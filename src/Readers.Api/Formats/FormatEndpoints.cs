using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using soft.square.net.Readers.Api.Data;
using soft.square.net.Readers.Api.Hosting;
using soft.square.net.Readers.Api.Ingest;
using soft.square.net.Readers.Api.Reading;
using soft.square.net.Readers.Api.Tenancy;
using soft.square.net.Readers.Contracts;

namespace soft.square.net.Readers.Api.Formats;

/// <summary>Format keys: <c>full</c> (Standard) or <c>full-{name}</c>, lowercase words joined by '-'.</summary>
public static partial class FormatKeys
{
    public const int MaxLength = 64;
    public const int MaxAllowed = 20;
    public const int MaxExploration = 50;

    public static bool IsKey(string? key) => key is { Length: <= MaxLength } && Key().IsMatch(key);

    [GeneratedRegex(@"^full(-[a-z0-9]+)*\z")]
    private static partial Regex Key();
}

/// <summary>
/// Formatter F3: what readers' browsers report about the formats they were shown, and the counts for the on-prem trainer.
/// <list type="bullet">
/// <item><c>POST /v1/formats/beacon</c>: anonymous, one per page view, only from a consented reader of a site whose mode
/// is <c>measure</c>. Counted per tenant, day, kind, primary category, device and format; no id, no address is kept.</item>
/// <item><c>GET /v1/formats/aggregates?since=</c>: server-to-server only, rows from <see cref="FormatOptions.MinImpressions"/>
/// views on.</item>
/// </list>
/// </summary>
public static class FormatEndpoints
{
    public const string BeaconPath = TenantResolution.ApiPrefix + "/formats/beacon";
    public const int MaxBeaconBytes = 1024;
    public const int MaxDaysBack = 400;

    public static readonly IReadOnlyList<string> Devices = ["mobile", "tablet", "desktop"];

    /// <summary>The body of a beacon (sent as <c>text/plain</c> by <c>navigator.sendBeacon</c>, so no preflight).</summary>
    public sealed record Beacon(string? PublicId, string? Format, string? Device, int? DepthBucket, bool? Completed);

    public sealed record AggregateItem(string Day, string Kind, string Category, string Device, string Format, long Impressions,
        long Completions, long[] Depth);

    public sealed record Aggregates(int MinImpressions, IReadOnlyList<AggregateItem> Items);

    public static void Map(IEndpointRouteBuilder app)
    {
        var formats = app.MapGroup(TenantResolution.ApiPrefix + "/formats");
        formats.MapPost("/beacon", BeaconAsync).RequireRateLimiting(RateLimiting.Beacon);
        formats.MapGet("/aggregates", AggregatesAsync);
    }

    private static async Task<IResult> BeaconAsync(HttpContext context, ReadersDbContext db, TimeProvider time, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (await ReadAsync(context.Request, ct) is not { } beacon) return Results.BadRequest();

        // Counted only where the site asks for it; anything else is dropped without telling the sender.
        var tenant = context.Tenant();
        if (tenant.IsServer || tenant.Site?.Settings.Formats is not { Consent: SiteFormats.Measure } formats
            || formats.Allowed is { Count: > 0 } allowed && !allowed.Contains(beacon.Format!))
            return Results.NoContent();

        var day = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        var depth = beacon.DepthBucket!.Value;
        int completed = beacon.Completed!.Value ? 1 : 0, d0 = depth == 0 ? 1 : 0, d1 = depth == 1 ? 1 : 0,
            d2 = depth == 2 ? 1 : 0, d3 = depth == 3 ? 1 : 0, d4 = depth == 4 ? 1 : 0;
        // The kind and primary category come from the live document (any culture); a post that is not live counts nothing.
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO format_stats (tenant_id, day, kind, category, device, format, impressions, completions, depth0, depth1, depth2, depth3, depth4)
            SELECT {tenant.TenantId}, {day}, coalesce(d.data->>'kind', ''),
                   coalesce((SELECT c->>'id' FROM jsonb_array_elements(CASE WHEN jsonb_typeof(d.data->'categories') = 'array' THEN d.data->'categories' ELSE '[]'::jsonb END) c
                             ORDER BY (c->>'primary') = 'true' DESC LIMIT 1), ''),
                   {beacon.Device}, {beacon.Format}, 1, {completed}, {d0}, {d1}, {d2}, {d3}, {d4}
            FROM documents d WHERE d.tenant_id = {tenant.TenantId} AND d.public_id = {beacon.PublicId}
            ORDER BY d.culture LIMIT 1
            ON CONFLICT (tenant_id, day, kind, category, device, format) DO UPDATE SET
                impressions = format_stats.impressions + 1,
                completions = format_stats.completions + excluded.completions,
                depth0 = format_stats.depth0 + excluded.depth0, depth1 = format_stats.depth1 + excluded.depth1,
                depth2 = format_stats.depth2 + excluded.depth2, depth3 = format_stats.depth3 + excluded.depth3,
                depth4 = format_stats.depth4 + excluded.depth4
            """, ct);
        return Results.NoContent();
    }

    /// <summary>The beacon, or null when it is too long, not JSON or has a value out of its range.</summary>
    private static async Task<Beacon?> ReadAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength > MaxBeaconBytes) return null;
        var buffer = new byte[MaxBeaconBytes + 1];
        var length = 0;
        int read;
        while (length < buffer.Length && (read = await request.Body.ReadAsync(buffer.AsMemory(length), ct)) > 0) length += read;
        if (length is 0 or > MaxBeaconBytes) return null;
        Beacon? beacon;
        try { beacon = JsonSerializer.Deserialize<Beacon>(buffer.AsSpan(0, length), ApiResponses.Json); }
        catch (JsonException) { return null; }
        return beacon is { DepthBucket: >= 0 and <= 4, Completed: not null }
               && EventRules.IsPublicId(beacon.PublicId) && FormatKeys.IsKey(beacon.Format) && Devices.Contains(beacon.Device ?? "")
            ? beacon
            : null;
    }

    private static async Task<IResult> AggregatesAsync(HttpContext context, ReadersDbContext db, TimeProvider time,
        IOptions<ReadersOptions> options, string? since, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        var tenant = context.Tenant();
        if (!tenant.IsServer)
            return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "The aggregates need the server credentials.");

        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        var from = today.AddDays(-30);
        if (since is not null && !DateOnly.TryParseExact(since, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out from))
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "since is a date such as 2026-12-01.");
        if (from < today.AddDays(-MaxDaysBack)) from = today.AddDays(-MaxDaysBack);

        var min = Math.Max(1, options.Value.Formats.MinImpressions);
        var rows = await db.FormatStats.AsNoTracking()
            .Where(s => s.TenantId == tenant.TenantId && s.Day >= from && s.Impressions >= min)
            .OrderBy(s => s.Day).ThenBy(s => s.Kind).ThenBy(s => s.Category).ThenBy(s => s.Device).ThenBy(s => s.Format)
            .Take(50_000)
            .ToListAsync(ct);
        return Results.Json(new Aggregates(min, [.. rows.Select(s => new AggregateItem(
            s.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), s.Kind, s.Category, s.Device, s.Format, s.Impressions,
            s.Completions, [s.Depth0, s.Depth1, s.Depth2, s.Depth3, s.Depth4]))]), ApiResponses.Json);
    }
}
