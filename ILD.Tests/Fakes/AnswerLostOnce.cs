using System.Reflection;
using ILD.Core.Services.Remote;

namespace ILD.Tests.Fakes;

/// <summary>
/// Lets the first call of one WorkItem server client method through to the server and then loses its answer, as a client
/// timeout would. Every other call goes through unchanged.
/// </summary>
public class AnswerLostOnce : DispatchProxy
{
    private IWorkItemServerClient _inner = null!;
    private string _method = string.Empty;
    private bool _lost;

    public static IWorkItemServerClient Around(IWorkItemServerClient inner, string method)
    {
        var proxy = Create<IWorkItemServerClient, AnswerLostOnce>();
        var lost = (AnswerLostOnce)(object)proxy;
        lost._inner = inner;
        lost._method = method;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var result = targetMethod!.Invoke(_inner, args);
        if (targetMethod.Name != _method || _lost)
            return result;
        _lost = true;
        return LoseAnswer((dynamic)result!);
    }

    private static async Task<T> LoseAnswer<T>(Task<T> call)
    {
        await call;
        throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout");
    }
}
