using Microsoft.Extensions.Configuration;

namespace ILD.Tests.Fakes;

/// <summary>Base clones put where ILD looks for them: <c>{App:DataPath}/repos/{id:N}</c>.</summary>
internal static class BaseClones
{
    public static string Create(string dataPath, Guid repositoryId)
    {
        var path = Path.GetFullPath(Path.Combine(dataPath, "repos", repositoryId.ToString("N")));
        Directory.CreateDirectory(Path.Combine(path, ".git"));
        return path;
    }

    public static IConfiguration Config(string dataPath) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["App:DataPath"] = dataPath })
        .Build();
}
