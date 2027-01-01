namespace ILD.Core.Services.Implementations;

/// <summary>
/// The provider sign-in terminals that are open. Each saves a login into ILD's data when it closes, so a
/// restore does not run while one is open.
/// </summary>
public sealed class SignInTerminalHolds
{
    private int _open;

    public bool AnyOpen => Volatile.Read(ref _open) > 0;

    /// <summary>Counts one terminal as open until the result is disposed.</summary>
    public IDisposable Open()
    {
        Interlocked.Increment(ref _open);
        return new Hold(this);
    }

    private sealed class Hold(SignInTerminalHolds holds) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) Interlocked.Decrement(ref holds._open);
        }
    }
}
