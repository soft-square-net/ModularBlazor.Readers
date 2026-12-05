using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using soft.square.net.Readers.Contracts;
using soft.square.net.Readers.Search;
using static soft.square.net.Readers.Api.Tests.TestSite;

namespace soft.square.net.Readers.Api.Tests;

/// <summary>
/// Federated search (M2) against a real OpenSearch: Arabic folding and light stemming, concept expansion, archive scope
/// and ranking, typo tolerance, facets, suggestions, and that removed posts never show.
/// </summary>
public sealed class SearchTests(Containers containers)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DocumentUpserted Post(string id, string culture, string title, string body, string? summary = null,
        int[]? concepts = null, bool archived = false, DateTimeOffset? publishedAt = null, string section = "u-12", string kind = "News") =>
        Document(id, culture, publishedAt: publishedAt ?? DateTimeOffset.UtcNow.AddDays(-1)) with
        {
            Title = title,
            Summary = summary ?? "",
            Archived = archived,
            Section = new ReaderRef(section, section == "u-12" ? (culture == "ar" ? "رياضة" : "Sports") : (culture == "ar" ? "اقتصاد" : "Economy")),
            Kind = kind,
            Keywords = (concepts ?? []).Select(c => new ReaderKeyword(c, $"c{c}")).ToList(),
            Views = new ReaderViews($"<article><p>{body}</p><script>secretWord()</script></article>", null)
        };

    private static ReaderConcept Concept(int id, string preferred, string[]? alternate = null, string[]? hidden = null, int[]? related = null) =>
        new(id, new Dictionary<string, ConceptLabels> { ["ar"] = new([preferred], alternate, hidden), ["en"] = new([$"concept {id}"], null, null) },
            related ?? []);

    private static async Task<JsonElement> SearchAsync(TestSite site, object body)
    {
        var response = await site.PostJsonAsync("/v1/search", body);
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode} {text}");
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static string[] Ids(JsonElement result) =>
        result.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("post").GetProperty("publicId").GetString()!).ToArray();

    [Fact]
    public async Task Arabic_matches_across_hamza_diacritics_tatweel_and_light_stems_and_ranks_the_exact_ta_marbuta_first()
    {
        var site = await CreateAsync(containers.App);
        await site.UpsertAsync(Post("p_1", "ar", "أحمد يقود المنتخب", "قاد اللاعبون الفريق إلى الفوز في المباراة"));
        await site.UpsertAsync(Post("p_2", "ar", "مُحَمَّد يعود للملاعب", "عاد بعد الإصابة"));
        await site.UpsertAsync(Post("p_3", "ar", "تقرير عن المدرسة", "زيارة"));
        await site.UpsertAsync(Post("p_4", "ar", "مدرسه", "نص"));

        Assert.Equal(["p_1"], Ids(await SearchAsync(site, new { q = "احمد", culture = "ar" })));
        Assert.Equal(["p_2"], Ids(await SearchAsync(site, new { q = "محمد", culture = "ar" })));
        Assert.Equal(["p_2"], Ids(await SearchAsync(site, new { q = "محـــمد", culture = "ar" })));
        // "اللاعبون" → "لاعب"; "المباراة" → "مبارا".
        Assert.Equal(["p_1"], Ids(await SearchAsync(site, new { q = "لاعب", culture = "ar" })));
        Assert.Equal(["p_1"], Ids(await SearchAsync(site, new { q = "مباراة", culture = "ar" })));
        // The exact field keeps ة and ه apart, so the exact spelling ranks first; the stem field drops either ending, so
        // the other spelling is still found.
        Assert.Equal(["p_3", "p_4"], Ids(await SearchAsync(site, new { q = "المدرسة", culture = "ar" })));
        Assert.Equal(["p_4", "p_3"], Ids(await SearchAsync(site, new { q = "مدرسه", culture = "ar" })));
        // A script in the body is never searchable.
        Assert.Empty(Ids(await SearchAsync(site, new { q = "secretWord", culture = "ar" })));
    }

    [Fact]
    public async Task A_word_with_an_attached_proclitic_is_found_by_the_bare_word_and_the_other_way_round()
    {
        var site = await CreateAsync(containers.App);
        await site.UpsertAsync(Post("p_1", "ar", "الحارس يتألق بركلات الترجيح", "فوز صعب"));
        await site.UpsertAsync(Post("p_2", "ar", "الفريق يتوج بالبطولة", "احتفال"));
        await site.UpsertAsync(Post("p_3", "ar", "فقال المدرب كلمته", "مؤتمر"));
        await site.UpsertAsync(Post("p_4", "ar", "بطولة جديدة", "إعلان"));

        // ب، ف stay on the word in the text; the bare query finds it.
        Assert.Equal(["p_1"], Ids(await SearchAsync(site, new { q = "ركلات", culture = "ar" })));
        Assert.Equal(["p_1"], Ids(await SearchAsync(site, new { q = "بركلات", culture = "ar" })));
        Assert.Equal(["p_3"], Ids(await SearchAsync(site, new { q = "قال المدرب", culture = "ar" })));
        // A word that starts with ب is not lost: بطولة finds both, and بالبطولة too.
        Assert.Equal(["p_2", "p_4"], Ids(await SearchAsync(site, new { q = "بطولة", culture = "ar" })).Order().ToArray());
        Assert.Contains("p_2", Ids(await SearchAsync(site, new { q = "بالبطولة", culture = "ar" })));
    }

    [Fact]
    public async Task An_index_of_an_older_mapping_is_replaced_and_filled_again()
    {
        var site = await CreateAsync(containers.App);
        await site.UpsertAsync(Post("p_1", "ar", "الحارس يتألق بركلات الترجيح", "فوز"));
        Assert.Equal(["p_1"], Ids(await SearchAsync(site, new { q = "بركلات", culture = "ar" })));

        // Point the alias at a version-1 index, as a service before this mapping left it.
        using var http = new HttpClient { BaseAddress = new Uri(containers.OpenSearch) };
        var alias = SearchIndex.Alias("readers", site.Tenant);
        var old = $"{alias}-v1";
        Assert.True((await http.PutAsync(old, Json(SearchIndex.Definition(alias, withAlias: false)), Ct)).IsSuccessStatusCode);
        var swap = new JsonObject
        {
            ["actions"] = new JsonArray(
                new JsonObject { ["add"] = new JsonObject { ["index"] = old, ["alias"] = alias } },
                new JsonObject { ["remove_index"] = new JsonObject { ["index"] = SearchIndex.IndexName(alias) } })
        };
        Assert.True((await http.PostAsync("_aliases", Json(swap), Ct)).IsSuccessStatusCode);

        // A fresh service sees the old version, builds the current one and queues the tenant's posts again.
        await using var app = new ReadersApp(containers, new() { ["Readers:RateLimit:Enabled"] = "false" });
        var again = new TestSite(app, site.Tenant, site.Host);
        _ = app.Services; // its search worker moves every tenant's alias at start
        for (var i = 0; i < 300 && !(await http.GetStringAsync($"_alias/{alias}", Ct)).Contains(SearchIndex.IndexName(alias)); i++)
            await Task.Delay(100, Ct);
        await again.SettleAsync();
        Assert.Equal(["p_1"], Ids(await SearchAsync(again, new { q = "ركلات", culture = "ar" })));
        var indices = await http.GetStringAsync($"_alias/{alias}", Ct);
        Assert.Contains(SearchIndex.IndexName(alias), indices);
        Assert.DoesNotContain($"\"{old}\"", indices);
    }

    private static StringContent Json(JsonNode node) => new(node.ToJsonString(), System.Text.Encoding.UTF8, "application/json");

    [Fact]
    public async Task A_query_naming_a_concept_finds_posts_tagged_with_it_by_any_of_its_labels()
    {
        var site = await CreateAsync(containers.App);
        await site.SendAsync(ReaderEventTypes.ConceptsChanged, new ConceptsChanged(
        [
            Concept(40, "كرة القدم", ["الساحرة المستديرة"], ["كوره القدم"], related: [41]),
            Concept(41, "كأس العالم")
        ]));
        await site.UpsertAsync(Post("p_1", "ar", "نتيجة مثيرة في النهائي", "فاز الفريق", concepts: [40]));
        await site.UpsertAsync(Post("p_2", "ar", "استعدادات البطولة", "مقال", concepts: [41]));
        await site.UpsertAsync(Post("p_3", "ar", "الطقس اليوم", "مشمس"));

        var bySynonym = await SearchAsync(site, new { q = "الساحرة المستديرة", culture = "ar" });
        Assert.Equal(["p_1", "p_2"], Ids(bySynonym));
        Assert.Equal(40, bySynonym.GetProperty("topics")[0].GetProperty("id").GetInt32());
        Assert.Equal("كرة القدم", bySynonym.GetProperty("topics")[0].GetProperty("label").GetString());

        // A hidden misspelling finds it too; the topic facet carries the label.
        var byHidden = await SearchAsync(site, new { q = "كوره القدم", culture = "ar" });
        Assert.Equal("p_1", Ids(byHidden)[0]);
        var topics = byHidden.GetProperty("facets").GetProperty("topics").EnumerateArray().ToList();
        Assert.Contains(topics, t => t.GetProperty("id").GetString() == "40" && t.GetProperty("name").GetString() == "كرة القدم");
    }

    [Fact]
    public async Task The_archive_is_a_scope_of_the_same_search_ranked_below_current_posts()
    {
        var site = await CreateAsync(containers.App);
        var old = DateTimeOffset.UtcNow.AddYears(-3);
        await site.UpsertAsync(Post("p_old", "en", "Budget vote in parliament", "The budget vote", archived: true, publishedAt: old, section: "u-7"));
        await site.UpsertAsync(Post("p_new", "en", "Budget vote in parliament", "The budget vote", section: "u-7", kind: "Analysis"));
        await site.UpsertAsync(Post("p_other", "en", "Budget talks", "A budget", section: "u-12"));

        var all = await SearchAsync(site, new { q = "budget vote", culture = "en" });
        // Both words are needed (short queries match every word), so "Budget talks" is not a result.
        Assert.Equal(["p_new", "p_old"], Ids(all));
        var facets = all.GetProperty("facets");
        Assert.Equal(1, facets.GetProperty("current").GetInt32());
        Assert.Equal(1, facets.GetProperty("archive").GetInt32());
        Assert.Contains(facets.GetProperty("sections").EnumerateArray(),
            s => s.GetProperty("id").GetString() == "u-7" && s.GetProperty("name").GetString() == "Economy" && s.GetProperty("count").GetInt32() == 2);
        Assert.Contains(facets.GetProperty("years").EnumerateArray(), y => y.GetProperty("id").GetString() == old.Year.ToString());

        var archive = await SearchAsync(site, new { q = "budget vote", culture = "en", scope = "archive" });
        Assert.Equal(["p_old"], Ids(archive));
        Assert.True(archive.GetProperty("items")[0].GetProperty("post").GetProperty("archived").GetBoolean());
        // Facets still count what the other choices would give.
        Assert.Equal(1, archive.GetProperty("facets").GetProperty("current").GetInt32());

        Assert.Equal(["p_new"], Ids(await SearchAsync(site, new { q = "budget", culture = "en", scope = "current", section = "u-7" })));
        Assert.Equal(["p_new"], Ids(await SearchAsync(site, new { q = "budget", culture = "en", kind = "Analysis" })));
        Assert.Equal(["p_old"], Ids(await SearchAsync(site, new { q = "budget", culture = "en", year = old.Year })));
    }

    [Fact]
    public async Task Typos_are_forgiven_only_when_the_exact_words_find_little()
    {
        var site = await CreateAsync(containers.App);
        await site.UpsertAsync(Post("p_1", "en", "Barcelona wins the derby", "A late goal"));
        await site.UpsertAsync(Post("p_2", "ar", "برشلونة يفوز بالديربي", "هدف متأخر"));

        var en = await SearchAsync(site, new { q = "Barcelna", culture = "en" });
        Assert.True(en.GetProperty("fuzzy").GetBoolean());
        Assert.Equal(["p_1"], Ids(en));

        var ar = await SearchAsync(site, new { q = "برشلونه", culture = "ar" });
        Assert.Equal(["p_2"], Ids(ar));

        var exact = await SearchAsync(site, new { q = "Barcelona", culture = "en" });
        Assert.False(exact.GetProperty("fuzzy").GetBoolean());
        // The matched words come back marked.
        var title = exact.GetProperty("items")[0].GetProperty("title").EnumerateArray().ToList();
        Assert.Contains(title, r => r.GetProperty("hit").GetBoolean() && r.GetProperty("text").GetString() == "Barcelona");
    }

    [Fact]
    public async Task Removed_posts_and_cultures_leave_the_results()
    {
        var site = await CreateAsync(containers.App);
        await site.UpsertAsync(Post("p_1", "en", "Election results tonight", "Counting"));
        await site.UpsertAsync(Post("p_1", "ar", "نتائج الانتخابات الليلة", "الفرز"));
        await site.UpsertAsync(Post("p_2", "en", "Election debate", "Debate"));
        Assert.Equal(2, Ids(await SearchAsync(site, new { q = "election", culture = "en" })).Length);

        await site.RemoveAsync("p_1", version: 2, culture: "en");
        Assert.Equal(["p_2"], Ids(await SearchAsync(site, new { q = "election", culture = "en" })));
        Assert.Equal(["p_1"], Ids(await SearchAsync(site, new { q = "الانتخابات", culture = "ar" })));

        await site.RemoveAsync("p_1", version: 3);
        Assert.Empty(Ids(await SearchAsync(site, new { q = "الانتخابات", culture = "ar" })));
    }

    [Fact]
    public async Task Pages_follow_the_cursor_without_repeating()
    {
        var site = await CreateAsync(containers.App);
        for (var i = 0; i < 5; i++) await site.UpsertAsync(Post($"p_{i}", "en", $"Market report {i}", "Shares rose"));

        var first = await SearchAsync(site, new { q = "market", culture = "en", take = 2 });
        Assert.Equal(5, first.GetProperty("total").GetInt32());
        var seen = Ids(first).ToList();
        var next = first.GetProperty("next").GetString();
        while (next is not null)
        {
            var page = await SearchAsync(site, new { q = "market", culture = "en", take = 2, cursor = next });
            Assert.Equal(JsonValueKind.Null, page.GetProperty("facets").ValueKind);
            seen.AddRange(Ids(page));
            next = page.GetProperty("next").ValueKind == JsonValueKind.Null ? null : page.GetProperty("next").GetString();
        }
        Assert.Equal(5, seen.Distinct().Count());
        Assert.Equal(5, seen.Count);
    }

    [Fact]
    public async Task Suggestions_offer_topics_and_titles_as_the_reader_types()
    {
        var site = await CreateAsync(containers.App);
        await site.SendAsync(ReaderEventTypes.ConceptsChanged, new ConceptsChanged([Concept(7, "برشلونة"), Concept(8, "بيروت")]));
        await site.UpsertAsync(Post("p_1", "ar", "برشلونة يفوز بالديربي", "هدف"));
        await site.UpsertAsync(Post("p_2", "ar", "الطقس في بيروت", "مطر"));

        var typed = await site.JsonAsync("/v1/search/suggest?q=" + Uri.EscapeDataString("برش") + "&culture=ar");
        Assert.Equal(7, typed.GetProperty("topics").EnumerateArray().Single().GetProperty("id").GetInt32());
        Assert.Equal("p_1", typed.GetProperty("posts").EnumerateArray().Single().GetProperty("publicId").GetString());

        var two = await site.JsonAsync("/v1/search/suggest?q=" + Uri.EscapeDataString("الطقس في بي") + "&culture=ar");
        Assert.Equal("p_2", two.GetProperty("posts")[0].GetProperty("publicId").GetString());
    }

    [Theory]
    [InlineData("""{ "q": "" }""")]
    [InlineData("""{ "q": "!!!" }""")]
    [InlineData("""{ "q": "x", "scope": "everything" }""")]
    [InlineData("""{ "q": "x", "take": 500 }""")]
    [InlineData("""{ "q": "x", "cursor": "not-a-cursor" }""")]
    [InlineData("""{ "q": "x", "culture": "not a culture" }""")]
    public async Task A_bad_search_is_refused(string body)
    {
        var site = await CreateAsync(containers.App);
        var response = await site.PostJsonAsync("/v1/search", JsonDocument.Parse(body).RootElement);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task A_site_without_search_says_so()
    {
        await using var app = new ReadersApp(containers, new() { ["ConnectionStrings:opensearch"] = "", ["Readers:RateLimit:Enabled"] = "false" });
        var site = await CreateAsync(app);
        var response = await site.PostJsonAsync("/v1/search", new { q = "x" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Theory]
    [InlineData("أَحْمَد", "احمد")]
    [InlineData("مستشفى", "مستشفي")]
    [InlineData("مدرسة", "مدرسة")]
    [InlineData("٢٠٢٦ كأس", "2026 كاس")]
    [InlineData("Café — Crème!", "cafe creme")]
    public void Folding_is_the_same_as_Keywords(string text, string folded) => Assert.Equal(folded, TextFold.For(text));
}
