using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using WoodenHousesAPI.Services;

using static WoodenHousesAPI.Common.LogSanitizer;
namespace WoodenHousesAPI.Controllers.Webhooks;

/// <summary>
/// Resend posts here when mail arrives for the domain (MX → Resend).
/// Configure in Resend → Webhooks: endpoint https://&lt;api host&gt;/api/webhooks/resend,
/// event <c>email.received</c>, and put its signing secret in Resend:WebhookSecret.
/// </summary>
[ApiController]
[Route("api/webhooks/resend")]
[AllowAnonymous]
public class ResendWebhookController(
    IResendInboxService     inbox,
    IOptions<MailboxConfig> cfg,
    IConfiguration          config,
    ILogger<ResendWebhookController> logger) : ControllerBase
{
    private const int MaxBodyBytes = 256 * 1024; // metadata only — bodies are fetched from the API

    [HttpPost]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<IActionResult> Receive(CancellationToken ct)
    {
        var secret = config["Resend:WebhookSecret"] ?? string.Empty;
        if (string.IsNullOrWhiteSpace(secret))
        {
            logger.LogError("Resend webhook received but Resend:WebhookSecret is not configured");
            return StatusCode(503); // Resend retries, so nothing is lost once it's set
        }

        string body;
        using (var reader = new StreamReader(Request.Body))
            body = await reader.ReadToEndAsync(ct);

        // Svix headers; paid plans may white-label them as webhook-*
        string? H(string name) =>
            Request.Headers.TryGetValue($"svix-{name}", out var v) || Request.Headers.TryGetValue($"webhook-{name}", out v)
                ? v.ToString() : null;

        if (!WebhookSignature.Verify(secret, H("id"), H("timestamp"), H("signature"), body, DateTimeOffset.UtcNow))
        {
            logger.LogWarning("Rejected Resend webhook with an invalid signature");
            return Unauthorized();
        }

        string? type, emailId;
        try
        {
            using var doc = JsonDocument.Parse(body);
            type    = doc.RootElement.TryGetProperty("type", out var t) ? t.GetString() : null;
            emailId = doc.RootElement.TryGetProperty("data", out var d) && d.TryGetProperty("email_id", out var id)
                ? id.GetString() : null;
        }
        catch (JsonException)
        {
            return BadRequest();
        }

        // Other event types (delivered, bounced…) aren't for the inbox — acknowledge them
        if (type != "email.received" || string.IsNullOrEmpty(emailId)) return Ok();

        if (!cfg.Value.UsesResend)
        {
            logger.LogWarning("Resend delivered inbound email {Id} but Mailboxes:Provider is not 'resend'; ignoring", Clean(emailId));
            return Ok();
        }

        try
        {
            await inbox.IngestAsync(emailId, ct);
            return Ok();
        }
        catch (Exception ex)
        {
            // Non-2xx makes Resend retry; the backfill poll is a second safety net
            logger.LogError(ex, "Could not file received email {Id}", Clean(emailId));
            return StatusCode(502);
        }
    }
}
