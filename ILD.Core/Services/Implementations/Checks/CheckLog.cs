using System.Text;
using ILD.Core.Services.RunHosts.Local;

namespace ILD.Core.Services.Implementations.Checks;

/// <summary>Where a run's check logs live: outside the worktree, in ILD's private directory, so the agent cannot edit them.</summary>
internal static class CheckLogFiles
{
    public static string CreateDirectory(Guid runId) => AgentIsolation.CreatePrivateDirectory("checks", runId.ToString("N"));

    /// <summary>Where the log is, without making its directory: reading a log never creates one.</summary>
    public static string PathOf(Guid runId, Guid executionId) => Path.Combine(AgentIsolation.PrivateRoot, "checks", runId.ToString("N"), $"{executionId:N}.log");

    /// <summary>Removes every log of the run; the logs go with the run.</summary>
    public static void DeleteForRun(Guid runId)
    {
        try { Directory.Delete(Path.GetDirectoryName(PathOf(runId, Guid.Empty))!, recursive: true); }
        catch (DirectoryNotFoundException) { }
    }

    public static void Delete(Guid runId, Guid executionId)
    {
        try { File.Delete(PathOf(runId, executionId)); }
        catch (IOException) { }
    }
}

/// <summary>
/// The log of one execution, written as the check prints. The file holds the first <c>headChars</c> characters; what
/// follows is kept in memory as the last <c>tailChars</c>, and when the execution ends the tail is appended behind a
/// marker saying how much was left out. <see cref="Snapshot"/> reads the same text while the execution runs.
/// </summary>
internal sealed class CheckLog : IDisposable
{
    public const int DefaultHeadChars = 1024 * 1024;
    public const int DefaultTailChars = 1024 * 1024;

    private readonly object _gate = new();
    private readonly string _path;
    private readonly int _headChars;
    private readonly FileStream _file;
    private readonly char[] _tail;
    private int _written;
    private int _tailStart;
    private int _tailCount;
    private long _omitted;
    private bool _completed;

    public CheckLog(string path, int headChars = DefaultHeadChars, int tailChars = DefaultTailChars)
    {
        _path = path;
        _headChars = headChars;
        _tail = new char[tailChars];
        _file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
    }

    public void Append(string text)
    {
        lock (_gate)
        {
            if (_completed || text.Length == 0) return;
            var toHead = Math.Min(text.Length, _headChars - _written);
            if (toHead > 0)
            {
                _file.Write(Encoding.UTF8.GetBytes(text[..toHead]));
                _file.Flush();
                _written += toHead;
                text = text[toHead..];
            }
            if (text.Length > 0) AppendToTail(text);
        }
    }

    private void AppendToTail(string text)
    {
        var capacity = _tail.Length;
        if (text.Length >= capacity)
        {
            _omitted += _tailCount + (text.Length - capacity);
            text.CopyTo(text.Length - capacity, _tail, 0, capacity);
            _tailStart = 0;
            _tailCount = capacity;
            return;
        }
        var overflow = Math.Max(0, _tailCount + text.Length - capacity);
        _omitted += overflow;
        _tailStart = (_tailStart + overflow) % capacity;
        _tailCount -= overflow;
        for (var i = 0; i < text.Length; i++)
            _tail[(_tailStart + _tailCount + i) % capacity] = text[i];
        _tailCount += text.Length;
    }

    private string TailText()
    {
        var text = new StringBuilder(_tailCount + 64);
        if (_omitted > 0) text.Append($"\n[… {_omitted} characters omitted …]\n");
        for (var i = 0; i < _tailCount; i++) text.Append(_tail[(_tailStart + i) % _tail.Length]);
        return text.ToString();
    }

    /// <summary>The log as it stands: the head from the file, then the tail, which with <paramref name="headOnly"/> is left out while the log is still written.</summary>
    public string Snapshot(bool headOnly = false)
    {
        lock (_gate)
        {
            using var read = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(read, Encoding.UTF8);
            return _completed || headOnly ? reader.ReadToEnd() : reader.ReadToEnd() + TailText();
        }
    }

    /// <summary>Writes the tail behind the head; the file then holds the whole log.</summary>
    public void Complete()
    {
        lock (_gate)
        {
            if (_completed) return;
            _completed = true;
            _file.Write(Encoding.UTF8.GetBytes(TailText()));
            _file.Flush();
        }
    }

    public void Dispose()
    {
        Complete();
        _file.Dispose();
    }
}
