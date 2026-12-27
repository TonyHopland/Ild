using System.Text;
using System.Text.Json;
using ILD.Core.Services.Interfaces;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Core.Services.Implementations;

public sealed class InstanceIdentity : IInstanceIdentity
{
    public const string NameVariable = "ILD_INSTANCE_NAME";
    public const string FileName = "instance-id";
    public const int MaxNameLength = 100;

    private readonly IServiceScopeFactory _scopes;
    private readonly string? _nameFromEnvironment;
    private readonly string _defaultName;
    private volatile string? _nameFromSettings;

    public InstanceIdentity(Guid id, string? nameFromEnvironment, string? url, string username, IServiceScopeFactory scopes)
    {
        Id = id;
        Url = url;
        _nameFromEnvironment = Clean(nameFromEnvironment);
        _defaultName = Clean($"{username}'s ILD")!;
        _scopes = scopes;
    }

    public Guid Id { get; }
    public string? Url { get; }
    public bool NameIsFromEnvironment => _nameFromEnvironment is not null;
    public string Name => _nameFromEnvironment ?? _nameFromSettings ?? _defaultName;

    public async Task RefreshNameAsync(CancellationToken ct = default)
    {
        using var scope = _scopes.CreateScope();
        _nameFromSettings = Clean((await scope.ServiceProvider.GetRequiredService<IAppSettingStore>()
            .GetByKeyAsync(AppSettingKeys.InstanceName, ct))?.Value);
    }

    /// <summary>The id stored in <paramref name="dataRoot"/>, made there the first time. Throws when it can be neither read nor stored.</summary>
    public static Guid LoadId(string dataRoot)
    {
        var path = Path.Combine(dataRoot, FileName);
        try
        {
            if (!File.Exists(path)) Create(dataRoot, path);
            var stored = File.ReadAllText(path).Trim();
            return Guid.TryParse(stored, out var id) && id != Guid.Empty
                ? id
                : throw new InvalidOperationException(
                    $"{path} does not hold this ILD's id. Restore the file, or delete it to start as a new ILD, which gives up the work items this one holds.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"This ILD keeps its id in {path} and could not read or store it: {ex.Message} It does not start without one, because its claims on work items belong to that id.", ex);
        }
    }

    private static void Create(string dataRoot, string path)
    {
        Directory.CreateDirectory(dataRoot);
        var draft = $"{path}.{Guid.NewGuid():N}";
        try
        {
            using (var file = new FileStream(draft, FileMode.CreateNew, FileAccess.Write))
            {
                file.Write(Encoding.UTF8.GetBytes(Guid.NewGuid().ToString()));
                file.Flush(flushToDisk: true);
            }
            File.Move(draft, path, overwrite: false);
        }
        catch (IOException) when (File.Exists(path))
        {
            // Another start of this ILD stored one first.
        }
        finally
        {
            File.Delete(draft);
        }
    }

    private static string? Clean(string? name)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;
        if (trimmed.Length <= MaxNameLength) return trimmed;
        return trimmed[..(char.IsHighSurrogate(trimmed[MaxNameLength - 1]) ? MaxNameLength - 1 : MaxNameLength)];
    }
}

public static class InstanceHeader
{
    public const string Name = "X-ILD-Instance";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Base64 of UTF-8 JSON, as the actor's header is, so any name travels intact.</summary>
    public static string ValueOf(IInstanceIdentity identity)
        => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new { id = identity.Id, name = identity.Name, url = identity.Url }, Json));

    public static void AddTo(HttpRequestMessage request, IInstanceIdentity? identity)
    {
        if (identity is not null) request.Headers.Add(Name, ValueOf(identity));
    }
}
