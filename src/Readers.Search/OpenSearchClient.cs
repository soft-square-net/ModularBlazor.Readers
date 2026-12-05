using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace soft.square.net.Readers.Search;

public sealed class SearchUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The few OpenSearch calls the service makes, over plain HTTP and JSON.</summary>
public sealed class OpenSearchClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _http;

    /// <param name="http">Its <c>BaseAddress</c> is the cluster; user and password in the address become basic auth.</param>
    public OpenSearchClient(HttpClient http)
    {
        _http = http;
        if (http.BaseAddress is { UserInfo.Length: > 0 } address)
        {
            var credentials = Uri.UnescapeDataString(address.UserInfo);
            http.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials)));
            http.BaseAddress = new UriBuilder(address) { UserName = "", Password = "" }.Uri;
        }
    }

    /// <summary>
    /// Creates the index and its alias unless the alias already names the current <see cref="SearchIndex.MappingVersion"/>.
    /// An alias on an older version moves to a new, empty index and the old one is dropped. True when the index is new
    /// (so every post must be written again).
    /// </summary>
    public async Task<bool> EnsureIndexAsync(string alias, CancellationToken ct)
    {
        var current = SearchIndex.IndexName(alias);
        using var get = await SendAsync(new HttpRequestMessage(HttpMethod.Get, $"_alias/{alias}"), ct);
        if (get.StatusCode == HttpStatusCode.NotFound)
            return await CreateIndexAsync(current, SearchIndex.Definition(alias), alias, ct);
        var text = await get.Content.ReadAsStringAsync(ct);
        if (!get.IsSuccessStatusCode) throw new SearchUnavailableException($"Reading alias {alias}: {(int)get.StatusCode} {Trim(text)}");

        var named = JsonNode.Parse(text)!.AsObject().Select(i => i.Key).ToList();
        if (named.Contains(current)) return false;

        // An older mapping: build the new index, then move the alias and drop the old ones in one step. Search finds
        // fewer posts until the queued posts are written again.
        if (!await CreateIndexAsync(current, SearchIndex.Definition(alias, withAlias: false), alias, ct)) return false;
        var actions = new JsonArray(new JsonObject { ["add"] = new JsonObject { ["index"] = current, ["alias"] = alias } });
        foreach (var old in named) actions.Add(new JsonObject { ["remove_index"] = new JsonObject { ["index"] = old } });
        using var move = await SendAsync(new HttpRequestMessage(HttpMethod.Post, "_aliases")
        {
            Content = JsonContent(new JsonObject { ["actions"] = actions })
        }, ct);
        if (!move.IsSuccessStatusCode)
            throw new SearchUnavailableException($"Moving alias {alias}: {(int)move.StatusCode} {Trim(await move.Content.ReadAsStringAsync(ct))}");
        return true;
    }

    /// <summary>False when another replica made it first.</summary>
    private async Task<bool> CreateIndexAsync(string index, JsonObject definition, string alias, CancellationToken ct)
    {
        using var put = await SendAsync(new HttpRequestMessage(HttpMethod.Put, index) { Content = JsonContent(definition) }, ct);
        if (put.IsSuccessStatusCode) return true;
        var body = await put.Content.ReadAsStringAsync(ct);
        if (put.StatusCode == HttpStatusCode.BadRequest && body.Contains("resource_already_exists_exception", StringComparison.Ordinal))
            return false;
        throw new SearchUnavailableException($"Creating index {alias}: {(int)put.StatusCode} {Trim(body)}");
    }

    /// <summary>Writes and deletes documents in one request; fails when any item failed (it is retried whole).</summary>
    public async Task BulkAsync(string alias, IReadOnlyList<SearchDocument> upserts, IReadOnlyList<string> deletes, bool refresh,
        CancellationToken ct)
    {
        if (upserts.Count == 0 && deletes.Count == 0) return;
        var body = new StringBuilder();
        foreach (var document in upserts)
        {
            // External versioning: an older version never overwrites a newer one.
            body.Append(JsonSerializer.Serialize(new { index = new { _id = document.DocId, version = document.Version, version_type = "external_gte" } }))
                .Append('\n').Append(JsonSerializer.Serialize(document, Json)).Append('\n');
        }
        foreach (var id in deletes) body.Append(JsonSerializer.Serialize(new { delete = new { _id = id } })).Append('\n');

        var url = $"{alias}/_bulk{(refresh ? "?refresh=wait_for" : "")}";
        using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body.ToString(), Encoding.UTF8, "application/x-ndjson")
        }, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode) throw new SearchUnavailableException($"Bulk: {(int)response.StatusCode} {Trim(text)}");
        using var result = JsonDocument.Parse(text);
        if (!result.RootElement.GetProperty("errors").GetBoolean()) return;
        foreach (var item in result.RootElement.GetProperty("items").EnumerateArray())
        {
            var op = item.EnumerateObject().First().Value;
            var status = op.GetProperty("status").GetInt32();
            // 404: already deleted. 409: the index has a newer version.
            if (status is >= 200 and < 300 or 404 or 409) continue;
            throw new SearchUnavailableException($"Bulk item failed: {Trim(op.GetRawText())}");
        }
    }

    /// <summary>Deletes the post's documents in every culture but <paramref name="keep"/> (all of them when empty).</summary>
    public async Task DeleteCulturesAsync(string alias, string publicId, IReadOnlyCollection<string> keep, bool refresh,
        CancellationToken ct)
    {
        var query = new JsonObject
        {
            ["query"] = new JsonObject
            {
                ["bool"] = new JsonObject
                {
                    ["filter"] = new JsonArray(new JsonObject { ["term"] = new JsonObject { ["publicId"] = publicId } }),
                    ["must_not"] = new JsonArray(new JsonObject
                    {
                        ["terms"] = new JsonObject { ["culture"] = new JsonArray(keep.Select(c => (JsonNode)c).ToArray()) }
                    })
                }
            }
        };
        using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Post,
            $"{alias}/_delete_by_query?conflicts=proceed{(refresh ? "&refresh=true" : "")}") { Content = JsonContent(query) }, ct);
        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound)
            throw new SearchUnavailableException($"Delete {publicId}: {(int)response.StatusCode} {Trim(await response.Content.ReadAsStringAsync(ct))}");
    }

    /// <summary>True when the cluster answers.</summary>
    public async Task<bool> PingAsync(CancellationToken ct)
    {
        try
        {
            using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, ""), ct);
            return response.IsSuccessStatusCode;
        }
        catch (SearchUnavailableException)
        {
            return false;
        }
    }

    public async Task<JsonDocument> SearchAsync(string alias, JsonObject body, CancellationToken ct)
    {
        using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Post, $"{alias}/_search") { Content = JsonContent(body) }, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode) throw new SearchUnavailableException($"Search: {(int)response.StatusCode} {Trim(text)}");
        return JsonDocument.Parse(text);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            return await _http.SendAsync(request, ct);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new SearchUnavailableException("OpenSearch is unreachable.", e);
        }
        finally
        {
            request.Dispose();
        }
    }

    private static StringContent JsonContent(JsonNode node) => new(node.ToJsonString(), Encoding.UTF8, "application/json");

    private static string Trim(string text) => text.Length <= 500 ? text : text[..500];
}
