using ILD.Core.Services.RunHosts.Isolated;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using k8s;
using k8s.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ILD.Tests.Fakes;

/// <summary>
/// A Kubernetes API on loopback: the REST objects a run host creates, lists and deletes, their owner-reference garbage
/// collection, and the exec websocket (channel protocol v5) with scripted commands. The real client talks to it.
/// </summary>
internal sealed class FakeKubernetesApi : IAsyncDisposable
{
    public const string Namespace = "runs";

    private readonly object _gate = new();
    private readonly WebApplication _app;
    private readonly Dictionary<(string Ns, string Kind, string Name), object> _objects = new();
    private int _podReadsBeforeReady;

    private FakeKubernetesApi(WebApplication app, bool offerV5)
    {
        _app = app;
        _offerV5 = offerV5;
    }

    private readonly bool _offerV5;

    public string Address { get; private set; } = string.Empty;

    /// <summary>Every create, as <c>kind/name</c>, in order.</summary>
    public List<string> Created { get; } = [];

    /// <summary>Every delete a client asked for, as <c>kind/name</c>, in order; the garbage collection that follows is not in it.</summary>
    public List<string> Deleted { get; } = [];

    /// <summary>Every patch a client made, as <c>kind/name</c>.</summary>
    public List<string> Patched { get; } = [];

    /// <summary>The pod's volume is gone: its next start finds no checkout and clones again.</summary>
    public void ForgetCheckout(string pod) { lock (_gate) { _checkedOut.Remove(pod); _preparing.Remove(pod); } }

    private readonly List<FakeExec> _execs = [];

    /// <summary>The commands started so far; a copy, since a command may start while a test reads them.</summary>
    public IReadOnlyList<FakeExec> Execs { get { lock (_gate) return _execs.ToList(); } }

    public void ClearExecs() { lock (_gate) _execs.Clear(); }

    /// <summary>The environment files commands were given, by path in the pod: <c>export NAME='value'</c> lines.</summary>
    public Dictionary<string, string> EnvironmentFiles { get; } = [];

    /// <summary>
    /// The environment <paramref name="command"/> starts with, as <c>NAME=value</c>: the lines of the file its wrapper sources (the third
    /// argument after the script, see <c>ExecRunHost</c>'s wrapper), or none for a command that has no such file.
    /// </summary>
    public IReadOnlyList<string> EnvironmentOf(FakeExec command)
    {
        var file = command.Command.Count > 6 ? command.Command[6] : "";
        string text;
        lock (_gate) text = EnvironmentFiles.GetValueOrDefault(file) ?? "";
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line["export ".Length..])
            .Select(line => line[..line.IndexOf('=')] + "=" + line[(line.IndexOf('=') + 2)..^1].Replace("'\\''", "'"))
            .ToList();
    }

    /// <summary>Awaited, with "kind/name", before a delete is carried out; a test holds one back with it.</summary>
    public Func<string, Task>? BeforeDelete { get; set; }

    /// <summary>What a command does; every command ends at once with code 0 until this is set.</summary>
    public Func<FakeExec, Task> OnExec { get; set; } = exec => exec.ExitAsync(0);

    /// <summary>Awaited once the client has its websocket, before the command runs; a test holds it to stand for a server slow to go on.</summary>
    public Func<Task> AfterHandshake { get; set; } = () => Task.CompletedTask;

    private readonly HashSet<string> _checkedOut = [];

    private readonly HashSet<string> _preparing = [];

    public List<V1StorageClass> StorageClasses { get; } = [];

    /// <summary>How many times a pod reads as Pending before it is Running.</summary>
    public int PodReadsBeforeReady { get => _podReadsBeforeReady; set => _podReadsBeforeReady = value; }

    public string PodIp { get; set; } = "10.42.0.7";

    public IKubernetes Client() => new k8s.Kubernetes(new KubernetesClientConfiguration { Host = Address });

    /// <param name="offerV5">False for a cluster that does not speak the v5 channel protocol: the exec is accepted with none.</param>
    public static async Task<FakeKubernetesApi> StartAsync(bool offerV5 = true)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var api = new FakeKubernetesApi(app, offerV5);
        api.Map(app);
        await app.StartAsync();
        api.Address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return api;
    }

    public T? Get<T>(string kind, string name, string ns = Namespace) where T : class
    {
        lock (_gate) return _objects.TryGetValue((ns, kind, name), out var o) ? o as T : null;
    }

    public IReadOnlyList<string> Names(string kind, string ns = Namespace)
    {
        lock (_gate) return _objects.Keys.Where(k => k.Kind == kind && k.Ns == ns).Select(k => k.Name).OrderBy(n => n).ToList();
    }

    /// <summary>Puts an object of a run in the cluster as if a run host had made it.</summary>
    public void Seed(string kind, string name, string instance, Guid run, string? managedBy = "ild", string? podPhase = null, string ns = Namespace)
    {
        var meta = new V1ObjectMeta
        {
            Name = name,
            NamespaceProperty = ns,
            Labels = new Dictionary<string, string>
            {
                ["app.kubernetes.io/managed-by"] = managedBy ?? "other",
                ["ild/instance"] = instance,
                ["ild/run"] = run.ToString("N"),
            },
        };
        lock (_gate)
        {
            _objects[(ns, kind, name)] = kind switch
            {
                "configmaps" => new V1ConfigMap { Metadata = meta },
                "pods" => new V1Pod { Metadata = meta, Status = podPhase is null ? null : new V1PodStatus { Phase = podPhase } },
                "persistentvolumeclaims" => new V1PersistentVolumeClaim { Metadata = meta },
                _ => new V1NetworkPolicy { Metadata = meta },
            };
        }
    }

    /// <summary>Puts a toolchain installer pod (or its NetworkPolicy) of an instance in the cluster, as if a host had made it and then crashed.</summary>
    public void SeedTools(string name, string instance, string kind = "pods")
    {
        lock (_gate)
        {
            var meta = new V1ObjectMeta
            {
                Name = name,
                NamespaceProperty = Namespace,
                Labels = new Dictionary<string, string>
                {
                    ["app.kubernetes.io/managed-by"] = "ild",
                    ["ild/instance"] = instance,
                    ["ild/role"] = "tools",
                },
            };
            _objects[(Namespace, kind, name)] = kind == "pods" ? new V1Pod { Metadata = meta } : new V1NetworkPolicy { Metadata = meta };
        }
    }

    /// <summary>Puts a sign-in pod (or its NetworkPolicy) of an instance in the cluster, as if a host had made it and then crashed.</summary>
    public void SeedSignIn(string name, string instance, string kind = "pods")
    {
        lock (_gate)
        {
            var meta = new V1ObjectMeta
            {
                Name = name,
                NamespaceProperty = Namespace,
                Labels = new Dictionary<string, string>
                {
                    ["app.kubernetes.io/managed-by"] = "ild",
                    ["ild/instance"] = instance,
                    ["ild/role"] = "signin",
                },
            };
            _objects[(Namespace, kind, name)] = kind == "pods" ? new V1Pod { Metadata = meta } : new V1NetworkPolicy { Metadata = meta };
        }
    }

    /// <summary>Puts a NetworkPolicy with the given spec in the namespace, replacing one of the name.</summary>
    public void SeedPolicy(string name, V1NetworkPolicySpec spec)
    {
        lock (_gate)
            _objects[(Namespace, "networkpolicies", name)] = new V1NetworkPolicy { Metadata = new V1ObjectMeta { Name = name, NamespaceProperty = Namespace }, Spec = spec };
    }

    private void Map(WebApplication app)
    {
        app.Use(async (http, next) =>
        {
            try { await next(http); }
            catch (Exception ex) when (!http.Response.HasStarted)
            {
                http.Response.StatusCode = 500;
                await http.Response.WriteAsync(ex.ToString());
            }
        });
        app.UseWebSockets();
        foreach (var (kind, prefix) in new[]
        {
            ("configmaps", "/api/v1"), ("pods", "/api/v1"), ("persistentvolumeclaims", "/api/v1"),
            ("networkpolicies", "/apis/networking.k8s.io/v1"),
        })
        {
            var root = $"{prefix}/namespaces/{{ns}}/{kind}";
            app.MapPost(root, (Func<HttpContext, Task<IResult>>)(http => Create(http, (string)http.Request.RouteValues["ns"]!, kind)));
            app.MapGet(root, (HttpContext http, string ns) => List(http, ns, kind));
            app.MapGet(root + "/{name}", (string ns, string name) => Read(ns, kind, name));
            app.MapDelete(root + "/{name}", async (HttpContext http, string ns, string name) => await Delete(http, ns, kind, name));
        }
        app.MapMethods("/api/v1/namespaces/{ns}/configmaps/{name}", ["PATCH"], async (HttpContext http, string ns, string name) =>
        {
            using var reader = new StreamReader(http.Request.Body);
            var patch = JsonDocument.Parse(await reader.ReadToEndAsync());
            lock (_gate)
            {
                if (!_objects.TryGetValue((ns, "configmaps", name), out var found)) return Failure(404, "NotFound", $"configmaps \"{name}\" not found");
                var map = (V1ConfigMap)found;
                map.Data ??= new Dictionary<string, string>();
                if (patch.RootElement.TryGetProperty("data", out var data))
                    foreach (var p in data.EnumerateObject()) map.Data[p.Name] = p.Value.GetString()!;
                Patched.Add($"configmaps/{name}");
                return Json(map);
            }
        });
        app.MapGet("/apis/storage.k8s.io/v1/storageclasses", () => Json(new V1StorageClassList { Items = StorageClasses }));
        app.MapGet("/api/v1/namespaces/{ns}/pods/{name}/exec", async (HttpContext http, string ns, string name) => await Exec(http, ns, name));
    }

    private static bool Flag(HttpContext http, string name) => http.Request.Query[name].ToString() is "1" or "true";

    private static IResult Json(object body, int status = 200)
        => Results.Text(KubernetesJson.Serialize(body), "application/json", Encoding.UTF8, status);

    private static IResult Failure(int code, string reason, string message)
        => Results.Text(JsonSerializer.Serialize(new { kind = "Status", apiVersion = "v1", status = "Failure", code, reason, message }), "application/json", Encoding.UTF8, code);

    private async Task<IResult> Create(HttpContext http, string ns, string kind)
    {
        using var reader = new StreamReader(http.Request.Body);
        var body = await reader.ReadToEndAsync();
        object created = kind switch
        {
            "configmaps" => KubernetesJson.Deserialize<V1ConfigMap>(body),
            "pods" => KubernetesJson.Deserialize<V1Pod>(body),
            "persistentvolumeclaims" => KubernetesJson.Deserialize<V1PersistentVolumeClaim>(body),
            _ => KubernetesJson.Deserialize<V1NetworkPolicy>(body),
        };
        var meta = ((IMetadata<V1ObjectMeta>)created).Metadata;
        // As the API: the namespace in the body, when there is one, is the one in the path.
        if (meta.NamespaceProperty is { Length: > 0 } given && given != ns)
            return Failure(400, "BadRequest", $"the namespace of the provided object does not match the namespace sent on the request ({given} != {ns})");
        meta.NamespaceProperty = ns;
        lock (_gate)
        {
            if (_objects.ContainsKey((ns, kind, meta.Name)))
                return Failure(409, "AlreadyExists", $"{kind} \"{meta.Name}\" already exists");
            meta.Uid = Guid.NewGuid().ToString();
            _objects[(ns, kind, meta.Name)] = created;
            Created.Add($"{kind}/{meta.Name}");
        }
        return Json(created, 201);
    }

    private IResult Read(string ns, string kind, string name)
    {
        lock (_gate)
        {
            if (!_objects.TryGetValue((ns, kind, name), out var found))
                return Failure(404, "NotFound", $"{kind} \"{name}\" not found");
            if (found is V1Pod pod && pod.Status is null)
            {
                var ready = _podReadsBeforeReady-- <= 0;
                pod.Status = ready
                    ? new V1PodStatus { Phase = "Running", PodIP = PodIp, ContainerStatuses = [new V1ContainerStatus { Name = "runner", Ready = true, Image = "i", ImageID = "i" }] }
                    : new V1PodStatus { Phase = "Pending", Conditions = [new V1PodCondition { Type = "PodScheduled", Status = "False", Message = "0/3 nodes are available" }] };
                var snapshot = pod.Status;
                if (!ready) pod.Status = null;
                return Json(new V1Pod { Metadata = pod.Metadata, Spec = pod.Spec, Status = snapshot });
            }
            return Json(found);
        }
    }

    /// <summary>When set, listing pods fails with this status.</summary>
    public int? ListPodsStatus { get; set; }

    private IResult List(HttpContext http, string ns, string kind)
    {
        if (kind == "pods" && ListPodsStatus is { } failing) return Failure(failing, "InternalError", "listing failed");
        var selector = http.Request.Query["labelSelector"].ToString()
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .ToList();
        lock (_gate)
        {
            var matching = _objects
                .Where(o => o.Key.Kind == kind && o.Key.Ns == ns)
                .Select(o => o.Value)
                .Where(o => selector.All(s => ((IMetadata<V1ObjectMeta>)o).Metadata.Labels is { } l && l.TryGetValue(s[0], out var v) && v == s[1]))
                .ToList();
            return kind switch
            {
                "configmaps" => Json(new V1ConfigMapList { Items = matching.Cast<V1ConfigMap>().ToList() }),
                "pods" => Json(new V1PodList { Items = matching.Cast<V1Pod>().ToList() }),
                "persistentvolumeclaims" => Json(new V1PersistentVolumeClaimList { Items = matching.Cast<V1PersistentVolumeClaim>().ToList() }),
                _ => Json(new V1NetworkPolicyList { Items = matching.Cast<V1NetworkPolicy>().ToList() }),
            };
        }
    }

    private async Task<IResult> Delete(HttpContext http, string ns, string kind, string name)
    {
        if (BeforeDelete is { } before) await before($"{kind}/{name}");
        using var reader = new StreamReader(http.Request.Body);
        var graceless = (await reader.ReadToEndAsync()).Replace(" ", "").Contains("\"gracePeriodSeconds\":0", StringComparison.Ordinal);
        object removed;
        lock (_gate)
        {
            // A pod that is terminating on a node that never confirms goes only when it is deleted with a grace period of 0.
            if (_objects.TryGetValue((ns, kind, name), out var terminating) && terminating is V1Pod { Metadata.DeletionTimestamp: not null } && !graceless)
            {
                Deleted.Add($"{kind}/{name}");
                return Json(terminating);
            }
            if (!_objects.Remove((ns, kind, name), out removed!))
                return Failure(404, "NotFound", $"{kind} \"{name}\" not found");
            Deleted.Add($"{kind}/{name}");
            // Garbage collection: whatever names the deleted object as its owner goes with it.
            foreach (var key in _objects.Keys.Where(k => k.Ns == ns).ToList())
                if (((IMetadata<V1ObjectMeta>)_objects[key]).Metadata.OwnerReferences?.Any(r => r.Name == name && r.Kind.ToLowerInvariant() + "s" == kind) == true)
                    _objects.Remove(key);
        }
        // The API answers a delete with the object it is deleting, or with a status for the kinds that have none to show.
        return kind is "pods" or "persistentvolumeclaims"
            ? Json(removed)
            : Results.Text("{\"kind\":\"Status\",\"apiVersion\":\"v1\",\"status\":\"Success\"}", "application/json");
    }

    private async Task Exec(HttpContext http, string ns, string pod)
    {
        if (!http.WebSockets.IsWebSocketRequest)
        {
            http.Response.StatusCode = 400;
            return;
        }
        lock (_gate)
        {
            if (!_objects.TryGetValue((ns, "pods", pod), out var found))
            {
                http.Response.StatusCode = 404;
                return;
            }
            // The API refuses a command in a pod that has ended.
            if (((V1Pod)found).Status?.Phase is "Failed" or "Succeeded")
            {
                http.Response.StatusCode = 409;
                return;
            }
        }

        var offered = http.WebSockets.WebSocketRequestedProtocols;
        var protocol = _offerV5 ? offered.FirstOrDefault(p => p == "v5.channel.k8s.io") ?? offered.First() : null;
        // Listed before the handshake: a client holds an open exec from the handshake on, so a test that looks then finds it.
        var exec = new FakeExec(pod, http.Request.Query["command"].Select(c => c!).ToList(), Flag(http, "stdin"), Flag(http, "tty")) { Protocol = protocol ?? string.Empty };
        lock (_gate) _execs.Add(exec);
        try
        {
            exec.Attach(await http.WebSockets.AcceptWebSocketAsync(protocol));
        }
        catch (Exception ex)
        {
            exec.Fail(ex);
            throw;
        }
        await AfterHandshake();
        var receive = exec.ReceiveAsync();
        try
        {
            // A real pod has a checkout once a clone has run in it, and not before.
            if (exec.Command.Any(c => c.Contains("$1/.git", StringComparison.Ordinal)))
                await exec.ExitAsync(_checkedOut.Contains(pod) && !_preparing.Contains(pod) ? 0 : 1);
            // The write of a command's environment file, which a pod keeps: the fake keeps it too, and the command's wrapper "sources" it.
            else if (exec.Command.Contains(ExecRunHost.WriteEnvironmentFileScript))
            {
                var text = Encoding.UTF8.GetString(await exec.ReadStdinToEndAsync());
                lock (_gate) EnvironmentFiles[exec.Command[^1]] = text;
                await exec.ExitAsync(0);
            }
            else
            {
                await OnExec(exec);
                if (exec.LastExitCode == 0 && exec.Command.Any(c => c.Contains("git clone", StringComparison.Ordinal)))
                    lock (_gate) _checkedOut.Add(pod);
                // The preparation marker: marking one that is already there deletes the checkout, as the host's script does.
                if (exec.LastExitCode == 0 && exec.Command.Any(c => c.EndsWith("/" + RunPaths.PreparingMarker, StringComparison.Ordinal)))
                    lock (_gate)
                    {
                        if (exec.Command.Any(c => c.StartsWith("rm -f", StringComparison.Ordinal))) _preparing.Remove(pod);
                        else if (!_preparing.Add(pod)) _checkedOut.Remove(pod);
                    }
            }
        }
        finally
        {
            await exec.CloseAsync();
            await receive;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

/// <summary>One command exec'd in a fake pod, from the pod's side of the websocket.</summary>
internal sealed class FakeExec(string pod, IReadOnlyList<string> command, bool wantsStdin, bool tty)
{
    private readonly TaskCompletionSource<WebSocket> _socket = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal void Attach(WebSocket socket) => _socket.SetResult(socket);

    internal void Fail(Exception handshake) => _socket.SetException(handshake);

    private readonly MemoryStream _stdin = new();
    private readonly TaskCompletionSource _stdinClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _send = new(1, 1);

    public string Pod { get; } = pod;
    public IReadOnlyList<string> Command { get; } = command;
    public bool WantsStdin { get; } = wantsStdin;
    public bool Tty { get; } = tty;

    public string Protocol { get; set; } = string.Empty;

    public string Joined => string.Join(' ', Command);

    public List<string> Resizes { get; } = [];

    /// <summary>Everything the client sent on stdin until it closed it.</summary>
    public async Task<byte[]> ReadStdinToEndAsync()
    {
        await _stdinClosed.Task;
        return _stdin.ToArray();
    }

    public string StdinSoFar() => Encoding.UTF8.GetString(_stdin.ToArray());

    public Task WriteStdoutAsync(string text) => SendAsync(1, Encoding.UTF8.GetBytes(text));

    public Task WriteStdoutBytesAsync(byte[] data) => SendAsync(1, data);

    public Task WriteStderrAsync(string text) => SendAsync(2, Encoding.UTF8.GetBytes(text));

    /// <summary>The code the command exited with; null while it has not.</summary>
    public int? LastExitCode { get; private set; }

    public async Task ExitAsync(int code)
    {
        LastExitCode = code;
        var status = code == 0
            ? "{\"status\":\"Success\"}"
            : JsonSerializer.Serialize(new
            {
                status = "Failure",
                reason = "NonZeroExitCode",
                details = new { causes = new[] { new { reason = "ExitCode", message = code.ToString() } } },
            });
        await SendAsync(3, Encoding.UTF8.GetBytes(status));
    }

    /// <summary>Ends the connection with no status: the stream is dropped.</summary>
    public Task DropAsync() => CloseAsync();

    public async Task CloseAsync()
    {
        var socket = await _socket.Task;
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        }
        catch (WebSocketException) { }
    }

    internal async Task ReceiveAsync()
    {
        var socket = await _socket.Task;
        var buffer = new byte[64 * 1024];
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                var received = await socket.ReceiveAsync(buffer, CancellationToken.None);
                if (received.MessageType == WebSocketMessageType.Close) break;
                if (received.Count == 0) continue;
                switch (buffer[0])
                {
                    case 0:
                        lock (_stdin) _stdin.Write(buffer, 1, received.Count - 1);
                        break;
                    case 255 when received.Count > 1 && buffer[1] == 0:
                        _stdinClosed.TrySetResult();
                        break;
                    case 4:
                        Resizes.Add(Encoding.UTF8.GetString(buffer, 1, received.Count - 1));
                        break;
                }
            }
        }
        catch (WebSocketException) { }
        finally
        {
            _stdinClosed.TrySetResult();
        }
    }

    private async Task SendAsync(byte channel, byte[] payload)
    {
        var frame = new byte[payload.Length + 1];
        frame[0] = channel;
        payload.CopyTo(frame, 1);
        var socket = await _socket.Task;
        await _send.WaitAsync();
        try { await socket.SendAsync(frame, WebSocketMessageType.Binary, true, CancellationToken.None); }
        finally { _send.Release(); }
    }
}
