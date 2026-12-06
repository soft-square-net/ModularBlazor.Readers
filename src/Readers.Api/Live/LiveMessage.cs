using System.Globalization;

namespace soft.square.net.Readers.Api.Live;

/// <summary>
/// What a follower is told, live or by <c>/v1/live/missed</c>: small on purpose, the client reads the post through the
/// API. <see cref="Seq"/> only grows within a tenant (it is not gapless) and is the cursor of <c>missed</c>.
/// </summary>
/// <param name="Type">
/// Why it was sent: <c>breaking</c>, or <c>published</c> (a new post in a followed section, topic or by a followed
/// author).
/// </param>
/// <param name="Kind">The post's kind, as on a card; null when the post is not in the read model yet.</param>
/// <param name="SentAt">When the newsroom sent it as breaking, or when the post was published.</param>
public sealed record LiveMessage(
    long Seq, string Type, string PublicId, string Culture, string Title, string Url, string? Kind, DateTimeOffset SentAt)
{
    public const string Breaking = "breaking";
    public const string Published = "published";

    /// <summary>The client method a message arrives on.</summary>
    public const string ClientMethod = "message";
}

/// <summary>A message still to send, and who follows it: <c>breaking</c> or <c>{kind}:{id}</c>.</summary>
internal sealed record LivePush(LiveMessage Message, IReadOnlyList<string> Targets);

/// <summary>What can be followed, and the hub group names.</summary>
internal static class LiveTargets
{
    public const string Breaking = "breaking";
    public const string Section = "section";
    public const string Topic = "topic";
    public const string Author = "author";

    /// <summary><c>breaking</c>, or <c>{kind}:{id}</c> with a usable id; null otherwise.</summary>
    public static string? Of(string? kind, string? id) => kind switch
    {
        Breaking when string.IsNullOrEmpty(id) => Breaking,
        Section or Topic or Author when Ingest.EventRules.IsId(id) => $"{kind}:{id}",
        _ => null
    };

    public static string? Parse(string? target)
    {
        if (target is null) return null;
        var colon = target.IndexOf(':');
        return colon < 0 ? Of(target, null) : Of(target[..colon], target[(colon + 1)..]);
    }

    /// <summary>The follows a post reaches: its section, its topics and its authors.</summary>
    public static IReadOnlyList<string> Of(Contracts.ReaderDocument document) =>
        new[] { document.Section is { } section ? Of(Section, section.Id) : null }
            .Concat(document.Keywords.Select(k => Of(Topic, k.ConceptId.ToString(CultureInfo.InvariantCulture))))
            .Concat(document.Authors.Select(a => Of(Author, a.Id)))
            .OfType<string>().Distinct().ToList();

    /// <summary>Tenant ids hold no comma and every part is checked, so a group cannot name another tenant's.</summary>
    public static string Group(string tenant, string target) => $"r,{tenant},{target}";
}
