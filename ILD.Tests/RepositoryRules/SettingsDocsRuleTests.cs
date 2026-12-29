using System.Text.RegularExpressions;
using ILD.Core.Documentation;

namespace ILD.Tests.RepositoryRules;

public sealed partial class SettingsDocsRuleTests
{
    [Fact]
    public void Every_settings_section_has_a_documentation_topic()
    {
        var shown = Section().Matches(RepositoryFiles.Read("frontend/src/pages/Settings/index.tsx"))
            .Select(m => $"{m.Groups[1].Value}: {m.Groups[2].Value}").ToList();
        Assert.NotEmpty(shown);
        var known = SettingsSections.All.Select(s => $"{s.Key}: {s.Value.Label}").ToList();

        RepositoryFiles.AssertNone(shown.Except(known).Select(s => $"{s} is in the UI only")
            .Concat(known.Except(shown).Select(s => $"{s} is in SettingsSections only"))
            .Concat(SettingsSections.All.Values.Where(s => !UserDocumentation.Exists(s.Topic)).Select(s => $"{s.Label}: no topic {s.Topic}")),
            "Keep ILD.Core/Documentation/SettingsSections.cs in step with the Settings page, and give each section a topic in docs/:");
    }

    [GeneratedRegex(@"\bid: ""([^""]+)"",\s*label: ""([^""]+)""")]
    private static partial Regex Section();
}
