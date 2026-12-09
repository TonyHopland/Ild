namespace ILD.Core.Services.Implementations.Adapters;

/// <summary>
/// The files in the agent read root that one turn points its CLI at. The turn names each file once, when it writes it;
/// <see cref="CliAgentAdapterBase"/> declares them with every launch of the turn, so a run host that cannot share ILD's
/// disk stages exactly those, and removes the turn's own when it ends.
/// </summary>
public sealed class LaunchFiles
{
    private readonly List<string> _declared = [];
    private readonly List<string> _own = [];

    /// <summary>The files to declare with a launch.</summary>
    public IReadOnlyList<string> Declared => _declared;

    /// <summary>A file written for this turn alone: declared, and deleted when the turn ends. A file that was not written (null) is passed through.</summary>
    public string? Add(string? path)
    {
        if (Keep(path) is not null)
            _own.Add(path!);
        return path;
    }

    /// <summary>A file later turns read too: declared, and left where it is.</summary>
    public string? Keep(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return null;
        _declared.Add(path);
        return path;
    }

    /// <summary>Removes the turn's own files. Best effort: what stays is collected with the run and at startup (<see cref="AgentRunFiles"/>).</summary>
    public void DeleteOwn()
    {
        foreach (var file in _own)
        {
            try { File.Delete(file); } catch { /* best effort */ }
        }
        _own.Clear();
    }
}
