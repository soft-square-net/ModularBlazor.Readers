using System.Net;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.Readers.Api.Caching;
using soft.square.net.Readers.Api.Data;
using soft.square.net.Readers.Api.Ingest;
using soft.square.net.Readers.Contracts;
using static soft.square.net.Readers.Api.Tests.TestSite;

namespace soft.square.net.Readers.Api.Tests;

public sealed class ApiTests(Containers containers)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_earlier_address_redirects_to_the_current_one()
    {
        var site = await CreateAsync(containers.App);
        await site.UpsertAsync(Document("p_1", "ar", 1, "/news/خبر-قديم"));
        await site.UpsertAsync(Document("p_1", "ar", 2, "/news/خبر جديد") with { RedirectsFrom = ["/archive/Older/"] });

        foreach (var path in new[] { "/news/خبر-قديم", "/archive/older" })
        {
            var response = await site.GetAsync("/v1/resolve?culture=ar&path=" + Uri.EscapeDataString(path));
            Assert.Equal(HttpStatusCode.MovedPermanently, response.StatusCode);
            Assert.Equal("/news/%D8%AE%D8%A8%D8%B1%20%D8%AC%D8%AF%D9%8A%D8%AF", response.Headers.Location!.OriginalString);
            Assert.Contains("post:p_1", response.Header("Surrogate-Key"));
        }
        Assert.Equal(HttpStatusCode.OK,
            await site.StatusAsync("/v1/resolve?path=" + Uri.EscapeDataString("/news/خبر جديد/")));
        Assert.Equal(HttpStatusCode.NotFound, await site.StatusAsync("/v1/resolve?path=/news/never"));
        Assert.Equal(HttpStatusCode.BadRequest, await site.StatusAsync("/v1/resolve?path=//evil.example.com"));
        Assert.Equal(HttpStatusCode.BadRequest, await site.StatusAsync("/v1/resolve"));
    }

    [Fact]
    public async Task A_live_post_wins_an_address_over_a_redirect_and_a_removed_post()
    {
        var site = await CreateAsync(containers.App);
        await site.UpsertAsync(Document("old", version: 1, permalink: "/news/shared"));
        await site.UpsertAsync(Document("old", version: 2, permalink: "/news/moved"));
        await site.UpsertAsync(Document("new", version: 1, permalink: "/news/shared"));

        Assert.Equal("new", (await site.JsonAsync("/v1/resolve?path=/news/shared")).GetProperty("publicId").GetString());

        await site.RemoveAsync("new", 2);
        var redirect = await site.GetAsync("/v1/resolve?path=/news/shared");
        Assert.Equal(HttpStatusCode.MovedPermanently, redirect.StatusCode);
        Assert.Equal("/news/moved", redirect.Headers.Location!.OriginalString);

        await site.RemoveAsync("old", 3);
        Assert.Equal(HttpStatusCode.Gone, await site.StatusAsync("/v1/resolve?path=/news/shared"));
    }

    [Fact]
    public async Task One_tenant_never_sees_another()
    {
        var first = await CreateAsync(containers.App);
        var second = await CreateAsync(containers.App);
        await first.UpsertAsync(Document("p_1", permalink: "/news/same", title: "First tenant"));
        await first.UpsertAsync(Document("p_only_first"));

        // Cached for the first tenant, then asked of the second.
        Assert.Equal(2, (await first.IdsAsync("/v1/home?culture=en")).Length);
        Assert.Empty(await second.IdsAsync("/v1/home?culture=en"));
        Assert.Empty(await second.IdsAsync("/v1/sections/u-12/posts?culture=en"));
        Assert.Empty(await second.IdsAsync("/v1/topics/40/posts?culture=en"));
        Assert.Empty(await second.IdsAsync("/v1/authors/a-9/posts?culture=en"));
        Assert.Equal(HttpStatusCode.OK, await first.StatusAsync("/v1/posts/p_1?culture=en"));
        Assert.Equal(HttpStatusCode.NotFound, await second.StatusAsync("/v1/posts/p_1?culture=en"));
        Assert.Equal(HttpStatusCode.NotFound, await second.StatusAsync("/v1/posts/p_1/html?culture=en"));
        Assert.Equal(HttpStatusCode.NotFound, await second.StatusAsync("/v1/resolve?path=/news/same"));
        Assert.DoesNotContain("/news/", await second.TextAsync("/v1/sitemap.xml"));

        // The same public id and address are the second tenant's own, and its removal does not reach the first.
        await second.UpsertAsync(Document("p_1", permalink: "/news/same", title: "Second tenant"));
        Assert.Contains("Second tenant", await second.TextAsync("/v1/posts/p_1?culture=en"));
        Assert.Contains("First tenant", await first.TextAsync("/v1/posts/p_1?culture=en"));
        await second.RemoveAsync("p_1", 9);
        Assert.Equal(HttpStatusCode.OK, await first.StatusAsync("/v1/posts/p_1?culture=en"));
        Assert.Equal(HttpStatusCode.OK, await first.StatusAsync("/v1/resolve?path=/news/same"));
    }

    [Fact]
    public async Task X_Tenant_needs_the_secret_and_is_marked_private()
    {
        var first = await CreateAsync(containers.App);
        var second = await CreateAsync(containers.App);
        await second.UpsertAsync(Document("p_1", title: "Second tenant"));
        const string url = "/v1/posts/p_1?culture=en";
        var named = ("X-Tenant", second.Tenant);

        var allowed = await first.RequestAsync(HttpMethod.Get, url, "internal.invalid", named, ("X-Readers-Key", ReadersApp.Secret));
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.True(allowed.Headers.CacheControl!.Private);
        Assert.False(allowed.Headers.CacheControl.Public);
        Assert.Null(allowed.Headers.CacheControl.SharedMaxAge);
        Assert.Contains("X-Tenant", allowed.Header("Vary"));

        // Cached now, and still refused without the secret; never answered as the host's tenant.
        Assert.Equal(HttpStatusCode.Unauthorized, (await first.GetAsync(url, named)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await first.GetAsync(url, named, ("X-Readers-Key", "wrong"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await second.GetAsync(url, named)).StatusCode);

        // The host's own answer is cached apart from the server's.
        Assert.StartsWith("public", (await second.GetAsync(url)).Header("Cache-Control"));
        Assert.Equal(HttpStatusCode.NotFound,
            (await first.RequestAsync(HttpMethod.Get, url, "unknown.example.test")).StatusCode);
    }

    [Fact]
    public async Task A_tenant_cannot_take_another_tenants_host()
    {
        var owner = await CreateAsync(containers.App);
        var other = await CreateAsync(containers.App);
        await owner.UpsertAsync(Document("p_1", title: "Owned"));
        await other.UpsertAsync(Document("p_1", title: "Squatted"));

        await other.SettingsAsync([owner.Host, other.Host]);

        Assert.Contains("Owned", await owner.TextAsync("/v1/posts/p_1?culture=en"));
    }

    [Fact]
    public async Task Newer_site_settings_replace_the_hosts_and_older_ones_are_dropped()
    {
        var site = await CreateAsync(containers.App);
        var moved = $"moved-{site.Tenant}.example.test";

        Assert.Equal(IngestResult.Stale, await site.SettingsAsync([moved], DateTimeOffset.UtcNow.AddDays(-1)));
        Assert.Equal(HttpStatusCode.OK, await site.StatusAsync("/v1/home"));

        Assert.Equal(IngestResult.Applied, await site.SettingsAsync([moved], DateTimeOffset.UtcNow.AddMinutes(1)));
        Assert.Equal(HttpStatusCode.NotFound, await site.StatusAsync("/v1/home"));
        Assert.Equal(HttpStatusCode.OK, (await site.RequestAsync(HttpMethod.Get, "/v1/home", moved)).StatusCode);
    }

    [Fact]
    public async Task The_headers_let_caches_keep_and_revalidate_an_answer()
    {
        var site = await CreateAsync(containers.App);
        await site.UpsertAsync(Document("p_1", "ar", 17));

        var response = await site.GetAsync("/v1/posts/p_1?culture=ar");
        Assert.Equal("\"p_1-ar-17\"", response.Header("ETag"));
        Assert.Equal("public, max-age=60, s-maxage=300, stale-while-revalidate=600", response.Header("Cache-Control"));
        Assert.Equal("post:p_1 site", response.Header("Surrogate-Key"));
        Assert.DoesNotContain("Accept-Language", response.Header("Vary"));
        Assert.Equal("nosniff", response.Header("X-Content-Type-Options"));

        // From the output cache, and from the handler (a URL not yet cached).
        foreach (var url in new[] { "/v1/posts/p_1?culture=ar", "/v1/posts/p_1/html?culture=ar" })
        {
            var again = await site.GetAsync(url, ("If-None-Match", "\"p_1-ar-17\""));
            Assert.Equal(HttpStatusCode.NotModified, again.StatusCode);
            Assert.Empty(await again.Content.ReadAsByteArrayAsync(Ct));
        }
        Assert.Equal(HttpStatusCode.OK,
            (await site.GetAsync("/v1/posts/p_1?culture=ar", ("If-None-Match", "\"p_1-ar-16\""))).StatusCode);

        var list = await site.GetAsync("/v1/sections/u-12/posts?culture=ar");
        Assert.Equal("section:u-12 post:p_1 site", list.Header("Surrogate-Key"));
        Assert.Equal(HttpStatusCode.NotModified,
            (await site.GetAsync("/v1/sections/u-12/posts?culture=ar", ("If-None-Match", list.Header("ETag")))).StatusCode);

        var negotiated = await site.GetAsync("/v1/home");
        Assert.Contains("Accept-Language", negotiated.Header("Vary"));
    }

    [Fact]
    public async Task Without_a_culture_the_browsers_language_chooses_then_the_sites()
    {
        var site = await CreateAsync(containers.App);
        await site.UpsertAsync(Document("p_1", "ar"));
        await site.UpsertAsync(Document("p_1", "en"));

        async Task<string> LanguageAsync(string url, string accept) =>
            (await site.GetAsync(url, ("Accept-Language", accept))).Header("Content-Language");

        foreach (var url in new[] { "/v1/posts/p_1", "/v1/home" })
        {
            Assert.Equal("en", await LanguageAsync(url, "en-GB, ar;q=0.5"));
            // Not the English answer just cached.
            Assert.Equal("ar", await LanguageAsync(url, "fr, ar;q=0.8"));
            Assert.Equal("ar", await LanguageAsync(url, "fr"));
        }
        Assert.Equal("en", await LanguageAsync("/v1/posts/p_1?culture=en-US", "ar"));
        Assert.Equal(HttpStatusCode.NotFound, await site.StatusAsync("/v1/posts/p_1?culture=fr"));
        Assert.Equal(HttpStatusCode.BadRequest, await site.StatusAsync("/v1/posts/p_1?culture=nonsense!"));
    }

    [Fact]
    public async Task Lists_are_newest_first_and_paged_by_a_cursor()
    {
        var site = await CreateAsync(containers.App);
        var start = new DateTimeOffset(2026, 5, 1, 8, 0, 0, TimeSpan.Zero);
        for (var i = 1; i <= 5; i++)
            await site.UpsertAsync(Document($"p_{i}", publishedAt: start.AddHours(i)));
        // Two at the same instant: the cursor still passes each once.
        await site.UpsertAsync(Document("p_6", publishedAt: start.AddHours(3)));

        var seen = new List<string>();
        string? url = "/v1/home?culture=en&take=2";
        while (url is not null)
        {
            var page = await site.JsonAsync(url);
            seen.AddRange(page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("publicId").GetString()!));
            var next = page.GetProperty("next").GetString();
            url = next is null ? null : "/v1/home?culture=en&take=2&cursor=" + next;
        }
        Assert.Equal(["p_5", "p_4", "p_6", "p_3", "p_2", "p_1"], seen);

        var card = (await site.JsonAsync("/v1/home?culture=en&take=1")).GetProperty("items")[0];
        Assert.Equal(["publicId", "title", "summary", "permalink", "leadMedia", "publishedAt", "section", "kind", "readingMinutes", "archived"],
            card.EnumerateObject().Select(p => p.Name));
        Assert.Equal("f-1", card.GetProperty("leadMedia").GetProperty("id").GetString());

        Assert.Equal(6, (await site.IdsAsync("/v1/home?culture=en&take=5000")).Length);
        Assert.Equal(HttpStatusCode.BadRequest, await site.StatusAsync("/v1/home?culture=en&cursor=garbage!"));
    }

    [Fact]
    public async Task The_sitemaps_use_the_sites_first_host_and_the_news_one_covers_48_hours()
    {
        var site = await CreateAsync(containers.App);
        await site.UpsertAsync(Document("fresh", "ar", permalink: "/news/خبر", title: "خبر <عاجل> & \u0001"));
        await site.UpsertAsync(Document("stale", publishedAt: DateTimeOffset.UtcNow.AddHours(-49)));
        XNamespace map = "http://www.sitemaps.org/schemas/sitemap/0.9";
        XNamespace news = "http://www.google.com/schemas/sitemap-news/0.9";

        var response = await site.GetAsync("/v1/sitemap.xml");
        Assert.Equal("application/xml", response.Content.Headers.ContentType!.MediaType);
        var all = XDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal(
            [$"https://{site.Host}/news/%D8%AE%D8%A8%D8%B1", $"https://{site.Host}/news/stale-en"],
            all.Descendants(map + "loc").Select(e => e.Value));

        var recent = XDocument.Parse(await site.TextAsync("/v1/news-sitemap.xml"));
        var entry = Assert.Single(recent.Descendants(map + "url"));
        Assert.Equal("الأخبار", entry.Descendants(news + "name").Single().Value);
        Assert.Equal("ar", entry.Descendants(news + "language").Single().Value);
        Assert.Equal("خبر <عاجل> & ", entry.Descendants(news + "title").Single().Value);
    }

    [Fact]
    public async Task A_change_evicts_what_the_output_cache_holds()
    {
        var site = await CreateAsync(containers.App);
        await site.UpsertAsync(Document("p_1", version: 1, title: "Original"));
        const string url = "/v1/posts/p_1?culture=en";
        Assert.Contains("Original", await site.TextAsync(url));
        Assert.Equal(["p_1"], await site.IdsAsync("/v1/home?culture=en"));

        // Changed behind the cache's back: still served as cached.
        await using (var scope = containers.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReadersDbContext>();
            await db.Documents.Where(d => d.TenantId == site.Tenant).ExecuteDeleteAsync(Ct);
        }
        Assert.Contains("Original", await site.TextAsync(url));
        Assert.Equal(["p_1"], await site.IdsAsync("/v1/home?culture=en"));

        await site.UpsertAsync(Document("p_1", version: 2, title: "Updated"));
        await site.UpsertAsync(Document("p_2"));

        Assert.Contains("Updated", await site.TextAsync(url));
        Assert.Equal(2, (await site.IdsAsync("/v1/home?culture=en")).Length);
        var purged = containers.App.Cdn.Purges.Where(p => p.Tenant == site.Tenant).SelectMany(p => p.Keys).ToHashSet();
        Assert.Superset(new HashSet<string> { "post:p_1", "home", "sitemap", "section:u-12", "topic:40", "author:a-9" }, purged);

        await site.RemoveAsync("p_2", 5);
        Assert.Equal(["p_1"], await site.IdsAsync("/v1/home?culture=en"));
    }

    [Fact]
    public async Task A_purge_that_fails_is_kept_and_run_again()
    {
        var site = await CreateAsync(containers.App);
        containers.App.Cdn.FailuresLeft[site.Tenant] = 1;

        Assert.Equal(IngestResult.Applied, await site.UpsertAsync(Document("p_retry")));

        Assert.Contains(containers.App.Cdn.Purges, p => p.Tenant == site.Tenant && p.Keys.Contains("post:p_retry"));
    }

    [Fact]
    public async Task Browsers_may_read_only_from_the_tenants_own_hosts()
    {
        var site = await CreateAsync(containers.App);
        var other = await CreateAsync(containers.App);
        await site.UpsertAsync(Document("p_1"));
        const string url = "/v1/posts/p_1?culture=en";

        async Task<string> AllowedAsync(string origin) =>
            (await site.GetAsync(url, ("Origin", origin))).Header("Access-Control-Allow-Origin");

        Assert.Equal($"https://{site.Host}", await AllowedAsync($"https://{site.Host}"));
        // The same cached answer, asked from elsewhere.
        Assert.Equal("", await AllowedAsync($"https://{other.Host}"));
        Assert.Equal("", await AllowedAsync("https://evil.example.com"));
        Assert.Equal("", await AllowedAsync($"http://{site.Host}"));
        Assert.Equal($"https://{site.Host}", await AllowedAsync($"https://{site.Host}"));

        var preflight = await site.RequestAsync(HttpMethod.Options, url, site.Host,
            ("Origin", $"https://{site.Host}"), ("Access-Control-Request-Method", "GET"));
        Assert.Equal(HttpStatusCode.NoContent, preflight.StatusCode);
        Assert.DoesNotContain("POST", preflight.Header("Access-Control-Allow-Methods"));
    }

    [Fact]
    public async Task The_health_checks_need_no_tenant()
    {
        var site = await CreateAsync(containers.App);
        foreach (var url in new[] { "/health/live", "/health/ready" })
            Assert.Equal(HttpStatusCode.OK, (await site.RequestAsync(HttpMethod.Get, url, "anything.invalid")).StatusCode);
    }

    [Fact]
    public async Task A_client_over_its_limit_gets_429_and_others_are_not_slowed()
    {
        await using var app = new ReadersApp(containers, new()
        {
            ["Readers:RateLimit:IpBurst"] = "3",
            ["Readers:RateLimit:IpPerSecond"] = "1"
        });
        var site = await CreateAsync(app);

        var answers = new List<HttpResponseMessage>();
        for (var i = 0; i < 8; i++) answers.Add(await site.GetAsync("/v1/home?culture=en"));

        Assert.Contains(answers, a => a.StatusCode == HttpStatusCode.OK);
        var refused = Assert.Single(answers.TakeLast(1));
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.NotEqual("", refused.Header("Retry-After"));

        // A server caller is not held by the address's bucket; health is never limited.
        var server = await site.GetAsync("/v1/home?culture=en", ("X-Tenant", site.Tenant), ("X-Readers-Key", ReadersApp.Secret));
        Assert.Equal(HttpStatusCode.OK, server.StatusCode);
        Assert.Equal(HttpStatusCode.OK, await site.StatusAsync("/health/live"));
    }

    [Fact]
    public async Task A_tenant_over_its_limit_gets_429_and_another_tenant_does_not()
    {
        await using var app = new ReadersApp(containers, new()
        {
            ["Readers:RateLimit:TenantBurst"] = "3",
            ["Readers:RateLimit:TenantPerSecond"] = "1"
        });
        var busy = await CreateAsync(app);
        var quiet = await CreateAsync(app);

        var answers = new List<HttpStatusCode>();
        for (var i = 0; i < 8; i++) answers.Add(await busy.StatusAsync("/v1/home?culture=en"));

        Assert.Equal(HttpStatusCode.TooManyRequests, answers[^1]);
        Assert.Equal(HttpStatusCode.OK, await quiet.StatusAsync("/v1/home?culture=en"));
    }
}
