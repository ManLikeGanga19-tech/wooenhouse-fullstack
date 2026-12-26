using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MimeKit;
using Npgsql;
using WoodenHousesAPI.Data;
using WoodenHousesAPI.Models;

using static WoodenHousesAPI.Common.LogSanitizer;
namespace WoodenHousesAPI.Services;

/// <summary>
/// Incoming mail when the domain's MX points at Resend. Resend has no IMAP, so
/// mail is pulled into the dashboard mailbox through its Received-emails API:
/// the <c>email.received</c> webhook ingests each message as it lands, and
/// <see cref="PollAsync"/> backfills anything a missed webhook left out.
/// </summary>
public interface IResendInboxService
{
    /// <summary>Fetches one received email from Resend and files it. Safe to call twice.</summary>
    Task<int> IngestAsync(string emailId, CancellationToken ct = default);

    /// <summary>Files every recent received email not yet in the dashboard.</summary>
    Task PollAsync(CancellationToken ct = default);

    /// <summary>
    /// Re-checks every received email already in Inbox or Junk against the
    /// current rules and lists the ones in the wrong folder; moves them only
    /// when <paramref name="apply"/> is true.
    /// </summary>
    Task<IReadOnlyList<Reclassification>> ReclassifyAsync(bool apply, CancellationToken ct = default);
}

public record Reclassification(string ExternalId, string From, string Subject, DateTime ReceivedAt, string FromFolder, string ToFolder);

public class ResendInboxService(
    HttpClient              http,
    AppDbContext            db,
    IOptions<MailboxConfig> cfg,
    IConfiguration          config,
    MailboxEvents           events,
    ILogger<ResendInboxService> logger) : IResendInboxService
{
    private const string ApiBase = "https://api.resend.com";
    // Resend's default limit is a few requests a second; stay under it.
    private static readonly TimeSpan PerRequestDelay = TimeSpan.FromMilliseconds(600);
    // After the first backfill, each poll only needs to look back this far.
    private static readonly TimeSpan PollWindow = TimeSpan.FromDays(2);

    private string ApiKey => config["Resend:ApiKey"] ?? string.Empty;

    // ── Webhook path ─────────────────────────────────────────────────────────

    public async Task<int> IngestAsync(string emailId, CancellationToken ct = default)
    {
        if (await db.InboxEmails.AnyAsync(e => e.ExternalId == emailId, ct)) return 0;

        using var doc = await GetJsonAsync($"/emails/receiving/{Uri.EscapeDataString(emailId)}", ct);
        var rows = BuildRows(doc.RootElement, cfg.Value);
        if (rows.Count == 0) return 0;

        if (rows[0].Folder == MailboxFolders.Junk && await IsKnownSenderAsync(rows[0].FromAddress, ct))
            foreach (var r in rows) r.Folder = MailboxFolders.Inbox;

        db.InboxEmails.AddRange(rows);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // The webhook and the backfill poll raced on the same message — already filed.
            db.ChangeTracker.Clear();
            return 0;
        }

        foreach (var account in rows.Select(r => r.AccountEmail).Distinct())
            events.Publish(account);

        logger.LogInformation("Received email {Id} filed for {Accounts}",
            Clean(emailId), string.Join(", ", rows.Select(r => MaskEmail(r.AccountEmail))));
        return rows.Count;
    }

    // ── Backfill path ────────────────────────────────────────────────────────

    public async Task PollAsync(CancellationToken ct = default)
    {
        var accounts = cfg.Value.Accounts.Where(a => !string.IsNullOrWhiteSpace(a.Email)).Select(a => a.Email).ToList();
        if (string.IsNullOrWhiteSpace(ApiKey) || ApiKey.StartsWith("YOUR_", StringComparison.Ordinal))
        {
            await RecordStatusAsync(accounts, "Resend API key is not configured on the server");
            return;
        }

        try
        {
            var firstRun = !await db.InboxEmails.AnyAsync(e => e.ExternalId != null, ct);
            var cutoff   = DateTime.UtcNow - (firstRun ? TimeSpan.FromDays(cfg.Value.ResendBackfillDays) : PollWindow);

            string? after = null;
            var filed = 0;
            while (!ct.IsCancellationRequested)
            {
                var path = "/emails/receiving?limit=100" + (after is null ? "" : $"&after={Uri.EscapeDataString(after)}");
                using var page = await GetJsonAsync(path, ct);
                var items = page.RootElement.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Array
                    ? d.EnumerateArray().ToList()
                    : [];
                if (items.Count == 0) break;

                var ids   = items.Select(i => Str(i, "id")).Where(id => id.Length > 0).ToList();
                var known = (await db.InboxEmails
                        .Where(e => e.ExternalId != null && ids.Contains(e.ExternalId))
                        .Select(e => e.ExternalId!)
                        .ToListAsync(ct))
                    .ToHashSet();

                var reachedCutoff = false;
                foreach (var item in items)
                {
                    if (ParseDate(Str(item, "created_at")) is { } at && at < cutoff) { reachedCutoff = true; break; }
                    var id = Str(item, "id");
                    if (id.Length == 0 || known.Contains(id)) continue;

                    await Task.Delay(PerRequestDelay, ct);
                    filed += await IngestAsync(id, ct);
                }

                var hasMore = page.RootElement.TryGetProperty("has_more", out var hm) && hm.ValueKind == JsonValueKind.True;
                if (reachedCutoff || !hasMore) break;
                after = ids[^1];
                await Task.Delay(PerRequestDelay, ct);
            }

            if (filed > 0) logger.LogInformation("Resend backfill filed {Count} emails", filed);
            await RecordStatusAsync(accounts, error: null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Resend inbox poll failed — {Msg}", Clean(ex.Message));
            await RecordStatusAsync(accounts, ex.Message);
        }
    }

    // ── One-off cleanup ──────────────────────────────────────────────────────

    public async Task<IReadOnlyList<Reclassification>> ReclassifyAsync(bool apply, CancellationToken ct = default)
    {
        var accounts = cfg.Value.Accounts.Where(a => !string.IsNullOrWhiteSpace(a.Email)).ToList();
        var groups = (await db.InboxEmails
                .Where(e => e.ExternalId != null && (e.Folder == MailboxFolders.Inbox || e.Folder == MailboxFolders.Junk))
                .ToListAsync(ct))
            .GroupBy(e => e.ExternalId!)
            .ToList();

        var changes = new List<Reclassification>();
        foreach (var group in groups)
        {
            await Task.Delay(PerRequestDelay, ct);
            JsonDocument doc;
            try { doc = await GetJsonAsync($"/emails/receiving/{Uri.EscapeDataString(group.Key)}", ct); }
            catch (HttpRequestException ex)
            {
                // Gone from Resend: leave it where it is rather than guess.
                logger.LogWarning("Skipped {Id}: {Msg}", Clean(group.Key), Clean(ex.Message));
                continue;
            }

            using (doc)
            {
                var (fromAddress, fromName) = ParseFrom(doc.RootElement);
                var target = IsPhishing(doc.RootElement, fromAddress, fromName, accounts)
                             && !await IsKnownSenderAsync(fromAddress, ct)
                    ? MailboxFolders.Junk
                    : MailboxFolders.Inbox;

                foreach (var row in group.Where(r => r.Folder != target))
                {
                    changes.Add(new Reclassification(group.Key,
                        string.IsNullOrEmpty(row.FromName) ? row.FromAddress : $"{row.FromName} <{row.FromAddress}>",
                        row.Subject, row.ReceivedAt, row.Folder, target));
                    if (apply) row.Folder = target;
                }
            }
        }

        if (apply && changes.Count > 0)
        {
            await db.SaveChangesAsync(ct);
            foreach (var account in groups.SelectMany(g => g).Select(r => r.AccountEmail).Distinct())
                events.Publish(account);
        }
        return changes;
    }

    /// <summary>
    /// Someone the business already deals with: a contact, a quote customer, a
    /// newsletter subscriber, or anyone we've emailed. Their mail always lands in
    /// the inbox, whatever the phishing rules say. Our own addresses never count —
    /// forging those is exactly what the phishing does.
    /// </summary>
    private async Task<bool> IsKnownSenderAsync(string address, CancellationToken ct)
    {
        var a = address.Trim().ToLowerInvariant();
        var at = a.LastIndexOf('@');
        if (at <= 0 || at == a.Length - 1) return false;
        if (OwnDomains(cfg.Value.Accounts).Contains(a[(at + 1)..])) return false;

        return await db.Contacts.AnyAsync(c => !c.IsSpam && c.Email.ToLower() == a, ct)
            || await db.Quotes.AnyAsync(q => q.CustomerEmail.ToLower() == a, ct)
            || await db.NewsletterSubscribers.AnyAsync(s => !s.IsSpam && s.Email.ToLower() == a, ct)
            || await db.EmailLogs.AnyAsync(l => l.Status == "sent" && l.ToAddress.ToLower() == a, ct)
            || await db.InboxEmails.AnyAsync(m => m.Folder == MailboxFolders.Sent && m.ToAddresses.ToLower().Contains(a), ct);
    }

    // ── Mapping ──────────────────────────────────────────────────────────────

    /// <summary>
    /// One row per dashboard account the message was addressed to — like a real
    /// mailbox, mail to info@ and sales@ shows in both. Mail to an address that
    /// isn't an account goes to the fallback account so nothing is lost.
    /// </summary>
    public static List<InboxEmail> BuildRows(JsonElement e, MailboxConfig cfg)
    {
        var id = Str(e, "id");
        if (id.Length == 0) return [];

        var to  = Addresses(e, "to");
        var cc  = Addresses(e, "cc");
        var recipients = to.Concat(cc)
            .Concat(Addresses(e, "bcc"))
            .Concat(Addresses(e, "received_for"))
            .Select(a => a.Trim().ToLowerInvariant())
            .ToHashSet();

        var accounts = cfg.Accounts.Where(a => !string.IsNullOrWhiteSpace(a.Email)).ToList();
        var targets  = accounts.Where(a => recipients.Contains(a.Email.ToLowerInvariant())).Select(a => a.Email).ToList();
        if (targets.Count == 0)
        {
            var fallback = !string.IsNullOrWhiteSpace(cfg.FallbackAccount) ? cfg.FallbackAccount : accounts.FirstOrDefault()?.Email;
            if (fallback is null) return [];
            targets.Add(fallback);
        }

        var html = NullIfEmpty(Str(e, "html"));
        var text = NullIfEmpty(Str(e, "text")) ?? (html is null ? null : HtmlToText(html));
        var hasAttachment = e.TryGetProperty("attachments", out var att)
            && att.ValueKind == JsonValueKind.Array
            && att.EnumerateArray().Any(a => Str(a, "content_disposition") != "inline");

        var (fromAddress, fromName) = ParseFrom(e);
        var folder = IsPhishing(e, fromAddress, fromName, accounts) ? MailboxFolders.Junk : MailboxFolders.Inbox;

        return targets.Select(account => new InboxEmail
        {
            AccountEmail  = account,
            Folder        = folder,
            FolderPath    = string.Empty,
            Uid           = null,
            ExternalId    = id,
            MessageId     = Str(e, "message_id"),
            Subject       = Str(e, "subject"),
            FromAddress   = fromAddress,
            FromName      = fromName,
            ToAddresses   = string.Join("; ", to),
            CcAddresses   = cc.Count > 0 ? string.Join("; ", cc) : null,
            TextBody      = text,
            HtmlBody      = html,
            HasAttachment = hasAttachment,
            ReceivedAt    = ParseDate(Str(e, "created_at")) ?? DateTime.UtcNow,
            SyncedAt      = DateTime.UtcNow,
        }).ToList();
    }

    /// <summary>
    /// Resend does no spam filtering, so the dashboard catches the phishing
    /// patterns aimed at this business: a forged own address (DMARC fail on our
    /// domain), our name worn as the display name of someone else's address
    /// ("Woodenhouseskenya via cPanel" &lt;support@elsewhere&gt;), "cPanel" in the
    /// sender name from an outside domain, and a From with no real address.
    /// A customer's own DMARC result is never held against
    /// them: forwarding and badly set-up company DNS make real mail fail it.
    /// </summary>
    public static bool IsPhishing(JsonElement e, string fromAddress, string fromName, IEnumerable<MailboxAccount> accounts)
    {
        var at = fromAddress.LastIndexOf('@');
        if (at <= 0 || at == fromAddress.Length - 1) return true;

        var ownDomains = OwnDomains(accounts);
        var senderDomain = fromAddress[(at + 1)..].ToLowerInvariant();
        if (ownDomains.Contains(senderDomain)) return FailsDmarc(e);

        var name = Regex.Replace(fromName.ToLowerInvariant(), "[^a-z0-9]", "");
        // The business doesn't use cPanel, so "cPanel Support" from an outside
        // domain is always a fake login-page lure.
        if (name.Contains("cpanel")) return true;
        return name.Length > 0 && ownDomains
            .Select(d => Regex.Replace(d.Split('.')[0], "[^a-z0-9]", ""))
            .Any(brand => brand.Length >= 6 && name.Contains(brand));
    }

    private static HashSet<string> OwnDomains(IEnumerable<MailboxAccount> accounts) =>
        accounts
            .Select(a => a.Email.Split('@').LastOrDefault()?.Trim().ToLowerInvariant() ?? "")
            .Where(d => d.Length > 0)
            .ToHashSet();

    /// <summary>
    /// True when the receiving server recorded <c>dmarc=fail</c>: the From domain
    /// didn't authorise the sender. That is how phishing forges our own address
    /// ("info@ to info@ — your messages are quarantined"), so it goes to Junk,
    /// still readable but out of the inbox.
    /// </summary>
    public static bool FailsDmarc(JsonElement e)
    {
        if (!e.TryGetProperty("headers", out var h) || h.ValueKind != JsonValueKind.Object) return false;
        foreach (var prop in h.EnumerateObject())
        {
            if (!prop.Name.Equals("authentication-results", StringComparison.OrdinalIgnoreCase)) continue;
            var values = prop.Value.ValueKind switch
            {
                JsonValueKind.String => [prop.Value.GetString() ?? ""],
                JsonValueKind.Array  => prop.Value.EnumerateArray()
                    .Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString() ?? "").ToList(),
                _ => new List<string>(),
            };
            if (values.Any(v => Regex.IsMatch(v, @"\bdmarc\s*=\s*fail\b", RegexOptions.IgnoreCase))) return true;
        }
        return false;
    }

    private static (string Address, string Name) ParseFrom(JsonElement e)
    {
        // The display name is only in the raw From header; "from" is the bare address.
        var header = e.TryGetProperty("headers", out var h) && h.ValueKind == JsonValueKind.Object ? Str(h, "from") : "";
        if (header.Length > 0 && MailboxAddress.TryParse(header, out var parsed))
            return (parsed.Address, parsed.Name ?? string.Empty);

        var raw = Str(e, "from");
        if (MailboxAddress.TryParse(raw, out var bare)) return (bare.Address, bare.Name ?? string.Empty);
        return (raw, string.Empty);
    }

    private static List<string> Addresses(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray()
                .Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() ?? "" : "")
                .Select(s => MailboxAddress.TryParse(s, out var m) ? m.Address : s)
                .Where(s => s.Length > 0)
                .ToList()
            : [];

    private static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? string.Empty
            : string.Empty;

    private static string? NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s;

    private static DateTime? ParseDate(string s) =>
        DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var d) ? d.UtcDateTime : null;

    private static string HtmlToText(string html)
    {
        var noBlocks = Regex.Replace(html, @"<(script|style|head)[^>]*>.*?</\1>", " ", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        var noTags   = Regex.Replace(noBlocks, "<[^>]+>", " ");
        return Regex.Replace(WebUtility.HtmlDecode(noTags), @"\s+", " ").Trim();
    }

    // ── Plumbing ─────────────────────────────────────────────────────────────

    private async Task<JsonDocument> GetJsonAsync(string path, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, ApiBase + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        using var res = await http.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode)
        {
            var body = await res.Content.ReadAsStringAsync(ct);
            var hint = res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                ? " — the API key needs full access (receiving is not covered by a sending-only key)"
                : string.Empty;
            throw new HttpRequestException(
                $"Resend {(int)res.StatusCode} on {path.Split('?')[0]}{hint}: {body[..Math.Min(200, body.Length)]}");
        }
        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
    }

    private async Task RecordStatusAsync(IEnumerable<string> accounts, string? error)
    {
        try
        {
            db.ChangeTracker.Clear();
            var now = DateTime.UtcNow;
            foreach (var account in accounts)
            {
                var status = await db.MailboxAccountStatuses.FindAsync(account);
                if (status is null)
                {
                    status = new MailboxAccountStatus { AccountEmail = account };
                    db.MailboxAccountStatuses.Add(status);
                }
                status.LastAttemptAt = now;
                status.LastError     = error is null ? null : Clean(error);
                if (error is null) status.LastSuccessAt = now;
            }
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not record mailbox status");
        }
    }
}
