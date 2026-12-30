using ILD.Core.Services.RunHosts.Kubernetes;

namespace ILD.Tests;

/// <summary>The startup checks of the Kubernetes run host's settings.</summary>
public sealed class KubernetesRunHostSettingsTests
{
    private static KubernetesRunHostOptions From(string? selector = null, string? ildNamespace = null) => KubernetesRunHostOptions.From(name => name switch
    {
        "ILD_API_URL" => "http://ild.example:8080",
        "ILD_K8S_RUNNER_IMAGE" => "registry.example/ild-runner:1",
        "ILD_K8S_ILD_POD_SELECTOR" => selector,
        "ILD_K8S_ILD_NAMESPACE" => ildNamespace,
        _ => null,
    });

    [Theory]
    [InlineData(",")]
    [InlineData(" , ")]
    [InlineData("=x")]
    [InlineData("a=")]
    [InlineData("a")]
    [InlineData("a=b,")]
    [InlineData("a=b,,c=d")]
    [InlineData("-a=b")]
    [InlineData("a=b c")]
    [InlineData("a/b/c=d")]
    public void A_pod_selector_that_is_empty_or_malformed_stops_startup(string selector)
        => Assert.Throws<InvalidOperationException>(() => From(selector));

    [Fact]
    public void A_pod_selector_of_labels_is_taken_and_the_ild_namespace_is_read()
    {
        var options = From("app.kubernetes.io/name=ild, tier=web", "ild-system");

        Assert.Equal(new Dictionary<string, string> { ["app.kubernetes.io/name"] = "ild", ["tier"] = "web" }, options.IldPodSelector);
        Assert.Equal("ild-system", options.IldNamespace);
    }

    [Fact]
    public void A_kubeconfig_without_an_ild_namespace_stops_startup_and_one_with_it_gets_past_the_check()
    {
        var file = Path.Combine(Path.GetTempPath(), $"ild-kubeconfig-{Guid.NewGuid():N}");
        File.WriteAllText(file, "apiVersion: v1\nkind: Config\n");
        try
        {
            string? Setting(string name, string? ildNamespace) => name switch
            {
                "ILD_API_URL" => "http://ild.example:8080",
                "ILD_K8S_RUNNER_IMAGE" => "i",
                "ILD_K8S_KUBECONFIG" => file,
                "ILD_K8S_ILD_NAMESPACE" => ildNamespace,
                _ => null,
            };
            var logs = Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance;
            var runner = new ILD.Core.Services.RunHosts.Local.ProcessRunner();

            var missing = Assert.Throws<InvalidOperationException>(() => KubernetesRunHostFactory.Create(new ILD.Core.Services.RunHosts.Local.LocalRunHost(), n => Setting(n, null), runner, logs));
            Assert.Contains("ILD_K8S_ILD_NAMESPACE", missing.Message);

            // With the namespace the check passes; the empty kubeconfig then fails on something else.
            var other = Record.Exception(() => KubernetesRunHostFactory.Create(new ILD.Core.Services.RunHosts.Local.LocalRunHost(), n => Setting(n, "ild"), runner, logs));
            Assert.DoesNotContain("ILD_K8S_ILD_NAMESPACE", other?.Message ?? "");
        }
        finally
        {
            File.Delete(file);
        }
    }
}
