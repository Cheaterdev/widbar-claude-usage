using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClaudeUsage.ExtensionApp;

// OpenAI: Codex's local session logs (~/.codex/sessions/YYYY/MM/DD/rollout-*.jsonl,
// plus archived_sessions). Everything comes from those files: token counts per
// response, and the plan limits Codex records when available. No sign-in,
// no credentials or session data are sent.
//
// Log lines used (one JSON object per line):
//   {"timestamp":..., "type":"token_usage_record", "payload":{"model":"gpt-6.3-astra",
//       "response_id":"resp_...", "usage":{"input_tokens":..., "cached_input_tokens":...,
//       "cache_write_input_tokens":..., "output_tokens":..., ...}}}
//   {"timestamp":..., "type":"event_msg", "payload":{"type":"token_count",
//       "info":{"total_token_usage":{...}, "last_token_usage":{...}},
//       "rate_limits":{"primary":{"used_percent":70.0, "window_minutes":300, "resets_at":1797531692},
//                      "secondary":{...}, "plan_type":"plus"}}}
//   {"timestamp":..., "type":"turn_context", "payload":{"model":"gpt-6.3-astra", ...}}
// Older Codex versions write no token_usage_record; their token_count events are used instead.
public sealed class OpenAiProvider : IUsageProvider
{
    public string Id => "openai";
    public string Name => "OpenAI";
    public string Vendor => "OpenAI";
    public string ToolName => "Codex";
    public string SyncPrefix => "openai-usage-";
    public bool CanSignIn => false;

    // Codex honours CODEX_HOME; ~/.codex otherwise.
    public string DefaultRoot
    {
        get
        {
            var home = Environment.GetEnvironmentVariable("CODEX_HOME");
            return string.IsNullOrWhiteSpace(home)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex")
                : home.Trim();
        }
    }

    public Task EnsurePricesAsync() => OpenAiPricing.EnsureAsync();

    public double Cost(string model, long input, long output, long cacheWrite, long cacheRead) =>
        OpenAiPricing.Cost(model, input, output, cacheWrite, cacheRead);

    // The Codex home holds much more than logs (plugins, caches, databases), so
    // only its session folders are searched. A folder picked by the user that has
    // no session folders is searched as a whole.
    private IEnumerable<string> SessionFiles(string? root)
    {
        root = string.IsNullOrWhiteSpace(root) ? DefaultRoot : root;
        if (!Directory.Exists(root)) return [];
        var dirs = new[] { "sessions", "archived_sessions" }.Select(d => Path.Combine(root, d)).Where(Directory.Exists).ToList();
        if (dirs.Count == 0) dirs.Add(root);
        return dirs.SelectMany(d =>
        {
            try { return Directory.EnumerateFiles(d, "rollout-*.jsonl", SearchOption.AllDirectories).ToList(); }
            catch { return []; }
        });
    }

    public List<Bucket> ReadLocal(string? root)
    {
        var cutoff = DateTime.Now.AddDays(-30);
        var seen = new HashSet<string>();
        var buckets = new BucketBuilder();

        foreach (var file in SessionFiles(root))
        {
            try
            {
                if (File.GetLastWriteTime(file) < cutoff) continue;
                var records = new List<(DateTime Ts, string Model, Totals T, string? Key)>();
                var counts = new List<(DateTime Ts, string Model, Totals T)>();
                var model = "unknown";
                long lastTotal = -1;
                using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var sr = new StreamReader(fs);
                string? line;
                while ((line = sr.ReadLine()) is not null)
                {
                    if (line.Contains("\"token_usage_record\"", StringComparison.Ordinal))
                    {
                        if (TryRecord(line, out var ts, out var m, out var t, out var key)) records.Add((ts, m, t, key));
                    }
                    else if (line.Contains("\"turn_context\"", StringComparison.Ordinal)) model = TurnModel(line) ?? model;
                    // Codex repeats the same count now and then; only a change is a new request.
                    else if (records.Count == 0 && line.Contains("\"token_count\"", StringComparison.Ordinal)
                        && TryCount(line, model, ref lastTotal, out var ts, out var t)) counts.Add((ts, model, t));
                }

                // Upgraded sessions can start with legacy counters and continue with response records.
                foreach (var c in counts)
                    if (c.Ts.ToLocalTime() >= cutoff && (records.Count == 0 || c.Ts < records[0].Ts)) buckets.Add(c.Ts, c.Model, c.T);
                foreach (var r in records)
                {
                    if (r.Ts.ToLocalTime() < cutoff) continue;
                    if (r.Key is not null && !seen.Add(r.Key)) continue;
                    buckets.Add(r.Ts, r.Model, r.T);
                }
            }
            catch { /* file locked or being rewritten; skip it this round */ }
        }

        return buckets.Build();
    }

    // OpenAI counts cached and cache-write tokens inside input_tokens, and reasoning
    // inside output_tokens. Input here is only the uncached part, as for Claude.
    private static Totals ToTotals(string model, JsonElement u)
    {
        long L(string n) => u.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var x) ? x : 0;

        long input = L("input_tokens"), cached = L("cached_input_tokens"),
            write = L("cache_write_input_tokens"), output = L("output_tokens");
        var fresh = Math.Max(0, input - cached - write);
        return new Totals(fresh, output, write, cached, OpenAiPricing.Cost(model, fresh, output, write, cached));
    }

    private static bool TryRecord(string line, out DateTime ts, out string model, out Totals totals, out string? key)
    {
        ts = default; model = "unknown"; totals = Totals.Zero; key = null;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var type) || type.GetString() != "token_usage_record") return false;
            if (!root.TryGetProperty("timestamp", out var tsEl) || !tsEl.TryGetDateTime(out ts)) return false;
            if (!root.TryGetProperty("payload", out var p) || p.ValueKind != JsonValueKind.Object) return false;
            if (!p.TryGetProperty("usage", out var u) || u.ValueKind != JsonValueKind.Object) return false;

            if (p.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String) model = m.GetString() ?? model;
            totals = ToTotals(model, u);
            key = p.TryGetProperty("response_id", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            return true;
        }
        catch { return false; }
    }

    private static string? TurnModel(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var type) || type.GetString() != "turn_context") return null;
            return root.TryGetProperty("payload", out var p) && p.ValueKind == JsonValueKind.Object
                && p.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
        }
        catch { return null; }
    }

    // A token_count event whose running total moved on: last_token_usage is that request.
    private static bool TryCount(string line, string model, ref long lastTotal, out DateTime ts, out Totals totals)
    {
        ts = default; totals = Totals.Zero;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!root.TryGetProperty("timestamp", out var tsEl) || !tsEl.TryGetDateTime(out ts)) return false;
            if (!root.TryGetProperty("payload", out var p) || p.ValueKind != JsonValueKind.Object) return false;
            if (!p.TryGetProperty("info", out var info) || info.ValueKind != JsonValueKind.Object) return false;
            if (!info.TryGetProperty("last_token_usage", out var last) || last.ValueKind != JsonValueKind.Object) return false;

            long total = info.TryGetProperty("total_token_usage", out var tt) && tt.ValueKind == JsonValueKind.Object
                && tt.TryGetProperty("total_tokens", out var tv) && tv.ValueKind == JsonValueKind.Number && tv.TryGetInt64(out var x) ? x : -1;
            if (total >= 0 && total == lastTotal) return false;
            lastTotal = total;

            totals = ToTotals(model, last);
            return totals.Headline(true) > 0;
        }
        catch { return false; }
    }

    // ---- Plan limits ----

    // Use the newest valid limits across sessions, skipping files older than that entry.
    public Task<PlanResult> FetchPlanAsync(string? root) => Task.Run(() => ReadLimits(root));

    private PlanResult ReadLimits(string? root)
    {
        try
        {
            (DateTimeOffset Ts, PlanLimits Limits)? best = null;
            foreach (var file in SessionFiles(root).Select(f => new FileInfo(f)).OrderByDescending(f => f.LastWriteTimeUtc))
            {
                if (best is { } latest && file.LastWriteTimeUtc < latest.Ts.UtcDateTime) break;
                try
                {
                    using var fs = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var sr = new StreamReader(fs);
                    string? line;
                    while ((line = sr.ReadLine()) is not null)
                    {
                        if (!line.Contains("\"rate_limits\"", StringComparison.Ordinal) || !line.Contains("\"used_percent\"", StringComparison.Ordinal)) continue;
                        if (ParseLimits(line) is { } f && (best is null || f.Ts > best.Value.Ts)) best = f;
                    }
                }
                catch { /* skip inaccessible files */ }
            }
            return best is { } b ? new PlanResult(PlanState.Ok, b.Limits) : new PlanResult(PlanState.Error);
        }
        catch (Exception ex) { return new PlanResult(PlanState.Error, Message: ex.GetType().Name); }
    }

    private static (DateTimeOffset Ts, PlanLimits Limits)? ParseLimits(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!root.TryGetProperty("timestamp", out var tsEl) || !tsEl.TryGetDateTimeOffset(out var ts)) return null;
            if (!root.TryGetProperty("payload", out var p) || p.ValueKind != JsonValueKind.Object) return null;
            if (!p.TryGetProperty("rate_limits", out var rl) || rl.ValueKind != JsonValueKind.Object) return null;

            var windows = new[] { Window(rl, "primary", ts), Window(rl, "secondary", ts) };
            var session = windows.FirstOrDefault(w => w?.Minutes == 300);
            var week = windows.FirstOrDefault(w => w?.Minutes == 10080);
            if (session is null && week is null) return null;
            var limits = new PlanLimits(session?.Pct ?? 0, session?.Resets, week?.Pct ?? 0, week?.Resets, session is not null, week is not null);
            return (ts, limits);
        }
        catch { return null; }
    }

    private readonly record struct Win(double Pct, DateTimeOffset? Resets, int Minutes);

    // A window that has reset since the log entry was written starts again at 0%;
    // when the next one ends is not known until Codex is used again.
    private static Win? Window(JsonElement rl, string name, DateTimeOffset loggedAt)
    {
        if (!rl.TryGetProperty(name, out var w) || w.ValueKind != JsonValueKind.Object) return null;
        if (!w.TryGetProperty("used_percent", out var u) || u.ValueKind != JsonValueKind.Number || !u.TryGetDouble(out var pct)) return null;

        if (!w.TryGetProperty("window_minutes", out var wm) || wm.ValueKind != JsonValueKind.Number || !wm.TryGetInt32(out var minutes)) return null;
        DateTimeOffset? resets = null;
        if (w.TryGetProperty("resets_at", out var ra) && ra.ValueKind == JsonValueKind.Number && ra.TryGetInt64(out var unix) && unix > 0) resets = DateTimeOffset.FromUnixTimeSeconds(unix);
        else if (w.TryGetProperty("resets_in_seconds", out var ri) && ri.ValueKind == JsonValueKind.Number && ri.TryGetInt64(out var secs)) resets = loggedAt.AddSeconds(secs);
        if (resets is { } r && r <= DateTimeOffset.UtcNow) { pct = 0; resets = null; }
        return new Win(pct, resets, minutes);
    }

    // gpt-6.3-astra -> GPT-6.3 Astra, gpt-5.3-codex -> GPT-5.3 Codex, o3 -> o3
    public string FriendlyModel(string model)
    {
        if (!model.StartsWith("gpt-", StringComparison.OrdinalIgnoreCase)) return model;
        var parts = Regex.Replace(model[4..], @"-\d{4}-\d{2}-\d{2}$", "").Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return model;
        var words = parts.Skip(1).Select(p => char.ToUpper(p[0]) + p[1..]);
        return string.Join(' ', new[] { "GPT-" + parts[0] }.Concat(words));
    }
}

// Estimated API-equivalent cost for OpenAI models. OpenAI publishes no machine-
// readable price list, so the prices come from LiteLLM's public list (which cites
// OpenAI's pricing page), fetched at most once a day and cached on disk. A small
// built-in table is only the offline fallback. A ChatGPT plan is not billed this way.
internal static class OpenAiPricing
{
    private const string Url = "https://raw.githubusercontent.com/BerriAI/litellm/main/model_prices_and_context_window.json";

    // Requests with more input than this use the long-context prices.
    private const long LongContext = 272_000;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    private static string CacheFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClaudeUsageWidget", "openai-pricing.json");

    // USD per million tokens: input, output, cache read, cache write (input price when not listed).
    private static ModelPrice P(double i, double o, double read, double? write = null) =>
        new(i, write ?? i, write ?? i, read, o);

    private static Dictionary<string, ModelPrice> _table = new()
    {
        ["gpt-6.3-astra"] = P(8, 40, 0.40, 10), ["gpt-6.3-astra:long"] = P(16, 60, 0.80, 20),
        ["gpt-6.2-astra"] = P(8, 40, 0.40, 10), ["gpt-6.2-astra:long"] = P(16, 60, 0.80, 20),
        ["gpt-6.2-sol"] = P(2, 10, 0.10, 2.5), ["gpt-6.2-sol:long"] = P(4, 15, 0.20, 5),
        ["gpt-6.1-sol"] = P(2, 10, 0.10, 2.5), ["gpt-6.1-sol:long"] = P(4, 15, 0.20, 5),
        ["gpt-6.1-terra"] = P(1, 5, 0.05, 1.25), ["gpt-6.1-terra:long"] = P(2, 7.5, 0.10, 2.5),
        ["gpt-6-astra"] = P(10, 50, 1, 12.5), ["gpt-6-astra:long"] = P(20, 75, 2, 25),
        ["gpt-6-sol"] = P(2, 10, 0.20, 2.5), ["gpt-6-sol:long"] = P(4, 15, 0.40, 5),
        ["gpt-6-luna"] = P(0.10, 0.50, 0.01, 0.125), ["gpt-6-luna:long"] = P(0.20, 0.75, 0.02, 0.25),
        ["gpt-5.6"] = P(5, 30, 0.50, 6.25), ["gpt-5.6:long"] = P(10, 45, 1, 12.5),
        ["gpt-5.5"] = P(5, 30, 0.50), ["gpt-5.5:long"] = P(10, 45, 1),
        ["gpt-5.4"] = P(2.5, 15, 0.25), ["gpt-5.4:long"] = P(5, 22.5, 0.50),
        ["gpt-5.4-mini"] = P(0.75, 4.5, 0.075),
        ["gpt-5.3-codex"] = P(1.75, 14, 0.175), ["gpt-5.2-codex"] = P(1.75, 14, 0.175),
        ["gpt-5.1-codex-mini"] = P(0.25, 2, 0.025),
        ["gpt-5"] = P(1.25, 10, 0.125),
    };
    private static bool _loaded;

    private static readonly Regex Date = new(@"-\d{4}-\d{2}-\d{2}$", RegexOptions.Compiled);

    // Picks the OpenAI chat models out of LiteLLM's list.
    private static Dictionary<string, ModelPrice> Parse(string json)
    {
        var map = new Dictionary<string, ModelPrice>(StringComparer.OrdinalIgnoreCase);
        using var doc = JsonDocument.Parse(json);
        foreach (var e in doc.RootElement.EnumerateObject())
        {
            var v = e.Value;
            if (v.ValueKind != JsonValueKind.Object) continue;
            if (!v.TryGetProperty("litellm_provider", out var prov) || prov.ValueKind != JsonValueKind.String || prov.GetString() != "openai") continue;

            double? Num(string n) => v.TryGetProperty(n, out var x) && x.ValueKind == JsonValueKind.Number && x.TryGetDouble(out var d) ? d * 1_000_000 : null;
            ModelPrice? Price(string suffix)
            {
                if (Num("input_cost_per_token" + suffix) is not { } i || Num("output_cost_per_token" + suffix) is not { } o) return null;
                var write = Num("cache_creation_input_token_cost" + suffix) ?? i;
                return new ModelPrice(i, write, write, Num("cache_read_input_token_cost" + suffix) ?? i, o);
            }

            if (Price("") is { } normal) map[e.Name] = normal;
            if (Price("_above_272k_tokens") is { } longer) map[e.Name + ":long"] = longer;
        }
        return map;
    }

    // Loads the cached table, and refreshes it from the price list when it is over a day old.
    public static async Task EnsureAsync()
    {
        try
        {
            var file = CacheFile;
            if (!_loaded && File.Exists(file))
            {
                var cached = JsonSerializer.Deserialize<Dictionary<string, ModelPrice>>(File.ReadAllText(file));
                if (cached is { Count: > 0 }) _table = new(cached, StringComparer.OrdinalIgnoreCase);
                _loaded = true;
            }
            if (File.Exists(file) && DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < TimeSpan.FromHours(24)) return;

            var json = await Http.GetStringAsync(Url);
            var parsed = await Task.Run(() => Parse(json));
            if (parsed.Count < 5) return; // list changed shape; keep what we have
            _table = parsed;
            _loaded = true;
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, JsonSerializer.Serialize(parsed));
        }
        catch { /* offline or blocked: keep the cached or built-in table */ }
    }

    private static ModelPrice? Find(string model, bool longPrompt)
    {
        var id = Date.Replace(model.ToLowerInvariant(), "");
        if (longPrompt && _table.TryGetValue(id + ":long", out var lp)) return lp;
        if (_table.TryGetValue(id, out var exact)) return exact;
        // e.g. "gpt-6.3-astra-preview": longest known key that prefixes the id
        return _table.Where(kv => !kv.Key.Contains(':') && id.StartsWith(kv.Key + "-", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(kv => kv.Key.Length).Select(kv => kv.Value).FirstOrDefault();
    }

    // input is the uncached part only; cached and cache-write tokens come separately.
    public static double Cost(string model, long input, long output, long write, long read)
    {
        if (string.IsNullOrEmpty(model)) return 0;
        var p = Find(model, input + write + read > LongContext);
        if (p is null) return 0; // unknown model: not priced
        return (input * p.In + output * p.Out + write * p.Write5m + read * p.Read) / 1_000_000d;
    }
}
