using System.Reflection;

namespace ILD.Tests;

/// <summary>
/// Runs the calls of a test double one at a time. <see cref="FakeWorkItemServerClient"/> shares a single
/// DbContext, which a real server gives each request; a test that waits on the API while it changes a work item
/// would otherwise use that context twice at once.
/// </summary>
public class SerializedCalls<T> : DispatchProxy where T : class
{
    private T _target = null!;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public static T Wrap(T target)
    {
        var proxy = Create<T, SerializedCalls<T>>();
        ((SerializedCalls<T>)(object)proxy)._target = target;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method is null)
            return null;
        if (method.ReturnType == typeof(Task))
            return RunAsync(method, args);
        if (method.ReturnType.IsGenericType && method.ReturnType.GetGenericTypeDefinition() == typeof(Task<>))
            return typeof(SerializedCalls<T>).GetMethod(nameof(RunAsyncOf), BindingFlags.NonPublic | BindingFlags.Instance)!
                .MakeGenericMethod(method.ReturnType.GetGenericArguments()[0])
                .Invoke(this, [method, args]);
        _gate.Wait();
        try { return Call(method, args); }
        finally { _gate.Release(); }
    }

    private async Task RunAsync(MethodInfo method, object?[]? args)
    {
        await _gate.WaitAsync();
        try { await (Task)Call(method, args)!; }
        finally { _gate.Release(); }
    }

    private async Task<TResult> RunAsyncOf<TResult>(MethodInfo method, object?[]? args)
    {
        await _gate.WaitAsync();
        try { return await (Task<TResult>)Call(method, args)!; }
        finally { _gate.Release(); }
    }

    private object? Call(MethodInfo method, object?[]? args)
    {
        try { return method.Invoke(_target, args); }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }
}
