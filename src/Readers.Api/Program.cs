using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.StackExchangeRedis;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.OutputCaching.StackExchangeRedis;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using RabbitMQ.Client;
using soft.square.net.Readers.Api.Caching;
using soft.square.net.Readers.Api.Data;
using soft.square.net.Readers.Api.Hosting;
using soft.square.net.Readers.Api.Ingest;
using soft.square.net.Readers.Api.Live;
using soft.square.net.Readers.Api.Reading;
using soft.square.net.Readers.Api.Search;
using soft.square.net.Readers.Api.Tenancy;
using soft.square.net.Readers.Search;
using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);
var configuration = builder.Configuration;

builder.Services.AddOptions<ReadersOptions>()
    .Bind(configuration.GetSection(ReadersOptions.Section))
    .Validate(o => o.ServerSecret.Length is 0 or >= ReadersOptions.MinSecretLength,
        $"Readers:ServerSecret must be empty or at least {ReadersOptions.MinSecretLength} characters.")
    .Validate(o => o.Apps.All(a => a.Value.Problem() is null),
        "Readers:Apps has an entry that is not valid: each needs a valid AndroidPackage with AndroidSha256, and/or IosAppIds.")
    .ValidateOnStart();
builder.Services.AddSingleton(TimeProvider.System);

// Connection strings are read when first used, so tests can set them on the host.
builder.Services.AddDbContext<ReadersDbContext>((services, db) =>
    db.UseNpgsql(ConnectionString(services.GetRequiredService<IConfiguration>(), "readers")));
builder.Services.AddSingleton<IConnectionMultiplexer>(services =>
{
    var redis = ConfigurationOptions.Parse(ConnectionString(services.GetRequiredService<IConfiguration>(), "redis"));
    redis.AbortOnConnectFail = false;
    return ConnectionMultiplexer.Connect(redis);
});

builder.Services.AddStackExchangeRedisOutputCache(o => o.InstanceName = "readers:");
builder.Services.AddOptions<RedisOutputCacheOptions>().Configure<IServiceProvider>((o, services) =>
    o.ConnectionMultiplexerFactory = () => Task.FromResult(services.GetRequiredService<IConnectionMultiplexer>()));
builder.Services.AddOutputCache(o =>
    o.AddPolicy(ReadersCachePolicy.Name, policy => policy.AddPolicy<ReadersCachePolicy>(), excludeDefaultPolicy: true));
builder.Services.AddSingleton<ICdnPurger, NoCdnPurger>();
builder.Services.AddSingleton<PurgeDispatcher>();
builder.Services.AddHostedService<PurgeWorker>();

builder.Services.AddSingleton<SiteDirectory>();

// Live: the Redis backplane carries a message to the clients of every replica.
builder.Services.AddSignalR()
    .AddHubOptions<ReadersHub>(o =>
    {
        o.MaximumReceiveMessageSize = 4 * 1024;
        o.HandshakeTimeout = TimeSpan.FromSeconds(5);
        o.KeepAliveInterval = TimeSpan.FromSeconds(15);
        o.StreamBufferCapacity = 1;
        o.EnableDetailedErrors = false;
    })
    .AddStackExchangeRedis();
builder.Services.AddOptions<HubOptions<ReadersHub>>().Configure<IOptions<ReadersOptions>>((o, readers) =>
    o.ClientTimeoutInterval = readers.Value.Live.ClientTimeout);
builder.Services.AddSingleton<LiveResync>();
builder.Services.AddOptions<RedisOptions>().Configure<IConfiguration, LiveResync>((o, settings, resync) =>
{
    o.Configuration.ChannelPrefix = RedisChannel.Literal("readers");
    // Its own connection: the backplane closes what it is given.
    o.ConnectionFactory = async log =>
    {
        var redis = ConfigurationOptions.Parse(ConnectionString(settings, "redis"));
        redis.AbortOnConnectFail = false;
        redis.ChannelPrefix = RedisChannel.Literal("readers");
        var connection = await ConnectionMultiplexer.ConnectAsync(redis, log);
        resync.Watch(connection);
        return connection;
    };
});
builder.Services.AddSingleton<LiveStream>();
builder.Services.AddSingleton<LiveDispatcher>();
builder.Services.AddHostedService<LiveWorker>();
builder.Services.AddSingleton<IngestProcessor>();
var broker = configuration.GetConnectionString("rabbitmq");
if (!string.IsNullOrWhiteSpace(broker))
{
    builder.Services.AddSingleton(new ConnectionFactory
    {
        Uri = new Uri(broker),
        ClientProvidedName = "readers-api",
        // The consumer reconnects itself, declaring the topology again.
        AutomaticRecoveryEnabled = false
    });
    builder.Services.AddSingleton<IngestState>();
    builder.Services.AddHostedService<RabbitMqIngest>();
}

// Search: on when an OpenSearch address is set.
var opensearch = configuration.GetConnectionString("opensearch");
var searchEnabled = !string.IsNullOrWhiteSpace(opensearch);
builder.Services.AddSingleton(new SearchSwitch(searchEnabled));
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<ConceptCache>();
if (searchEnabled)
{
    builder.Services.AddSingleton(_ => new OpenSearchClient(new HttpClient(
        new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
    {
        BaseAddress = new Uri(opensearch!.TrimEnd('/') + "/"),
        Timeout = TimeSpan.FromSeconds(10)
    }));
    builder.Services.AddSingleton<SearchIndexer>();
    builder.Services.AddHostedService<SearchWorker>();
}

builder.Services.AddCors();
builder.Services.AddSingleton<ICorsPolicyProvider, TenantCorsPolicyProvider>();
builder.Services.AddReadersRateLimiting();
builder.Services.AddProblemDetails();
builder.Services.AddReadersHealth(ingest: !string.IsNullOrWhiteSpace(broker), search: searchEnabled);

var telemetry = builder.Services.AddOpenTelemetry()
    .WithTracing(t => t.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation().AddSource(Telemetry.Name, "Npgsql"))
    .WithMetrics(m => m.AddAspNetCoreInstrumentation().AddRuntimeInstrumentation().AddMeter(Telemetry.Name, "Npgsql"));
builder.Logging.AddOpenTelemetry(l => l.IncludeScopes = true);
if (!string.IsNullOrWhiteSpace(configuration["OTEL_EXPORTER_OTLP_ENDPOINT"])) telemetry.UseOtlpExporter();

var app = builder.Build();
var options = app.Services.GetRequiredService<IOptions<ReadersOptions>>().Value;

if (options.Database.Migrate)
{
    await using var scope = app.Services.CreateAsyncScope();
    // Replicas starting together take turns; see DatabaseMigration.
    await DatabaseMigration.MigrateAsync(scope.ServiceProvider.GetRequiredService<ReadersDbContext>(),
        app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(DatabaseMigration)));
}

if (options.Proxy.UseForwardedHeaders)
{
    var forwarded = new ForwardedHeadersOptions
    {
        ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost
    };
    foreach (var network in options.Proxy.KnownNetworks) forwarded.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(network));
    app.UseForwardedHeaders(forwarded);
}

app.UseExceptionHandler();
app.Use((context, next) =>
{
    context.Response.Headers.XContentTypeOptions = "nosniff";
    return next(context);
});
app.UseRouting();
// Before the rate limiter, which asks whether a request opens a WebSocket.
app.UseWebSockets();
app.UseTenantResolution();
app.UseCors();
app.UseRateLimiter();
app.RequireTenant();
app.RequireSiteOriginOnHub();
app.UseOutputCache();

var api = app.MapGroup(TenantResolution.ApiPrefix).CacheOutput(ReadersCachePolicy.Name);
PostEndpoints.Map(api);
ListEndpoints.Map(api);
SitemapEndpoints.Map(api);
AppEndpoints.Map(api);
SearchEndpoints.Map(api);
AppLinks.Map(app);
// Not output-cached: a beacon writes, the aggregates are for one server caller.
soft.square.net.Readers.Api.Formats.FormatEndpoints.Map(app);
LiveEndpoints.Map(app);
app.MapReadersHealth();

app.Run();

static string ConnectionString(IConfiguration configuration, string name) =>
    configuration.GetConnectionString(name) is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException($"ConnectionStrings:{name} is not set.");

/// <summary>Visible to the tests' <c>WebApplicationFactory</c>.</summary>
public partial class Program;
