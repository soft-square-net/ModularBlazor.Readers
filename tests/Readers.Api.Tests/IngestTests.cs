using System.Net;
using soft.square.net.Readers.Api.Ingest;
using soft.square.net.Readers.Contracts;
using static soft.square.net.Readers.Api.Tests.TestSite;

namespace soft.square.net.Readers.Api.Tests;

public sealed class IngestTests(Containers containers)
{
    [Fact]
    public async Task An_upsert_is_served_in_Arabic_and_English()
    {
        var site = await CreateAsync(containers.App);
        Assert.Equal(IngestResult.Applied, await site.UpsertAsync(Document("p_1", "ar", 3)));
        Assert.Equal(IngestResult.Applied, await site.UpsertAsync(Document("p_1", "en", 3)));

        // Arabic travels as itself, not as escapes.
        Assert.Contains("الفريق يفوز", await site.TextAsync("/v1/posts/p_1?culture=ar"));
        var arabic = await site.JsonAsync("/v1/posts/p_1?culture=ar");
        Assert.Equal("الفريق يفوز بالبطولة", arabic.GetProperty("title").GetString());
        Assert.Equal("رياضة", arabic.GetProperty("section").GetProperty("name").GetString());
        Assert.Equal("News", arabic.GetProperty("document").GetProperty("schemaId").GetString());
        Assert.False(arabic.TryGetProperty("views", out _));

        var english = await site.JsonAsync("/v1/posts/p_1?culture=en");
        Assert.Equal("The team wins the cup", english.GetProperty("title").GetString());

        var html = await site.GetAsync("/v1/posts/p_1/html?culture=ar");
        Assert.Equal("text/html", html.Content.Headers.ContentType!.MediaType);
        Assert.Equal("<article>p_1 ar v3</article>", await html.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Contains("sandbox", html.Header("Content-Security-Policy"));
        Assert.Contains("<html amp>", await site.TextAsync("/v1/posts/p_1/amp?culture=en"));

        var resolved = await site.JsonAsync("/v1/resolve?path=/news/p_1-ar&culture=ar");
        Assert.Equal("p_1", resolved.GetProperty("publicId").GetString());
        Assert.Equal("ar", resolved.GetProperty("culture").GetString());
    }

    [Fact]
    public async Task A_post_without_views_has_no_html_or_amp()
    {
        var site = await CreateAsync(containers.App);
        await site.UpsertAsync(Document("p_1") with { Views = null });

        Assert.Equal(HttpStatusCode.OK, await site.StatusAsync("/v1/posts/p_1?culture=en"));
        Assert.Equal(HttpStatusCode.NotFound, await site.StatusAsync("/v1/posts/p_1/html?culture=en"));
        Assert.Equal(HttpStatusCode.NotFound, await site.StatusAsync("/v1/posts/p_1/amp?culture=en"));
    }

    [Fact]
    public async Task Only_a_newer_version_is_applied()
    {
        var site = await CreateAsync(containers.App);
        await site.UpsertAsync(Document("p_1", version: 5, title: "Five"));

        Assert.Equal(IngestResult.Stale, await site.UpsertAsync(Document("p_1", version: 3, title: "Three")));
        Assert.Equal(IngestResult.Stale, await site.UpsertAsync(Document("p_1", version: 5, title: "Five again")));
        Assert.Equal("Five", (await site.JsonAsync("/v1/posts/p_1?culture=en")).GetProperty("title").GetString());

        Assert.Equal(IngestResult.Applied, await site.UpsertAsync(Document("p_1", version: 6, title: "Six")));
        Assert.Equal("Six", (await site.JsonAsync("/v1/posts/p_1?culture=en")).GetProperty("title").GetString());
    }

    [Fact]
    public async Task A_second_delivery_of_an_envelope_changes_nothing()
    {
        var site = await CreateAsync(containers.App);
        var id = Guid.NewGuid();
        Assert.Equal(IngestResult.Applied,
            await site.SendAsync(ReaderEventTypes.DocumentUpserted, Document("p_1", version: 1, title: "First"), id: id));
        Assert.Equal(IngestResult.Duplicate,
            await site.SendAsync(ReaderEventTypes.DocumentUpserted, Document("p_1", version: 2, title: "Second"), id: id));

        Assert.Equal("First", (await site.JsonAsync("/v1/posts/p_1?culture=en")).GetProperty("title").GetString());
    }

    [Fact]
    public async Task A_removed_post_answers_410_on_its_addresses_and_leaves_the_lists()
    {
        var site = await CreateAsync(containers.App);
        await site.UpsertAsync(Document("p_1", version: 1, permalink: "/news/first"));
        await site.UpsertAsync(Document("p_1", version: 2, permalink: "/news/second"));
        await site.UpsertAsync(Document("p_2"));
        Assert.Contains("p_1", await site.IdsAsync("/v1/home?culture=en"));

        Assert.Equal(IngestResult.Applied, await site.RemoveAsync("p_1", 3));

        Assert.Equal(HttpStatusCode.Gone, await site.StatusAsync("/v1/resolve?path=/news/second"));
        Assert.Equal(HttpStatusCode.Gone, await site.StatusAsync("/v1/resolve?path=/news/first"));
        Assert.Equal(HttpStatusCode.Gone, await site.StatusAsync("/v1/posts/p_1?culture=en"));
        Assert.Equal(HttpStatusCode.Gone, await site.StatusAsync("/v1/posts/p_1/html"));
        Assert.Equal(["p_2"], await site.IdsAsync("/v1/home?culture=en"));
        Assert.Equal(["p_2"], await site.IdsAsync("/v1/sections/u-12/posts?culture=en"));
        Assert.Equal(["p_2"], await site.IdsAsync("/v1/topics/40/posts?culture=en"));
        Assert.Equal(["p_2"], await site.IdsAsync("/v1/authors/a-9/posts?culture=en"));
        Assert.DoesNotContain("/news/second", await site.TextAsync("/v1/sitemap.xml"));
        Assert.DoesNotContain("/news/second", await site.TextAsync("/v1/news-sitemap.xml"));
    }

    [Fact]
    public async Task A_late_upsert_does_not_bring_a_removed_post_back_but_a_republish_does()
    {
        var site = await CreateAsync(containers.App);
        await site.UpsertAsync(Document("p_1", version: 4));
        await site.RemoveAsync("p_1", 6);

        Assert.Equal(IngestResult.Stale, await site.UpsertAsync(Document("p_1", version: 5)));
        Assert.Equal(IngestResult.Stale, await site.UpsertAsync(Document("p_1", version: 6)));
        Assert.Equal(IngestResult.Stale, await site.UpsertAsync(Document("p_1", "ar", version: 5)));
        Assert.Equal(HttpStatusCode.Gone, await site.StatusAsync("/v1/posts/p_1?culture=en"));

        Assert.Equal(IngestResult.Applied, await site.UpsertAsync(Document("p_1", version: 7)));
        Assert.Equal(HttpStatusCode.OK, await site.StatusAsync("/v1/posts/p_1?culture=en"));
        Assert.Equal(HttpStatusCode.OK, await site.StatusAsync("/v1/resolve?path=/news/p_1-en"));
    }

    [Fact]
    public async Task A_removal_that_arrives_first_still_stops_the_older_upsert()
    {
        var site = await CreateAsync(containers.App);
        Assert.Equal(IngestResult.Applied, await site.RemoveAsync("p_1", 8));
        Assert.Equal(IngestResult.Stale, await site.RemoveAsync("p_1", 8));

        Assert.Equal(IngestResult.Stale, await site.UpsertAsync(Document("p_1", version: 7)));
        Assert.Equal(HttpStatusCode.Gone, await site.StatusAsync("/v1/posts/p_1?culture=en"));
    }

    private static AuthorChanged Writer(string bio = "Covers sport.") => new("a-key", ["a-9", "a-10"],
        new Dictionary<string, string> { ["ar"] = "كاتب", ["en"] = "A. Writer" }, new Dictionary<string, string> { ["en"] = bio },
        "https://cdn.example.com/w.jpg", [new AuthorLink("Site", "https://w.example.com"), new AuthorLink("Bad", "javascript:alert(1)")], "a-writer");

    [Fact]
    public async Task An_author_has_their_record_and_the_posts_of_all_their_names()
    {
        var site = await CreateAsync(containers.App);
        await site.UpsertAsync(Document("p_1"));
        await site.UpsertAsync(Document("p_2") with { Authors = [new ReaderRef("a-10", "كاتب")] });

        // No record yet: the name the posts show, and each name's own posts.
        var bare = await site.JsonAsync("/v1/authors/a-9?culture=en");
        Assert.Equal("A. Writer", bare.GetProperty("name").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, bare.GetProperty("photoUrl").ValueKind);
        Assert.Equal(["p_1"], await site.IdsAsync("/v1/authors/a-9/posts?culture=en"));
        Assert.Equal(HttpStatusCode.NotFound, await site.StatusAsync("/v1/authors/a-77?culture=en"));

        Assert.Equal(IngestResult.Applied, await site.SendAsync(ReaderEventTypes.AuthorChanged, Writer()));

        var english = await site.JsonAsync("/v1/authors/a-10?culture=en");
        Assert.Equal("A. Writer", english.GetProperty("name").GetString());
        Assert.Equal("Covers sport.", english.GetProperty("bio").GetString());
        Assert.Equal("https://cdn.example.com/w.jpg", english.GetProperty("photoUrl").GetString());
        Assert.Equal("https://w.example.com", Assert.Single(english.GetProperty("links").EnumerateArray()).GetProperty("url").GetString());
        Assert.Equal("كاتب", (await site.JsonAsync("/v1/authors/a-9?culture=ar")).GetProperty("name").GetString());
        Assert.Equal(["p_1", "p_2"], (await site.IdsAsync("/v1/authors/a-9/posts?culture=en")).Order());
    }

    [Fact]
    public async Task A_withdrawn_author_keeps_only_the_name_and_an_older_record_does_not_bring_them_back()
    {
        var site = await CreateAsync(containers.App);
        await site.UpsertAsync(Document("p_1"));
        var now = DateTimeOffset.UtcNow;
        await site.SendAsync(ReaderEventTypes.AuthorChanged, Writer(), at: now);
        Assert.Equal(IngestResult.Stale, await site.SendAsync(ReaderEventTypes.AuthorChanged, Writer("Old."), at: now.AddMinutes(-1)));
        Assert.Equal("Covers sport.", (await site.JsonAsync("/v1/authors/a-9?culture=en")).GetProperty("bio").GetString());

        var removed = new AuthorChanged("a-key", [], new Dictionary<string, string>(), Removed: true);
        Assert.Equal(IngestResult.Applied, await site.SendAsync(ReaderEventTypes.AuthorChanged, removed, at: now.AddMinutes(1)));
        Assert.Equal(IngestResult.Stale, await site.SendAsync(ReaderEventTypes.AuthorChanged, Writer(), at: now));

        var author = await site.JsonAsync("/v1/authors/a-9?culture=en");
        Assert.Equal("A. Writer", author.GetProperty("name").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, author.GetProperty("bio").ValueKind);
    }

    [Fact]
    public async Task A_removal_wins_a_tie_and_an_older_removal_loses()
    {
        var site = await CreateAsync(containers.App);
        await site.UpsertAsync(Document("p_1", version: 5));
        await site.RemoveAsync("p_1", 4);
        Assert.Equal(HttpStatusCode.OK, await site.StatusAsync("/v1/posts/p_1?culture=en"));

        await site.RemoveAsync("p_1", 5);
        Assert.Equal(HttpStatusCode.Gone, await site.StatusAsync("/v1/posts/p_1?culture=en"));
    }

    [Fact]
    public async Task Removing_one_culture_leaves_the_others()
    {
        var site = await CreateAsync(containers.App);
        await site.UpsertAsync(Document("p_1", "ar", 1));
        await site.UpsertAsync(Document("p_1", "en", 1));

        await site.RemoveAsync("p_1", 2, "en");

        Assert.Equal(HttpStatusCode.Gone, await site.StatusAsync("/v1/posts/p_1?culture=en"));
        Assert.Equal(HttpStatusCode.Gone, await site.StatusAsync("/v1/resolve?path=/news/p_1-en"));
        Assert.Equal(HttpStatusCode.OK, await site.StatusAsync("/v1/posts/p_1?culture=ar"));
        Assert.Equal(HttpStatusCode.OK, await site.StatusAsync("/v1/resolve?path=/news/p_1-ar"));
        Assert.Equal(HttpStatusCode.OK, await site.StatusAsync("/v1/posts/p_1"));
        Assert.Empty(await site.IdsAsync("/v1/home?culture=en"));
        Assert.Equal(["p_1"], await site.IdsAsync("/v1/home?culture=ar"));
    }

    [Fact]
    public async Task A_removal_that_is_not_gone_answers_404()
    {
        var site = await CreateAsync(containers.App);
        await site.UpsertAsync(Document("p_1", version: 1));
        await site.RemoveAsync("p_1", 2, gone: false);

        Assert.Equal(HttpStatusCode.NotFound, await site.StatusAsync("/v1/posts/p_1?culture=en"));
        Assert.Equal(HttpStatusCode.NotFound, await site.StatusAsync("/v1/resolve?path=/news/p_1-en"));
    }

    [Fact]
    public async Task Concurrent_upserts_and_removals_never_leave_a_removed_post_live()
    {
        var site = await CreateAsync(containers.App);
        var posts = Enumerable.Range(0, 25).Select(i => $"p_{i}").ToList();

        await Task.WhenAll(posts.SelectMany(id => new[]
        {
            site.UpsertAsync(Document(id, "en", 1)),
            site.RemoveAsync(id, 2),
            site.UpsertAsync(Document(id, "ar", 1))
        }));

        Assert.Empty(await site.IdsAsync("/v1/home?culture=en&take=50"));
        Assert.Empty(await site.IdsAsync("/v1/home?culture=ar&take=50"));
    }

    [Theory]
    [InlineData("p 1", "/news/a", 1)]
    [InlineData("p_1", "//evil.example.com/a", 1)]
    [InlineData("p_1", "https://evil.example.com/a", 1)]
    [InlineData("p_1", "/\\evil.example.com", 1)]
    [InlineData("p_1", "/%2F%2Fevil.example.com", 1)]
    [InlineData("p_1", "/news/a\r\nSet-Cookie: x", 1)]
    [InlineData("p_1", "/news/a", 0)]
    public async Task An_event_that_cannot_be_applied_is_refused(string publicId, string permalink, long version)
    {
        var site = await CreateAsync(containers.App);
        await Assert.ThrowsAsync<InvalidEventException>(() =>
            site.UpsertAsync(Document(publicId, version: version, permalink: permalink)));
    }

    [Fact]
    public async Task A_refused_event_leaves_no_inbox_row()
    {
        var site = await CreateAsync(containers.App);
        var id = Guid.NewGuid();
        await Assert.ThrowsAsync<InvalidEventException>(() =>
            site.SendAsync(ReaderEventTypes.DocumentUpserted, Document("p_1", version: 0), id: id));

        Assert.Equal(IngestResult.Applied,
            await site.SendAsync(ReaderEventTypes.DocumentUpserted, Document("p_1", version: 1), id: id));
    }

    [Fact]
    public async Task Missing_lists_are_read_as_empty()
    {
        var site = await CreateAsync(containers.App);
        await site.SendAsync(ReaderEventTypes.DocumentUpserted, new
        {
            publicId = "p_1", postId = 1, culture = "en", version = 1, kind = "News", permalink = "/news/bare",
            title = "Bare", publishedAt = DateTimeOffset.UtcNow, section = (object?)null, views = (object?)null
        });

        var post = await site.JsonAsync("/v1/posts/p_1?culture=en");
        Assert.Equal(0, post.GetProperty("categories").GetArrayLength());
        Assert.Equal(0, post.GetProperty("redirectsFrom").GetArrayLength());
        var card = (await site.JsonAsync("/v1/home?culture=en")).GetProperty("items")[0];
        Assert.Equal(System.Text.Json.JsonValueKind.Null, card.GetProperty("leadMedia").ValueKind);
    }

    [Fact]
    public async Task A_rename_changes_the_names_in_place_with_a_new_ETag()
    {
        var site = await CreateAsync(containers.App);
        var built = DateTimeOffset.UtcNow.AddMinutes(-10);
        await site.UpsertAsync(Document("p_1", "ar", 4), built);
        await site.UpsertAsync(Document("p_1", "en", 4), built);
        var before = await site.GetAsync("/v1/posts/p_1?culture=ar");
        Assert.Contains("رياضة", await site.TextJsonAsync("/v1/home?culture=ar"));

        await site.SendAsync(ReaderEventTypes.TaxonomyChanged, new TaxonomyChanged("section", "u-12",
            new Dictionary<string, string> { ["ar"] = "الرياضة", ["en"] = "Sport" }));
        await site.SendAsync(ReaderEventTypes.TaxonomyChanged, new TaxonomyChanged("keyword", "40",
            new Dictionary<string, string> { ["en"] = "Trophy" }));

        var after = await site.GetAsync("/v1/posts/p_1?culture=ar", ("If-None-Match", before.Header("ETag")));
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
        Assert.Equal("\"p_1-ar-4.1\"", after.Header("ETag"));
        Assert.Contains("الرياضة", await site.TextJsonAsync("/v1/home?culture=ar"));

        var english = await site.JsonAsync("/v1/posts/p_1?culture=en");
        Assert.Equal("Sport", english.GetProperty("section").GetProperty("name").GetString());
        Assert.Equal("Trophy", english.GetProperty("keywords")[0].GetProperty("label").GetString());

        // A new version built before the rename arrives after it: it gets the new name. One built after it keeps its own.
        await site.UpsertAsync(Document("p_1", "en", 5), built);
        Assert.Equal("Sport",
            (await site.JsonAsync("/v1/posts/p_1?culture=en")).GetProperty("section").GetProperty("name").GetString());
        await site.UpsertAsync(Document("p_1", "en", 6), DateTimeOffset.UtcNow.AddMinutes(1));
        Assert.Equal("Sports",
            (await site.JsonAsync("/v1/posts/p_1?culture=en")).GetProperty("section").GetProperty("name").GetString());
    }

    [Fact]
    public async Task An_older_rename_is_dropped()
    {
        var site = await CreateAsync(containers.App);
        await site.UpsertAsync(Document("p_1"), DateTimeOffset.UtcNow.AddHours(-1));
        var now = DateTimeOffset.UtcNow;
        await site.SendAsync(ReaderEventTypes.TaxonomyChanged,
            new TaxonomyChanged("author", "a-9", new Dictionary<string, string> { ["en"] = "New Name" }), now);

        Assert.Equal(IngestResult.Stale, await site.SendAsync(ReaderEventTypes.TaxonomyChanged,
            new TaxonomyChanged("author", "a-9", new Dictionary<string, string> { ["en"] = "Old Name" }), now.AddMinutes(-1)));
        Assert.Equal("New Name",
            (await site.JsonAsync("/v1/posts/p_1?culture=en")).GetProperty("authors")[0].GetProperty("name").GetString());
    }
}

internal static class SiteTextExtensions
{
    /// <summary>A JSON answer with its escapes read, so Arabic can be searched for.</summary>
    public static async Task<string> TextJsonAsync(this TestSite site, string url) =>
        System.Text.Json.JsonSerializer.Serialize(await site.JsonAsync(url), new System.Text.Json.JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
}
