using ILD.Core.Services.RunHosts;

namespace ILD.Core.Services.Implementations.Files;

/// <summary>
/// Reads files of a throwaway home that a CLI and its agent wrote: only the names asked for, each never through a link,
/// and only up to a size.
/// </summary>
public static class HomeFiles
{
    /// <returns>
    /// Whether something is at <paramref name="relativePath"/>, and its text; the text is null for a link, a path through
    /// one, what is not a regular file, and a file larger than <paramref name="maxBytes"/>. An empty file has empty text.
    /// </returns>
    public static async Task<(bool Exists, string? Text)> ReadAsync(string home, string relativePath, int maxBytes, CancellationToken ct)
    {
        var path = home;
        foreach (var part in relativePath.Split('/'))
        {
            path = Path.Combine(path, part);
            if (new FileInfo(path).LinkTarget is not null) return (true, null);
        }
        if (await AgentWritableFiles.GetFileLengthAsync(path, ct) is not { } length)
            return (Path.Exists(path), null);
        if (length > maxBytes) return (true, null);
        if (length == 0) return (true, string.Empty);

        string? text = null;
        await AgentWritableFiles.ReadFileRangeAsync(path, 0, length, async content =>
        {
            using var reader = new StreamReader(content);
            text = await reader.ReadToEndAsync(ct);
        }, ct);
        return (true, text);
    }

    public static async Task<HomeSnapshot> SnapshotAsync(
        string home, IReadOnlyList<string> files, IReadOnlyList<string> folders, CancellationToken ct)
    {
        var content = new Dictionary<string, string>(StringComparer.Ordinal);
        var unreadable = new List<string>();
        foreach (var file in files)
        {
            bool exists;
            string? text;
            try { (exists, text) = await ReadAsync(home, file, SettingsReadLimit.MaxBytes, ct); }
            // There and not readable, such as with its permissions taken away: never to be taken for absent.
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { (exists, text) = (true, null); }
            if (text is not null) content[file] = text;
            else if (exists) unreadable.Add(file);
        }

        var entries = new List<string>();
        foreach (var folder in folders)
        {
            var path = Path.Combine(home, folder);
            if (!Directory.Exists(path) || new DirectoryInfo(path).LinkTarget is not null) continue;
            entries.AddRange(Directory.EnumerateFileSystemEntries(path).Select(e => $"{folder}/{Path.GetFileName(e)}"));
        }
        return new HomeSnapshot(content, unreadable, entries);
    }
}
