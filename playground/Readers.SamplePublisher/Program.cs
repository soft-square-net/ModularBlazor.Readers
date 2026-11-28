// Stands in for Module.Readers: sends sample readers.* events to the "on-prem" broker's integration exchange.
// Steps: demo (two sites, one post in Arabic and English), update (new address and title), rename (the section),
// unpublish.
using System.Text.Json;
using RabbitMQ.Client;
using soft.square.net.Readers.Contracts;

var step = args.FirstOrDefault() ?? "demo";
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

DocumentUpserted Post(string culture, string slug, string title, string summary) => new()
{
    PublicId = PublicId,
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
        Console.Error.WriteLine("Steps: demo, update, rename, unpublish.");
        return 1;
}
return 0;
