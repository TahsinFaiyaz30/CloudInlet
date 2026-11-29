using System.Text.RegularExpressions;
using CloudInlet.Core.Sync;

namespace CloudInlet.Core.Transfers;

public enum PurgeRuleKind { Exact, Glob, Legacy, Regex }
public sealed record CloudPurgeRule(PurgeRuleKind Kind, string Pattern, ExclusionTarget Target, string? RelativeDirectory = null)
{
    public static CloudPurgeRule FromGuided(GuidedExclusion rule) =>
        new(PurgeRuleKind.Glob, rule.Pattern, rule.Target, rule.RelativeDirectory);

    public static IReadOnlyList<CloudPurgeRule> FromExclusions(AppSettings settings, string? selectedBackupRoot)
    {
        bool Selected(string? root) => root is null || string.Equals(root, selectedBackupRoot, StringComparison.OrdinalIgnoreCase);
        return settings.Exclusions.Except(settings.DisabledLegacyExclusions, StringComparer.OrdinalIgnoreCase)
            .Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => new CloudPurgeRule(PurgeRuleKind.Legacy, p, ExclusionTarget.All))
            .Concat(settings.GuidedExclusions.Where(r => r.Enabled && Selected(r.RootPath)).Select(FromGuided))
            .Concat(settings.SelectedExclusions.Where(r => r.Enabled && Selected(r.RootPath)).Select(r =>
                new CloudPurgeRule(PurgeRuleKind.Exact, r.RelativePath, r.IsFolder ? ExclusionTarget.Folders : ExclusionTarget.Files)))
            .Distinct().ToArray();
    }

    public Func<string, bool, bool> Compile()
    {
        if (string.IsNullOrWhiteSpace(Pattern) || Pattern.Length > 4096 || !Enum.IsDefined(Kind) || !Enum.IsDefined(Target))
            throw new InvalidDataException("Enter a valid matching rule of up to 4,096 characters.");
        if (RelativeDirectory is not null) PathRules.ValidateRelative(RelativeDirectory);
        switch (Kind)
        {
            case PurgeRuleKind.Exact:
                PathRules.ValidateRelative(Pattern);
                return (path, folder) => string.Equals(path, Pattern, StringComparison.OrdinalIgnoreCase) &&
                    (Target == ExclusionTarget.All || folder == (Target == ExclusionTarget.Folders)) ||
                    Target != ExclusionTarget.Files && path.StartsWith(Pattern + "/", StringComparison.OrdinalIgnoreCase);
            case PurgeRuleKind.Regex:
                var regex = new Regex(Pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
                return (path, folder) => !folder && regex.IsMatch(path);
            case PurgeRuleKind.Legacy:
                return (path, _) => PathRules.IsExcluded(path, [Pattern]);
            default:
                PathRules.ValidateGuidedPattern(Pattern);
                var guided = new GuidedExclusion(Pattern, Target, RelativeDirectory: RelativeDirectory);
                return (path, folder) => PathRules.MatchesGuidedExclusion(path, folder, guided);
        }
    }
}
