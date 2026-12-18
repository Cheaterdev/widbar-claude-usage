namespace ClaudeUsage.ExtensionApp;

public sealed record Totals(long Input, long Output, long CacheWrite, long CacheRead, double Cost = 0)
{
    public static readonly Totals Zero = new(0, 0, 0, 0, 0);

    // Cache reads are billed at a fraction of normal input, so they are kept
    // out of the headline number unless the user asks for them.
    public long Headline(bool includeCacheRead) =>
        Input + Output + CacheWrite + (includeCacheRead ? CacheRead : 0);

    public static Totals operator +(Totals a, Totals b) =>
        new(a.Input + b.Input, a.Output + b.Output, a.CacheWrite + b.CacheWrite, a.CacheRead + b.CacheRead, a.Cost + b.Cost);
}

public sealed record UsageSnapshot(
    DateTime GeneratedAt,
    Totals Last5Hours,
    Totals Today,
    Totals Last7Days,
    Totals Last30Days,
    IReadOnlyList<(DateOnly Day, Totals Totals)> Daily7,
    IReadOnlyList<(string Model, Totals Totals)> ByModel30,
    int Messages30,
    Totals? WeekWindow = null,       // since the current weekly window started
    Totals? TodayInWindow = null,    // today, but only the part inside that window
    IReadOnlyList<string>? Sources = null); // computers that contributed (all of them, even when filtered)

public sealed record ModelPrice(double In, double Write5m, double Write1h, double Read, double Out);

internal sealed class BucketBuilder
{
    private const long BucketTicks = TimeSpan.TicksPerMinute * 15;

    private readonly Dictionary<(long Ticks, string Model), (Totals T, int N)> _buckets = new();

    public void Add(DateTime timestamp, string model, Totals totals)
    {
        var utcTicks = timestamp.ToUniversalTime().Ticks;
        var k = (utcTicks - utcTicks % BucketTicks, model);
        var (t, n) = _buckets.GetValueOrDefault(k, (Totals.Zero, 0));
        _buckets[k] = (t + totals, n + 1);
    }

    public List<Bucket> Build() =>
        _buckets.Select(kv => new Bucket(new DateTime(kv.Key.Ticks, DateTimeKind.Utc), kv.Key.Model, kv.Value.T, kv.Value.N, Environment.MachineName)).ToList();
}

public static class UsageReader
{
    // Reads this computer's logs, optionally shares them through syncFolder and
    // merges in what other computers shared there.
    public static List<Bucket> ReadBuckets(IUsageProvider provider, string? root, string? syncFolder = null)
    {
        var local = provider.ReadLocal(root);
        var all = local;
        if (!string.IsNullOrWhiteSpace(syncFolder))
        {
            var folder = syncFolder.Trim();
            SyncStore.Offline = !SyncStore.Reachable(folder);
            if (!SyncStore.Offline)
            {
                SyncStore.Write(provider, folder, local);
                all = local.Concat(SyncStore.ReadOthers(provider, folder, DateTime.UtcNow.AddDays(-31))).ToList();
            }
        }
        else SyncStore.Offline = false;
        return all;
    }

    // source = null sums every computer; otherwise only the named one.
    public static UsageSnapshot Aggregate(IReadOnlyList<Bucket> allBuckets, DateTime? weekStart, string? source = null)
    {
        var sources = allBuckets.Select(b => b.Source).Distinct().OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
        var buckets = source is null ? allBuckets : allBuckets.Where(b => b.Source == source).ToList();
        var now = DateTime.Now;
        var today = DateOnly.FromDateTime(now);
        var cutoff = now.AddDays(-30);
        var perDay = new Dictionary<DateOnly, Totals>();
        var perModel = new Dictionary<string, Totals>();
        Totals h5 = Totals.Zero, d1 = Totals.Zero, d7 = Totals.Zero, d30 = Totals.Zero, ww = Totals.Zero, tw = Totals.Zero;
        int messages = 0;

        foreach (var b in buckets)
        {
            var local = DateTime.SpecifyKind(b.StartUtc, DateTimeKind.Utc).ToLocalTime();
            if (local < cutoff) continue;
            var t = b.Totals;
            messages += b.Messages;
            d30 += t;
            var day = DateOnly.FromDateTime(local);
            perDay[day] = perDay.GetValueOrDefault(day, Totals.Zero) + t;
            perModel[b.Model] = perModel.GetValueOrDefault(b.Model, Totals.Zero) + t;
            if (day == today) d1 += t;
            if (day >= today.AddDays(-6)) d7 += t;
            if (local >= now.AddHours(-5)) h5 += t;
            if (weekStart is { } ws && local >= ws) { ww += t; if (day == today) tw += t; }
        }

        var daily = Enumerable.Range(0, 7)
            .Select(i => today.AddDays(i - 6))
            .Select(d => (d, perDay.GetValueOrDefault(d, Totals.Zero)))
            .ToList();
        var models = perModel
            .OrderByDescending(kv => kv.Value.Headline(false))
            .Select(kv => (kv.Key, kv.Value))
            .ToList();

        return new UsageSnapshot(now, h5, d1, d7, d30, daily, models, messages, weekStart is null ? null : ww, weekStart is null ? null : tw, sources);
    }

    public static string Money(double d) => d switch
    {
        >= 100 => $"${d:0}",
        >= 1 => $"${d:0.00}",
        _ => $"${d:0.00}",
    };

    public static string Compact(long n) => n switch
    {
        >= 1_000_000_000 => $"{n / 1_000_000_000d:0.##}B",
        >= 1_000_000 => $"{n / 1_000_000d:0.#}M",
        >= 1_000 => $"{n / 1_000d:0.#}K",
        _ => n.ToString(),
    };
}
