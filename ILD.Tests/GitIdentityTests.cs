using System.Diagnostics;
using ILD.Core.Services.RunHosts;

namespace ILD.Tests;

public sealed class GitIdentityTests
{
    private static IReadOnlyDictionary<string, string> From(params (string Name, string Value)[] settings)
        => GitIdentity.From(name => settings.FirstOrDefault(s => s.Name == name).Value);

    private static void AssertIdentity(IReadOnlyDictionary<string, string> identity, string authorName, string authorEmail, string committerName, string committerEmail)
        => Assert.Equal(
            new Dictionary<string, string>
            {
                ["GIT_AUTHOR_NAME"] = authorName,
                ["GIT_AUTHOR_EMAIL"] = authorEmail,
                ["GIT_COMMITTER_NAME"] = committerName,
                ["GIT_COMMITTER_EMAIL"] = committerEmail,
            },
            identity);

    [Fact]
    public void With_nothing_set_author_and_committer_are_the_default()
        => AssertIdentity(From(), "ILD Developer", "ild@localhost", "ILD Developer", "ild@localhost");

    [Fact]
    public void The_committer_follows_an_author_that_is_set()
        => AssertIdentity(
            From(("GIT_AUTHOR_NAME", "Ada"), ("GIT_AUTHOR_EMAIL", "ada@example.test")),
            "Ada", "ada@example.test", "Ada", "ada@example.test");

    [Theory]
    [InlineData("GIT_AUTHOR_NAME", "Grace", "ild@localhost", "Grace", "ild@localhost")]
    [InlineData("GIT_AUTHOR_EMAIL", "ILD Developer", "Grace", "ILD Developer", "Grace")]
    [InlineData("GIT_COMMITTER_NAME", "ILD Developer", "ild@localhost", "Grace", "ild@localhost")]
    [InlineData("GIT_COMMITTER_EMAIL", "ILD Developer", "ild@localhost", "ILD Developer", "Grace")]
    public void One_value_that_is_set_wins(string name, string authorName, string authorEmail, string committerName, string committerEmail)
        => AssertIdentity(From((name, "Grace")), authorName, authorEmail, committerName, committerEmail);

    [Fact]
    public void Blank_values_count_as_unset()
        => AssertIdentity(
            From(("GIT_AUTHOR_NAME", ""), ("GIT_AUTHOR_EMAIL", "  "), ("GIT_COMMITTER_NAME", " "), ("GIT_COMMITTER_EMAIL", "")),
            "ILD Developer", "ild@localhost", "ILD Developer", "ild@localhost");

    [Fact]
    public void All_four_set_are_passed_on_trimmed()
        => AssertIdentity(
            From(("GIT_AUTHOR_NAME", " Ada "), ("GIT_AUTHOR_EMAIL", "ada@example.test"), ("GIT_COMMITTER_NAME", "Bot"), ("GIT_COMMITTER_EMAIL", "bot@example.test ")),
            "Ada", "ada@example.test", "Bot", "bot@example.test");

    [Theory]
    [InlineData("Ada", "ild@localhost", true)]
    [InlineData("", "", true)]
    [InlineData("Ada", "", false)]
    [InlineData("", "ada@example.test", false)]
    [InlineData("Ada", "example.test", false)]
    [InlineData("Ada", "ada @example.test", false)]
    [InlineData("Ada", "<ada@example.test>", false)]
    [InlineData("Ada\n", "ada@example.test", false)]
    public void A_set_identity_is_a_whole_pair_git_can_store(string name, string email, bool accepted)
        => Assert.Equal(accepted, CommitIdentity.TryRead(name, email, out _, out _));

    [Fact]
    public void A_commit_with_no_git_config_at_all_succeeds_under_the_default()
    {
        var root = Directory.CreateTempSubdirectory("ild-git-identity-").FullName;
        try
        {
            Git(root, "init", "-q");
            Git(root, "commit", "-q", "--allow-empty", "-m", "first");

            Assert.Equal(
                "ILD Developer <ild@localhost>|ILD Developer <ild@localhost>",
                Git(root, "log", "-1", "--format=%an <%ae>|%cn <%ce>"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string Git(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment.Clear();
        psi.Environment["PATH"] = Environment.GetEnvironmentVariable("PATH");
        psi.Environment["HOME"] = cwd;
        psi.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        psi.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        foreach (var (name, value) in From()) psi.Environment[name] = value;
        using var p = Process.Start(psi)!;
        var error = p.StandardError.ReadToEndAsync();
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, error.Result);
        return output.Trim();
    }
}
