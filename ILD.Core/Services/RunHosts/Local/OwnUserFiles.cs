using ILD.Core.Services.Implementations.Files;

namespace ILD.Core.Services.RunHosts.Local;

/// <summary>
/// Writes to the files of the user ILD runs as, such as their CLI settings. The opposite of <see cref="AgentWritableFiles"/>:
/// a link there is the user's own, so it is followed and stays a link.
/// </summary>
public static class OwnUserFiles
{
    /// <summary>The content of the file at <paramref name="path"/>, or null when there is none.</summary>
    public static async Task<string?> ReadAsync(string path, CancellationToken ct = default)
        => File.Exists(path) ? await File.ReadAllTextAsync(path, ct) : null;

    /// <summary>
    /// Makes the folder a new file at <paramref name="path"/> goes in, through the user's links. Throws an
    /// <see cref="IOException"/>, with nothing removed, where only replacing what is there would make room.
    /// </summary>
    public static void MakeRoomFor(string path)
    {
        if (new FileInfo(path).LinkTarget is not null)
            throw new IOException($"{path} is a link, which writing the file there would replace");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new IOException(ex.Message, ex);
        }
    }

    /// <summary>
    /// Puts <paramref name="content"/> in the file at <paramref name="path"/>. The new content is written beside the file and renamed
    /// over it, so a write that fails leaves the old file whole. The file keeps its mode; a new one is only the user's to read.
    /// </summary>
    public static async Task ReplaceAsync(string path, string content, CancellationToken ct = default)
    {
        // Folder by folder, as a relative link in a linked folder counts from where that folder really is.
        var target = LocalWorktrees.ResolveLinks(Path.GetFullPath(path))
            ?? throw new IOException($"{path} is a chain of links too long to follow");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);

        var temporary = $"{target}.ild-{Guid.NewGuid():N}";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var stream = new FileStream(temporary, options))
            {
                await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(content), ct);
                stream.Flush(flushToDisk: true);
            }
            if (!OperatingSystem.IsWindows() && File.Exists(target))
                File.SetUnixFileMode(temporary, File.GetUnixFileMode(target));
            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
