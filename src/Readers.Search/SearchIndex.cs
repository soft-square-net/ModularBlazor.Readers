using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace soft.square.net.Readers.Search;

/// <summary>
/// One index per tenant, published posts only (one document per post and culture). Text fields are indexed three ways:
/// <c>folded</c> (exact words, folded like <see cref="TextFold"/>), <c>.stem</c> (Arabic light stemming) and <c>.en</c>
/// (English stemming); queries pick the stemmed field of their culture and boost the folded one for phrases.
/// </summary>
public static class SearchIndex
{
    /// <summary>Raised when the mapping or analysis changes: a new index is built and the alias moved.</summary>
    /// <remarks>2: the stem field also reads a word without an attached ب، ل، ك، ف or و.</remarks>
    public const int MappingVersion = 2;

    /// <summary>The alias queries and writes use, e.g. <c>readers-news-1a2b3c4d</c>. Safe for any tenant id.</summary>
    public static string Alias(string prefix, string tenantId)
    {
        var safe = new string(tenantId.ToLowerInvariant().Where(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_').Take(40).ToArray());
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(tenantId)).AsSpan(0, 4));
        return $"{prefix}-{safe}-{hash}";
    }

    public static string IndexName(string alias) => $"{alias}-v{MappingVersion}";

    public static string DocumentId(string publicId, string culture) => $"{publicId}:{culture}";

    /// <summary>The index body: settings (analysis) and mappings; with the alias unless <paramref name="withAlias"/> is false.</summary>
    public static JsonObject Definition(string alias, bool withAlias = true)
    {
        // Applied before the tokenizer, so every analyzer folds the same way.
        var fold = new JsonArray("أ=>ا", "إ=>ا", "آ=>ا", "ٱ=>ا", "ى=>ي", "ؤ=>و", "ئ=>ي");
        for (var d = 0; d <= 9; d++)
        {
            fold.Add($"{(char)('٠' + d)}=>{d}");
            fold.Add($"{(char)('۰' + d)}=>{d}");
        }

        JsonObject Analyzer(params string[] filters) => new()
        {
            ["type"] = "custom",
            ["char_filter"] = new JsonArray("strip_marks", "fold_chars"),
            ["tokenizer"] = "standard",
            ["filter"] = new JsonArray(filters.Select(f => (JsonNode)f).ToArray())
        };

        JsonObject Text(bool suggest = false)
        {
            var fields = new JsonObject
            {
                ["stem"] = new JsonObject { ["type"] = "text", ["analyzer"] = "ar_light" },
                ["en"] = new JsonObject { ["type"] = "text", ["analyzer"] = "en_light" }
            };
            if (suggest) fields["prefix"] = new JsonObject { ["type"] = "search_as_you_type", ["analyzer"] = "folded" };
            return new JsonObject { ["type"] = "text", ["analyzer"] = "folded", ["fields"] = fields };
        }

        JsonObject Keyword() => new() { ["type"] = "keyword" };

        return new JsonObject
        {
            ["aliases"] = withAlias ? new JsonObject { [alias] = new JsonObject() } : new JsonObject(),
            ["settings"] = new JsonObject
            {
                ["number_of_shards"] = 1,
                ["analysis"] = new JsonObject
                {
                    ["char_filter"] = new JsonObject
                    {
                        // Harakat, shadda, sukun, hamza marks, superscript alef, tatweel.
                        ["strip_marks"] = new JsonObject
                        {
                            ["type"] = "pattern_replace", ["pattern"] = "[\\u064B-\\u065F\\u0670\\u0640]", ["replacement"] = ""
                        },
                        ["fold_chars"] = new JsonObject { ["type"] = "mapping", ["mappings"] = fold }
                    },
                    ["filter"] = new JsonObject
                    {
                        ["en_stop"] = new JsonObject { ["type"] = "stop", ["stopwords"] = "_english_" },
                        ["en_stem"] = new JsonObject { ["type"] = "stemmer", ["language"] = "light_english" },
                        // A single-letter proclitic (بركلات، لللاعب، كالبرق، فقال، والفريق) stays on the word, and arabic_stem
                        // only strips ال forms and و. The word is read both ways at one position, so ركلات finds بركلات and
                        // بطولة still finds بالبطولة. The rest must keep three letters.
                        ["ar_proclitic"] = new JsonObject
                        {
                            ["type"] = "pattern_replace", ["pattern"] = "^[\u0628\u0644\u0643\u0641\u0648](?=\\p{L}{3,})", ["replacement"] = ""
                        },
                        ["ar_stem_both"] = new JsonObject
                        {
                            ["type"] = "multiplexer", ["filters"] = new JsonArray("arabic_stem", "ar_proclitic, arabic_stem"),
                            ["preserve_original"] = false
                        }
                    },
                    ["analyzer"] = new JsonObject
                    {
                        ["folded"] = Analyzer("lowercase", "asciifolding"),
                        ["ar_light"] = Analyzer("lowercase", "asciifolding", "ar_stem_both"),
                        ["en_light"] = Analyzer("lowercase", "asciifolding", "en_stop", "en_stem")
                    }
                }
            },
            ["mappings"] = new JsonObject
            {
                ["dynamic"] = "strict",
                ["properties"] = new JsonObject
                {
                    ["docId"] = Keyword(),
                    ["publicId"] = Keyword(),
                    ["culture"] = Keyword(),
                    ["kind"] = Keyword(),
                    ["sectionId"] = Keyword(),
                    ["sectionName"] = Keyword(),
                    ["categoryIds"] = Keyword(),
                    ["authorIds"] = Keyword(),
                    ["conceptIds"] = new JsonObject { ["type"] = "integer" },
                    ["archived"] = new JsonObject { ["type"] = "boolean" },
                    ["publishedAt"] = new JsonObject { ["type"] = "date" },
                    ["version"] = new JsonObject { ["type"] = "long" },
                    ["title"] = Text(suggest: true),
                    ["summary"] = Text(),
                    ["keywords"] = Text(),
                    ["body"] = Text()
                }
            }
        };
    }
}
