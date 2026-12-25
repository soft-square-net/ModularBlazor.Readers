using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using soft.square.net.Readers.Api.Caching;
using soft.square.net.Readers.Api.Data;
using soft.square.net.Readers.Api.Hosting;
using soft.square.net.Readers.Api.Live;
using soft.square.net.Readers.Api.Reading;
using soft.square.net.Readers.Api.Search;
using soft.square.net.Readers.Api.Tenancy;
using soft.square.net.Readers.Contracts;

namespace soft.square.net.Readers.Api.Ingest;

public enum IngestResult
{
    Applied,
    /// <summary>The read model already has something as new or newer.</summary>
    Stale,
    /// <summary>The inbox already had the envelope.</summary>
    Duplicate,
    /// <summary>A type this phase does not use.</summary>
    Ignored
}

/// <summary>
/// Applies one event to the read model: the inbox row, the change and the purges it needs commit together or not at all.
/// Events of one post are serialized by an advisory lock, so replicas cannot interleave an upsert and a removal.
/// </summary>
public sealed class IngestProcessor(
    IServiceScopeFactory scopes, PurgeDispatcher purges, SiteDirectory sites, TimeProvider time,
    IOptions<ReadersOptions> options, SearchSwitch search, LiveDispatcher live,
    ILogger<IngestProcessor> log)
{
    /// <summary>Above this many posts a rename purges the whole tenant.</summary>
    private const int MaxPostKeys = 200;

    private static readonly JsonSerializerOptions Json = IntegrationEnvelope.JsonOptions;

    public async Task<IngestResult> ProcessAsync(IntegrationEnvelope envelope, CancellationToken ct)
    {
        EventRules.CheckEnvelope(envelope);
        var (result, siteChanged, queued) = await ApplyInTransactionAsync(envelope, ct);
        if (siteChanged) sites.Invalidate();
        if (result == IngestResult.Applied)
        {
            // The purge rows are committed; if this fails, the worker runs them.
            try { await purges.FlushDueAsync(ct); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning(e, "Purging after event {Id} failed; the purge worker retries", envelope.Id);
            }
            // Readers are told after the purge, so what they then read is the new answer.
            if (queued)
            {
                try { await live.FlushDueAsync(ct); }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    log.LogWarning(e, "Sending after event {Id} failed; the live worker retries", envelope.Id);
                }
            }
        }
        return result;
    }

    private async Task<(IngestResult, bool SiteChanged, bool Queued)> ApplyInTransactionAsync(IntegrationEnvelope envelope, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReadersDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        var received = time.GetUtcNow();
        var inserted = await db.Database.ExecuteSqlAsync(
            $"INSERT INTO inbox (id, tenant_id, type, received_at) VALUES ({envelope.Id}, {envelope.TenantId}, {envelope.Type}, {received}) ON CONFLICT (id) DO NOTHING",
            ct);
        if (inserted == 0) return (IngestResult.Duplicate, false, false);

        var tenant = envelope.TenantId;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        // Posts whose search documents must be written again.
        var posts = new HashSet<string>(StringComparer.Ordinal);
        var result = envelope.Type switch
        {
            ReaderEventTypes.DocumentUpserted =>
                await UpsertAsync(db, envelope, EventRules.Checked(EventRules.Read<DocumentUpserted>(envelope)), keys, posts, ct),
            ReaderEventTypes.DocumentRemoved =>
                await RemoveAsync(db, tenant, EventRules.Checked(EventRules.Read<DocumentRemoved>(envelope)), keys, posts, ct),
            ReaderEventTypes.TaxonomyChanged =>
                await RenameAsync(db, envelope, EventRules.Checked(EventRules.Read<TaxonomyChanged>(envelope)), keys, posts, ct),
            ReaderEventTypes.SiteSettingsChanged =>
                await SiteAsync(db, envelope, EventRules.Checked(EventRules.Read<SiteSettingsChanged>(envelope)), keys, ct),
            ReaderEventTypes.ConceptsChanged =>
                await ConceptsAsync(db, envelope, EventRules.Checked(EventRules.Read<ConceptsChanged>(envelope)), ct),
            ReaderEventTypes.AuthorChanged =>
                await AuthorAsync(db, envelope, EventRules.Checked(EventRules.Read<AuthorChanged>(envelope)), keys, ct),
            ReaderEventTypes.Breaking =>
                await BreakingAsync(db, tenant, EventRules.Checked(EventRules.Read<BreakingNews>(envelope)), ct),
            _ => IngestResult.Ignored
        };

        if (keys.Count > 0)
        {
            var now = time.GetUtcNow();
            var list = keys.Order(StringComparer.Ordinal).ToArray();
            db.PendingPurges.Add(new PendingPurgeRow { TenantId = tenant, Keys = list, DueAt = now });
            db.PendingPurges.Add(new PendingPurgeRow { TenantId = tenant, Keys = list, DueAt = now + options.Value.Cache.SecondPurgeDelay });
        }
        // The search index follows the read model through this queue, committed with the change.
        if (search.Enabled && result == IngestResult.Applied)
        {
            var now = time.GetUtcNow();
            foreach (var post in posts) db.SearchQueue.Add(new SearchQueueRow { TenantId = tenant, PublicId = post, DueAt = now });
        }
        var queued = db.ChangeTracker.Entries<LiveQueueRow>().Any();
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return (result, envelope.Type == ReaderEventTypes.SiteSettingsChanged && result == IngestResult.Applied, queued);
    }

    // ---- locks: taken in this order (tenant, then post) so they cannot deadlock ----

    private static Task LockTenantSharedAsync(ReadersDbContext db, string tenant, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock_shared(hashtextextended({tenant}, 1))", ct);

    private static Task LockTenantAsync(ReadersDbContext db, string tenant, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({tenant}, 1))", ct);

    private static async Task LockPostAsync(ReadersDbContext db, string tenant, string publicId, CancellationToken ct)
    {
        await LockTenantSharedAsync(db, tenant, ct);
        var name = tenant + "\n" + publicId;
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({name}, 2))", ct);
    }

    // ---- documents ----

    private async Task<IngestResult> UpsertAsync(
        ReadersDbContext db, IntegrationEnvelope envelope, DocumentUpserted upsert, HashSet<string> keys, HashSet<string> posts,
        CancellationToken ct)
    {
        var tenant = envelope.TenantId;
        var id = upsert.PublicId;
        var culture = Cultures.Key(upsert.Culture);
        await LockPostAsync(db, tenant, id, ct);

        var removedAt = await db.Removals
            .Where(r => r.TenantId == tenant && r.PublicId == id && (r.Culture == culture || r.Culture == RemovalRow.AllCultures))
            .MaxAsync(r => (long?)r.Version, ct);
        var row = await db.Documents.FindAsync([tenant, id, culture], ct);
        if (upsert.Version <= removedAt || upsert.Version <= row?.Version) return IngestResult.Stale;

        ReaderDocument document = upsert;
        document = await WithNewerNamesAsync(db, envelope, document, ct);

        // New to readers: never seen here in this culture (not an edit, a rename, a resync or a return after a removal),
        // and recently published (a first sending of old posts is not news).
        var isNew = row is null && removedAt is null && !document.Archived
                    && time.GetUtcNow() - document.PublishedAt <= options.Value.Live.Retention;

        if (row is not null)
        {
            AddListKeys(keys, row.SectionId, await TagsOfAsync(db, tenant, id, culture, ct));
        }
        else
        {
            row = new DocumentRow { TenantId = tenant, PublicId = id, Culture = culture, Title = "", Permalink = "", Data = "{}" };
            db.Documents.Add(row);
        }

        await db.DocumentTags.Where(t => t.TenantId == tenant && t.PublicId == id && t.Culture == culture).ExecuteDeleteAsync(ct);

        var previousPermalink = row.Permalink;
        row.Version = upsert.Version;
        row.Revision = 0;
        row.Title = document.Title;
        row.Permalink = document.Permalink.Trim();
        row.SectionId = document.Section?.Id;
        row.PublishedAt = document.PublishedAt;
        row.UpdatedAt = document.UpdatedAt;
        row.Data = Serialize(document);
        row.Html = NullIfEmpty(upsert.Views?.Html);
        row.Amp = NullIfEmpty(upsert.Views?.Amp);
        row.Blocks = upsert.Views?.Blocks is { ValueKind: JsonValueKind.Object } blocks ? blocks.GetRawText() : null;
        row.Archived = document.Archived;

        var tags = Tags(tenant, id, culture, document);
        db.DocumentTags.AddRange(tags);
        AddListKeys(keys, row.SectionId, tags.Select(t => (t.Kind, t.RefId)));

        await WriteAddressesAsync(db, tenant, id, culture, document, previousPermalink, ct);
        if (isNew) await QueuePublishedAsync(db, tenant, culture, document, ct);

        keys.Add(SurrogateKeys.Post(id));
        keys.Add(SurrogateKeys.Home);
        keys.Add(SurrogateKeys.Sitemap);
        keys.Add(SurrogateKeys.Sections);
        posts.Add(id);
        return IngestResult.Applied;
    }

    private async Task WriteAddressesAsync(
        ReadersDbContext db, string tenant, string id, string culture, ReaderDocument document, string previousPermalink,
        CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var current = PathKeys.Of(document.Permalink)!;
        var known = await db.Addresses.Where(a => a.TenantId == tenant && a.PublicId == id && a.Culture == culture).ToListAsync(ct);
        foreach (var address in known) address.IsCurrent = false;

        // The previous permalink is already among the known ones; redirectsFrom adds the history Content has.
        var paths = document.RedirectsFrom.Append(previousPermalink).Append(document.Permalink)
            .Select(PathKeys.Of).OfType<string>().Distinct();
        foreach (var path in paths)
        {
            var address = known.FirstOrDefault(a => a.PathKey == path);
            if (address is null)
            {
                address = new AddressRow { TenantId = tenant, PathKey = path, PublicId = id, Culture = culture, ChangedAt = now };
                db.Addresses.Add(address);
            }
            if (path != current) continue;
            address.IsCurrent = true;
            address.ChangedAt = now;
        }
    }

    private async Task<IngestResult> RemoveAsync(
        ReadersDbContext db, string tenant, DocumentRemoved removed, HashSet<string> keys, HashSet<string> posts, CancellationToken ct)
    {
        var id = removed.PublicId;
        var culture = removed.Culture is null ? null : Cultures.Key(removed.Culture);
        await LockPostAsync(db, tenant, id, ct);

        var tombstoneCulture = culture ?? RemovalRow.AllCultures;
        var tombstone = await db.Removals.FindAsync([tenant, id, tombstoneCulture], ct);
        // A removal wins a tie with an upsert: a takedown must never be the event that is dropped.
        var documents = await db.Documents
            .Where(d => d.TenantId == tenant && d.PublicId == id && (culture == null || d.Culture == culture) && d.Version <= removed.Version)
            .ToListAsync(ct);
        if (documents.Count == 0 && tombstone?.Version >= removed.Version) return IngestResult.Stale;

        if (tombstone is null)
        {
            tombstone = new RemovalRow { TenantId = tenant, PublicId = id, Culture = tombstoneCulture, Reason = removed.Reason };
            db.Removals.Add(tombstone);
        }
        if (removed.Version >= tombstone.Version)
        {
            tombstone.Version = removed.Version;
            tombstone.Gone = removed.Gone;
            tombstone.Reason = removed.Reason;
            tombstone.RemovedAt = time.GetUtcNow();
        }

        foreach (var document in documents)
        {
            AddListKeys(keys, document.SectionId, await TagsOfAsync(db, tenant, id, document.Culture, ct));
            await db.DocumentTags.Where(t => t.TenantId == tenant && t.PublicId == id && t.Culture == document.Culture)
                .ExecuteDeleteAsync(ct);
            db.Documents.Remove(document);
        }
        keys.Add(SurrogateKeys.Post(id));
        keys.Add(SurrogateKeys.Home);
        keys.Add(SurrogateKeys.Sitemap);
        keys.Add(SurrogateKeys.Sections);
        posts.Add(id);
        return IngestResult.Applied;
    }

    private static async Task<List<(string Kind, string RefId)>> TagsOfAsync(
        ReadersDbContext db, string tenant, string id, string culture, CancellationToken ct)
    {
        var tags = await db.DocumentTags.AsNoTracking()
            .Where(t => t.TenantId == tenant && t.PublicId == id && t.Culture == culture)
            .Select(t => new { t.Kind, t.RefId })
            .ToListAsync(ct);
        return tags.Select(t => (t.Kind, t.RefId)).ToList();
    }

    private static List<DocumentTagRow> Tags(string tenant, string id, string culture, ReaderDocument document) =>
        document.Categories.Select(c => (Kind: DocumentTagRow.Category, RefId: c.Id))
            .Concat(document.Keywords.Select(k => (Kind: DocumentTagRow.Keyword, RefId: k.ConceptId.ToString(CultureInfo.InvariantCulture))))
            .Concat(document.Authors.Select(a => (Kind: DocumentTagRow.Author, RefId: a.Id)))
            .Distinct()
            .Select(t => new DocumentTagRow { TenantId = tenant, PublicId = id, Culture = culture, Kind = t.Kind, RefId = t.RefId })
            .ToList();

    /// <summary>The lists a document is, or was, in.</summary>
    private static void AddListKeys(HashSet<string> keys, string? sectionId, IEnumerable<(string Kind, string RefId)> tags)
    {
        if (sectionId is not null) keys.Add(SurrogateKeys.Section(sectionId));
        foreach (var (kind, refId) in tags)
        {
            if (kind == DocumentTagRow.Keyword) keys.Add(SurrogateKeys.Topic(refId));
            if (kind == DocumentTagRow.Author) keys.Add(SurrogateKeys.Author(refId));
            if (kind == DocumentTagRow.Category) keys.Add(SurrogateKeys.Category(refId));
        }
    }

    // ---- taxonomy ----

    private static async Task<IngestResult> RenameAsync(
        ReadersDbContext db, IntegrationEnvelope envelope, TaxonomyChanged change, HashSet<string> keys, HashSet<string> posts,
        CancellationToken ct)
    {
        var tenant = envelope.TenantId;
        await LockTenantAsync(db, tenant, ct);

        var occurred = envelope.OccurredAt.ToUniversalTime();
        var label = await db.Labels.FindAsync([tenant, change.Kind, change.Id], ct);
        if (label is not null && occurred <= label.OccurredAt) return IngestResult.Stale;
        if (label is null)
        {
            label = new LabelRow { TenantId = tenant, Kind = change.Kind, RefId = change.Id, Names = "{}" };
            db.Labels.Add(label);
        }
        label.Names = JsonSerializer.Serialize(change.Names, Json);
        label.OccurredAt = occurred;

        var affected = change.Kind == TaxonomyChanged.Section
            ? db.Documents.Where(d => d.TenantId == tenant && d.SectionId == change.Id)
            : db.Documents.Where(d => d.TenantId == tenant && db.DocumentTags.Any(t =>
                t.TenantId == tenant && t.PublicId == d.PublicId && t.Culture == d.Culture && t.Kind == change.Kind && t.RefId == change.Id));
        // Without the rendered views, which a rename does not change.
        var documents = await affected.Select(d => new { d.PublicId, d.Culture, d.Data }).ToListAsync(ct);

        var changed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in documents)
        {
            var before = Deserialize(item.Data);
            var after = Rename(before, change.Kind, change.Id, change.Names);
            if (ReferenceEquals(before, after)) continue;
            var data = Serialize(after);
            await db.Documents.Where(d => d.TenantId == tenant && d.PublicId == item.PublicId && d.Culture == item.Culture)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.Data, data).SetProperty(d => d.Revision, d => d.Revision + 1), ct);
            changed.Add(item.PublicId);
        }
        // Search documents carry the section's name.
        if (change.Kind == TaxonomyChanged.Section) posts.UnionWith(changed);

        if (change.Kind == TaxonomyChanged.Section && changed.Count > 0)
        {
            // Cards and the section list carry the section's name.
            keys.Add(SurrogateKeys.Sections);
            keys.Add(SurrogateKeys.Section(change.Id));
        }
        if (changed.Count > MaxPostKeys) keys.Add(SurrogateKeys.Site);
        else if (changed.Count > 0)
        {
            foreach (var id in changed) keys.Add(SurrogateKeys.Post(id));
            keys.Add(SurrogateKeys.Home);
        }
        return IngestResult.Applied;
    }

    /// <summary>An upsert built before a rename that has already arrived gets the new names.</summary>
    private static async Task<ReaderDocument> WithNewerNamesAsync(
        ReadersDbContext db, IntegrationEnvelope envelope, ReaderDocument document, CancellationToken ct)
    {
        var ids = document.Categories.Select(c => c.Id)
            .Concat(document.Authors.Select(a => a.Id))
            .Concat(document.Keywords.Select(k => k.ConceptId.ToString(CultureInfo.InvariantCulture)))
            .Concat(document.Section is null ? [] : [document.Section.Id])
            .Distinct().ToList();
        if (ids.Count == 0) return document;

        var occurred = envelope.OccurredAt.ToUniversalTime();
        var tenant = envelope.TenantId;
        var labels = await db.Labels.AsNoTracking()
            .Where(l => l.TenantId == tenant && ids.Contains(l.RefId) && l.OccurredAt > occurred)
            .ToListAsync(ct);
        return labels.Aggregate(document, (current, label) => Rename(current, label.Kind, label.RefId,
            JsonSerializer.Deserialize<Dictionary<string, string>>(label.Names, Json)!));
    }

    /// <summary>The same instance when nothing changes: the document does not use the item, or has no name in its culture.</summary>
    private static ReaderDocument Rename(ReaderDocument document, string kind, string refId, IReadOnlyDictionary<string, string> names)
    {
        var culture = Cultures.Chain(document.Culture).FirstOrDefault(names.ContainsKey);
        if (culture is null) return document;
        var name = names[culture];
        switch (kind)
        {
            case TaxonomyChanged.Section when document.Section is { } section && section.Id == refId && section.Name != name:
                return document with { Section = section with { Name = name } };
            case TaxonomyChanged.Category when document.Categories.Any(c => c.Id == refId && c.Name != name):
                return document with { Categories = document.Categories.Select(c => c.Id == refId ? c with { Name = name } : c).ToList() };
            case TaxonomyChanged.Author when document.Authors.Any(a => a.Id == refId && a.Name != name):
                return document with { Authors = document.Authors.Select(a => a.Id == refId ? a with { Name = name } : a).ToList() };
            case TaxonomyChanged.Keyword when document.Keywords.Any(k => Is(k, refId) && k.Label != name):
                return document with { Keywords = document.Keywords.Select(k => Is(k, refId) ? k with { Label = name } : k).ToList() };
            default:
                return document;
        }

        static bool Is(ReaderKeyword keyword, string refId) => keyword.ConceptId.ToString(CultureInfo.InvariantCulture) == refId;
    }

    // ---- authors ----

    /// <summary>The record replaces the stored one unless that came from a newer envelope.</summary>
    private static async Task<IngestResult> AuthorAsync(
        ReadersDbContext db, IntegrationEnvelope envelope, AuthorChanged change, HashSet<string> keys, CancellationToken ct)
    {
        var tenant = envelope.TenantId;
        await LockTenantAsync(db, tenant, ct);

        var occurred = envelope.OccurredAt.ToUniversalTime();
        var row = await db.Authors.FindAsync([tenant, change.Key], ct);
        if (row is not null && occurred <= row.OccurredAt) return IngestResult.Stale;
        if (row is null)
        {
            row = new AuthorRow { TenantId = tenant, Key = change.Key, Ids = [], Data = "{}" };
            db.Authors.Add(row);
        }
        // The pages of the names it had and of those it has now.
        foreach (var id in row.Ids.Concat(change.Ids)) keys.Add(SurrogateKeys.Author(id));
        row.Ids = change.Removed ? [] : [.. change.Ids];
        row.Data = change.Removed ? "{}" : JsonSerializer.Serialize(change, Json);
        row.OccurredAt = occurred;
        return IngestResult.Applied;
    }

    // ---- site settings ----

    private async Task<IngestResult> SiteAsync(
        ReadersDbContext db, IntegrationEnvelope envelope, SiteSettingsChanged settings, HashSet<string> keys, CancellationToken ct)
    {
        var tenant = envelope.TenantId;
        // One lock for all tenants: host claims are checked against each other.
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended('readers:site-hosts', 3))", ct);

        var occurred = envelope.OccurredAt.ToUniversalTime();
        var site = await db.Sites.FindAsync([tenant], ct);
        if (site is not null && occurred <= site.OccurredAt) return IngestResult.Stale;
        if (site is null)
        {
            site = new SiteRow { TenantId = tenant, Settings = "{}" };
            db.Sites.Add(site);
        }

        var hosts = settings.Hosts.ToList();
        var taken = await db.SiteHosts.AsNoTracking()
            .Where(h => hosts.Contains(h.Host) && h.TenantId != tenant).Select(h => h.Host).ToListAsync(ct);
        foreach (var host in taken)
            log.LogError("Tenant {Tenant} claims the host {Host}, which belongs to another tenant; the claim is ignored", tenant, host);
        hosts = hosts.Except(taken).ToList();

        site.Settings = JsonSerializer.Serialize(settings with { Hosts = hosts }, Json);
        site.OccurredAt = occurred;

        var existing = await db.SiteHosts.Where(h => h.TenantId == tenant).ToListAsync(ct);
        db.SiteHosts.RemoveRange(existing.Where(h => !hosts.Contains(h.Host)));
        db.SiteHosts.AddRange(hosts.Except(existing.Select(h => h.Host)).Select(h => new SiteHostRow { Host = h, TenantId = tenant }));

        keys.Add(SurrogateKeys.Site);
        return IngestResult.Applied;
    }

    // ---- live messages ----

    private async Task QueuePublishedAsync(
        ReadersDbContext db, string tenant, string culture, ReaderDocument document, CancellationToken ct)
    {
        var targets = LiveTargets.Of(document);
        if (targets.Count == 0) return;

        // The address on the site, as the newsroom writes breaking links; the path alone before the settings arrive.
        var host = await FirstHostAsync(db, tenant, ct);
        var permalink = document.Permalink.Trim();
        var url = host is null ? permalink : $"https://{host}{permalink}";
        Queue(db, tenant, new LiveMessage(0, LiveMessage.Published, document.PublicId, culture,
            EventRules.ShortTitle(document.Title), url, document.Kind, document.PublishedAt), targets);
    }

    private static async Task<string?> FirstHostAsync(ReadersDbContext db, string tenant, CancellationToken ct)
    {
        var settings = await db.Sites.AsNoTracking().Where(s => s.TenantId == tenant).Select(s => s.Settings).FirstOrDefaultAsync(ct);
        return settings is null ? null : JsonSerializer.Deserialize<SiteSettingsChanged>(settings, Json)!.Hosts.FirstOrDefault();
    }

    private void Queue(ReadersDbContext db, string tenant, LiveMessage message, IReadOnlyList<string> targets)
    {
        var now = time.GetUtcNow();
        db.LiveQueue.Add(new LiveQueueRow
        {
            TenantId = tenant,
            Data = JsonSerializer.Serialize(new LivePush(message, targets), Json),
            CreatedAt = now,
            DueAt = now
        });
    }

    /// <summary>
    /// Queues the message with the inbox row. News older than the retention (a bridge that was down) and news of a post
    /// that was removed are not sent. The sender's name stays here.
    /// </summary>
    private async Task<IngestResult> BreakingAsync(ReadersDbContext db, string tenant, BreakingNews news, CancellationToken ct)
    {
        await LockPostAsync(db, tenant, news.PublicId, ct);
        var now = time.GetUtcNow();
        if (now - news.SentAt > options.Value.Live.Retention) return IngestResult.Stale;

        var culture = Cultures.Key(news.Culture);
        var data = await db.Documents.AsNoTracking()
            .Where(d => d.TenantId == tenant && d.PublicId == news.PublicId && d.Culture == culture)
            .Select(d => d.Data).FirstOrDefaultAsync(ct);
        if (data is null && await db.Removals.AnyAsync(r => r.TenantId == tenant && r.PublicId == news.PublicId
                && (r.Culture == culture || r.Culture == RemovalRow.AllCultures), ct))
            return IngestResult.Stale;

        var post = data is null ? null : Deserialize(data);
        // Followers of the post's section, topics and authors are told too.
        Queue(db, tenant, new LiveMessage(0, LiveMessage.Breaking, news.PublicId, culture, news.Title, news.Url, post?.Kind, news.SentAt),
            post is null ? [LiveTargets.Breaking] : [LiveTargets.Breaking, .. LiveTargets.Of(post)]);
        return IngestResult.Applied;
    }

    // ---- concepts ----

    /// <summary>Each concept of the batch replaces the stored one unless that came from a newer envelope.</summary>
    private static async Task<IngestResult> ConceptsAsync(
        ReadersDbContext db, IntegrationEnvelope envelope, ConceptsChanged change, CancellationToken ct)
    {
        var tenant = envelope.TenantId;
        await LockTenantSharedAsync(db, tenant, ct);
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({tenant}, 4))", ct);

        var occurred = envelope.OccurredAt.ToUniversalTime();
        var ids = change.Concepts.Select(c => c.Id).ToList();
        var stored = await db.Concepts.Where(c => c.TenantId == tenant && ids.Contains(c.ConceptId)).ToDictionaryAsync(c => c.ConceptId, ct);
        var applied = false;
        foreach (var concept in change.Concepts)
        {
            if (stored.TryGetValue(concept.Id, out var row) && occurred <= row.OccurredAt) continue;
            if (row is null)
            {
                row = new ConceptRow { TenantId = tenant, ConceptId = concept.Id, Labels = "{}", Related = "[]" };
                db.Concepts.Add(row);
            }
            row.Labels = JsonSerializer.Serialize(concept.Labels, Json);
            row.Related = JsonSerializer.Serialize(concept.Related ?? [], Json);
            row.Retired = concept.Retired;
            row.OccurredAt = occurred;
            applied = true;
        }
        // Concepts change search only; no response is cached from them.
        return applied ? IngestResult.Applied : IngestResult.Stale;
    }

    private static string Serialize(ReaderDocument document) => JsonSerializer.Serialize<ReaderDocument>(document, Json);

    internal static ReaderDocument Deserialize(string data) => JsonSerializer.Deserialize<ReaderDocument>(data, Json)!;

    private static string? NullIfEmpty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;
}
