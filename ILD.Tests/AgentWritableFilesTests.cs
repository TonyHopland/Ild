using ILD.Core.Services.Implementations.Files;
using System.Text;
using ILD.Core.Services.Implementations;

namespace ILD.Tests;

/// <summary>
/// <see cref="AgentWritableFiles"/> touches paths the agent can write, so whatever
/// the agent planted there — a link, a directory, a read-only folder — must be
/// replaced or cleared, never followed, and must never make the operation fail.
/// </summary>
public sealed class AgentWritableFilesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ild-agent-files-").FullName;

    public void Dispose()
    {
        if (OperatingSystem.IsLinux())
        {
            foreach (var directory in Directory.GetDirectories(_dir, "*", SearchOption.AllDirectories))
            {
                try { File.SetUnixFileMode(directory, File.GetUnixFileMode(directory) | UnixFileMode.UserWrite); } catch { /* best effort */ }
            }
        }
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public async Task CreateDirectoryAsync_creates_every_missing_level()
    {
        var path = Path.Combine(_dir, "a", "b");

        await AgentWritableFiles.CreateDirectoryAsync(path, TestContext.Current.CancellationToken);

        Assert.True(Directory.Exists(path));
    }

    [Fact]
    public async Task WriteFileAsync_replaces_a_planted_link_without_touching_its_target()
    {
        var victim = Path.Combine(_dir, "orchestrator-owned.txt");
        File.WriteAllText(victim, "victim");
        var path = Path.Combine(_dir, "models.json");
        File.CreateSymbolicLink(path, victim);

        await AgentWritableFiles.WriteFileAsync(path, "ours", TestContext.Current.CancellationToken);

        Assert.Equal("victim", File.ReadAllText(victim));
        Assert.Null(new FileInfo(path).LinkTarget);
        Assert.Equal("ours", File.ReadAllText(path));
    }

    [Fact]
    public async Task WriteFileAsync_replaces_a_planted_read_only_directory()
    {
        var path = Path.Combine(_dir, "models.json");
        PlantReadOnlyFolder(path);

        await AgentWritableFiles.WriteFileAsync(path, "ours", TestContext.Current.CancellationToken);

        Assert.Equal("ours", File.ReadAllText(path));
    }

    [Fact]
    public async Task CreateDirectoryAsync_replaces_a_planted_file_or_dangling_link_at_the_path_or_on_the_way()
    {
        var fileAtPath = Path.Combine(_dir, "file-at-path");
        File.WriteAllText(fileAtPath, "x");
        var linkAtPath = Path.Combine(_dir, "link-at-path");
        File.CreateSymbolicLink(linkAtPath, Path.Combine(_dir, "nowhere"));
        var fileOnTheWay = Path.Combine(_dir, "file-on-the-way");
        File.WriteAllText(fileOnTheWay, "x");

        await AgentWritableFiles.CreateDirectoryAsync(fileAtPath, TestContext.Current.CancellationToken);
        await AgentWritableFiles.CreateDirectoryAsync(linkAtPath, TestContext.Current.CancellationToken);
        await AgentWritableFiles.CreateDirectoryAsync(Path.Combine(fileOnTheWay, "run"), TestContext.Current.CancellationToken);

        Assert.True(Directory.Exists(fileAtPath));
        Assert.Null(new DirectoryInfo(linkAtPath).LinkTarget);
        Assert.True(Directory.Exists(linkAtPath));
        Assert.True(Directory.Exists(Path.Combine(fileOnTheWay, "run")));
    }

    [Fact]
    public async Task CreateDirectoryAsync_replaces_a_link_to_a_directory_the_agent_cannot_write()
    {
        // /usr stands in for a directory the agent cannot write; root could write it.
        if (!OperatingSystem.IsLinux() || Environment.UserName == "root") return;

        var atPath = Path.Combine(_dir, "ild-pi-agent-run");
        Directory.CreateSymbolicLink(atPath, "/usr");
        var onTheWay = Path.Combine(_dir, "ild-pi-sessions");
        Directory.CreateSymbolicLink(onTheWay, "/usr");

        await AgentWritableFiles.CreateDirectoryAsync(atPath, TestContext.Current.CancellationToken);
        await AgentWritableFiles.CreateDirectoryAsync(Path.Combine(onTheWay, "run"), TestContext.Current.CancellationToken);

        Assert.Null(new DirectoryInfo(atPath).LinkTarget);
        Assert.True(Directory.Exists(atPath));
        Assert.Null(new DirectoryInfo(onTheWay).LinkTarget);
        Assert.True(Directory.Exists(Path.Combine(onTheWay, "run")));
    }

    [Fact]
    public async Task DeleteInSubdirectoriesAsync_skips_a_subdirectory_that_is_a_link()
    {
        var root = Directory.CreateDirectory(Path.Combine(_dir, "agents")).FullName;
        var real = Directory.CreateDirectory(Path.Combine(root, "real", "extensions")).FullName;
        File.WriteAllText(Path.Combine(real, "ild.ts"), "token");
        var outside = Directory.CreateDirectory(Path.Combine(_dir, "outside", "extensions")).FullName;
        File.WriteAllText(Path.Combine(outside, "ild.ts"), "not ours");
        Directory.CreateSymbolicLink(Path.Combine(root, "linked"), Path.GetDirectoryName(outside)!);

        Assert.True(await AgentWritableFiles.DeleteInSubdirectoriesAsync(root, "extensions/ild.ts", TestContext.Current.CancellationToken));

        Assert.False(File.Exists(Path.Combine(real, "ild.ts")));
        Assert.True(File.Exists(Path.Combine(outside, "ild.ts")), "the sweep built a path through a linked subdirectory");
    }

    [Fact]
    public async Task CreateDirectoryAsync_replaces_a_link_to_another_writable_directory_at_the_target()
    {
        var otherRun = Directory.CreateDirectory(Path.Combine(_dir, "other-run")).FullName;
        var target = Path.Combine(_dir, "run", "session");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        Directory.CreateSymbolicLink(target, otherRun);

        await AgentWritableFiles.CreateDirectoryAsync(target, TestContext.Current.CancellationToken);

        Assert.Null(new DirectoryInfo(target).LinkTarget);
        Assert.True(Directory.Exists(target));
        Assert.Empty(Directory.GetFileSystemEntries(otherRun));
    }

    [Fact]
    public async Task CreateDirectoryAsync_keeps_a_link_to_a_directory_on_the_way()
    {
        var real = Directory.CreateDirectory(Path.Combine(_dir, "store")).FullName;
        var link = Path.Combine(_dir, ".claude");
        Directory.CreateSymbolicLink(link, real);

        await AgentWritableFiles.CreateDirectoryAsync(Path.Combine(link, "projects", "wt"), TestContext.Current.CancellationToken);

        Assert.Equal(real, new DirectoryInfo(link).LinkTarget);
        Assert.True(Directory.Exists(Path.Combine(real, "projects", "wt")));
    }

    [Fact]
    public async Task CreateDirectoryAsync_leaves_a_read_only_directory_on_the_way_writable()
    {
        // Root can write a directory whatever its mode, so nothing is made writable for it.
        if (!OperatingSystem.IsLinux() || Environment.UserName == "root") return;

        var parent = Directory.CreateDirectory(Path.Combine(_dir, "ild-pi-agent")).FullName;
        var existing = Directory.CreateDirectory(Path.Combine(parent, "run-1")).FullName;
        File.SetUnixFileMode(existing, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        await AgentWritableFiles.CreateDirectoryAsync(existing, TestContext.Current.CancellationToken);
        await AgentWritableFiles.CreateDirectoryAsync(Path.Combine(parent, "run-2"), TestContext.Current.CancellationToken);

        Assert.True(File.GetUnixFileMode(existing).HasFlag(UnixFileMode.UserWrite));
        Assert.True(Directory.Exists(Path.Combine(parent, "run-2")));
    }

    [Fact]
    public async Task FileExistsAsync_is_true_only_for_a_regular_file()
    {
        var file = Path.Combine(_dir, "session.jsonl");
        File.WriteAllText(file, "x");
        var link = Path.Combine(_dir, "link.jsonl");
        File.CreateSymbolicLink(link, file);
        var directory = Directory.CreateDirectory(Path.Combine(_dir, "folder.jsonl")).FullName;

        Assert.True(await AgentWritableFiles.FileExistsAsync(file, TestContext.Current.CancellationToken));
        Assert.False(await AgentWritableFiles.FileExistsAsync(link, TestContext.Current.CancellationToken));
        Assert.False(await AgentWritableFiles.FileExistsAsync(directory, TestContext.Current.CancellationToken));
        Assert.False(await AgentWritableFiles.FileExistsAsync(Path.Combine(_dir, "missing.jsonl"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GetFileLengthAsync_and_ReadFileRangeAsync_read_a_regular_file_but_never_through_a_link()
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(_dir, "session.jsonl");
        File.WriteAllText(file, "0123456789");
        var link = Path.Combine(_dir, "other.jsonl");
        File.CreateSymbolicLink(link, file);
        var read = new MemoryStream();

        await AgentWritableFiles.ReadFileRangeAsync(file, 3, 4, range => range.CopyToAsync(read, ct), ct);

        Assert.Equal(10, await AgentWritableFiles.GetFileLengthAsync(file, ct));
        Assert.Null(await AgentWritableFiles.GetFileLengthAsync(link, ct));
        Assert.Null(await AgentWritableFiles.GetFileLengthAsync(Path.Combine(_dir, "missing.jsonl"), ct));
        Assert.Equal("3456", Encoding.UTF8.GetString(read.ToArray()));
        await Assert.ThrowsAsync<IOException>(() => AgentWritableFiles.ReadFileRangeAsync(link, 0, 10, range => range.CopyToAsync(Stream.Null, ct), ct));

        // Written again at the same length, as a database can be.
        File.SetLastWriteTimeUtc(file, DateTime.UnixEpoch.AddSeconds(1));
        Assert.Equal(1_000_000_000, await AgentWritableFiles.GetFileModifiedAsync(file, ct));
        File.WriteAllText(file, "9876543210");
        Assert.True(await AgentWritableFiles.GetFileModifiedAsync(file, ct) > 1_000_000_000);
        Assert.Null(await AgentWritableFiles.GetFileModifiedAsync(link, ct));
    }

    [Fact]
    public async Task ListFilesAsync_lists_regular_files_below_with_their_first_line_and_skips_links()
    {
        var nested = Directory.CreateDirectory(Path.Combine(_dir, "nested")).FullName;
        File.WriteAllText(Path.Combine(_dir, "a.jsonl"), "first a\nsecond a\n");
        File.WriteAllText(Path.Combine(nested, "b.jsonl"), "first b\n");
        File.WriteAllText(Path.Combine(_dir, "c.txt"), "not a match\n");
        File.CreateSymbolicLink(Path.Combine(_dir, "link.jsonl"), Path.Combine(_dir, "a.jsonl"));

        var files = await AgentWritableFiles.ListFilesAsync(_dir, "*.jsonl", TestContext.Current.CancellationToken);

        Assert.Equal(
            new[] { (Path.Combine(_dir, "a.jsonl"), "first a"), (Path.Combine(nested, "b.jsonl"), "first b") },
            files.OrderBy(f => f.Path, StringComparer.Ordinal));
        Assert.Empty(await AgentWritableFiles.ListFilesAsync(Path.Combine(_dir, "missing"), "*.jsonl", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DeleteAsync_clears_trees_with_read_only_folders_and_unlinks_links_without_following_them()
    {
        var tree = Path.Combine(_dir, "agent-dir");
        PlantReadOnlyFolder(Path.Combine(tree, "extensions", "ild.ts"));
        var victim = Directory.CreateDirectory(Path.Combine(_dir, "orchestrator-owned")).FullName;
        File.WriteAllText(Path.Combine(victim, "keep.txt"), "keep");
        var link = Path.Combine(_dir, "session-dir");
        Directory.CreateSymbolicLink(link, victim);

        Assert.True(await AgentWritableFiles.DeleteAsync([tree, link, Path.Combine(_dir, "missing")], TestContext.Current.CancellationToken));

        Assert.False(Directory.Exists(tree));
        Assert.False(Path.Exists(link));
        Assert.True(File.Exists(Path.Combine(victim, "keep.txt")));
    }

    [Fact]
    public async Task DeleteMeasuredAsync_deletes_and_counts_a_folder_with_a_line_break_in_its_name()
    {
        var folders = new[] { Path.Combine(_dir, "line\nbreak"), Path.Combine(_dir, "plain") };
        foreach (var folder in folders)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, "session.jsonl"), new byte[64 * 1024]);
        }

        var (allGone, bytes) = await AgentWritableFiles.DeleteMeasuredAsync(folders, TestContext.Current.CancellationToken);

        Assert.True(allGone);
        Assert.All(folders, folder => Assert.False(Directory.Exists(folder)));
        Assert.InRange(bytes, 128 * 1024, long.MaxValue);
    }

    [Fact]
    public async Task DeleteInSubdirectoriesAsync_removes_the_path_in_every_subdirectory_and_nothing_else()
    {
        var first = Path.Combine(_dir, "run-1");
        var second = Path.Combine(_dir, "run-2");
        Directory.CreateDirectory(Path.Combine(first, "extensions"));
        File.WriteAllText(Path.Combine(first, "extensions", "ild.ts"), "old token");
        File.WriteAllText(Path.Combine(first, "models.json"), "{}");
        PlantReadOnlyFolder(Path.Combine(second, "extensions", "ild.ts"));

        Assert.True(await AgentWritableFiles.DeleteInSubdirectoriesAsync(_dir, "extensions/ild.ts", TestContext.Current.CancellationToken));

        Assert.False(Path.Exists(Path.Combine(first, "extensions", "ild.ts")));
        Assert.False(Path.Exists(Path.Combine(second, "extensions", "ild.ts")));
        Assert.True(File.Exists(Path.Combine(first, "models.json")));
    }

    [Fact]
    public async Task DeleteInSubdirectoriesAsync_is_fine_with_a_missing_or_empty_directory()
    {
        Assert.True(await AgentWritableFiles.DeleteInSubdirectoriesAsync(Path.Combine(_dir, "missing"), "extensions/ild.ts", TestContext.Current.CancellationToken));
        Assert.True(await AgentWritableFiles.DeleteInSubdirectoriesAsync(_dir, "extensions/ild.ts", TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriteFileAsync_from_a_stream_that_breaks_off_midway_leaves_nothing_behind(bool cancelled)
    {
        var path = Path.Combine(_dir, "session.jsonl");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var content = new BreakingStream(Encoding.UTF8.GetBytes(new string('x', 512 * 1024)), breakAt: 256 * 1024,
            onBreak: cancelled ? cts.Cancel : (Action?)null);

        await Assert.ThrowsAnyAsync<Exception>(() => AgentWritableFiles.WriteFileAsync(path, content, cts.Token));

        Assert.False(Path.Exists(path));
        Assert.Empty(Directory.GetFileSystemEntries(_dir));
    }

    [Fact]
    public async Task WriteFileAsync_from_a_stream_writes_every_byte()
    {
        var path = Path.Combine(_dir, "session.jsonl");
        var bytes = Enumerable.Range(0, 3 * 256 * 1024).Select(i => (byte)(i * 7)).ToArray();

        await AgentWritableFiles.WriteFileAsync(path, new MemoryStream(bytes), TestContext.Current.CancellationToken);

        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Single(Directory.GetFileSystemEntries(_dir));
    }

    /// <summary>Yields its bytes up to <c>breakAt</c>, then fails as a broken database read or a cancellation would.</summary>
    private sealed class BreakingStream(byte[] bytes, int breakAt, Action? onBreak) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_position >= breakAt)
            {
                if (onBreak is null) throw new IOException("the source broke off");
                onBreak();
                throw new OperationCanceledException();
            }
            var n = Math.Min(buffer.Length, breakAt - _position);
            bytes.AsSpan(_position, n).CopyTo(buffer);
            _position += n;
            return n;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Read(buffer.Span));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => Task.FromResult(Read(buffer.AsSpan(offset, count)));

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A directory at <paramref name="path"/> with a read-only folder inside, as an agent could leave.</summary>
    private static void PlantReadOnlyFolder(string path)
    {
        var locked = Path.Combine(path, "locked");
        Directory.CreateDirectory(locked);
        File.WriteAllText(Path.Combine(locked, "file"), "x");
        if (OperatingSystem.IsLinux())
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    }

#pragma warning disable CA1416 // ILD runs on Linux
    [Fact]
    public async Task WritePrivateFileAsync_leaves_the_file_and_its_folder_to_their_owner_alone()
    {
        var folder = Path.Combine(_dir, "home");
        Directory.CreateDirectory(folder);
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        var path = Path.Combine(folder, "mcp.json");

        await AgentWritableFiles.WritePrivateFileAsync(path, "{}", TestContext.Current.CancellationToken);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(folder));
    }
#pragma warning restore CA1416
}
