using MimeKit;
using WoodenHousesAPI.Models;

namespace WoodenHousesAPI.Services;

/// <summary>
/// Mailbox write-back when mail is received through Resend: there is no IMAP
/// server behind the dashboard, so the database is the mailbox and read, star,
/// move and delete are applied there only.
/// </summary>
public class LocalMailStore : IImapService
{
    public Task SyncAccountAsync(MailboxAccount account, CancellationToken ct = default) => Task.CompletedTask;

    public Task SetFlagsAsync(InboxEmail email, bool? isRead, bool? isStarred, CancellationToken ct = default) => Task.CompletedTask;

    public Task MoveAsync(InboxEmail email, string targetFolder, CancellationToken ct = default)
    {
        email.Folder = targetFolder;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(InboxEmail email, CancellationToken ct = default) => Task.CompletedTask;

    public Task<(string FolderPath, long? Uid)?> AppendSentAsync(MailboxAccount account, MimeMessage message, CancellationToken ct = default)
        => Task.FromResult<(string FolderPath, long? Uid)?>(null);
}
