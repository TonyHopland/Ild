using System.Text;
using ILD.Core.Services.RunHosts;
using ILD.Core.Services.RunHosts.Isolated;
using ILD.Core.Services.RunHosts.Local;
using ILD.Core.Services.RunHosts.Tools;

namespace ILD.Tests.Fakes;

/// <summary>
/// The isolated run host on an engine that has no pod or container behind it: every run exists, a command is an
/// <see cref="InMemoryExec"/> that <see cref="OnExec"/> answers, and what the engine was asked is kept in lists. For what the
/// host does whichever engine holds its runs; what an engine does is tested against that engine's own fake.
/// </summary>
internal sealed class InMemoryRunHost() : ExecRunHost(new ProcessRunner(), null), IDirectRouteEngine, IChatEngine
{
    public const string ChatName = "chat";
    public const string Address = "10.9.0.7";
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(10);

    private readonly Lock _gate = new();
    private readonly List<InMemoryExec> _execs = [];
    private bool _chatUp;

    /// <summary>What the engine says about the run's pod or container: whether it is there, and why it ended when it has.</summary>
    public bool RunPresent { get; set; } = true;

    public RunTermination? RunEndedBy { get; set; }

    /// <summary>Whether the engine has an environment for a run; a chat is never one.</summary>
    public Func<Guid, bool> HoldsRun { get; set; } = _ => true;

    protected override Task<RunState> ReadRunStateAsync(Guid run, CancellationToken ct) => Task.FromResult(new RunState(RunPresent, RunEndedBy));


    /// <summary>What a command does once it is started. By default it reads its input to the end and exits 0.</summary>
    public Func<InMemoryExec, Task> OnExec { get; set; } = async exec =>
    {
        if (exec.WantsStdin) await exec.ReadStdinToEndAsync();
        await exec.ExitAsync(0);
    };

    /// <summary>What stops a command from starting, when it returns one.</summary>
    public Func<InMemoryExec, Exception?> RefuseExec { get; set; } = _ => null;

    public bool Revives { get; set; }
    public Exception? SignInFailure { get; set; }

    public IReadOnlyList<InMemoryExec> Execs { get { lock (_gate) return _execs.ToList(); } }
    public List<Guid> Revived { get; } = [];
    public HashSet<Guid> Ready { get; } = [];
    public List<Guid> Made { get; } = [];
    public List<Guid> Undone { get; } = [];
    public List<Guid> Removed { get; } = [];
    public List<string> SignInsStarted { get; } = [];
    public List<string> SignInsRemoved { get; } = [];
    public int ChatsMade { get; private set; }
    public int ChatsRemoved { get; private set; }

    public IEnumerable<string> Open => OpenSideEnvironments;

    public string NameOf(Guid run) => RunEnvironmentName(run);

    /// <summary>Whether a command's environment goes in a file its wrapper sources, as on an engine whose exec has no field for it.</summary>
    public bool EnvironmentInAFile { get; init; }

    protected override bool ExecTakesEnvironment => !EnvironmentInAFile;

    /// <summary>The environment the last command was started with, as <c>NAME=value</c>, whichever way it travelled.</summary>
    public async Task<IReadOnlyList<string>> LaunchEnvironmentAsync()
    {
        if (!EnvironmentInAFile) return Execs.Last().Env;
        var written = Encoding.UTF8.GetString(await Execs.Last(e => e.Command.Contains(WriteEnvironmentFileScript)).ReadStdinToEndAsync());
        return written.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line["export ".Length..])
            .Select(line => line[..line.IndexOf('=')] + "=" + line[(line.IndexOf('=') + 2)..^1].Replace("'\\''", "'"))
            .ToList();
    }

    protected override Task<IExecStream> OpenExecInAsync(
        string name, IReadOnlyList<string> command, IReadOnlyDictionary<string, string>? environment, bool stdin, bool tty, bool asRoot, CancellationToken ct)
    {
        var exec = new InMemoryExec(name, command, environment, stdin, tty);
        lock (_gate) _execs.Add(exec);
        if (RefuseExec(exec) is { } refusal) return Task.FromException<IExecStream>(refusal);
        _ = Task.Run(() => OnExec(exec), CancellationToken.None);
        return Task.FromResult<IExecStream>(exec);
    }

    protected override string RunEnvironmentName(Guid run) => $"run-{run:N}";

    protected override Task<bool> ReviveRunAsync(Guid run, Exception failure, CancellationToken ct)
    {
        if (Revives) Revived.Add(run);
        return Task.FromResult(Revives);
    }

    protected override Task<bool> IsRunReadyAsync(Guid run, CancellationToken ct) => Task.FromResult(Ready.Contains(run));

    protected override Task<Func<Task>> MakeRunAsync(RunEnvironmentRequest request, RunToolEnvironment? tools, CancellationToken ct)
    {
        Made.Add(request.OwnerId);
        return Task.FromResult<Func<Task>>(() =>
        {
            Undone.Add(request.OwnerId);
            return Task.CompletedTask;
        });
    }

    protected override Task RemoveRunAsync(Guid run, CancellationToken ct)
    {
        Removed.Add(run);
        return Task.CompletedTask;
    }

    protected override Task StartSignInAsync(string name, Guid id, RunToolEnvironment? tools, SignInSetup? setup, CancellationToken ct)
    {
        SignInsStarted.Add(name);
        return SignInFailure is { } failure ? Task.FromException(failure) : Task.CompletedTask;
    }

    protected override Task RemoveSignInAsync(string name)
    {
        SignInsRemoved.Add(name);
        return Task.CompletedTask;
    }

    /// <summary>Whether this host keeps chats in its chat container, as a Docker or Kubernetes host does.</summary>
    public bool KeepsChats { get; init; } = true;

    public override bool HostsChats => KeepsChats;
    protected override TimeSpan ChatIdleTimeout => IdleTimeout;
    protected override IChatEngine ChatEngine => this;
    string IChatEngine.Name => ChatName;
    Task<bool> IChatEngine.IsUpAsync(CancellationToken ct) => Task.FromResult(_chatUp);
    Task<bool> IChatEngine.ExistsAsync(CancellationToken ct) => Task.FromResult(_chatUp);

    Task IChatEngine.MakeAsync(CancellationToken ct)
    {
        ChatsMade++;
        _chatUp = true;
        return Task.CompletedTask;
    }

    Task IChatEngine.RemoveAsync(CancellationToken ct)
    {
        ChatsRemoved++;
        _chatUp = false;
        return Task.CompletedTask;
    }

    /// <summary>How many times the engine was asked whether a run has an environment: once per lookup of who holds an id.</summary>
    public int RunLookups { get; private set; }

    protected override Task<bool> RunExistsAsync(ExecOwner owner, CancellationToken ct)
    {
        if (!owner.Chat) RunLookups++;
        return Task.FromResult(owner.Chat ? _chatUp : HoldsRun(owner.Id));
    }
    protected override Task<bool> IsRunningAsync(Guid owner, CancellationToken ct) => Task.FromResult(true);
    protected override Task<string> RunAddressAsync(Guid run, CancellationToken ct) => Task.FromResult(Address);

    public override RunHostKind Kind => RunHostKind.Container;
    public override string LeftoverKind => "in-memory";
    public override TimeSpan SweepInterval => TimeSpan.FromMinutes(1);
    protected override string Noun => "pod";
    /// <summary>The address ILD is known by to the run.</summary>
    public string IldAddress { get; init; } = "http://ild.example:8080";

    protected override string IldUrl => IldAddress;
    protected override int EgressProxyPort => 3128;
    protected override bool UsesToolStore => false;
    protected override string ToolZoneName(RunToolMount zone) => zone.Zone.ToString();
    protected override Task<IReadOnlyList<string>> ActiveToolPathsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([]);
    protected override Task StartToolInstallerAsync(string name, Guid id, ToolInstaller installer, CancellationToken ct) => Task.CompletedTask;
    protected override Task RemoveToolInstallerAsync(string name) => Task.CompletedTask;
    protected override IDirectRouteEngine DirectRouteEngine => this;
    Task IDirectRouteEngine.OpenAsync(ExecOwner owner, CancellationToken ct) => Task.CompletedTask;
    Task IDirectRouteEngine.CloseAsync(ExecOwner owner, CancellationToken ct) => Task.CompletedTask;
    Task<bool> IDirectRouteEngine.HasAsync(ExecOwner owner, CancellationToken ct) => Task.FromResult(false);
    Task<IReadOnlyList<DirectRoute>> IDirectRouteEngine.ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<DirectRoute>>([]);
    // -- Sweep: what the engine finds, and what it is asked to delete ----------------------

    /// <summary>What the engine says it holds; the policy decides which of it is a leftover.</summary>
    public SweepFacts Facts { get; set; } = SweepFacts.None;

    /// <summary>The names the engine takes for open routes when a leftover is given by its location alone.</summary>
    public HashSet<string> OpenRouteNames { get; } = [];

    /// <summary>What the engine is asked to delete, by what it was handed.</summary>
    public List<Guid> RunsDeleted { get; } = [];
    public List<(string Name, bool IsInstaller)> SideEnvironmentsDeleted { get; } = [];
    public List<string> OpenRoutesDeleted { get; } = [];

    /// <summary>What a delete does instead of deleting: an engine failure, or a run whose pod is still there.</summary>
    public bool EngineFails { get; set; }
    public bool RunStays { get; set; }

    /// <summary>The failure of the engine this host survives.</summary>
    public sealed class EngineDownException : Exception;

    protected override Task<SweepFacts> FindLeftoverFactsAsync(CancellationToken ct)
        => EngineFails ? throw new EngineDownException() : Task.FromResult(Facts);

    protected override Task<bool> DeleteRunAsync(Guid run, CancellationToken ct)
    {
        if (EngineFails) throw new EngineDownException();
        if (RunStays) return Task.FromResult(false);
        RunsDeleted.Add(run);
        return Task.FromResult(true);
    }

    protected override Task<bool> DeleteSideEnvironmentAsync(string name, bool isInstaller, CancellationToken ct)
    {
        if (EngineFails) throw new EngineDownException();
        SideEnvironmentsDeleted.Add((name, isInstaller));
        return Task.FromResult(true);
    }

    protected override Task DeleteOpenRouteAsync(string name, CancellationToken ct)
    {
        if (EngineFails) throw new EngineDownException();
        OpenRoutesDeleted.Add(name);
        return Task.CompletedTask;
    }

    protected override bool IsOpenRoute(string location) => OpenRouteNames.Contains(location);
    protected override bool IsEngineFailure(Exception ex) => ex is EngineDownException;
}

/// <summary>One command started on the <see cref="InMemoryRunHost"/>: what it was started with, and the means for a test to answer it.</summary>
internal sealed class InMemoryExec : IExecStream
{
    private readonly ByteChannelStream _stdout = new();
    private readonly ByteChannelStream? _stderr;
    private readonly MemoryStream _stdin = new();
    private readonly TaskCompletionSource _stdinClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<int?> _status = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public InMemoryExec(string name, IReadOnlyList<string> command, IReadOnlyDictionary<string, string>? environment, bool stdin, bool tty)
    {
        Name = name;
        Command = command;
        Env = (environment ?? new Dictionary<string, string>()).Select(e => $"{e.Key}={e.Value}").ToList();
        WantsStdin = stdin;
        Tty = tty;
        _stderr = tty ? null : new ByteChannelStream();
    }

    /// <summary>The pod or container it was started in.</summary>
    public string Name { get; }
    public IReadOnlyList<string> Command { get; }
    public string Joined => string.Join(' ', Command);

    /// <summary>The environment the exec was given, as <c>NAME=value</c>.</summary>
    public IReadOnlyList<string> Env { get; }
    public bool WantsStdin { get; }
    public bool Tty { get; }

    public Stream Stdout => _stdout;
    public Stream? Stderr => _stderr;
    public Task<int?> Status => _status.Task;

    public Task WriteStdinAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        lock (_stdin) _stdin.Write(data.Span);
        return Task.CompletedTask;
    }

    public Task CloseStdinAsync(CancellationToken ct = default)
    {
        _stdinClosed.TrySetResult();
        return Task.CompletedTask;
    }

    /// <summary>The sizes the terminal was resized to, as <c>COLSxROWS</c>.</summary>
    public List<string> Resizes { get; } = [];

    public Task ResizeAsync(int cols, int rows, CancellationToken ct = default)
    {
        lock (Resizes) Resizes.Add($"{cols}x{rows}");
        return Task.CompletedTask;
    }

    /// <summary>What was written to its input so far, as text.</summary>
    public string StdinSoFar()
    {
        lock (_stdin) return Encoding.UTF8.GetString(_stdin.ToArray());
    }

    /// <summary>What was written to its input, once the input was closed or the command was let go.</summary>
    public async Task<byte[]> ReadStdinToEndAsync()
    {
        if (WantsStdin) await _stdinClosed.Task;
        lock (_stdin) return _stdin.ToArray();
    }

    public async Task WriteStdoutAsync(string text) => await _stdout.AppendAsync(Encoding.UTF8.GetBytes(text));

    public async Task WriteStderrAsync(string text)
    {
        if (_stderr is not null) await _stderr.AppendAsync(Encoding.UTF8.GetBytes(text));
    }

    public Task ExitAsync(int code)
    {
        _stdout.Complete();
        _stderr?.Complete();
        _status.TrySetResult(code);
        return Task.CompletedTask;
    }

    /// <summary>Ends the connection with the command still running: its streams end and it has no exit status.</summary>
    public Task DropAsync()
    {
        _stdout.Complete();
        _stderr?.Complete();
        _status.TrySetResult(null);
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _stdinClosed.TrySetResult();
        _stdout.Complete();
        _stderr?.Complete();
        _status.TrySetResult(null);
    }
}
