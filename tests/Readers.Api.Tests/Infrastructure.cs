using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.Readers.Api.Caching;
using soft.square.net.Readers.Api.Data;
using soft.square.net.Readers.Api.Ingest;
using soft.square.net.Readers.Contracts;
using soft.square.net.Readers.Api.Search;
using Testcontainers.OpenSearch;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using Testcontainers.Redis;

[assembly: AssemblyFixture(typeof(soft.square.net.Readers.Api.Tests.Containers))]

namespace soft.square.net.Readers.Api.Tests;

/// <summary>One Postgres, Redis, RabbitMQ and OpenSearch for the whole run; tests keep apart by tenant.</summary>
public sealed class Containers : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();
    private readonly RedisContainer _redis = new RedisBuilder("redis:8.2").Build();
    private readonly RabbitMqContainer _rabbit = new RabbitMqBuilder("rabbitmq:4-alpine").Build();
    private readonly OpenSearchContainer _opensearch = new OpenSearchBuilder("opensearchproject/opensearch:3.9.0")
        .WithSecurityEnabled(false).Build();

    public string Postgres => _postgres.GetConnectionString();
    public string Redis => _redis.GetConnectionString();
    public string Rabbit => _rabbit.GetConnectionString();
    public string OpenSearch => _opensearch.GetConnectionString();

    /// <summary>The service shared by the tests that call ingest directly: no broker, no rate limit.</summary>
    public ReadersApp App { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        await Task.WhenAll(_postgres.StartAsync(), _redis.StartAsync(), _rabbit.StartAsync(), _opensearch.StartAsync());
        App = new ReadersApp(this, new() { ["Readers:RateLimit:Enabled"] = "false" });
        _ = App.Services;
    }

    public async ValueTask DisposeAsync()
    {
        await App.DisposeAsync();
        await _postgres.DisposeAsync();
        await _redis.DisposeAsync();
        await _rabbit.DisposeAsync();
        await _opensearch.DisposeAsync();
    }
}

/// <summary>Records the purges; it can be told to fail for one tenant.</summary>
public sealed class RecordingPurger : ICdnPurger
{
    public ConcurrentQueue<(string Tenant, string[] Keys)> Purges { get; } = new();
    public ConcurrentDictionary<string, int> FailuresLeft { get; } = new();

    public Task PurgeAsync(string tenantId, IReadOnlyCollection<string> keys, CancellationToken ct)
    {
        if (FailuresLeft.TryGetValue(tenantId, out var left) && left > 0)
        {
            FailuresLeft[tenantId] = left - 1;
            throw new InvalidOperationException("The CDN is away.");
        }
        Purges.Enqueue((tenantId, keys.ToArray()));
        return Task.CompletedTask;
    }
}

public sealed class ReadersApp(Containers containers, Dictionary<string, string> settings) : WebApplicationFactory<Program>
{
    public const string Secret = "test-only-server-secret-0123456789abcdef";

    public RecordingPurger Cdn { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:readers", containers.Postgres);
        builder.UseSetting("ConnectionStrings:redis", containers.Redis);
        builder.UseSetting("ConnectionStrings:opensearch", containers.OpenSearch);
        builder.UseSetting("Readers:Search:Refresh", "true");
        builder.UseSetting("Readers:ServerSecret", Secret);
        builder.UseSetting("Readers:Cache:SecondPurgeDelay", "00:00:00.300");
        foreach (var (key, value) in settings) builder.UseSetting(key, value);
        builder.ConfigureTestServices(services => services.AddSingleton<ICdnPurger>(Cdn));
    }

    public IngestProcessor Ingest => Services.GetRequiredService<IngestProcessor>();
}

/// <summary>A tenant with its own host: sends its events and reads its API.</summary>
public sealed class TestSite(ReadersApp app, string tenant, string host)
{
    private readonly HttpClient _client = app.CreateClient(
        new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = app.ClientOptions.BaseAddress });
    private static int _eventSequence;

    public ReadersApp App => app;
    public string Tenant => tenant;
    public string Host => host;

    public static async Task<TestSite> CreateAsync(ReadersApp app, params string[] extraHosts)
    {
        var id = "t" + Guid.NewGuid().ToString("n")[..12];
        var site = new TestSite(app, id, id + ".example.test");
        Assert.Equal(IngestResult.Applied, await site.SettingsAsync([site.Host, .. extraHosts]));
        return site;
    }

    public Task<IngestResult> SettingsAsync(IReadOnlyList<string> hosts, DateTimeOffset? at = null, SiteFormats? formats = null) =>
        SendAsync(ReaderEventTypes.SiteSettingsChanged, new SiteSettingsChanged(hosts, "ar", ["ar", "en"],
            new Dictionary<string, string> { ["ar"] = "الأخبار", ["en"] = "The News" }, new SiteCdn("none"), Formats: formats), at);

    /// <summary>Applies an event and, when it changed something, waits for both passes of its purge.</summary>
    public async Task<IngestResult> SendAsync(string type, object data, DateTimeOffset? at = null, Guid? id = null)
    {
        var result = await app.Ingest.ProcessAsync(Envelope(type, data, at, id), TestContext.Current.CancellationToken);
        if (result == IngestResult.Applied) await SettleAsync();
        return result;
    }

    /// <summary>
    /// Until no purge or search write is pending. A response may reach its client just before the output cache stores
    /// it, so only the second pass is sure to have evicted what an earlier request read.
    /// </summary>
    public async Task SettleAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var dispatcher = app.Services.GetRequiredService<PurgeDispatcher>();
        var indexer = app.Services.GetService<SearchIndexer>();
        for (var i = 0; i < 300; i++)
        {
            await dispatcher.FlushDueAsync(ct);
            if (indexer is not null) await indexer.FlushDueAsync(ct);
            await using var scope = app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ReadersDbContext>();
            if (!await db.PendingPurges.AnyAsync(p => p.TenantId == tenant, ct)
                && !await db.SearchQueue.AnyAsync(q => q.TenantId == tenant, ct)) return;
            await Task.Delay(100, ct);
        }
        Assert.Fail("The purges or search writes did not finish.");
    }

    public Task<HttpResponseMessage> PostJsonAsync(string url, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        request.Headers.Host = host;
        return _client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    public IntegrationEnvelope Envelope(string type, object data, DateTimeOffset? at = null, Guid? id = null) =>
        IntegrationEnvelope.Create(type, tenant, "test", data,
            // Strictly later for each event, as a real publisher's clock would be.
            at ?? DateTimeOffset.UtcNow.AddTicks(Interlocked.Increment(ref _eventSequence) * 10), id);

    public Task<IngestResult> UpsertAsync(DocumentUpserted document, DateTimeOffset? at = null) =>
        SendAsync(ReaderEventTypes.DocumentUpserted, document, at);

    public Task<IngestResult> RemoveAsync(string publicId, long version, string? culture = null, bool gone = true) =>
        SendAsync(ReaderEventTypes.DocumentRemoved,
            new DocumentRemoved(publicId, culture, version, DocumentRemoved.Unpublished, gone));

    public static DocumentUpserted Document(string publicId, string culture = "en", long version = 1, string? permalink = null,
        string? title = null, DateTimeOffset? publishedAt = null) => new()
    {
        PublicId = publicId,
        PostId = 42,
        Culture = culture,
        Version = version,
        Kind = "News",
        Permalink = permalink ?? $"/news/{publicId}-{culture}",
        Slug = $"{publicId}-{culture}",
        Prefix = "news",
        Title = title ?? (culture == "ar" ? "الفريق يفوز بالبطولة" : "The team wins the cup"),
        Summary = "Summary",
        PublishedAt = publishedAt ?? DateTimeOffset.UtcNow.AddHours(-1),
        UpdatedAt = publishedAt ?? DateTimeOffset.UtcNow.AddHours(-1),
        Languages = ["ar", "en"],
        Section = new ReaderRef("u-12", culture == "ar" ? "رياضة" : "Sports"),
        Categories = [new ReaderCategory("c-3", "Football", true)],
        Keywords = [new ReaderKeyword(40, "Cup")],
        Authors = [new ReaderRef("a-9", "A. Writer")],
        Media =
        [
            new ReaderMedia("f-0", "https://media.example.test/public/other.jpg", null, 100, 100, "inline"),
            new ReaderMedia("f-1", "https://media.example.test/public/lead.jpg", "Lead", 1200, 675, "lead")
        ],
        Document = JsonSerializer.SerializeToElement(new { schemaId = "News", content = new { headline = title ?? "h" } }),
        Views = new ReaderViews($"<article>{publicId} {culture} v{version}</article>", $"<!doctype html><html amp>{publicId}</html>"),
        Seo = new ReaderSeo("Description", $"https://example.test/news/{publicId}", JsonSerializer.SerializeToElement(new { type = "NewsArticle" })),
        RedirectsFrom = []
    };

    public Task<HttpResponseMessage> GetAsync(string url, params (string Name, string Value)[] headers) =>
        RequestAsync(HttpMethod.Get, url, host, headers);

    public Task<HttpResponseMessage> RequestAsync(HttpMethod method, string url, string? asHost,
        params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(method, url);
        if (asHost is not null) request.Headers.Host = asHost;
        foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
        return _client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    public async Task<JsonElement> JsonAsync(string url)
    {
        var response = await GetAsync(url);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{url}: {(int)response.StatusCode} {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    public async Task<HttpStatusCode> StatusAsync(string url) => (await GetAsync(url)).StatusCode;

    public async Task<string> TextAsync(string url) =>
        await (await GetAsync(url)).Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

    public async Task<string[]> IdsAsync(string url) =>
        (await JsonAsync(url)).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("publicId").GetString()!).ToArray();
}

internal static class ResponseExtensions
{
    public static string Header(this HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values)
            ? string.Join(", ", values)
            : "";
}
