using System.Net;
using System.Net.Sockets;

namespace ILD.Core.Services.Implementations;

/// <summary>
/// Chooses the ports a preview's services listen on. <paramref name="isPortAvailable"/> is how a port is probed: binding it
/// on loopback unless a test supplies its own. <paramref name="held"/> are the ports of the live throwaway copies, which no
/// preview is given. With <paramref name="inUse"/> the ports are a copy's: none is a suggested one, none is one of those, and
/// each is held until <see cref="Release"/>. The probe alone cannot see a port that is not yet listening, or one a run's
/// container holds.
/// </summary>
internal sealed class PreviewPorts(Func<int, bool>? isPortAvailable = null, HashSet<int>? held = null, Func<IEnumerable<int>>? inUse = null)
{
    // Below the ports the system hands out on its own (32768 and up on Linux, 49152 and up elsewhere) and below
    // Kubernetes' node ports (30000-32767).
    private const int FirstChosenPort = 20_000;
    private const int ChosenPortCount = 10_000;
    private const int ChosenPortTries = 100;

    private readonly Func<int, bool> _isPortAvailable = isPortAvailable ?? IsPortAvailable;
    private readonly HashSet<int> _held = held ?? [];
    private readonly HashSet<int> _mine = [];

    /// <summary>
    /// Allocates every profile service's port: an override where the caller gave one,
    /// otherwise one the preview chooses (<see cref="ChoosePort"/>). Each is probed once.
    /// </summary>
    public Dictionary<string, int> AllocatePorts(PreviewProfileConfig profile, IReadOnlyDictionary<string, int>? overrides)
    {
        lock (_held)
        {
            var ports = Allocate(profile, overrides, [.. _held, .. inUse?.Invoke() ?? []]);
            if (inUse is not null)
            {
                _held.UnionWith(ports.Values);
                _mine.UnionWith(ports.Values);
            }
            return ports;
        }
    }

    /// <summary>Lets go of every port this one holds, those of a start that failed included.</summary>
    public void Release()
    {
        lock (_held)
        {
            _held.ExceptWith(_mine);
            _mine.Clear();
        }
    }

    private Dictionary<string, int> Allocate(PreviewProfileConfig profile, IReadOnlyDictionary<string, int>? overrides, HashSet<int> reservedPorts)
    {
        var ports = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        if (overrides != null)
        {
            foreach (var (alias, port) in overrides)
            {
                if (port <= 0)
                    throw new InvalidOperationException($"Preview port override for alias '{alias}' must be greater than zero.");
                if (!reservedPorts.Add(port))
                    throw new InvalidOperationException($"Preview port override '{port}' is assigned more than once.");
            }
        }

        foreach (var service in profile.Services)
        {
            if (ports.ContainsKey(service.Port))
                continue;

            if (overrides != null && overrides.TryGetValue(service.Port, out var overriddenPort))
            {
                ports[service.Port] = ClaimRequestedPort(service.Port, overriddenPort);
                continue;
            }

            var port = ChoosePort(service, reservedPorts);
            ports[service.Port] = port;
            reservedPorts.Add(port);
        }

        return ports;
    }

    /// <summary>
    /// A port the caller asked for by name, refused when something already holds it.
    /// </summary>
    private int ClaimRequestedPort(string alias, int port)
    {
        if (!_isPortAvailable(port))
            throw new InvalidOperationException($"Preview port '{port}' for alias '{alias}' is already in use.");
        return port;
    }

    /// <summary>
    /// A port the preview chooses for a service: its suggested port when that is free
    /// and not <paramref name="reserved"/>, otherwise a free one. The probe that chose it
    /// is the only one: once released, any socket on the host may be handed the port, so
    /// probing it again can only fail the start over a port that was free when chosen.
    /// </summary>
    private int ChoosePort(PreviewServiceConfig service, ISet<int> reserved)
    {
        var suggested = inUse is null ? service.SuggestedPort : null;
        return suggested is > 0 && !reserved.Contains(suggested.Value) && _isPortAvailable(suggested.Value)
            ? suggested.Value
            : FindFreePort(reserved, _isPortAvailable);
    }

    private static bool IsPortAvailable(int port)
    {
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    /// <summary>
    /// A free port to bind later, not one of <paramref name="reservedPorts"/>. It is taken from below the range
    /// the system hands out on its own: a port from that range, released now, can be given to any other socket
    /// before the service binds it. Only when a number of tries find none free does the system choose.
    /// </summary>
    internal static int FindFreePort(ISet<int>? reservedPorts = null, Func<int, bool>? isPortAvailable = null)
    {
        var available = isPortAvailable ?? IsPortAvailable;
        for (var attempt = 0; attempt < ChosenPortTries; attempt++)
        {
            var port = Random.Shared.Next(FirstChosenPort, FirstChosenPort + ChosenPortCount);
            if (reservedPorts?.Contains(port) != true && available(port))
                return port;
        }

        return FindSystemPort(reservedPorts);
    }

    private static int FindSystemPort(ISet<int>? reservedPorts)
    {
        while (true)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                if (reservedPorts == null || !reservedPorts.Contains(port))
                    return port;
            }
            finally
            {
                listener.Stop();
            }
        }
    }

    /// <summary>
    /// Allocates a port for a single service whose alias is not already reserved on a
    /// running runtime — the case where a service was added to the config after the
    /// runtime was created. Honours an explicit override, otherwise prefers the
    /// service's suggested port and falls back to a free one.
    /// </summary>
    public void EnsureServicePortAllocated(PreviewServiceConfig service, Dictionary<string, int> ports, IReadOnlyDictionary<string, int>? overrides)
    {
        if (ports.ContainsKey(service.Port))
            return;

        HashSet<int> reserved;
        lock (_held) reserved = [.. ports.Values, .. _held];
        int port;
        if (overrides != null && overrides.TryGetValue(service.Port, out var overridden))
        {
            if (overridden <= 0)
                throw new InvalidOperationException($"Preview port override for alias '{service.Port}' must be greater than zero.");
            if (reserved.Contains(overridden))
                throw new InvalidOperationException($"Preview port '{overridden}' for alias '{service.Port}' is already in use.");
            port = ClaimRequestedPort(service.Port, overridden);
        }
        else
        {
            port = ChoosePort(service, reserved);
        }

        ports[service.Port] = port;
    }
}
