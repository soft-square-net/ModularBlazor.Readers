// Stands in for Module.Readers: sends sample readers.* events to the "on-prem" broker's integration exchange.
// Steps: demo (two sites, one post in Arabic and English), update (new address and title), rename (the section),
// unpublish, new (another post: "published" to its followers), breaking (the sample post as breaking news).
// And a reader: listen [api address] [follow...] connects to the hub and prints what arrives.
using System.Text.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using RabbitMQ.Client;
using soft.square.net.Readers.Contracts;

var step = args.FirstOrDefault() ?? "demo";
if (step == "listen")
{
    await ListenAsync(args.Length > 1 ? args[1] : "http://127.0.0.1:5610", args.Length > 2 ? args[2..] : ["breaking"]);
    return 0;
}
var broker = Environment.GetEnvironmentVariable("READERS_ONPREM_BROKER")
             ?? throw new InvalidOperationException("Set READERS_ONPREM_BROKER (playground/publish.ps1 does).");
const string Tenant = "demo";
const string PublicId = "p_sample1";
// As the exporter does: about Unix milliseconds, so any later run has a higher version.
var version = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

await using var connection = await new ConnectionFactory { Uri = new Uri(broker) }.CreateConnectionAsync();
await using var channel = await connection.CreateChannelAsync(
    new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true));
await channel.ExchangeDeclareAsync("integration", ExchangeType.Topic, durable: true, autoDelete: false);

async Task SendAsync(string tenant, string type, string subject, object data)
{
    var envelope = IntegrationEnvelope.Create(type, tenant, subject, data);
    await channel.BasicPublishAsync("integration", type, mandatory: false,
        new BasicProperties { ContentType = "application/json", MessageId = envelope.Id.ToString("n"), Persistent = true },
        envelope.ToUtf8Bytes());
    Console.WriteLine($"{tenant}: {type} ({subject})");
}

Task SiteAsync(string tenant, string arabicName, string englishName) => SendAsync(tenant, ReaderEventTypes.SiteSettingsChanged,
    ReaderEventTypes.SiteSubject, new SiteSettingsChanged([$"{tenant}.localhost"], "ar", ["ar", "en"],
        new Dictionary<string, string> { ["ar"] = arabicName, ["en"] = englishName }, new SiteCdn("none")));

DocumentUpserted Post(string culture, string slug, string title, string summary, string publicId = PublicId) => new()
{
    PublicId = publicId,
    PostId = 42,
    Culture = culture,
    Version = version,
    Kind = "News",
    Permalink = $"/news/{slug}",
    Slug = slug,
    Prefix = "news",
    Title = title,
    Summary = summary,
    PublishedAt = DateTimeOffset.UtcNow,
    UpdatedAt = DateTimeOffset.UtcNow,
    Languages = ["ar", "en"],
    Section = new ReaderRef("u-12", culture == "ar" ? "رياضة" : "Sports"),
    Categories = [new ReaderCategory("c-3", culture == "ar" ? "كرة القدم" : "Football", true)],
    Keywords = [new ReaderKeyword(40, culture == "ar" ? "البطولة" : "Championship")],
    Authors = [new ReaderRef("a-9", culture == "ar" ? "قسم الرياضة" : "Sports desk")],
    Media = [new ReaderMedia("f-1", "https://media.example.test/public/lead.jpg", title, 1200, 675, ReaderMedia.LeadRole)],
    Document = JsonSerializer.SerializeToElement(new { schemaId = "News", content = new { headline = title } }),
    Views = new ReaderViews(
        $"<article lang=\"{culture}\" dir=\"{(culture == "ar" ? "rtl" : "ltr")}\"><h1>{title}</h1><p>{summary}</p></article>",
        null),
    Seo = new ReaderSeo(summary, $"https://{Tenant}.localhost/news/{slug}", null)
};

Task UpsertAsync(DocumentUpserted post) =>
    SendAsync(Tenant, ReaderEventTypes.DocumentUpserted, ReaderEventTypes.PostSubject(post.PublicId), post);

switch (step)
{
    case "demo":
        await SiteAsync(Tenant, "الأخبار", "The News");
        await SiteAsync("other", "موقع آخر", "Another site");
        await UpsertAsync(Post("ar", "الفريق-يفوز", "الفريق يفوز بالبطولة", "فوز تاريخي في المباراة النهائية."));
        await UpsertAsync(Post("en", "team-wins", "The team wins the championship", "A historic win in the final."));
        break;
    case "new":
        var id = $"p_{version}";
        await UpsertAsync(Post("ar", $"خبر-{version}", "خبر جديد في الرياضة", "تفاصيل الخبر.", id));
        await UpsertAsync(Post("en", $"story-{version}", "A new sports story", "The details.", id));
        break;
    case "breaking":
        var news = new BreakingNews(Guid.NewGuid().ToString("n"), PublicId, "ar", "عاجل: الفريق يفوز بالبطولة",
            $"https://{Tenant}.localhost/news/الفريق-يفوز", DateTimeOffset.UtcNow, "Sports desk");
        await SendAsync(Tenant, ReaderEventTypes.Breaking, ReaderEventTypes.BreakingSubject(news.Id), news);
        break;
    case "update":
        await UpsertAsync(Post("ar", "الفريق-بطلا", "الفريق بطلاً", "احتفالات في المدينة."));
        await UpsertAsync(Post("en", "team-champions", "The team are champions", "The city celebrates."));
        break;
    case "rename":
        await SendAsync(Tenant, ReaderEventTypes.TaxonomyChanged, "section:u-12", new TaxonomyChanged(TaxonomyChanged.Section,
            "u-12", new Dictionary<string, string> { ["ar"] = "الرياضة المحلية", ["en"] = "Local sport" }));
        break;
    case "unpublish":
        await SendAsync(Tenant, ReaderEventTypes.DocumentRemoved, ReaderEventTypes.PostSubject(PublicId),
            new DocumentRemoved(PublicId, null, version, DocumentRemoved.Unpublished));
        break;
    default:
        Console.Error.WriteLine("Steps: demo, update, rename, unpublish, new, breaking, listen.");
        return 1;
}
return 0;

// A reader of the demo site, as an app would be: WebSockets only, no negotiation (so no sticky sessions are needed),
// the follows sent again after each connection, and what was missed read from the API.
static async Task ListenAsync(string api, string[] follows)
{
    const string Site = "demo.localhost";
    Console.OutputEncoding = System.Text.Encoding.UTF8;
    using var http = new HttpClient { BaseAddress = new Uri(api) };
    http.DefaultRequestHeaders.Add("X-Readers-Site", Site);
    long last = 0;
    var seen = new HashSet<long>();
    // Replicas send side by side, so a lower number can arrive after a higher one: ask from a little earlier and drop
    // what was already shown. A number is milliseconds × 1000.
    const long Overlap = 10_000 * 1000L;

    void Show(string how, JsonElement message)
    {
        var seq = message.GetProperty("seq").GetInt64();
        // One message reaches a reader once for each follow it matches.
        lock (seen)
        {
            last = Math.Max(last, seq);
            if (!seen.Add(seq)) return;
        }
        Console.WriteLine($"{how} {message.GetProperty("type").GetString()} {message.GetProperty("culture").GetString()} " +
                          $"{message.GetProperty("publicId").GetString()} \"{message.GetProperty("title").GetString()}\" seq={seq}");
    }

    while (true)
    {
        await using var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(new Uri(api), "/hubs/readers"), o =>
            {
                o.Transports = HttpTransportType.WebSockets;
                o.SkipNegotiation = true;
                o.Headers["X-Readers-Site"] = Site;
            })
            .Build();
        var closed = new TaskCompletionSource();
        hub.Closed += _ =>
        {
            closed.TrySetResult();
            return Task.CompletedTask;
        };
        hub.On<JsonElement>("message", m => Show("live  ", m));
        var query = string.Concat(follows.Select(f => "&follow=" + Uri.EscapeDataString(f)));
        async Task CatchUpAsync()
        {
            var after = Math.Max(0, last - Overlap);
            var more = true;
            while (more)
            {
                var missed = JsonDocument.Parse(await http.GetStringAsync($"/v1/live/missed?after={after}{query}")).RootElement;
                foreach (var item in missed.GetProperty("items").EnumerateArray()) Show("missed", item);
                after = missed.GetProperty("latest").GetInt64();
                last = Math.Max(last, after);
                more = missed.GetProperty("more").GetBoolean();
            }
        }
        // The server lost its backplane for a moment.
        hub.On("resync", CatchUpAsync);
        try
        {
            await hub.StartAsync();
            foreach (var follow in follows)
            {
                var parts = follow.Split(':', 2);
                await hub.InvokeAsync("Follow", parts[0], parts.Length > 1 ? parts[1] : null);
            }
            Console.WriteLine($"Connected to {api}, following {string.Join(", ", follows)}.");

            await CatchUpAsync();
            await closed.Task;
        }
        catch (Exception e) when (e is HttpRequestException or Microsoft.AspNetCore.SignalR.HubException or IOException
                                      or System.Net.WebSockets.WebSocketException)
        {
            Console.WriteLine(e.Message);
        }
        Console.WriteLine("Disconnected; trying again in 3 seconds.");
        await Task.Delay(TimeSpan.FromSeconds(3));
    }
}
