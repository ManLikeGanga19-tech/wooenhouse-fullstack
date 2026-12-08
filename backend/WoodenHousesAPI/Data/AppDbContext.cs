using Microsoft.EntityFrameworkCore;
using WoodenHousesAPI.Models;

namespace WoodenHousesAPI.Data;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<AdminUser>             AdminUsers             => Set<AdminUser>();
    public DbSet<Contact>               Contacts               => Set<Contact>();
    public DbSet<Quote>                 Quotes                 => Set<Quote>();
    public DbSet<QuoteLineItem>         QuoteLineItems         => Set<QuoteLineItem>();
    public DbSet<NewsletterSubscriber>  NewsletterSubscribers  => Set<NewsletterSubscriber>();
    public DbSet<Project>               Projects               => Set<Project>();
    public DbSet<Service>               Services               => Set<Service>();
    public DbSet<SiteSetting>           SiteSettings           => Set<SiteSetting>();
    public DbSet<BlogPost>              BlogPosts              => Set<BlogPost>();
    public DbSet<EmailLog>              EmailLogs              => Set<EmailLog>();
    public DbSet<AuditLog>              AuditLogs              => Set<AuditLog>();
    public DbSet<AgentTask>             AgentTasks             => Set<AgentTask>();
    public DbSet<AgentContext>          AgentContexts          => Set<AgentContext>();
    public DbSet<InboxEmail>            InboxEmails            => Set<InboxEmail>();
    public DbSet<MailboxFolderState>    MailboxFolderStates    => Set<MailboxFolderState>();
    public DbSet<MailboxAccountStatus>  MailboxAccountStatuses => Set<MailboxAccountStatus>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // Contact
        modelBuilder.Entity<Contact>(e =>
        {
            e.HasKey(c => c.Id);
            e.Property(c => c.Status).HasDefaultValue("new");
            e.Property(c => c.Priority).HasDefaultValue("medium");
            e.Property(c => c.CreatedAt).HasDefaultValueSql("NOW()");
            e.Property(c => c.UpdatedAt).HasDefaultValueSql("NOW()");
        });

        // Quote
        modelBuilder.Entity<Quote>(e =>
        {
            e.HasKey(q => q.Id);
            e.HasOne(q => q.Contact)
             .WithMany(c => c.Quotes)
             .HasForeignKey(q => q.ContactId)
             .OnDelete(DeleteBehavior.SetNull);
            e.HasIndex(q => q.PublicToken).IsUnique()
             .HasFilter("\"PublicToken\" IS NOT NULL");
            e.Property(q => q.Status).HasDefaultValue("draft");
            e.Property(q => q.CreatedAt).HasDefaultValueSql("NOW()");
            e.Property(q => q.UpdatedAt).HasDefaultValueSql("NOW()");
        });

        // QuoteLineItem
        modelBuilder.Entity<QuoteLineItem>(e =>
        {
            e.HasKey(li => li.Id);
            e.HasOne(li => li.Quote)
             .WithMany(q => q.LineItems)
             .HasForeignKey(li => li.QuoteId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        // NewsletterSubscriber
        modelBuilder.Entity<NewsletterSubscriber>(e =>
        {
            e.HasKey(s => s.Id);
            e.HasIndex(s => s.Email).IsUnique();
            e.Property(s => s.Status).HasDefaultValue("active");
            e.Property(s => s.SubscribedAt).HasDefaultValueSql("NOW()");
        });

        // Project
        modelBuilder.Entity<Project>(e =>
        {
            e.HasKey(p => p.Id);
            e.HasIndex(p => p.Slug).IsUnique();
            e.Property(p => p.Status).HasDefaultValue("published");
            e.Property(p => p.Featured).HasDefaultValue(false);
            e.Property(p => p.CreatedAt).HasDefaultValueSql("NOW()");
            e.Property(p => p.UpdatedAt).HasDefaultValueSql("NOW()");
        });

        // Service
        modelBuilder.Entity<Service>(e =>
        {
            e.HasKey(s => s.Id);
            e.HasIndex(s => s.Slug).IsUnique();
            e.Property(s => s.Status).HasDefaultValue("published");
            e.Property(s => s.SortOrder).HasDefaultValue(0);
            e.Property(s => s.CreatedAt).HasDefaultValueSql("NOW()");
            e.Property(s => s.UpdatedAt).HasDefaultValueSql("NOW()");
        });

        // SiteSetting
        modelBuilder.Entity<SiteSetting>(e =>
        {
            e.HasKey(s => s.Key);
        });

        // AdminUser
        modelBuilder.Entity<AdminUser>(e =>
        {
            e.HasKey(u => u.Id);
            e.HasIndex(u => u.Email).IsUnique();
            e.Property(u => u.Role).HasDefaultValue("admin");
            e.Property(u => u.CreatedAt).HasDefaultValueSql("NOW()");
        });

        // BlogPost
        modelBuilder.Entity<BlogPost>(e =>
        {
            e.HasKey(b => b.Id);
            e.HasIndex(b => b.Slug).IsUnique();
            e.Property(b => b.Status).HasDefaultValue("draft");
            e.Property(b => b.Featured).HasDefaultValue(false);
            e.Property(b => b.ReadTimeMinutes).HasDefaultValue(5);
            e.Property(b => b.CreatedAt).HasDefaultValueSql("NOW()");
            e.Property(b => b.UpdatedAt).HasDefaultValueSql("NOW()");
        });

        // EmailLog
        modelBuilder.Entity<EmailLog>(e =>
        {
            e.HasKey(l => l.Id);
            e.Property(l => l.Status).HasDefaultValue("sent");
            e.Property(l => l.SentAt).HasDefaultValueSql("NOW()");
        });

        // AuditLog
        modelBuilder.Entity<AuditLog>(e =>
        {
            e.HasKey(l => l.Id);
            e.Property(l => l.CreatedAt).HasDefaultValueSql("NOW()");
            e.HasIndex(l => l.Action);
            e.HasIndex(l => l.AdminEmail);
        });

        // AgentTask
        modelBuilder.Entity<AgentTask>(e =>
        {
            e.HasKey(t => t.Id);
            e.Property(t => t.Status).HasDefaultValue("pending_approval");
            e.Property(t => t.CreatedAt).HasDefaultValueSql("NOW()");
            e.HasOne(t => t.Contact)
             .WithMany()
             .HasForeignKey(t => t.ContactId)
             .OnDelete(DeleteBehavior.SetNull);
            e.HasOne(t => t.Quote)
             .WithMany()
             .HasForeignKey(t => t.QuoteId)
             .OnDelete(DeleteBehavior.SetNull);
            e.HasIndex(t => t.Status);
            e.HasIndex(t => t.AgentType);
            e.HasIndex(t => t.CreatedAt);
        });

        // AgentContext
        modelBuilder.Entity<AgentContext>(e =>
        {
            e.HasKey(c => c.Key);
            e.Property(c => c.UpdatedAt).HasDefaultValueSql("NOW()");
        });

        // InboxEmail
        modelBuilder.Entity<InboxEmail>(e =>
        {
            e.HasKey(i => i.Id);
            e.Property(i => i.IsRead).HasDefaultValue(false);
            e.Property(i => i.IsStarred).HasDefaultValue(false);
            e.Property(i => i.HasAttachment).HasDefaultValue(false);
            e.Property(i => i.SyncedAt).HasDefaultValueSql("NOW()");
            e.Property(i => i.ReceivedAt).HasDefaultValueSql("NOW()");
            // Dedup index: one row per (account, IMAP folder, uid). Rows not yet on
            // the server have a null Uid, which Postgres treats as distinct.
            e.HasIndex(i => new { i.AccountEmail, i.FolderPath, i.Uid }).IsUnique();
            // Dedup index for mail received through Resend: the webhook and the
            // backfill poll can both see the same message.
            e.HasIndex(i => new { i.AccountEmail, i.ExternalId }).IsUnique();
            e.HasIndex(i => new { i.AccountEmail, i.Folder });
            e.HasIndex(i => i.ReceivedAt);
            e.HasIndex(i => i.AccountEmail);
        });

        modelBuilder.Entity<MailboxFolderState>(e =>
        {
            e.HasKey(s => new { s.AccountEmail, s.FolderPath });
        });

        modelBuilder.Entity<MailboxAccountStatus>(e =>
        {
            e.HasKey(s => s.AccountEmail);
        });
    }
}
