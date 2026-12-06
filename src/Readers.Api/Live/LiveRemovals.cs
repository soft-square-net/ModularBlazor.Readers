using Microsoft.EntityFrameworkCore;
using soft.square.net.Readers.Api.Data;
using soft.square.net.Readers.Api.Reading;

namespace soft.square.net.Readers.Api.Live;

/// <summary>A message about a post that was removed since is not told any more.</summary>
internal static class LiveRemovals
{
    /// <summary>Which of the messages' posts are gone in the message's culture.</summary>
    public static async Task<Func<LiveMessage, bool>> GoneAsync(
        ReadersDbContext db, string tenant, IEnumerable<LiveMessage> messages, CancellationToken ct)
    {
        var ids = messages.Select(m => m.PublicId).Distinct().ToList();
        var removed = (await db.Removals.AsNoTracking().Where(r => r.TenantId == tenant && ids.Contains(r.PublicId))
            .Select(r => new { r.PublicId, r.Culture }).ToListAsync(ct)).Select(r => (r.PublicId, r.Culture)).ToHashSet();
        if (removed.Count == 0) return _ => false;
        // A post published again after its removal is live again.
        var live = (await db.Documents.AsNoTracking().Where(d => d.TenantId == tenant && ids.Contains(d.PublicId))
            .Select(d => new { d.PublicId, d.Culture }).ToListAsync(ct)).Select(d => (d.PublicId, d.Culture)).ToHashSet();
        return message =>
        {
            var key = (message.PublicId, Cultures.Key(message.Culture));
            return !live.Contains(key)
                   && (removed.Contains(key) || removed.Contains((message.PublicId, RemovalRow.AllCultures)));
        };
    }
}
