using System.Reflection;
using ILD.Core.Services.Remote;

namespace ILD.Tests.Fakes;

/// <summary>
/// Lets the first call of one WorkItem server client method through to the server and then loses its answer, as a client
/// timeout would, or with the failure <c>lose</c> makes, such as a proxy's 504. With <c>reaches</c> false the call never
/// gets to the server at all, though it fails the same way. Every other call goes through unchanged.
/// </summary>
public class AnswerLostOnce : DispatchProxy
{
    private IWorkItemServerClient _inner = null!;
    private string _method = string.Empty;
    private Func<Exception> _lose = null!;
    private bool _reaches;
    private bool _lost;

    public static IWorkItemServerClient Around(IWorkItemServerClient inner, string method, Func<Exception>? lose = null, bool reaches = true)
    {
        var proxy = Create<IWorkItemServerClient, AnswerLostOnce>();
        var lost = (AnswerLostOnce)(object)proxy;
        lost._inner = inner;
        lost._method = method;
        lost._lose = lose ?? (() => new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout"));
        lost._reaches = reaches;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod!.Name != _method || _lost)
            return targetMethod.Invoke(_inner, args);
        _lost = true;
        var result = _reaches
            ? targetMethod.Invoke(_inner, args)
            : typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(targetMethod.ReturnType.GetGenericArguments()[0]).Invoke(null, [null]);
        return LoseAnswer((dynamic)result!, _lose);
    }

    private static async Task<T> LoseAnswer<T>(Task<T> call, Func<Exception> lose)
    {
        await call;
        throw lose();
    }
}
