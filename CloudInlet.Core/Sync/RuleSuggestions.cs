namespace CloudInlet.Core.Sync;

public sealed record RuleSuggestion(string Label, GuidedExclusion Rule);

public static class RuleSuggestions
{
    public static IReadOnlyList<RuleSuggestion> All { get; } =
    [
        new("Node.js dependencies", new("**/node_modules/**", ExclusionTarget.Folders)),
        new("pnpm folders", new("**/.pnpm/**", ExclusionTarget.Folders)),
        new("Next.js build output", new("**/.next/**", ExclusionTarget.Folders)),
        new("Turborepo caches", new("**/.turbo/**", ExclusionTarget.Folders)),
        new("Cache folders", new("**/.cache/**", ExclusionTarget.Folders)),
        new("pycache folders", new("**/pycache/**", ExclusionTarget.Folders)),
        new("Python .venv folders", new("**/.venv/**", ExclusionTarget.Folders)),
        new("Python venv folders", new("**/venv/**", ExclusionTarget.Folders))
    ];
}
