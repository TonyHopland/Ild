using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.RunHosts.Local;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ILD.Tests;

/// <summary>The status lists every profile with its services, so the Preview tab can offer one to start.</summary>
public class WorktreePreviewServiceProfilesTests : IDisposable
{
    private readonly string _worktree = Path.Combine(Path.GetTempPath(), "ild-profiles-tests-" + Guid.NewGuid().ToString("N"));

    public WorktreePreviewServiceProfilesTests() => Directory.CreateDirectory(_worktree);

    public void Dispose()
    {
        try { Directory.Delete(_worktree, recursive: true); } catch { /* best effort */ }
        GC.SuppressFinalize(this);
    }

    private WorktreePreviewService BuildService()
        => new(Mock.Of<IHttpClientFactory>(), new ConfigurationBuilder().Build(), PreviewProxyBase.Disabled,
            NullLogger<WorktreePreviewService>.Instance, new PreviewDataClaims(), LocalRunHost.Shared);

    [Fact]
    public async Task A_stopped_status_lists_every_profile_with_its_services_and_names_the_default_one()
    {
        File.WriteAllText(Path.Combine(_worktree, "ild.config.json"), """
        {
          "preview": {
            "defaultProfile": "app",
            "profiles": {
              "app": { "services": [ { "name": "web", "port": "web", "suggestedPort": 3100, "command": "true" } ] },
              "storybook": { "services": [ { "name": "storybook", "port": "storybook", "suggestedPort": 6100, "command": "true" } ] }
            }
          }
        }
        """);
        using var service = BuildService();

        var status = await service.GetStatusAsync(_worktree, TestContext.Current.CancellationToken);

        Assert.Equal("app", status.ProfileName);
        Assert.Equal(["web"], status.Services.Select(s => s.Name));
        Assert.Equal(["app", "storybook"], status.Profiles.Select(p => p.Name).Order());
        var storybook = Assert.Single(status.Profiles, p => p.Name == "storybook");
        var row = Assert.Single(storybook.Services);
        Assert.Equal(("storybook", "stopped", 6100), (row.Name, row.Status, row.SuggestedPort));
    }
}
