using System.Text;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.RunHosts.Local;

namespace ILD.Core.Services.Implementations;

/// <summary>Takes the bundle an agent writes into a repository of ILD's.</summary>
internal static class AgentBundle
{
    /// <summary>
    /// Index the objects of the bundle <paramref name="createBundle"/> writes and answer the commit it names for
    /// <paramref name="reference"/>; no ref is moved. The bundle is the agent's output, so it lives only in a file of
    /// ours the agent cannot reach, is refused past <paramref name="maxBytes"/>, has its objects checked one by one as
    /// they are indexed, and is gone before anything else is done with what came out of it.
    /// </summary>
    /// <param name="git">Runs git in the repository that takes the bundle, with the stream as its standard input.</param>
    public static async Task<(string? Tip, string? Error)> ImportAsync(
        Func<IReadOnlyList<string>, Stream?, Task<ProcessResult>> git, string reference, long maxBytes,
        Func<Stream, Task<ProcessResult>> createBundle, CancellationToken ct)
    {
        var file = Path.Combine(AgentIsolation.CreatePrivateDirectory("git-bundles"), $"{Guid.NewGuid():N}.bundle");
        try
        {
            try
            {
                ProcessResult written;
                var create = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
                if (!OperatingSystem.IsWindows())
                    create.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                await using (var sink = new FileStream(file, create))
                {
                    written = await createBundle(new CappedWriteStream(sink, maxBytes));
                }
                if (!written.Success)
                    return (null, RepositoryManager.RedactUserInfo(written.StdErr));
            }
            catch (ReadLimitExceededException)
            {
                return (null, $"the bundle is larger than {maxBytes / RunReadLimits.Megabyte} MB");
            }
            catch (IOException ex)
            {
                return (null, ex.Message);
            }

            // Not `git fetch <bundle>`: git before 2.46 does not apply transfer.fsckObjects to a
            // bundle, so the pack is indexed by hand, with its objects checked.
            await using var bundle = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            var (tip, prerequisites) = await ReadHeaderAsync(bundle, reference, ct);
            if (tip is null)
                return (null, $"the bundle does not hold {reference}");
            foreach (var prerequisite in prerequisites)
            {
                if (!(await git(["cat-file", "-e", $"{prerequisite}^{{commit}}"], null)).Success)
                    return (null, $"the repository lacks {prerequisite}, which the bundle builds on");
            }

            var index = await git(["index-pack", "--stdin", "--fix-thin", "--fsck-objects"], bundle);
            return index.Success ? (tip, null) : (null, RepositoryManager.RedactUserInfo(index.StdErr));
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>
    /// The commit the bundle names for <paramref name="reference"/> and the commits it builds on, leaving
    /// <paramref name="bundle"/> at the start of its pack; no tip when the file is not a bundle that names it.
    /// </summary>
    private static async Task<(string? Tip, List<string> Prerequisites)> ReadHeaderAsync(
        Stream bundle, string reference, CancellationToken ct)
    {
        string? tip = null;
        var prerequisites = new List<string>();
        var first = true;
        while (await ReadLineAsync(bundle, ct) is { } line)
        {
            if (first && !line.StartsWith("# v", StringComparison.Ordinal))
                return (null, prerequisites);
            first = false;
            if (line.Length == 0)
                return (tip, prerequisites);
            if (line[0] is '#' or '@')
                continue;
            if (line[0] == '-')
            {
                var id = line[1..].Split(' ', 2)[0];
                if (!RepositoryManager.IsCommitSha(id))
                    return (null, prerequisites);
                prerequisites.Add(id);
                continue;
            }

            var space = line.IndexOf(' ');
            if (space > 0 && line[(space + 1)..] == reference && RepositoryManager.IsCommitSha(line[..space]))
                tip = line[..space];
        }

        return (null, prerequisites);
    }

    private static async Task<string?> ReadLineAsync(Stream stream, CancellationToken ct)
    {
        const int MaxHeaderLine = 4096;
        var bytes = new List<byte>();
        var one = new byte[1];
        while (await stream.ReadAsync(one, ct) == 1)
        {
            if (one[0] == '\n')
                return Encoding.UTF8.GetString(bytes.ToArray());
            bytes.Add(one[0]);
            if (bytes.Count > MaxHeaderLine)
                return null;
        }

        return null;
    }
}
