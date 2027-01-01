using ILD.Core.Services.Implementations;

namespace ILD.Tests;

public class PreviewPortsTests
{
    private static PreviewProfileConfig Profile(int? suggestedPort = null)
        => new() { Services = { new PreviewServiceConfig { Name = "web", Port = "web", SuggestedPort = suggestedPort } } };

    [Fact]
    public void A_copys_ports_are_its_own_until_it_releases_them()
    {
        var held = new HashSet<int>();
        // The whole range a port is chosen from, so a copy that did not look at these would be given one of them.
        var live = Enumerable.Range(20_000, 10_000).ToList();
        var copy = new PreviewPorts(_ => true, held, () => live);
        var preview = new PreviewPorts(_ => true, held);

        var copied = copy.AllocatePorts(Profile(), null)["web"];

        Assert.DoesNotContain(copied, live);
        Assert.NotEqual(copied, preview.AllocatePorts(Profile(copied), null)["web"]);

        copy.Release();

        Assert.Equal(copied, preview.AllocatePorts(Profile(copied), null)["web"]);
    }
}
