namespace ClaudeUsage.ExtensionApp;

// One AI service the widget can show. Each provider knows where its tool keeps
// usage logs, how to price them and where its plan limits come from. The rest
// of the widget (rings, flyout, sync, settings) works on what a provider returns.
//
// To add a service: implement this interface and list it in Providers.All.
public interface IUsageProvider
{
    // Saved in settings. Never change it once released.
    string Id { get; }

    // "Claude", "OpenAI": shown in titles and the service picker.
    string Name { get; }

    // The company behind it, for the "costs use X's prices" and "not affiliated" notes.
    string Vendor { get; }

    // The local tool whose logs are read: "Claude Code", "Codex".
    string ToolName { get; }

    // Folder with the tool's logs when the user has not picked one.
    string DefaultRoot { get; }

    // File name prefix in the shared folder, so services never mix.
    string SyncPrefix { get; }

    // True when real plan limits need a sign-in (Claude). False when they are
    // read from local files (OpenAI): there is then nothing to sign in to.
    bool CanSignIn { get; }

    // Loads cached prices and refreshes them when they are old.
    Task EnsurePricesAsync();

    // This computer's usage, summed into 15-minute buckets per model.
    List<Bucket> ReadLocal(string? root);

    // Real plan limits, or the reason they are missing.
    Task<PlanResult> FetchPlanAsync(string? root);

    // Estimated cost in USD, for shared files written without one.
    double Cost(string model, long input, long output, long cacheWrite, long cacheRead);

    // "claude-opus-5-5" -> "Opus 5.5", "gpt-6.3-astra" -> "GPT-6.3 Astra".
    string FriendlyModel(string model);
}

public static class Providers
{
    public static readonly IUsageProvider[] All = [new ClaudeProvider(), new OpenAiProvider()];

    public static IUsageProvider Default => All[0];

    // Unknown or missing ids fall back to Claude, the only service of older versions.
    public static IUsageProvider Get(string? id) =>
        All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) ?? Default;
}
