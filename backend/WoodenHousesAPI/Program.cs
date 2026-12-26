using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using Resend;
using Serilog;
using SerilogLog = Serilog.Log;
using WoodenHousesAPI.Data;
using WoodenHousesAPI.Middleware;
using WoodenHousesAPI.Services;

// ─── Container healthcheck probe ─────────────────────────────────────────────
// Self-contained: the Docker HEALTHCHECK runs `dotnet WoodenHousesAPI.dll
// --healthcheck`, which hits /health with the app's own runtime and exits 0/1 —
// no curl/wget/apt in the image (smaller, builds offline).
if (args.Contains("--healthcheck"))
{
    try
    {
        using var hc = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        // Use "localhost", NOT "127.0.0.1": Host Filtering (AllowedHosts) rejects
        // any Host header not in its allow-list with 400 "Invalid Hostname". The
        // list includes "localhost" but not the bare IP — hitting 127.0.0.1 makes
        // the probe 400 and the container is wrongly marked unhealthy.
        var resp = await hc.GetAsync("http://localhost:8080/health");
        Environment.Exit(resp.IsSuccessStatusCode ? 0 : 1);
    }
    catch { Environment.Exit(1); }
}

// ─── Serilog early init (captures startup errors too) ────────────────────────
SerilogLog.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);

    // ─── Kestrel — raise body size limit for large image/video uploads ────────
    builder.WebHost.ConfigureKestrel(opts =>
        opts.Limits.MaxRequestBodySize = 200L * 1024 * 1024); // 200 MB

    // ─── Serilog ─────────────────────────────────────────────────────────────
    builder.Host.UseSerilog((ctx, lc) => lc
        .ReadFrom.Configuration(ctx.Configuration)
        .Enrich.FromLogContext()
        .Enrich.WithProperty("Application", "WoodenHousesAPI")
        .WriteTo.Console(outputTemplate:
            "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj} {Properties:j}{NewLine}{Exception}")
        .WriteTo.File(
            path: "logs/api-.log",
            rollingInterval: RollingInterval.Day,
            retainedFileCountLimit: 30,
            outputTemplate:
                "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {Message:lj} {Properties:j}{NewLine}{Exception}"
        )
    );

    // ─── Database ─────────────────────────────────────────────────────────────
    builder.Services.AddDbContext<AppDbContext>(options =>
    {
        options.UseNpgsql(
            builder.Configuration.GetConnectionString("DefaultConnection"),
            npgsql => npgsql.EnableRetryOnFailure(
                maxRetryCount: 5,
                maxRetryDelay: TimeSpan.FromSeconds(10),
                errorCodesToAdd: null
            )
        );

        // EnableSensitiveDataLogging intentionally omitted — keep SQL params out of logs
    });

    // ─── Authentication (JWT) ─────────────────────────────────────────────────
    var jwtKey = builder.Configuration["Jwt:Key"]
        ?? throw new InvalidOperationException("Jwt:Key is not configured.");

    if (jwtKey.Length < 64)
        throw new InvalidOperationException("Jwt:Key must be at least 64 characters. Generate one with: openssl rand -base64 64");

    builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddJwtBearer(options =>
        {
            // Keep original JWT claim names (email, sub, etc.) instead of
            // mapping them to the long ClaimTypes.* URIs
            options.MapInboundClaims = false;

            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer           = true,
                ValidateAudience         = true,
                ValidateLifetime         = true,
                ValidateIssuerSigningKey = true,
                ValidIssuer              = builder.Configuration["Jwt:Issuer"],
                ValidAudience            = builder.Configuration["Jwt:Audience"],
                IssuerSigningKey         = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey)),
                ClockSkew                = TimeSpan.Zero, // No tolerance — token expires exactly on time
            };

            // Also read JWT from httpOnly cookie (for browser clients)
            options.Events = new JwtBearerEvents
            {
                OnMessageReceived = ctx =>
                {
                    // Try Authorization header first, then fall back to cookie
                    if (ctx.Request.Cookies.TryGetValue("wh_access_token", out var cookieToken))
                        ctx.Token ??= cookieToken;
                    return Task.CompletedTask;
                },
            };
        });

    builder.Services.AddAuthorization();

    // ─── CORS ─────────────────────────────────────────────────────────────────
    var allowedOrigins = builder.Configuration["Cors:AllowedOrigins"]
        ?.Split(",", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        ?? ["http://localhost:3000"];

    builder.Services.AddCors(options =>
    {
        options.AddPolicy("AllowFrontend", policy =>
            policy
                .WithOrigins(allowedOrigins)
                .AllowAnyHeader()
                .AllowAnyMethod()
                .AllowCredentials() // Required for httpOnly cookies
        );
    });

    // ─── Forwarded headers (behind Cloudflare → Caddy) ────────────────────────
    // Make scheme/host/RemoteIp reflect the real request, not the reverse proxy.
    // The app container is reachable ONLY via Caddy on the Docker network, so the
    // upstream is trusted (KnownProxies/Networks cleared → accept the forwarded
    // headers). Client-IP for rate limiting is resolved separately via ClientIp.
    builder.Services.Configure<ForwardedHeadersOptions>(o =>
    {
        o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        o.KnownNetworks.Clear();
        o.KnownProxies.Clear();
    });

    // ─── Rate Limiting ────────────────────────────────────────────────────────
    builder.Services.AddRateLimiter(options =>
    {
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

        var isTest = builder.Environment.IsEnvironment("Testing");

        // Partition on the REAL client IP (CF-Connecting-IP → X-Forwarded-For → peer)
        // so limits are per-user. A non-partitioned limiter behind Cloudflare/Caddy
        // would either be global (one user locks out everyone) or key on the proxy.

        // Strict: contact form & auth — 5 req/min per client (unlimited in tests)
        options.AddPolicy("strict", httpContext =>
            RateLimitPartition.GetFixedWindowLimiter(
                partitionKey: WoodenHousesAPI.Common.ClientIp.Get(httpContext),
                factory: _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit          = isTest ? int.MaxValue : 5,
                    Window               = TimeSpan.FromMinutes(1),
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                    QueueLimit           = isTest ? int.MaxValue : 0,
                }));

        // Standard: general API — 60 req/min per client (unlimited in tests)
        options.AddPolicy("standard", httpContext =>
            RateLimitPartition.GetFixedWindowLimiter(
                partitionKey: WoodenHousesAPI.Common.ClientIp.Get(httpContext),
                factory: _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit          = isTest ? int.MaxValue : 60,
                    Window               = TimeSpan.FromMinutes(1),
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                    QueueLimit           = isTest ? int.MaxValue : 2,
                }));
    });

    // ─── Response Compression ─────────────────────────────────────────────────
    builder.Services.AddResponseCompression(options =>
    {
        options.EnableForHttps = true;
        options.Providers.Add<BrotliCompressionProvider>();
        options.Providers.Add<GzipCompressionProvider>();
    });

    // ─── Response Caching ─────────────────────────────────────────────────────
    builder.Services.AddResponseCaching();

    // ─── HTTP Context ─────────────────────────────────────────────────────────
    builder.Services.AddHttpContextAccessor();

    // ─── Memory Cache ─────────────────────────────────────────────────────────
    builder.Services.AddMemoryCache();

    // ─── Application Services ─────────────────────────────────────────────────
    builder.Services.AddScoped<IAuthService, AuthService>();
    builder.Services.AddScoped<IEmailService, EmailService>();
    builder.Services.AddScoped<IAuditService, AuditService>();
    builder.Services.AddHttpClient<IRecaptchaService, RecaptchaService>();

    // Resend — transactional email via HTTPS (replaces SMTP which is blocked on Render)
    builder.Services.AddOptions();
    builder.Services.AddHttpClient<ResendClient>();
    builder.Services.Configure<ResendClientOptions>(o =>
    {
        o.ApiToken = builder.Configuration["Resend:ApiKey"] ?? string.Empty;
    });

    // Object storage: Contabo Object Storage (S3-compatible) in production;
    // fall back to local disk when S3 is not configured (dev).
    builder.Services.Configure<S3Settings>(builder.Configuration.GetSection("S3"));
    if (!string.IsNullOrWhiteSpace(builder.Configuration["S3:Bucket"]))
    {
        builder.Services.AddSingleton<Amazon.S3.IAmazonS3>(_ =>
        {
            var s3 = builder.Configuration.GetSection("S3").Get<S3Settings>()!;
            return new Amazon.S3.AmazonS3Client(
                s3.AccessKey, s3.SecretKey,
                new Amazon.S3.AmazonS3Config
                {
                    ServiceURL            = s3.ServiceUrl,
                    ForcePathStyle        = true,             // Contabo uses path-style addressing
                    AuthenticationRegion  = s3.Region,
                });
        });
        builder.Services.AddScoped<IFileService, S3FileService>();
    }
    else
    {
        builder.Services.AddScoped<IFileService, FileService>();
    }

    // ─── Claude AI Agent Services ─────────────────────────────────────────────
    builder.Services.Configure<ClaudeSettings>(
        builder.Configuration.GetSection("Claude"));
    // Explicit timeout so a stuck Claude call can't hold an agent/thread for the
    // default 100s. Concurrency is bounded inside ClaudeService (see the gate).
    builder.Services.AddHttpClient<IClaudeService, ClaudeService>(c =>
        c.Timeout = TimeSpan.FromSeconds(60));
    builder.Services.AddScoped<IAgentContextService, AgentContextService>();
    builder.Services.AddScoped<ISalesAgentService,    SalesAgentService>();
    builder.Services.AddScoped<IQuoteAgentService,    QuoteAgentService>();
    builder.Services.AddScoped<IFollowupAgentService, FollowupAgentService>();
    builder.Services.AddScoped<IAccountsAgentService, AccountsAgentService>();

    // Scheduled background agents
    builder.Services.AddHostedService<FollowupSchedulerService>();
    builder.Services.AddHostedService<AccountsSchedulerService>();

    // ─── Mailbox (IMAP) ───────────────────────────────────────────────────────
    builder.Services.Configure<MailboxConfig>(
        builder.Configuration.GetSection("Mailboxes"));
    // Resend mode: MX points at Resend, mail comes in by webhook and the
    // dashboard DB is the mailbox. IMAP mode: two-way sync with cPanel.
    var mailboxProvider = builder.Configuration["Mailboxes:Provider"] ?? MailboxConfig.ProviderImap;
    if (mailboxProvider.Equals(MailboxConfig.ProviderResend, StringComparison.OrdinalIgnoreCase))
        builder.Services.AddScoped<IImapService, LocalMailStore>();
    else
        builder.Services.AddScoped<IImapService, ImapService>();
    builder.Services.AddSingleton<MailboxEvents>();
    builder.Services.AddHttpClient<IResendInboxService, ResendInboxService>(c => c.Timeout = TimeSpan.FromSeconds(30));
    builder.Services.AddSingleton<MailboxSyncService>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<MailboxSyncService>());

    // ─── Controllers ─────────────────────────────────────────────────────────
    builder.Services.AddControllers(options =>
    {
        // Return 406 if client requests unsupported format
        options.ReturnHttpNotAcceptable = true;
    })
    .AddJsonOptions(options =>
    {
        // Break circular references (e.g. Quote → LineItems → Quote)
        // instead of throwing an exception
        options.JsonSerializerOptions.ReferenceHandler =
            System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles;
    });

    // ─── Health Checks ────────────────────────────────────────────────────────
    builder.Services.AddHealthChecks()
        .AddCheck("self", () => Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Healthy());

    // ─── Swagger (Dev + Staging only) ─────────────────────────────────────────
    builder.Services.AddEndpointsApiExplorer();
    builder.Services.AddSwaggerGen(c =>
    {
        c.SwaggerDoc("v1", new OpenApiInfo
        {
            Title       = "Wooden Houses Kenya API",
            Version     = "v1",
            Description = "REST API for woodenhouseskenya.com — public + admin endpoints.",
            Contact     = new OpenApiContact
            {
                Name  = "Wooden Houses Kenya",
                Email = "info@woodenhouseskenya.com",
            },
        });

        c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
        {
            In          = ParameterLocation.Header,
            Description = "Enter: Bearer {token}",
            Name        = "Authorization",
            Type        = SecuritySchemeType.Http,
            Scheme      = "bearer",
            BearerFormat = "JWT",
        });

        c.AddSecurityRequirement(new OpenApiSecurityRequirement
        {
            {
                new OpenApiSecurityScheme
                {
                    Reference = new OpenApiReference
                    {
                        Type = ReferenceType.SecurityScheme,
                        Id   = "Bearer",
                    },
                },
                Array.Empty<string>()
            },
        });
    });

    // ─── Build App ────────────────────────────────────────────────────────────
    var app = builder.Build();

    // ─── Run Migrations + Seed ────────────────────────────────────────────────
    using (var scope = app.Services.CreateScope())
    {
        var db     = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
        var config = scope.ServiceProvider.GetRequiredService<IConfiguration>();

        try
        {
            logger.LogInformation("Applying database migrations...");
            await db.Database.MigrateAsync();
            logger.LogInformation("Migrations applied successfully.");

            await DatabaseSeeder.SeedAsync(db, config, logger);
        }
        catch (Exception ex)
        {
            logger.LogCritical(ex, "Failed to apply migrations. Shutting down.");
            throw;
        }
    }

    // ─── One-off: re-sort received mail into Inbox / Junk ─────────────────────
    // `dotnet WoodenHousesAPI.dll --reclassify-junk` lists what would move;
    // add `--apply` to move it. Exits without starting the web server.
    if (args.Contains("--reclassify-junk"))
    {
        var apply = args.Contains("--apply");
        using var scope = app.Services.CreateScope();
        var inbox   = scope.ServiceProvider.GetRequiredService<IResendInboxService>();
        var changes = await inbox.ReclassifyAsync(apply);
        foreach (var c in changes)
            Console.WriteLine($"{c.ReceivedAt:yyyy-MM-dd HH:mm}  {c.FromFolder,-5} -> {c.ToFolder,-5}  {c.From}  |  {c.Subject}");
        Console.WriteLine(apply
            ? $"Moved {changes.Count} email(s)."
            : $"{changes.Count} email(s) would move. Run again with --apply to move them.");
        return;
    }

    // ─── Middleware Pipeline (ORDER MATTERS) ──────────────────────────────────

    // 1. Exception handler — must be first so it catches everything below
    // MUST be first: rewrite scheme/RemoteIp from Caddy's forwarded headers
    // before anything (rate limiting, auth, redirects) reads them.
    app.UseForwardedHeaders();

    app.UseMiddleware<ExceptionMiddleware>();

    // 2. Security headers
    app.UseMiddleware<SecurityHeadersMiddleware>();

    // 3. HTTPS redirect in production
    if (!app.Environment.IsDevelopment())
        app.UseHttpsRedirection();

    // 4. Response compression
    app.UseResponseCompression();

    // 5. Response caching
    app.UseResponseCaching();

    // 6. Serilog request logging
    app.UseSerilogRequestLogging(options =>
    {
        options.MessageTemplate =
            "HTTP {RequestMethod} {RequestPath} responded {StatusCode} in {Elapsed:0.0000} ms";
    });

    // 7. Swagger — only in non-production environments
    if (!app.Environment.IsProduction())
    {
        app.UseSwagger();
        app.UseSwaggerUI(c =>
        {
            c.SwaggerEndpoint("/swagger/v1/swagger.json", "Wooden Houses Kenya API v1");
            c.RoutePrefix = "swagger";
        });
    }

    // 8. Static files (uploaded images)
    app.UseStaticFiles();

    // 9. Rate limiting
    app.UseRateLimiter();

    // 10. CORS — before auth
    app.UseCors("AllowFrontend");

    // 11. Auth
    app.UseAuthentication();
    app.UseAuthorization();

    // 12. Health check endpoint
    app.MapHealthChecks("/health");

    // 13. Controllers
    app.MapControllers();

    SerilogLog.Information("Wooden Houses Kenya API starting on {Environment}",
        app.Environment.EnvironmentName);

    await app.RunAsync();
}
catch (Exception ex) when (ex is not HostAbortedException)
{
    SerilogLog.Fatal(ex, "Application startup failed.");
}
finally
{
    SerilogLog.CloseAndFlush();
}

// Required so WebApplicationFactory<Program> works in integration tests
public partial class Program { }
