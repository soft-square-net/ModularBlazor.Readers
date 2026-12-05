using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.Readers.Api.Data;
using soft.square.net.Readers.Api.Ingest;
using soft.square.net.Readers.Contracts;
using static soft.square.net.Readers.Api.Tests.TestSite;

namespace soft.square.net.Readers.Api.Tests;

/// <summary>The read API for native apps (M0): site, sections, categories, related posts, blocks and concepts.</summary>
public sealed class AppTests(Containers containers)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SiteSettingsChanged Settings(TestSite site, SiteBranding? branding, params SiteNavItem[] navigation) =>
        new([site.Host], "ar", ["ar", "en"], new Dictionary<string, string> { ["ar"] = "الأخبار", ["en"] = "The News" },
            new SiteCdn("none"), branding, navigation);

    private static SiteNavItem Nav(string kind, string id, string ar, string en) =>
        new(kind, id, new Dictionary<string, string> { ["ar"] = ar, ["en"] = en });

    [Fact]
    public async Task The_site_gives_its_name_branding_and_navigation_in_the_culture()
    {
        var site = await CreateAsync(containers.App);
        await site.SendAsync(ReaderEventTypes.SiteSettingsChanged, Settings(site,
            new SiteBranding("https://cdn.example.test/logo.svg", "#0a5", "#C0392B"),
            Nav(SiteNavItem.Section, "u-12", "رياضة", "Sports"),
            Nav("tag", "x-1", "x", "x"),
            Nav(SiteNavItem.Category, "c-3", "كرة القدم", "Football")));

        var ar = await site.JsonAsync("/v1/site");
        Assert.Equal("الأخبار", ar.GetProperty("name").GetString());
        Assert.Equal("ar", ar.GetProperty("culture").GetString());
        Assert.Equal("رياضة", ar.GetProperty("navigation")[0].GetProperty("name").GetString());

        var en = await site.JsonAsync("/v1/site?culture=en");
        Assert.Equal("The News", en.GetProperty("name").GetString());
        // A color that is not #RRGGBB is dropped; a good one is upper-cased.
        Assert.Equal(JsonValueKind.Null, en.GetProperty("branding").GetProperty("primaryColor").ValueKind);
        Assert.Equal("#C0392B", en.GetProperty("branding").GetProperty("accentColor").GetString());
        Assert.Equal("https://cdn.example.test/logo.svg", en.GetProperty("branding").GetProperty("logoUrl").GetString());
        var navigation = en.GetProperty("navigation").EnumerateArray().Select(n => n.GetProperty("id").GetString()!).ToArray();
        Assert.Equal(["u-12", "c-3"], navigation);
    }

    [Fact]
    public async Task A_withdrawn_file_is_served_marked_and_never_with_an_address()
    {
        var site = await CreateAsync(containers.App);
        var at = new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);
        var live = Document("p_gone") with
        {
            Media = [new ReaderMedia("f-1", "https://files.example.test/1.jpg", "A goal", 1200, 675, ReaderMedia.LeadRole,
                [new ReaderImageSize(320, 180, "https://files.example.test/1-320.webp")])]
        };
        await site.UpsertAsync(live);
        Assert.Contains("files.example.test", (await site.JsonAsync("/v1/posts/p_gone")).GetRawText());

        // The correction, with an address and a text the service must not pass on.
        await site.UpsertAsync(live with
        {
            Version = live.Version + 1,
            Media = [live.Media[0] with { Withdrawn = new ReaderWithdrawn("legal", at) }]
        });

        var post = await site.JsonAsync("/v1/posts/p_gone");
        var card = (await site.JsonAsync("/v1/home?culture=en")).GetProperty("items")[0].GetProperty("leadMedia");
        foreach (var media in new[] { post.GetProperty("media")[0], card })
        {
            Assert.Equal("f-1", media.GetProperty("id").GetString());
            Assert.Equal(1200, media.GetProperty("width").GetInt32());
            Assert.Equal("legal", media.GetProperty("withdrawn").GetProperty("reason").GetString());
            Assert.Equal(at, media.GetProperty("withdrawn").GetProperty("at").GetDateTimeOffset());
            Assert.DoesNotContain("files.example.test", media.GetRawText());
            Assert.DoesNotContain("A goal", media.GetRawText());
        }
    }

    [Fact]
    public async Task An_app_names_the_site_in_a_header_on_a_shared_api_host()
    {
        var site = await CreateAsync(containers.App);
        await site.UpsertAsync(Document("p_1"));

        var named = await site.RequestAsync(HttpMethod.Get, "/v1/home?culture=en", "api.readers.example.test",
            ("X-Readers-Site", site.Host.ToUpperInvariant()));
        Assert.Equal(HttpStatusCode.OK, named.StatusCode);
        Assert.Contains("X-Readers-Site", named.Header("Vary"));
        Assert.Contains("p_1", await named.Content.ReadAsStringAsync(Ct));

        var unknown = await site.RequestAsync(HttpMethod.Get, "/v1/home?culture=en", "api.readers.example.test",
            ("X-Readers-Site", "nobody.example.test"));
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task Sections_put_the_navigation_first_and_carry_the_current_name()
    {
        var site = await CreateAsync(containers.App);
        await site.SendAsync(ReaderEventTypes.SiteSettingsChanged, Settings(site, null, Nav(SiteNavItem.Section, "u-old", "قديم", "Old")));
        var now = DateTimeOffset.UtcNow;
        await site.UpsertAsync(Document("p_1", "en", publishedAt: now.AddDays(-3)) with { Section = new ReaderRef("u-old", "Old desk") });
        await site.UpsertAsync(Document("p_2", "en", publishedAt: now.AddHours(-1)) with { Section = new ReaderRef("u-new", "New desk") });
        await site.UpsertAsync(Document("p_3", "en", publishedAt: now.AddHours(-2)) with { Section = new ReaderRef("u-new", "New desk") });
        await site.UpsertAsync(Document("p_4", "ar", publishedAt: now) with { Section = new ReaderRef("u-ar", "عربي") });

        var items = (await site.JsonAsync("/v1/sections?culture=en")).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["u-old", "u-new"], items.Select(i => i.GetProperty("id").GetString()!));
        Assert.True(items[0].GetProperty("inNavigation").GetBoolean());
        Assert.Equal(2, items[1].GetProperty("posts").GetInt32());
        Assert.Equal("New desk", items[1].GetProperty("name").GetString());

        // A rename reaches the list (its purge evicts the cached answer).
        await site.SendAsync(ReaderEventTypes.TaxonomyChanged,
            new TaxonomyChanged(TaxonomyChanged.Section, "u-new", new Dictionary<string, string> { ["en"] = "Newsdesk" }));
        var renamed = (await site.JsonAsync("/v1/sections?culture=en")).GetProperty("items")[1];
        Assert.Equal("Newsdesk", renamed.GetProperty("name").GetString());

        // A section whose last post goes leaves the list.
        await site.RemoveAsync("p_1", 9);
        Assert.Equal(["u-new"], (await site.JsonAsync("/v1/sections?culture=en")).GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("id").GetString()!));
    }

    [Fact]
    public async Task A_category_lists_its_posts_newest_first()
    {
        var site = await CreateAsync(containers.App);
        var now = DateTimeOffset.UtcNow;
        await site.UpsertAsync(Document("p_1", publishedAt: now.AddHours(-2)));
        await site.UpsertAsync(Document("p_2", publishedAt: now.AddHours(-1)));
        await site.UpsertAsync(Document("p_3", publishedAt: now) with { Categories = [new ReaderCategory("c-9", "Tennis", true)] });

        Assert.Equal(["p_2", "p_1"], await site.IdsAsync("/v1/categories/c-3/posts?culture=en"));
        Assert.Equal(["p_3"], await site.IdsAsync("/v1/categories/c-9/posts?culture=en"));

        // Moving a post out of the category purges the category's list.
        await site.UpsertAsync(Document("p_2", version: 2, publishedAt: now.AddHours(-1)) with { Categories = [] });
        Assert.Equal(["p_1"], await site.IdsAsync("/v1/categories/c-3/posts?culture=en"));
    }

    [Fact]
    public async Task Related_posts_rank_shared_topics_over_categories_and_the_section()
    {
        var site = await CreateAsync(containers.App);
        var now = DateTimeOffset.UtcNow;
        ReaderKeyword Topic(int id) => new(id, $"Topic {id}");
        await site.UpsertAsync(Document("src", publishedAt: now) with
        {
            Keywords = [Topic(1), Topic(2)], Categories = [new ReaderCategory("c-1", "One", true)]
        });
        // Two shared topics (4) beat one topic and the category (3), which beats the category only (1).
        await site.UpsertAsync(Document("two_topics", publishedAt: now.AddDays(-5)) with { Keywords = [Topic(1), Topic(2)], Categories = [] });
        await site.UpsertAsync(Document("topic_cat", publishedAt: now.AddDays(-1)) with
        {
            Keywords = [Topic(2)], Categories = [new ReaderCategory("c-1", "One", true)]
        });
        await site.UpsertAsync(Document("cat_only", publishedAt: now.AddHours(-1)) with
        {
            Keywords = [], Categories = [new ReaderCategory("c-1", "One", true)]
        });
        // Archived loses half a point: below the live post with the same share.
        await site.UpsertAsync(Document("cat_archived", publishedAt: now.AddMinutes(-1)) with
        {
            Keywords = [], Categories = [new ReaderCategory("c-1", "One", true)], Section = new ReaderRef("u-99", "Other"), Archived = true
        });
        // Shares nothing but the section: only a top-up.
        await site.UpsertAsync(Document("section_only", publishedAt: now.AddMinutes(-2)) with { Keywords = [], Categories = [] });
        await site.UpsertAsync(Document("nothing", publishedAt: now) with
        {
            Keywords = [], Categories = [], Section = new ReaderRef("u-99", "Other")
        });

        var related = await site.IdsAsync("/v1/posts/src/related?culture=en&take=10");
        Assert.Equal(["two_topics", "topic_cat", "cat_only", "cat_archived", "section_only"], related);
        Assert.Equal(["two_topics", "topic_cat"], await site.IdsAsync("/v1/posts/src/related?culture=en&take=2"));
        Assert.Equal(HttpStatusCode.NotFound, await site.StatusAsync("/v1/posts/none/related?culture=en"));

        // A new post on a shared topic purges the source's related list (its topic key).
        await site.UpsertAsync(Document("newcomer", publishedAt: now) with { Keywords = [Topic(1), Topic(2)], Categories = [new ReaderCategory("c-1", "One", true)] });
        Assert.Equal("newcomer", (await site.IdsAsync("/v1/posts/src/related?culture=en"))[0]);
    }

    [Fact]
    public async Task Blocks_cards_and_image_sizes_are_served_for_apps()
    {
        var site = await CreateAsync(containers.App);
        var blocks = JsonSerializer.SerializeToElement(new
        {
            v = 1,
            blocks = new object[] { new { type = "heading", level = 2, text = "عنوان" }, new { type = "paragraph", spans = new[] { new { text = "نص" } } } }
        });
        var lead = new ReaderMedia("f-1", "https://media.example.test/public/lead.jpg", "Lead", 1200, 675, "lead",
        [
            new ReaderImageSize(640, 360, "https://media.example.test/public/f/640x360/lead.webp?v=1"),
            new ReaderImageSize(320, 180, "https://media.example.test/public/f/320x180/lead.webp?v=1"),
            new ReaderImageSize(100, 0, "https://media.example.test/bad"),
            new ReaderImageSize(100, 50, "http://media.example.test/plain-http")
        ]);
        await site.UpsertAsync(Document("p_1", "ar") with
        {
            Views = new ReaderViews("<article>x</article>", null, blocks), Media = [lead], ReadingMinutes = 4, Kind = "Article",
            Archived = true
        });
        await site.UpsertAsync(Document("p_2", "ar"));

        var response = await site.GetAsync("/v1/posts/p_1/blocks?culture=ar");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement;
        Assert.Equal("عنوان", body.GetProperty("blocks")[0].GetProperty("text").GetString());
        Assert.False(string.IsNullOrEmpty(response.Header("ETag")));
        Assert.Equal(HttpStatusCode.NotFound, await site.StatusAsync("/v1/posts/p_2/blocks?culture=ar"));

        var card = (await site.JsonAsync("/v1/home?culture=ar")).GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("publicId").GetString() == "p_1");
        Assert.Equal("Article", card.GetProperty("kind").GetString());
        Assert.Equal(4, card.GetProperty("readingMinutes").GetInt32());
        Assert.True(card.GetProperty("archived").GetBoolean());
        var sizes = card.GetProperty("leadMedia").GetProperty("sizes").EnumerateArray().Select(s => s.GetProperty("width").GetInt32());
        Assert.Equal([320, 640], sizes);

        var post = await site.JsonAsync("/v1/posts/p_1?culture=ar");
        Assert.True(post.GetProperty("archived").GetBoolean());
        Assert.Equal(JsonValueKind.String, post.GetProperty("archivedAt").ValueKind);
    }

    [Fact]
    public async Task Blocks_that_are_not_an_object_are_refused()
    {
        var site = await CreateAsync(containers.App);
        var bad = Document("p_1") with { Views = new ReaderViews(null, null, JsonSerializer.SerializeToElement(new[] { 1, 2 })) };
        await Assert.ThrowsAsync<InvalidEventException>(() => site.UpsertAsync(bad));
    }

    [Fact]
    public async Task Concepts_keep_the_newest_labels_per_concept()
    {
        var site = await CreateAsync(containers.App);
        var t0 = DateTimeOffset.UtcNow;
        ReaderConcept Concept(int id, string preferred, params string[] alternate) => new(id,
            new Dictionary<string, ConceptLabels> { ["AR"] = new([preferred, " "], alternate, null), ["bad tag!"] = new(["x"], null, null) },
            [id, 7, 7, -1]);

        Assert.Equal(IngestResult.Applied, await site.SendAsync(ReaderEventTypes.ConceptsChanged,
            new ConceptsChanged([Concept(1, "مصر", "جمهورية مصر العربية"), Concept(2, "القاهرة")]), t0));
        // An older batch changes nothing; a newer one replaces only its concepts.
        Assert.Equal(IngestResult.Stale, await site.SendAsync(ReaderEventTypes.ConceptsChanged,
            new ConceptsChanged([Concept(1, "قديم")]), t0.AddMinutes(-1)));
        Assert.Equal(IngestResult.Applied, await site.SendAsync(ReaderEventTypes.ConceptsChanged,
            new ConceptsChanged([Concept(2, "القاهرة", "قاهرة المعز") with { Retired = true }]), t0.AddMinutes(1)));

        await using var scope = containers.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReadersDbContext>();
        var rows = await db.Concepts.AsNoTracking().Where(c => c.TenantId == site.Tenant).OrderBy(c => c.ConceptId).ToListAsync(Ct);
        Assert.Equal(2, rows.Count);
        var labels = JsonSerializer.Deserialize<Dictionary<string, ConceptLabels>>(rows[0].Labels, IntegrationEnvelope.JsonOptions)!;
        Assert.Equal(["ar"], labels.Keys);
        Assert.Equal(["مصر"], labels["ar"].Preferred!);
        Assert.Equal(["جمهورية مصر العربية"], labels["ar"].Alternate!);
        Assert.Equal("[7]", rows[0].Related);
        Assert.True(rows[1].Retired);

        await Assert.ThrowsAsync<InvalidEventException>(() =>
            site.SendAsync(ReaderEventTypes.ConceptsChanged, new ConceptsChanged([])));
    }

    private const string Fingerprint =
        "14:6d:e9:83:c5:73:06:50:d8:ee:b9:95:2f:34:fc:64:16:a0:83:42:e6:1d:be:a8:8a:04:96:b2:3f:cf:44:e5";

    [Fact]
    public async Task A_site_with_apps_answers_the_app_link_files_at_its_root()
    {
        var tenant = "t" + Guid.NewGuid().ToString("n")[..12];
        await using var app = new ReadersApp(containers, new()
        {
            ["Readers:RateLimit:Enabled"] = "false",
            [$"Readers:Apps:{tenant}:AndroidPackage"] = "net.example.news",
            [$"Readers:Apps:{tenant}:AndroidSha256:0"] = Fingerprint,
            [$"Readers:Apps:{tenant}:IosAppIds:0"] = "ABCDE12345.net.example.news",
        });
        var site = new TestSite(app, tenant, tenant + ".example.test");
        await site.SettingsAsync([site.Host]);

        var android = await site.GetAsync("/.well-known/assetlinks.json");
        Assert.Equal(HttpStatusCode.OK, android.StatusCode);
        Assert.Equal("application/json", android.Content.Headers.ContentType?.MediaType);
        var statement = JsonDocument.Parse(await android.Content.ReadAsStringAsync(Ct)).RootElement[0];
        Assert.Equal("delegate_permission/common.handle_all_urls", statement.GetProperty("relation")[0].GetString());
        var target = statement.GetProperty("target");
        Assert.Equal("android_app", target.GetProperty("namespace").GetString());
        Assert.Equal("net.example.news", target.GetProperty("package_name").GetString());
        Assert.Equal(Fingerprint.ToUpperInvariant(), target.GetProperty("sha256_cert_fingerprints")[0].GetString());

        var apple = await site.GetAsync("/.well-known/apple-app-site-association");
        Assert.Equal(HttpStatusCode.OK, apple.StatusCode);
        Assert.Equal("application/json", apple.Content.Headers.ContentType?.MediaType);
        var details = JsonDocument.Parse(await apple.Content.ReadAsStringAsync(Ct)).RootElement
            .GetProperty("applinks").GetProperty("details")[0];
        Assert.Equal("ABCDE12345.net.example.news", details.GetProperty("appIDs")[0].GetString());
        var components = details.GetProperty("components").EnumerateArray().ToList();
        var excluded = components.Where(c => c.TryGetProperty("exclude", out var e) && e.GetBoolean())
            .Select(c => c.GetProperty("/").GetString()).ToList();
        Assert.Equal(["/v1/*", "/.well-known/*", "/sitemap*.xml", "/news-sitemap.xml", "/*/feed.xml", "/*/atom.xml", "/robots.txt", "/llms.txt"],
            excluded);
        Assert.Equal("*", components[^1].GetProperty("/").GetString());

        // Another site of the same service has no apps; an unknown host is not a site.
        var other = await CreateAsync(app);
        Assert.Equal(HttpStatusCode.NotFound, await other.StatusAsync("/.well-known/assetlinks.json"));
        Assert.Equal(HttpStatusCode.NotFound, await other.StatusAsync("/.well-known/apple-app-site-association"));
        var unknown = await site.RequestAsync(HttpMethod.Get, "/.well-known/assetlinks.json", "nobody.example.test");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task An_app_entry_that_is_not_valid_stops_the_service_at_start()
    {
        await using var app = new ReadersApp(containers, new()
        {
            ["Readers:Apps:t1:AndroidPackage"] = "net.example.news",
            ["Readers:Apps:t1:AndroidSha256:0"] = "not-a-fingerprint",
        });
        var error = Assert.ThrowsAny<Exception>(() => app.Services);
        Assert.Contains("Readers:Apps", error.ToString());
    }
}
