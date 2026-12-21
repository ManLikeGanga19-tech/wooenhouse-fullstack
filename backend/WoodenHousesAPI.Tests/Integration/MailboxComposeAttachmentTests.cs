using System.Net.Http.Json;
using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using WoodenHousesAPI.Services;
using WoodenHousesAPI.Tests.Integration.Helpers;

namespace WoodenHousesAPI.Tests.Integration;

[Collection("Integration")]
public class MailboxComposeAttachmentTests(TestWebApplicationFactory factory)
{
    private const string From = "info@woodenhouseskenya.com";

    private async Task<(HttpClient Client, CapturingEmailService Sent)> ClientAsync()
    {
        var sent = new CapturingEmailService();
        var app = factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Mailboxes:Provider", "resend");
            b.UseSetting("Mailboxes:Accounts:0:Email", From);
            b.UseSetting("Mailboxes:Accounts:0:DisplayName", "Wooden Houses Kenya");
            b.ConfigureTestServices(s => s.AddSingleton<IEmailService>(sent));
        });
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync("/api/auth/login", new
        {
            email    = TestWebApplicationFactory.AdminEmail,
            password = TestWebApplicationFactory.AdminPassword,
        });
        login.EnsureSuccessStatusCode();
        return (client, sent);
    }

    private static MultipartFormDataContent Form(params (string Name, byte[] Bytes, string Type)[] files)
    {
        var form = new MultipartFormDataContent
        {
            { new StringContent(From), "from" },
            { new StringContent("client@example.com"), "to" },
            { new StringContent("House plans"), "subject" },
            { new StringContent("Please find the plans attached."), "body" },
        };
        foreach (var (name, bytes, type) in files)
        {
            var part = new ByteArrayContent(bytes);
            part.Headers.ContentType = new(type);
            form.Add(part, "attachments", name);
        }
        return form;
    }

    [Fact]
    public async Task Compose_WithFileAndImage_SendsBothAttachments()
    {
        var (client, sent) = await ClientAsync();
        var pdf = Encoding.ASCII.GetBytes("%PDF-1.7 plans");
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

        var res = await client.PostAsync("/api/admin/mailbox/compose",
            Form(("plans.pdf", pdf, "application/pdf"), ("site.png", png, "image/png")));

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        sent.Attachments.Should().NotBeNull();
        sent.Attachments!.Select(a => a.FileName).Should().Equal("plans.pdf", "site.png");
        sent.Attachments![0].Content.Should().Equal(pdf);
        sent.Attachments![1].ContentType.Should().Be("image/png");
    }

    [Fact]
    public async Task Compose_WithOneFile_SendsItAndFilesSentCopyWithPaperclip()
    {
        var (client, sent) = await ClientAsync();
        var pdf = Encoding.ASCII.GetBytes("%PDF-1.7 quotation");

        var res = await client.PostAsync("/api/admin/mailbox/compose",
            Form(("quotation.pdf", pdf, "application/pdf")));

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        sent.Calls.Should().Be(1);
        sent.Attachments.Should().ContainSingle();
        sent.Attachments![0].FileName.Should().Be("quotation.pdf");
        sent.Attachments![0].ContentType.Should().Be("application/pdf");
        sent.Attachments![0].Content.Should().Equal(pdf);

        var id = (await res.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("id").GetString();
        var detail = await client.GetFromJsonAsync<System.Text.Json.JsonElement>($"/api/admin/mailbox/emails/{id}");
        detail.GetProperty("folder").GetString().Should().Be("sent");
        detail.GetProperty("hasAttachment").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Compose_WithoutAttachments_StillSends()
    {
        var (client, sent) = await ClientAsync();
        var res = await client.PostAsync("/api/admin/mailbox/compose", Form());
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        sent.Calls.Should().Be(1);
        sent.Attachments.Should().BeEmpty();
    }

    [Theory]
    [InlineData("archive.zip")]
    [InlineData("renamed-zip.pdf")] // zip bytes behind a harmless-looking name
    public async Task Compose_WithZip_IsRefusedAndNothingSent(string name)
    {
        var (client, sent) = await ClientAsync();
        var zip = new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x14, 0x00, 0x00, 0x00 };

        var res = await client.PostAsync("/api/admin/mailbox/compose", Form((name, zip, "application/octet-stream")));

        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("security");
        sent.Calls.Should().Be(0);
    }

    private sealed class CapturingEmailService : IEmailService
    {
        public int Calls;
        public IReadOnlyList<MailAttachment>? Attachments;

        public Task ComposeEmailAsync(string fromAddress, string fromDisplay, string toEmail, string subject,
            string htmlBody, string? cc = null, string? inReplyTo = null, IReadOnlyList<MailAttachment>? attachments = null)
        {
            Calls++;
            Attachments = attachments;
            return Task.CompletedTask;
        }

        public Task SendContactNotificationAsync(string fromName, string fromEmail, string? message) => Task.CompletedTask;
        public Task SendContactAutoReplyAsync(string toEmail, string toName) => Task.CompletedTask;
        public Task SendQuoteToCustomerAsync(string toEmail, string customerName, string quoteNumber, string quoteHtml) => Task.CompletedTask;
        public Task SendNewsletterAsync(IEnumerable<string> recipients, string subject, string htmlBody) => Task.CompletedTask;
        public Task SendNewsletterWelcomeAsync(string toEmail, string? name) => Task.CompletedTask;
        public Task SendNewsletterSubscriptionAlertAsync(string email, string? name) => Task.CompletedTask;
        public Task SendNewsletterBroadcastAsync(IEnumerable<string> recipients, string subject, string content) => Task.CompletedTask;
        public Task SendAgentEmailAsync(string toEmail, string subject, string htmlBody, CancellationToken ct = default) => Task.CompletedTask;
        public Task ResendEmailAsync(string fromAddress, string toEmail, string subject, string htmlBody) => Task.CompletedTask;
        public Task SendAdminReportAsync(string toEmail, string subject, string htmlBody) => Task.CompletedTask;
        public Task SendSystemUpdateAsync(IEnumerable<string> recipients, string subject, string message) => Task.CompletedTask;
    }
}
