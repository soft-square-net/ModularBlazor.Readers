using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.Readers.Contracts;
using static soft.square.net.Readers.Api.Tests.TestSite;

namespace soft.square.net.Readers.Api.Tests;

/// <summary>Formatter F3: the consented beacon and the aggregates the on-prem trainer pulls.</summary>
public sealed class FormatTests(Containers containers)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly SiteFormats Measure = new(SiteFormats.Measure, 10, ["full", "full-skim", "full-visual"]);

    private static async Task<TestSite> MeasuredSiteAsync(ReadersApp app, SiteFormats? formats = null)
    {
        var site = await CreateAsync(app);
        await site.SettingsAsync([site.Host], formats: formats ?? Measure);
        await site.UpsertAsync(Document("p_1", "ar") with
        {
            Kind = "post.news",
            Categories = [new ReaderCategory("c-1", "Other", false), new ReaderCategory("c-3", "Football", true)]
        });
        return site;
    }

    private static Task<HttpResponseMessage> BeaconAsync(TestSite site, object body, string? asHost = null,
        params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/formats/beacon")
        {
            // What navigator.sendBeacon sends for a string: text/plain, so the browser asks no preflight.
            Content = new StringContent(body as string ?? JsonSerializer.Serialize(body), Encoding.UTF8, "text/plain")
        };
        request.Headers.Host = asHost ?? site.Host;
        foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
        return site.App.CreateClient().SendAsync(request, Ct);
    }

    private static object View(string format = "full-skim", string device = "mobile", int depth = 3, bool completed = true) =>
        new { publicId = "p_1", format, device, depthBucket = depth, completed };

    private static Task<HttpResponseMessage> AggregatesAsync(TestSite site, string query = "") =>
        site.GetAsync("/v1/formats/aggregates" + query, ("X-Tenant", site.Tenant), ("X-Readers-Key", ReadersApp.Secret));

    private static async Task<JsonElement> ItemsAsync(TestSite site)
    {
        var response = await AggregatesAsync(site);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("items").Clone();
    }

    [Fact]
    public async Task Counts_are_served_only_from_the_minimum_number_of_views_on()
    {
        var site = await MeasuredSiteAsync(containers.App);
        for (var i = 0; i < 29; i++)
            Assert.Equal(HttpStatusCode.NoContent, (await BeaconAsync(site, View(depth: i % 5, completed: i % 5 >= 3))).StatusCode);
        Assert.Equal(0, (await ItemsAsync(site)).GetArrayLength());

        await BeaconAsync(site, View(depth: 4));
        var item = Assert.Single((await ItemsAsync(site)).EnumerateArray());
        Assert.Equal("post.news", item.GetProperty("kind").GetString());
        Assert.Equal("c-3", item.GetProperty("category").GetString());
        Assert.Equal("mobile", item.GetProperty("device").GetString());
        Assert.Equal("full-skim", item.GetProperty("format").GetString());
        Assert.Equal(DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd"), item.GetProperty("day").GetString());
        Assert.Equal(30, item.GetProperty("impressions").GetInt64());
        Assert.Equal(12, item.GetProperty("completions").GetInt64());
        Assert.Equal([6, 6, 6, 6, 6], item.GetProperty("depth").EnumerateArray().Select(d => d.GetInt64()).ToArray());

        // Another device or format is its own row, still under the minimum.
        await BeaconAsync(site, View("full-visual", "desktop"));
        Assert.Single((await ItemsAsync(site)).EnumerateArray());
    }

    [Fact]
    public async Task Nothing_is_counted_unless_the_site_measures_and_the_post_is_live()
    {
        foreach (var mode in new[] { SiteFormats.Off, SiteFormats.Contextual, SiteFormats.Personalized })
        {
            var site = await MeasuredSiteAsync(containers.App, Measure with { Consent = mode });
            for (var i = 0; i < 30; i++) Assert.Equal(HttpStatusCode.NoContent, (await BeaconAsync(site, View())).StatusCode);
            Assert.Equal(0, (await ItemsAsync(site)).GetArrayLength());
        }

        var settingsWithoutFormats = await CreateAsync(containers.App);
        await settingsWithoutFormats.UpsertAsync(Document("p_1"));
        for (var i = 0; i < 30; i++) await BeaconAsync(settingsWithoutFormats, View());
        Assert.Equal(0, (await ItemsAsync(settingsWithoutFormats)).GetArrayLength());

        var measured = await MeasuredSiteAsync(containers.App);
        for (var i = 0; i < 30; i++)
        {
            Assert.Equal(HttpStatusCode.NoContent, (await BeaconAsync(measured, View())).StatusCode);
            await BeaconAsync(measured, new { publicId = "p_unknown", format = "full-skim", device = "mobile", depthBucket = 1, completed = false });
            await BeaconAsync(measured, View("full-long-read")); // not one of the site's formats
        }
        Assert.Equal(30, Assert.Single((await ItemsAsync(measured)).EnumerateArray()).GetProperty("impressions").GetInt64());
    }

    [Fact]
    public async Task A_malformed_beacon_is_refused()
    {
        var site = await MeasuredSiteAsync(containers.App);
        object[] bad =
        [
            "not json",
            new { publicId = "p_1", format = "full-skim", device = "mobile", depthBucket = 5, completed = true },
            new { publicId = "p_1", format = "card", device = "mobile", depthBucket = 1, completed = true },
            new { publicId = "p_1", format = "full-skim", device = "watch", depthBucket = 1, completed = true },
            new { publicId = "../x", format = "full-skim", device = "mobile", depthBucket = 1, completed = true },
            new { publicId = "p_1", format = "full-skim", device = "mobile", depthBucket = 1 },
            "{\"publicId\":\"p_1\",\"format\":\"full-skim\",\"device\":\"mobile\",\"depthBucket\":1,\"completed\":true,\"pad\":\"" + new string('x', 1100) + "\"}"
        ];
        foreach (var body in bad) Assert.Equal(HttpStatusCode.BadRequest, (await BeaconAsync(site, body)).StatusCode);
    }

    [Fact]
    public async Task A_beacon_sent_to_the_services_own_host_is_the_site_of_its_origin()
    {
        var site = await MeasuredSiteAsync(containers.App);
        for (var i = 0; i < 30; i++)
            Assert.Equal(HttpStatusCode.NoContent,
                (await BeaconAsync(site, View(), "readers-api.example.test", ("Origin", $"https://{site.Host}"))).StatusCode);
        Assert.Equal(30, Assert.Single((await ItemsAsync(site)).EnumerateArray()).GetProperty("impressions").GetInt64());

        Assert.Equal(HttpStatusCode.NotFound,
            (await BeaconAsync(site, View(), "readers-api.example.test", ("Origin", "https://elsewhere.example.test"))).StatusCode);
    }

    [Fact]
    public async Task The_aggregates_are_for_servers_only()
    {
        var site = await MeasuredSiteAsync(containers.App);

        Assert.Equal(HttpStatusCode.Unauthorized, await site.StatusAsync("/v1/formats/aggregates"));
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await site.GetAsync("/v1/formats/aggregates", ("X-Tenant", site.Tenant), ("X-Readers-Key", "wrong"))).StatusCode);
        var response = await AggregatesAsync(site, "?since=2026-01-01");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        Assert.Equal(30, JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("minImpressions").GetInt32());
        Assert.Equal(HttpStatusCode.BadRequest, (await AggregatesAsync(site, "?since=yesterday")).StatusCode);
    }

    [Fact]
    public async Task One_address_may_send_only_so_many_beacons_a_minute()
    {
        await using var app = new ReadersApp(containers, new() { ["Readers:Formats:BeaconsPerMinute"] = "3" });
        var site = await MeasuredSiteAsync(app);
        for (var i = 0; i < 3; i++) Assert.Equal(HttpStatusCode.NoContent, (await BeaconAsync(site, View())).StatusCode);
        var refused = await BeaconAsync(site, View());
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.NotNull(refused.Headers.RetryAfter);
    }

    [Fact]
    public async Task Site_settings_keep_known_modes_and_well_formed_keys_only()
    {
        var site = await CreateAsync(containers.App);
        Assert.Equal(Ingest.IngestResult.Applied, await site.SettingsAsync([site.Host],
            formats: new SiteFormats(" Measure ", 90, ["full", "full-skim", "full-skim", "Full-Visual", "card", "full-"])));
        var stored = (await containers.App.Services.GetRequiredService<Tenancy.SiteDirectory>().ByTenantAsync(site.Tenant, Ct))!;
        var formats = stored.Settings.Formats!;
        Assert.Equal(("measure", 50), (formats.Consent, formats.Exploration));
        Assert.Equal(["full", "full-skim"], formats.Allowed);

        await Assert.ThrowsAsync<Ingest.InvalidEventException>(() => containers.App.Ingest.ProcessAsync(
            site.Envelope(ReaderEventTypes.SiteSettingsChanged, new SiteSettingsChanged([site.Host], "ar", ["ar"], null, null,
                Formats: new SiteFormats("always", 10, []))), Ct));
    }
}
