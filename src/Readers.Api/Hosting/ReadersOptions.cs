namespace soft.square.net.Readers.Api.Hosting;

/// <summary>Configuration section <c>Readers</c>.</summary>
public sealed class ReadersOptions
{
    public const string Section = "Readers";
    public const string TenantHeader = "X-Tenant";
    public const string SecretHeader = "X-Readers-Key";
    /// <summary>
    /// A site host named by an app that calls a shared API host (not the site's own): resolved exactly like
    /// <c>Host</c>, so it needs no secret and grants nothing more.
    /// </summary>
    public const string SiteHeader = "X-Readers-Site";
    public const int MinSecretLength = 32;

    /// <summary>
    /// Shared secret of server-to-server callers (Site): with it in <c>X-Readers-Key</c>, <c>X-Tenant</c> names the
    /// tenant. Empty turns <c>X-Tenant</c> off. At least 32 characters.
    /// </summary>
    public string ServerSecret { get; set; } = "";

    public IngestOptions Ingest { get; set; } = new();
    public CacheOptions Cache { get; set; } = new();
    public RateLimitOptions RateLimit { get; set; } = new();
    public CorsSettings Cors { get; set; } = new();
    public DatabaseOptions Database { get; set; } = new();
    public ProxyOptions Proxy { get; set; } = new();
    public SearchOptions Search { get; set; } = new();

    public FormatOptions Formats { get; set; } = new();
    public LiveOptions Live { get; set; } = new();

    /// <summary>
    /// The native apps of each tenant, keyed by tenant id: the site's hosts then answer
    /// <c>/.well-known/assetlinks.json</c> and <c>/.well-known/apple-app-site-association</c>, so links to the site open in
    /// its app. A tenant without an entry answers 404.
    /// </summary>
    public Dictionary<string, AppIdentity> Apps { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>A tenant's apps, as the stores know them. Nothing here is secret.</summary>
public sealed class AppIdentity
{
    /// <summary>The Android application id, e.g. <c>net.example.news</c>.</summary>
    public string? AndroidPackage { get; set; }
    /// <summary>SHA-256 fingerprints of the signing certificates (<c>AB:CD:…</c>, 32 bytes), Play's app signing key first.</summary>
    public string[] AndroidSha256 { get; set; } = [];
    /// <summary>iOS app ids: <c>{TeamId}.{BundleId}</c>.</summary>
    public string[] IosAppIds { get; set; } = [];

    /// <summary>Why the entry cannot be served, or null.</summary>
    public string? Problem()
    {
        if (AndroidPackage is not null && !Reading.AppLinks.IsAndroidPackage(AndroidPackage))
            return $"'{AndroidPackage}' is not an Android application id.";
        if (AndroidPackage is not null && AndroidSha256.Length == 0) return "AndroidSha256 is required with AndroidPackage.";
        if (AndroidSha256.FirstOrDefault(f => !Reading.AppLinks.IsFingerprint(f)) is { } fingerprint)
            return $"'{fingerprint}' is not a SHA-256 fingerprint (32 bytes as AB:CD:…).";
        if (IosAppIds.FirstOrDefault(id => !Reading.AppLinks.IsIosAppId(id)) is { } appId)
            return $"'{appId}' is not an iOS app id ({{TeamId}}.{{BundleId}}).";
        return null;
    }
}

/// <summary>
/// <c>/hubs/readers</c>. The connection and call limits are per replica and are switched off with
/// <c>Readers:RateLimit:Enabled</c>.
/// </summary>
public sealed class LiveOptions
{
    /// <summary>How long messages can be read again from <c>/v1/live/missed</c>.</summary>
    public TimeSpan Retention { get; set; } = TimeSpan.FromHours(24);
    /// <summary>What one connection may follow.</summary>
    public int MaxFollows { get; set; } = 50;
    /// <summary>Open connections of one client address.</summary>
    public int ConnectionsPerIp { get; set; } = 20;
    /// <summary>Follow and unfollow calls of one connection; the burst covers sending every follow again.</summary>
    public int CallBurst { get; set; } = 60;
    public int CallsPerSecond { get; set; } = 2;
    /// <summary>Refused calls after which the connection is closed.</summary>
    public int MaxRefusedCalls { get; set; } = 20;
    /// <summary>A connection that follows nothing for this long is closed.</summary>
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromSeconds(60);
    /// <summary>A client that sends nothing, not even a ping, for this long is closed.</summary>
    public TimeSpan ClientTimeout { get; set; } = TimeSpan.FromSeconds(60);
}

/// <summary>Formatter F3: the reading counts of formats.</summary>
public sealed class FormatOptions
{
    /// <summary>A row of the aggregates is served only from this many views on: small counts could single out a reader.</summary>
    public int MinImpressions { get; set; } = 30;
    /// <summary>Days the counts are kept.</summary>
    public int RetentionDays { get; set; } = 400;
    /// <summary>Beacons one client address may send a minute (per replica).</summary>
    public int BeaconsPerMinute { get; set; } = 30;
}

public sealed class IngestOptions
{
    /// <summary>
    /// The topic exchange the queue is bound to: <c>readers</c> behind a shovel, or <c>integration</c> to consume the
    /// on-prem broker directly.
    /// </summary>
    public string Exchange { get; set; } = "readers";
    public string DeadLetterExchange { get; set; } = "readers.dlx";
    public string Queue { get; set; } = "readers-api";
    public string BindingKey { get; set; } = "readers.#";
    public int MaxAttempts { get; set; } = 5;
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(30);
    public ushort Prefetch { get; set; } = 16;
    /// <summary>How long handled envelope ids are kept.</summary>
    public int InboxRetentionDays { get; set; } = 30;
}

public sealed class CacheOptions
{
    /// <summary>Lifetime of an output-cache entry. It also bounds how long a missed eviction can be seen.</summary>
    public TimeSpan OutputCacheDuration { get; set; } = TimeSpan.FromSeconds(60);
    /// <summary>Every purge runs again after this, for a response that was being built while the change committed.</summary>
    public TimeSpan SecondPurgeDelay { get; set; } = TimeSpan.FromSeconds(5);
    public string CacheControl { get; set; } = "public, max-age=60, s-maxage=300, stale-while-revalidate=600";
    /// <summary>For <c>X-Tenant</c> calls: a shared cache must not keep an answer that depends on a request header.</summary>
    public string ServerCacheControl { get; set; } = "private, max-age=60";
}

/// <summary>Token buckets, per replica.</summary>
public sealed class RateLimitOptions
{
    public bool Enabled { get; set; } = true;
    public int IpBurst { get; set; } = 100;
    public int IpPerSecond { get; set; } = 20;
    public int TenantBurst { get; set; } = 2000;
    public int TenantPerSecond { get; set; } = 1000;
}

public sealed class CorsSettings
{
    /// <summary>Also allow <c>http://</c> origins of the tenant's hosts (local playgrounds only).</summary>
    public bool AllowHttpOrigins { get; set; }
}

public sealed class DatabaseOptions
{
    /// <summary>Apply pending migrations at startup.</summary>
    public bool Migrate { get; set; } = true;
}

public sealed class ProxyOptions
{
    /// <summary>Take the client address, scheme and host from <c>X-Forwarded-*</c>, only from <see cref="KnownNetworks"/>.</summary>
    public bool UseForwardedHeaders { get; set; }
    /// <summary>CIDR ranges of the proxies in front of the service, e.g. <c>10.0.0.0/8</c>. Loopback is always trusted.</summary>
    public string[] KnownNetworks { get; set; } = [];
}

/// <summary>Search runs when <c>ConnectionStrings:opensearch</c> is set (e.g. <c>http://user:password@host:9200</c>).</summary>
public sealed class SearchOptions
{
    /// <summary>Indexes are named <c>{prefix}-{tenant}-{hash}-v{n}</c>.</summary>
    public string IndexPrefix { get; set; } = "readers";
    /// <summary>Wait until writes are searchable (tests); off in production, where the index refreshes every second.</summary>
    public bool Refresh { get; set; }
    public int BatchSize { get; set; } = 100;
    /// <summary>How long a tenant's concept labels are kept in memory for query expansion.</summary>
    public TimeSpan ConceptCacheDuration { get; set; } = TimeSpan.FromSeconds(60);
}
