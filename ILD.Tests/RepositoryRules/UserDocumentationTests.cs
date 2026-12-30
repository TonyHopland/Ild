using ILD.Core.Documentation;

namespace ILD.Tests.RepositoryRules;

public class UserDocumentationTests
{
    [Fact]
    public void The_list_names_the_topics_and_a_topic_is_read_by_its_id_or_link()
    {
        Assert.Contains("- configuration#tools — Tools", UserDocumentation.List());

        var section = UserDocumentation.Read("troubleshooting");

        Assert.StartsWith("# Troubleshooting", section);
        Assert.Equal(section, UserDocumentation.Read("docs/troubleshooting.md"));
    }

    [Fact]
    public void An_unknown_topic_or_part_is_nothing()
    {
        Assert.Null(UserDocumentation.Read("configuration#no-such-heading"));
        Assert.Null(UserDocumentation.Read("troubleshooting", part: 99));
    }

    [Fact]
    public void A_long_section_names_its_subsections_and_no_topic_is_answered_at_great_length()
    {
        Assert.Contains("- configuration#chrome — Chrome", UserDocumentation.Read("configuration#tools"));

        var topics = UserDocumentation.List().Split('\n').Select(l => l.TrimStart()).Where(l => l.StartsWith("- "))
            .Select(l => l.Split(' ')[1]);
        foreach (var topic in topics)
            for (var part = 1; UserDocumentation.Read(topic, part) is { } answer; part++)
                Assert.True(answer.Length < UserDocumentation.MaxPartLength + 2000, $"{topic} part {part} is {answer.Length} characters");
    }
}
