using System.Reflection;
using System.Runtime.ExceptionServices;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.RunHosts.Local;

namespace ILD.Tests.Fakes;

/// <summary>
/// The local run host, but refusing a range over <see cref="MaxRangeBytes"/> as the isolated one does over its read
/// limit, and failing where a test says so.
/// </summary>
internal class RangeLimitedRunHost : DispatchProxy
{
    public long MaxRangeBytes { get; private set; }

    /// <summary>Whether measuring a file fails.</summary>
    public bool FailLength { get; set; }

    /// <summary>Whether the range at this offset fails to be read.</summary>
    public Func<long, bool> FailRange { get; set; } = _ => false;

    /// <summary>Whether every range comes back a byte short, as a piped read in a container can.</summary>
    public bool ShortRanges { get; set; }

    public List<(string Path, long Offset, long Count)> Ranges { get; } = [];

    public IRunWorkspace Host => (IRunWorkspace)(object)this;

    public static RangeLimitedRunHost Over(long maxRangeBytes)
    {
        var proxy = (RangeLimitedRunHost)(object)Create<IRunWorkspace, RangeLimitedRunHost>();
        proxy.MaxRangeBytes = maxRangeBytes;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.Name == nameof(IRunFiles.GetFileLengthAsync) && FailLength)
            return Task.FromException<long?>(new IOException("the file could not be measured"));
        if (method.Name == nameof(IRunFiles.ReadFileRangeAsync))
            return ReadRangeAsync((string)args![0]!, (long)args[1]!, (long)args[2]!, (Func<Stream, Task>)args[3]!, (CancellationToken)args[4]!);
        try
        {
            return method.Invoke(LocalRunHost.Shared, args);
        }
        catch (TargetInvocationException ex)
        {
            ExceptionDispatchInfo.Throw(ex.InnerException!);
            throw;
        }
    }

    private async Task ReadRangeAsync(string path, long offset, long count, Func<Stream, Task> consume, CancellationToken ct)
    {
        lock (Ranges) Ranges.Add((path, offset, count));
        if (count > MaxRangeBytes) throw new ReadLimitExceededException(MaxRangeBytes);
        if (FailRange(offset)) throw new IOException("the range could not be read");
        if (!ShortRanges)
        {
            await LocalRunHost.Shared.ReadFileRangeAsync(path, offset, count, consume, ct);
            return;
        }
        await LocalRunHost.Shared.ReadFileRangeAsync(path, offset, count - 1, consume, ct);
    }
}
