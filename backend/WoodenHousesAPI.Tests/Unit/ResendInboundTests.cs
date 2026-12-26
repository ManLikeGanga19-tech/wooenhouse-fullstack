using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WoodenHousesAPI.Services;

namespace WoodenHousesAPI.Tests.Unit;

public class ResendInboundTests
{
    // ─── Webhook signature ──────────────────────────────────────────────────

    private static readonly byte[] Key    = Encoding.UTF8.GetBytes("test-webhook-signing-key-32bytes");
    private static readonly string Secret = "whsec_" + Convert.ToBase64String(Key);
    private const string Body = """{"type":"email.received","data":{"email_id":"abc"}}""";

    private static string Sign(string id, string ts, string body) =>
        "v1," + Convert.ToBase64String(HMACSHA256.HashData(Key, Encoding.UTF8.GetBytes($"{id}.{ts}.{body}")));

    private static (string Ts, DateTimeOffset Now) Clock()
    {
        var now = DateTimeOffset.UtcNow;
        return (now.ToUnixTimeSeconds().ToString(), now);
    }

    [Fact]
    public void Signature_Valid_IsAccepted()
    {
        var (ts, now) = Clock();
        WebhookSignature.Verify(Secret, "msg_1", ts, Sign("msg_1", ts, Body), Body, now).Should().BeTrue();
    }

    [Fact]
    public void Signature_AnyOfSeveral_IsAccepted()
    {
        var (ts, now) = Clock();
        var header = "v1,AAAA " + Sign("msg_1", ts, Body);
        WebhookSignature.Verify(Secret, "msg_1", ts, header, Body, now).Should().BeTrue();
    }

    [Fact]
    public void Signature_TamperedBody_IsRejected()
    {
        var (ts, now) = Clock();
        WebhookSignature.Verify(Secret, "msg_1", ts, Sign("msg_1", ts, Body), Body.Replace("abc", "xyz"), now)
            .Should().BeFalse();
    }

    [Fact]
    public void Signature_OldTimestamp_IsRejected()
    {
        var now = DateTimeOffset.UtcNow;
        var ts  = now.AddMinutes(-10).ToUnixTimeSeconds().ToString();
        WebhookSignature.Verify(Secret, "msg_1", ts, Sign("msg_1", ts, Body), Body, now).Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("whsec_not-base64!!")]
    public void Signature_BadSecret_IsRejected(string secret)
    {
        var (ts, now) = Clock();
        WebhookSignature.Verify(secret, "msg_1", ts, Sign("msg_1", ts, Body), Body, now).Should().BeFalse();
    }

    // ─── Mapping a received email onto mailboxes ────────────────────────────

    private static readonly MailboxConfig Cfg = new()
    {
        Provider        = MailboxConfig.ProviderResend,
        FallbackAccount = "info@woodenhouseskenya.com",
        Accounts =
        [
            new() { Email = "director@woodenhouseskenya.com" },
            new() { Email = "info@woodenhouseskenya.com" },
            new() { Email = "sales@woodenhouseskenya.com" },
        ],
    };

    private static JsonElement Received(string to, string cc = "[]", string html = "<p>Hello <b>there</b></p>", string text = "") =>
        JsonDocument.Parse($$"""
        {
          "object": "email",
          "id": "56761188-7520-42d8-8898-ff6fc54ce618",
          "to": {{to}},
          "cc": {{cc}},
          "bcc": [],
          "received_for": [],
          "from": "jane@example.com",
          "headers": { "from": "Jane Client <jane@example.com>" },
          "created_at": "2026-12-01T09:30:00.000Z",
          "subject": "Quote for a 3-bedroom",
          "message_id": "<111@example.com>",
          "html": {{JsonSerializer.Serialize(html)}},
          "text": {{JsonSerializer.Serialize(text)}},
          "attachments": [ { "id": "a1", "filename": "plan.pdf", "content_disposition": "attachment" } ]
        }
        """).RootElement;

    [Fact]
    public void Rows_FiledInEveryAddressedAccount()
    {
        var rows = ResendInboxService.BuildRows(
            Received("""["Sales@WoodenHousesKenya.com"]""", """["director@woodenhouseskenya.com"]"""), Cfg);

        rows.Select(r => r.AccountEmail).Should().BeEquivalentTo(
            ["sales@woodenhouseskenya.com", "director@woodenhouseskenya.com"]);
        rows.Should().AllSatisfy(r =>
        {
            r.Folder.Should().Be("inbox");
            r.ExternalId.Should().Be("56761188-7520-42d8-8898-ff6fc54ce618");
            r.FromAddress.Should().Be("jane@example.com");
            r.FromName.Should().Be("Jane Client");
            r.Subject.Should().Be("Quote for a 3-bedroom");
            r.HasAttachment.Should().BeTrue();
            r.IsRead.Should().BeFalse();
            r.ReceivedAt.Should().Be(new DateTime(2026, 12, 1, 9, 30, 0, DateTimeKind.Utc));
        });
    }

    [Fact]
    public void Rows_UnknownAddress_GoesToFallback()
    {
        var rows = ResendInboxService.BuildRows(Received("""["hello@woodenhouseskenya.com"]"""), Cfg);
        rows.Should().ContainSingle().Which.AccountEmail.Should().Be("info@woodenhouseskenya.com");
    }

    [Fact]
    public void Rows_HtmlOnly_GetsTextPreview()
    {
        var row = ResendInboxService.BuildRows(Received("""["info@woodenhouseskenya.com"]"""), Cfg).Single();
        row.TextBody.Should().Be("Hello there");
        row.HtmlBody.Should().Contain("<b>there</b>");
    }

    // ─── Spoofed sender ─────────────────────────────────────────────────────

    private static JsonElement WithAuthResults(string headerJson) =>
        JsonDocument.Parse($$$"""
        {"id":"spoof-1","from":"info@woodenhouseskenya.com","to":["info@woodenhouseskenya.com"],
         "subject":"Messages have been blocked","html":"<p>x</p>","created_at":"2026-12-21T20:45:27Z",
         "headers":{"authentication-results":{{{headerJson}}}}}
        """).RootElement;

    [Fact]
    public void Rows_DmarcFail_GoesToJunk()
    {
        var e = WithAuthResults("\"receive.forge.rmta.net; spf=softfail smtp.mailfrom=info@woodenhouseskenya.com; dkim=none; dmarc=fail (p=none) header.from=woodenhouseskenya.com\"");
        ResendInboxService.BuildRows(e, Cfg).Single().Folder.Should().Be("junk");
    }

    [Fact]
    public void Rows_DmarcFail_InHeaderArray_GoesToJunk()
    {
        var e = WithAuthResults("""["mx.example; dmarc=pass", "receive.forge.rmta.net; DMARC=Fail"]""");
        ResendInboxService.BuildRows(e, Cfg).Single().Folder.Should().Be("junk");
    }

    [Fact]
    public void Rows_DmarcPass_StaysInInbox()
    {
        var e = WithAuthResults("\"receive.forge.rmta.net; spf=pass; dkim=pass; dmarc=pass header.from=example.com\"");
        ResendInboxService.BuildRows(e, Cfg).Single().Folder.Should().Be("inbox");
    }

    [Fact]
    public void Rows_CustomerFailingDmarc_StaysInInbox()
    {
        // Forwarded or badly set-up customer mail fails DMARC for *their* domain: still a customer.
        var e = FromHeader("\"\\\"Jane Client\\\" <jane@example.com>\"",
            "mx; spf=softfail; dkim=none; dmarc=fail (p=none) header.from=example.com");
        Junk(e).Should().BeFalse();
    }

    [Fact]
    public void Rows_OwnAddressPassingDmarc_StaysInInbox()
    {
        var e = FromHeader("\"info@woodenhouseskenya.com\"",
            "mx; spf=pass; dkim=pass; dmarc=pass header.from=woodenhouseskenya.com");
        Junk(e).Should().BeFalse();
    }

    private static JsonElement FromHeader(string fromJson, string auth) =>
        JsonDocument.Parse($$$"""
        {"id":"p-1","from":"x","to":["info@woodenhouseskenya.com"],"subject":"s","html":"<p>x</p>",
         "created_at":"2026-12-21T11:35:29Z",
         "headers":{"from":{{{fromJson}}},"authentication-results":"{{{auth}}}"}}
        """).RootElement;

    [Fact]
    public void Rows_OurNameOnAnotherDomain_GoesToJunk()
    {
        var e = FromHeader("\"\\\"Woodenhouseskenya  via cPanel\\\" <support@saillingsport.net>\"",
            "mx; spf=pass; dkim=pass; dmarc=pass header.from=saillingsport.net");
        ResendInboxService.BuildRows(e, Cfg).Single().Folder.Should().Be("junk");
    }

    [Theory]
    [InlineData("\"\\\"CPanel Support\\\" <duaa@grueningretours.com>\"")]
    [InlineData("\"\\\"c-Panel Admin\\\" <alerts@example.net>\"")]
    public void Rows_CpanelNameFromOutside_GoesToJunk(string from)
    {
        var e = FromHeader(from, "mx; spf=pass; dkim=pass; dmarc=pass header.from=grueningretours.com");
        Junk(e).Should().BeTrue();
    }

    [Fact]
    public void Rows_FromWithoutAddress_GoesToJunk()
    {
        var e = FromHeader("\"\\\"NOREPLY\\\" <woodenhouseskenya.com>\"", "mx; spf=none; dkim=none; dmarc=none");
        Junk(e).Should().BeTrue();
    }

    private static bool Junk(JsonElement e) => ResendInboxService.BuildRows(e, Cfg).Single().Folder == "junk";

    [Theory]
    [InlineData("\"Jane Client <jane@example.com>\"")]
    [InlineData("\"Alex Kamau <alex@letsdrift.co.ke>\"")]
    [InlineData("\"Wooden Houses Kenya <info@woodenhouseskenya.com>\"")]
    public void Rows_OrdinarySender_StaysInInbox(string from)
    {
        var e = FromHeader(from, "mx; spf=pass; dkim=pass; dmarc=pass");
        Junk(e).Should().BeFalse();
    }
}
