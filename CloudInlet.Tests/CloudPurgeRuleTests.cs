using CloudInlet.Core;
using CloudInlet.Core.Sync;
using CloudInlet.Core.Transfers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CloudInlet.Tests;

[TestClass]
public sealed class CloudPurgeRuleTests
{
    [TestMethod]
    public void SuggestionsHaveExactlyTheSameFolderSemanticsInBothEditors()
    {
        string[] names = ["node_modules", ".pnpm", ".next", ".turbo", ".cache", "pycache", ".venv", "venv"];
        CollectionAssert.AreEqual(names.Select(name => $"**/{name}/**").ToArray(), RuleSuggestions.All.Select(s => s.Rule.Pattern).ToArray());
        foreach (var suggestion in RuleSuggestions.All)
        {
            var name = suggestion.Rule.Pattern.Split('/')[1];
            var settings = new AppSettings { Exclusions = [], GuidedExclusions = [suggestion.Rule] };
            var matches = CloudPurgeRule.FromGuided(suggestion.Rule).Compile();
            foreach (var (path, directory, expected) in new[] { (name, true, true), (name, false, false),
                (name + "/packages/file", false, true), ("src/" + name + "/build", false, true), ("src/" + name + "-keep/file", false, false) })
            {
                Assert.AreEqual(expected, matches(path, directory), path);
                Assert.AreEqual(expected, PathRules.IsExcluded(path, settings, directory), path);
            }
        }
        Assert.AreEqual(0, new AppSettings().GuidedExclusions.Count);
    }

    [TestMethod]
    public void ImportCopiesOnlyEnabledRulesFromTheSelectedBackupAndPreservesPatternKinds()
    {
        var settings = new AppSettings { Exclusions = ["*.tmp", "*.keep"], DisabledLegacyExclusions = ["*.keep"],
            SelectedExclusions = [new("first", "build", true), new("other", "notes.txt", false), new("first", "disabled", false, false)],
            GuidedExclusions = [new("*.log", ExclusionTarget.Files, "first", "logs"), new("off", ExclusionTarget.All, Enabled: false)] };
        var globals = CloudPurgeRule.FromExclusions(settings, null);
        Assert.AreEqual(1, globals.Count);
        var imported = CloudPurgeRule.FromExclusions(settings, "first");
        Assert.AreEqual(3, imported.Count);
        var checks = imported.Select(r => r.Compile()).ToArray();
        bool Match(string path) => checks.Any(check => check(path, false));
        Assert.IsTrue(Match("build/x")); Assert.IsTrue(Match("logs/a.log")); Assert.IsTrue(Match("a.tmp"));
        Assert.IsFalse(Match("a.log")); Assert.IsFalse(Match("a.keep")); Assert.IsFalse(Match("notes.txt")); Assert.IsFalse(Match("disabled"));
        var regex = new CloudPurgeRule(PurgeRuleKind.Regex, @"^logs/run-\d+\.tmp$", ExclusionTarget.Files).Compile();
        Assert.IsTrue(regex("logs/run-7.tmp", false)); Assert.IsFalse(regex("logs/run-7Xtmp", false));
    }
}
