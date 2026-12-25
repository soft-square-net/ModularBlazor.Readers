using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace soft.square.net.Readers.Api.Data;

/// <summary>
/// The read model: one database, <c>tenant_id</c> on every row. There are no global query filters; every query names
/// its tenant.
/// </summary>
public sealed class ReadersDbContext(DbContextOptions<ReadersDbContext> options) : DbContext(options)
{
    public DbSet<DocumentRow> Documents => Set<DocumentRow>();
    public DbSet<DocumentTagRow> DocumentTags => Set<DocumentTagRow>();
    public DbSet<RemovalRow> Removals => Set<RemovalRow>();
    public DbSet<AddressRow> Addresses => Set<AddressRow>();
    public DbSet<InboxRow> Inbox => Set<InboxRow>();
    public DbSet<SiteRow> Sites => Set<SiteRow>();
    public DbSet<SiteHostRow> SiteHosts => Set<SiteHostRow>();
    public DbSet<LabelRow> Labels => Set<LabelRow>();
    public DbSet<AuthorRow> Authors => Set<AuthorRow>();
    public DbSet<PendingPurgeRow> PendingPurges => Set<PendingPurgeRow>();
    public DbSet<FormatStatRow> FormatStats => Set<FormatStatRow>();
    public DbSet<ConceptRow> Concepts => Set<ConceptRow>();
    public DbSet<SearchQueueRow> SearchQueue => Set<SearchQueueRow>();
    public DbSet<LiveQueueRow> LiveQueue => Set<LiveQueueRow>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<DocumentRow>(e =>
        {
            e.ToTable("documents");
            e.HasKey(x => new { x.TenantId, x.PublicId, x.Culture });
            e.Property(x => x.Data).HasColumnType("jsonb");
            e.Property(x => x.Blocks).HasColumnType("jsonb");
            e.HasIndex(x => new { x.TenantId, x.Culture, x.PublishedAt, x.PublicId });
            e.HasIndex(x => new { x.TenantId, x.SectionId, x.Culture, x.PublishedAt, x.PublicId });
        });
        model.Entity<DocumentTagRow>(e =>
        {
            e.ToTable("document_tags");
            e.HasKey(x => new { x.TenantId, x.PublicId, x.Culture, x.Kind, x.RefId });
            e.HasIndex(x => new { x.TenantId, x.Kind, x.RefId, x.Culture });
        });
        model.Entity<RemovalRow>(e =>
        {
            e.ToTable("removals");
            e.HasKey(x => new { x.TenantId, x.PublicId, x.Culture });
        });
        model.Entity<AddressRow>(e =>
        {
            e.ToTable("addresses");
            e.HasKey(x => new { x.TenantId, x.PathKey, x.PublicId, x.Culture });
            e.HasIndex(x => new { x.TenantId, x.PublicId, x.Culture });
        });
        model.Entity<InboxRow>(e =>
        {
            e.ToTable("inbox");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.ReceivedAt);
        });
        model.Entity<SiteRow>(e =>
        {
            e.ToTable("sites");
            e.HasKey(x => x.TenantId);
            e.Property(x => x.Settings).HasColumnType("jsonb");
        });
        model.Entity<SiteHostRow>(e =>
        {
            e.ToTable("site_hosts");
            e.HasKey(x => x.Host);
            e.HasIndex(x => x.TenantId);
        });
        model.Entity<LabelRow>(e =>
        {
            e.ToTable("labels");
            e.HasKey(x => new { x.TenantId, x.Kind, x.RefId });
            e.Property(x => x.Names).HasColumnType("jsonb");
        });
        model.Entity<AuthorRow>(e =>
        {
            e.ToTable("authors");
            e.HasKey(x => new { x.TenantId, x.Key });
            e.Property(x => x.Data).HasColumnType("jsonb");
            e.HasIndex(x => x.Ids).HasMethod("gin");
        });
        model.Entity<PendingPurgeRow>(e =>
        {
            e.ToTable("pending_purges");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.DueAt);
        });
        model.Entity<FormatStatRow>(e =>
        {
            e.ToTable("format_stats");
            e.HasKey(x => new { x.TenantId, x.Day, x.Kind, x.Category, x.Device, x.Format });
            e.HasIndex(x => x.Day);
        });

        model.Entity<ConceptRow>(e =>
        {
            e.ToTable("concepts");
            e.HasKey(x => new { x.TenantId, x.ConceptId });
            e.Property(x => x.Labels).HasColumnType("jsonb");
            e.Property(x => x.Related).HasColumnType("jsonb");
        });

        model.Entity<SearchQueueRow>(e =>
        {
            e.ToTable("search_queue");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.DueAt);
        });

        model.Entity<LiveQueueRow>(e =>
        {
            e.ToTable("live_queue");
            e.HasKey(x => x.Id);
            e.Property(x => x.Data).HasColumnType("jsonb");
            e.HasIndex(x => x.DueAt);
        });

        // snake_case columns.
        foreach (var property in model.Model.GetEntityTypes().SelectMany(e => e.GetProperties()))
            property.SetColumnName(Snake(property.Name));
    }

    private static string Snake(string name) =>
        string.Concat(name.Select((c, i) => char.IsUpper(c) ? (i > 0 ? "_" : "") + char.ToLowerInvariant(c) : c.ToString()));
}

/// <summary>For <c>dotnet ef migrations</c> only; no database is opened.</summary>
internal sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<ReadersDbContext>
{
    public ReadersDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<ReadersDbContext>().UseNpgsql("Host=localhost;Database=readers").Options);
}
