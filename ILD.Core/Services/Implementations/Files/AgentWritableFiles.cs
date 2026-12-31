using ILD.Core.Services.RunHosts;
using ILD.Core.Services.RunHosts.Local;
using System.Globalization;

namespace ILD.Core.Services.Implementations.Files;

/// <summary>
/// File operations on paths the agent can write, such as pi's agent and session
/// directories in scratch. Whatever the agent left there — a link, a directory, a
/// read-only folder — is replaced or cleared, never followed, and never makes the
/// operation fail.
/// </summary>
public static class AgentWritableFiles
{
    // Clears whatever is at "$p": a file, a link (unlinked, never followed) or a
    // directory tree, making the agent's own read-only folders writable first.
    private const string Remove =
        """rm -rf -- "$p" 2>/dev/null || { chmod -R u+w -- "$p" 2>/dev/null; rm -rf -- "$p"; }""";

    // Walks the path from the root so that what the agent left never stops a turn:
    // a directory on the way is made writable if it is not, and anything that is
    // still not a writable directory — a planted file, a dangling link, a link to
    // a directory the agent cannot write — is removed, but only where the agent
    // could have planted it, i.e. in a directory it can write. So a link it cannot
    // have made, like the path through $HOME/.claude, is kept on the way; a link at
    // the target itself never is, since it would redirect the whole directory.
    private const string CreateDirectory = """
        target="$1"; set --; d="$target"
        while [ "$d" != / ] && [ "$d" != . ]; do set -- "$d" "$@"; d=$(dirname -- "$d"); done
        for p; do
          if [ "$p" = "$target" ] && [ -L "$p" ]; then
            rm -f -- "$p" || exit 1
            continue
          fi
          if [ -d "$p" ]; then
            [ -w "$p" ] || chmod u+w -- "$p" 2>/dev/null
            { [ -w "$p" ] || [ ! -L "$p" ]; } && continue
          fi
          if [ -L "$p" ] || [ -e "$p" ]; then
            [ -w "$(dirname -- "$p")" ] || continue
            rm -f -- "$p" || exit 1
          fi
        done
        mkdir -p -- "$target"
        """;

    public static Task CreateDirectoryAsync(string path, CancellationToken ct = default)
        => RunCheckedAsync(CreateDirectory, [path], stdin: null, ct);

    private const string LinkEntries = """
        source="$1"; target="$2"; shift 2
        for entry in "$source"/* "$source"/.[!.]* "$source"/..?*; do
          [ -e "$entry" ] || [ -L "$entry" ] || continue
          name=${entry##*/}
          for skipped; do [ "$name" = "$skipped" ] && continue 2; done
          [ -e "$target/$name" ] || [ -L "$target/$name" ] || ln -s -- "$entry" "$target/$name" || exit 1
        done
        """;

    /// <summary>
    /// Make <paramref name="target"/> a directory holding a link to each entry of <paramref name="source"/> but the
    /// <paramref name="skipped"/> ones; what <paramref name="target"/> already has stays.
    /// </summary>
    public static async Task LinkEntriesAsync(string source, string target, IReadOnlyList<string> skipped, CancellationToken ct = default)
    {
        await CreateDirectoryAsync(target, ct);
        await RunCheckedAsync(LinkEntries, [source, target, .. skipped], stdin: null, ct);
    }

    /// <summary>
    /// Replace whatever is at <paramref name="path"/> with a new file holding
    /// <paramref name="content"/>. The file is created exclusively, so it is never
    /// written through a link planted after the old entry was cleared.
    /// </summary>
    public static Task WriteFileAsync(string path, string content, CancellationToken ct = default)
        => RunCheckedAsync($"""p="$1"; {Remove} && set -C && cat > "$p" """, [path], content, ct);

    // A folder of another owner's keeps its mode: the file in it is closed whatever it is.
    private const string OwnerOnlyFolder = """{ chmod go-rwx -- "$(dirname -- "$p")" 2>/dev/null || :; }""";

    /// <summary>
    /// <see cref="WriteFileAsync(string, string, CancellationToken)"/> for a file that holds secrets, in a home made for a
    /// launch: the file and the folder it is in are their owner's alone.
    /// </summary>
    public static Task WritePrivateFileAsync(string path, string content, CancellationToken ct = default)
        => RunCheckedAsync(
            $"""p="$1"; {Remove} && umask 077 && set -C && cat > "$p" && {OwnerOnlyFolder} """, [path], content, ct);

    /// <summary>
    /// <see cref="WriteFileAsync(string, string, CancellationToken)"/> for a file only its owner
    /// can read, and nobody can change: the run's copy of a credential (ADR-0031).
    /// </summary>
    public static Task WriteReadOnlyFileAsync(string path, string content, CancellationToken ct = default)
        => RunCheckedAsync($"""p="$1"; {Remove} && umask 0277 && set -C && cat > "$p" """, [path], content, ct);

    /// <summary>
    /// Replace whatever is at <paramref name="path"/> with a file holding everything
    /// <paramref name="content"/> yields. The bytes go to a new sibling file first, created
    /// exclusively, which is renamed onto the path only once the stream has ended; a stream
    /// that fails or is cancelled midway leaves nothing behind, not even a partial file.
    /// </summary>
    public static async Task WriteFileAsync(string path, Stream content, CancellationToken ct = default)
    {
        var temporary = $"{path}.ild-restore-{Guid.NewGuid():N}";
        try
        {
            using (var process = LocalShell.Start("""set -C && exec cat > "$1" """, [temporary]))
            {
                var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
                try
                {
                    await content.CopyToAsync(process.StandardInput.BaseStream, ct);
                }
                catch (Exception ex)
                {
                    // cat then ends a partial file that is never renamed into place, and goes below.
                    try { process.StandardInput.Close(); } catch (IOException) { }
                    await process.WaitForExitAsync(CancellationToken.None);
                    if (ex is IOException && process.ExitCode != 0)
                        throw new IOException($"'{temporary}': {(await stderr).Trim()} (exit {process.ExitCode})", ex);
                    throw;
                }
                process.StandardInput.Close();
                await process.WaitForExitAsync(ct);
                if (process.ExitCode != 0)
                    throw new IOException($"'{temporary}': {(await stderr).Trim()} (exit {process.ExitCode})");
            }

            await RunCheckedAsync($$"""p="$1"; {{Remove}} && exec mv -fT -- "$2" "$1" """, [path, temporary], stdin: null, ct);
        }
        catch
        {
            await DeleteAsync([temporary], CancellationToken.None);
            throw;
        }
    }

    /// <summary>The length of the regular file at <paramref name="path"/>, or null when there is none; a link is never followed.</summary>
    public static async Task<long?> GetFileLengthAsync(string path, CancellationToken ct = default)
    {
        var result = await RunAsync("""[ -f "$1" ] && [ ! -L "$1" ] || exit 3; exec wc -c < "$1" """, [path], stdin: null, ct);
        if (result.ExitCode == 3) return null;
        if (result.ExitCode != 0 || !long.TryParse(result.Stdout.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var length))
            throw new IOException($"'{path}': {result.Stderr.Trim()} (exit {result.ExitCode})");
        return length;
    }

    /// <summary>When the regular file at <paramref name="path"/> was last written, in nanoseconds since 1970; null when there is none. A link is never followed.</summary>
    public static async Task<long?> GetFileModifiedAsync(string path, CancellationToken ct = default)
    {
        // The second form is BSD's stat, as on macOS.
        var result = await RunAsync("""[ -f "$1" ] && [ ! -L "$1" ] || exit 3; stat -c %.9Y -- "$1" 2>/dev/null || stat -f %Fm -- "$1" """, [path], stdin: null, ct);
        if (result.ExitCode == 3) return null;
        return result.ExitCode == 0 && ParseModified(result.Stdout) is { } modified
            ? modified
            : throw new IOException($"'{path}': {result.Stderr.Trim()} (exit {result.ExitCode})");
    }

    /// <summary>What <c>stat</c> prints as seconds with nine decimals, in nanoseconds: the decimal mark is the locale's.</summary>
    internal static long? ParseModified(string seconds)
        => long.TryParse(string.Concat(seconds.Where(char.IsAsciiDigit)), NumberStyles.None, CultureInfo.InvariantCulture, out var nanoseconds)
            ? nanoseconds
            : null;

    /// <summary>
    /// Hand <paramref name="consume"/> a stream of exactly <paramref name="count"/> bytes of the
    /// regular file at <paramref name="path"/>, starting at <paramref name="offset"/>. A link is
    /// never read through. The stream throws if the file is gone or ends before the range does,
    /// so a consumer that reads it to the end never takes a short read for the whole range.
    /// </summary>
    public static async Task ReadFileRangeAsync(string path, long offset, long count, Func<Stream, Task> consume, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        using var process = LocalShell.Start(
            """[ -f "$1" ] && [ ! -L "$1" ] || exit 3; tail -c "+$2" -- "$1" | head -c "$3" """,
            [path, (offset + 1).ToString(CultureInfo.InvariantCulture), count.ToString(CultureInfo.InvariantCulture)]);
        process.StandardInput.Close();
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
        // Ends a read that hangs: its pipe closes with the processes.
        await using var stopping = ct.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
        });
        var range = new ExactLengthStream(process.StandardOutput.BaseStream, count, path);
        try
        {
            await consume(range);
        }
        catch (IOException ex) when (range.EndedEarly)
        {
            ct.ThrowIfCancellationRequested();
            // Say why tail or head stopped, when one of them failed rather than the file being gone or short.
            await process.WaitForExitAsync(CancellationToken.None);
            if (process.ExitCode is not (0 or 3))
                throw new IOException($"'{path}': {(await stderr).Trim()} (exit {process.ExitCode})", ex);
            throw;
        }
        finally
        {
            // A consumer that stopped early leaves head writing to a pipe nobody reads;
            // closing it ends head and tail without having to signal them.
            process.StandardOutput.Dispose();
            await process.WaitForExitAsync(CancellationToken.None);
            await stderr;
        }
    }

    /// <summary>Whether a regular file, not a link, is at <paramref name="path"/>.</summary>
    public static async Task<bool> FileExistsAsync(string path, CancellationToken ct = default)
        => (await RunAsync("""[ -f "$1" ] && [ ! -L "$1" ]""", [path], stdin: null, ct)).ExitCode == 0;

    /// <summary>
    /// Every regular file below <paramref name="directory"/> whose name matches
    /// <paramref name="namePattern"/>, with its first line. Links are not followed.
    /// </summary>
    public static async Task<IReadOnlyList<(string Path, string FirstLine)>> ListFilesAsync(
        string directory, string namePattern, CancellationToken ct = default)
    {
        const string script =
            """find "$1" -type f -name "$2" -exec sh -c 'for f; do printf "%s\0" "$f"; head -n 1 -- "$f" | tr -d "\000"; printf "\0"; done' sh {} + 2>/dev/null; exit 0""";
        var result = await RunAsync(script, [directory, namePattern], stdin: null, ct);

        var fields = result.Stdout.Split('\0');
        var files = new List<(string, string)>();
        for (var i = 0; i + 1 < fields.Length; i += 2)
            files.Add((fields[i], fields[i + 1].TrimEnd('\n', '\r')));
        return files;
    }

    /// <summary>
    /// Whether nothing at all is at <paramref name="path"/>, or an empty directory
    /// that is not a link. A link, a file or anything unreadable answers false.
    /// </summary>
    public static async Task<bool> IsMissingOrEmptyDirectoryAsync(string path, CancellationToken ct = default)
    {
        const string script =
            """p="$1"; [ -L "$p" ] && exit 1; [ -e "$p" ] || exit 0; [ -d "$p" ] && [ -r "$p" ] || exit 1; [ -z "$(ls -A -- "$p")" ]""";
        return (await RunAsync(script, [path], stdin: null, ct)).ExitCode == 0;
    }

    /// <summary>
    /// The names of the directories directly below <paramref name="directory"/>,
    /// leaving out links and names starting with '.'; none when it is not there.
    /// </summary>
    public static async Task<IReadOnlyList<string>> ListDirectoriesAsync(string directory, CancellationToken ct = default)
    {
        const string script =
            """for d in "$1"/*/; do d="${d%/}"; [ -d "$d" ] && [ ! -L "$d" ] && printf '%s\0' "${d##*/}"; done; exit 0""";
        var result = await RunAsync(script, [directory], stdin: null, ct);
        return result.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>
    /// Delete each of <paramref name="paths"/>, whatever it is. Never throws for
    /// what it finds there; returns whether every path is gone.
    /// </summary>
    public static async Task<bool> DeleteAsync(IEnumerable<string> paths, CancellationToken ct = default)
    {
        var arguments = paths.ToList();
        if (arguments.Count == 0) return true;

        var result = await RunAsync($$"""status=0; for p; do { {{Remove}}; } || status=1; done; exit $status""", arguments, stdin: null, ct);
        return result.ExitCode == 0;
    }

    /// <summary>
    /// <see cref="DeleteAsync"/>, also answering how many bytes of disk the paths
    /// that were removed took up. A path that is not there counts nothing.
    /// </summary>
    public static async Task<(bool AllGone, long BytesFreed)> DeleteMeasuredAsync(IEnumerable<string> paths, CancellationToken ct = default)
    {
        var arguments = paths.ToList();
        if (arguments.Count == 0) return (true, 0);

        var result = await RunAsync(
            $$"""
            status=0; total=0
            for p; do
              [ -e "$p" ] || [ -L "$p" ] || continue
              k=$(du -sk -- "$p" 2>/dev/null)
              k=${k%%[!0-9]*}
              if { {{Remove}}; }; then total=$((total + ${k:-0})); else status=1; fi
            done
            echo "$total"; exit $status
            """,
            arguments, stdin: null, ct);
        long.TryParse(result.Stdout.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var kibibytes);
        return (result.ExitCode == 0, kibibytes * 1024);
    }

    /// <summary>
    /// For every directory directly below <paramref name="directory"/>, not a link,
    /// with at least one <c>*.jsonl</c> file and nothing in it modified within the
    /// last <paramref name="quietMinutes"/> minutes: its name and every distinct
    /// <c>"cwd"</c> string those files record, still JSON-encoded.
    /// </summary>
    public static async Task<IReadOnlyList<(string Name, IReadOnlyList<string> Cwds)>> ListQuietTranscriptFoldersAsync(
        string directory, int quietMinutes, CancellationToken ct = default)
    {
        const string script = """
            root=$1; minutes=$2
            for d in "$root"/*/; do
              d=${d%/}
              [ -d "$d" ] && [ ! -L "$d" ] || continue
              [ -n "$(find "$d" -mmin "-$minutes" 2>/dev/null | head -n 1)" ] && continue
              set -- "$d"/*.jsonl
              [ -f "$1" ] || continue
              printf 'D%s\0' "${d##*/}"
              grep -ohE '"cwd": *"([^"\\]|\\.)*"' -- "$@" 2>/dev/null | sort -u | while IFS= read -r c; do printf 'C%s\0' "$c"; done
            done
            exit 0
            """;
        var result = await RunAsync(script, [directory, quietMinutes.ToString(CultureInfo.InvariantCulture)], stdin: null, ct);

        var folders = new List<(string, IReadOnlyList<string>)>();
        List<string>? cwds = null;
        foreach (var record in result.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (record[0] == 'D')
                folders.Add((record[1..], cwds = []));
            else if (record[0] == 'C' && cwds is not null)
                cwds.Add(record[1..]);
        }
        return folders;
    }

    /// <summary>
    /// Whether anything is at <paramref name="path"/>: a file, a directory, or a
    /// link, dangling or not. The entry is never followed, so a link the agent
    /// planted counts as something that is there, not as whatever it points at.
    /// </summary>
    public static bool EntryExists(string path)
        => File.Exists(path) || Directory.Exists(path) || new FileInfo(path).LinkTarget is not null;

    /// <summary>
    /// Delete <paramref name="relativePath"/> inside every directory directly below
    /// <paramref name="directory"/>, whatever it is. A symlinked entry is skipped
    /// rather than descended into, so nothing is built onto a path that leads out.
    /// Never throws for what it finds there; returns whether every one is gone.
    /// </summary>
    public static async Task<bool> DeleteInSubdirectoriesAsync(string directory, string relativePath, CancellationToken ct = default)
    {
        var result = await RunAsync(
            $$"""status=0; for d in "$1"/*/; do [ -L "${d%/}" ] && continue; p="$d$2"; { {{Remove}}; } || status=1; done; exit $status""",
            [directory, relativePath.TrimStart('/')],
            stdin: null,
            ct);
        return result.ExitCode == 0;
    }

    private static async Task RunCheckedAsync(string script, IReadOnlyList<string> arguments, string? stdin, CancellationToken ct)
    {
        var result = await RunAsync(script, arguments, stdin, ct);
        if (result.ExitCode != 0)
            throw new IOException($"'{arguments[0]}': {result.Stderr.Trim()} (exit {result.ExitCode})");
    }

    private static async Task<AgentProcessResult> RunAsync(
        string script, IReadOnlyList<string> arguments, string? stdin, CancellationToken ct)
    {
        using var process = new LocalRunProcess(
            LocalShell.Start(script, arguments),
            mark: null,
            static _ => { });
        return await AgentProcess.RunAsync(process, stdin, ct);
    }

    /// <summary>Exactly <c>length</c> bytes of a stream, failing if it ends sooner.</summary>
    private sealed class ExactLengthStream(Stream inner, long length, string path) : Stream
    {
        private long _read;

        public bool EndedEarly { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _read; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_read == length || buffer.IsEmpty) return 0;
            return Took(inner.Read(buffer[..(int)Math.Min(buffer.Length, length - _read)]));
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_read == length || buffer.IsEmpty) return 0;
            return Took(await inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, length - _read)], cancellationToken));
        }

        private int Took(int read)
        {
            if (read == 0)
            {
                EndedEarly = true;
                throw new IOException($"'{path}' ended {length - _read} byte(s) before the range read from it, or is gone.");
            }
            _read += read;
            return read;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
