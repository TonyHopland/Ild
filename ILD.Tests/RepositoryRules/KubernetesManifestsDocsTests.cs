using k8s;
using k8s.Models;

namespace ILD.Tests.RepositoryRules;

/// <summary>The manifests shipped in <c>docs/kubernetes</c>.</summary>
public sealed class KubernetesManifestsDocsTests
{
    private static string Docs(string file) => RepositoryFiles.Read($"docs/kubernetes/{file}");

    [Fact]
    public void The_default_deny_policy_selects_every_pod_ild_makes_and_allows_nothing()
    {
        var policy = Assert.IsType<V1NetworkPolicy>(Assert.Single(KubernetesYaml.LoadAllFromString(Docs("default-deny-networkpolicy.yaml"))));

        Assert.Equal("ild-default-deny", policy.Metadata.Name);
        Assert.Equal("ild-runs", policy.Metadata.NamespaceProperty);
        Assert.Equal(new Dictionary<string, string> { ["app.kubernetes.io/managed-by"] = "ild" }, policy.Spec.PodSelector.MatchLabels);
        Assert.Empty(policy.Spec.PodSelector.MatchExpressions ?? []);
        Assert.Equal(["Ingress", "Egress"], policy.Spec.PolicyTypes);
        Assert.Empty(policy.Spec.Ingress ?? []);
        Assert.Empty(policy.Spec.Egress ?? []);
    }

    [Fact]
    public void The_run_namespace_enforces_the_restricted_pod_security_level()
    {
        var ns = Assert.Single(KubernetesYaml.LoadAllFromString(Docs("role.yaml")).OfType<V1Namespace>());

        Assert.Equal("ild-runs", ns.Metadata.Name);
        Assert.Equal("restricted", ns.Metadata.Labels["pod-security.kubernetes.io/enforce"]);
    }

    [Fact]
    public void The_role_can_use_config_maps_and_has_no_access_to_secrets()
    {
        var role = Assert.Single(KubernetesYaml.LoadAllFromString(Docs("role.yaml")).OfType<V1Role>());
        var resources = role.Rules.SelectMany(r => r.Resources).ToList();

        Assert.Contains("configmaps", resources);
        Assert.DoesNotContain("secrets", resources);
    }

    [Fact]
    public void The_optional_endpoints_reader_can_read_only_the_kubernetes_service_endpoints()
    {
        var role = Assert.Single(KubernetesYaml.LoadAllFromString(Docs("kubernetes-endpoints-reader-optional.yaml")).OfType<V1Role>());
        var rule = Assert.Single(role.Rules);

        Assert.Equal("default", role.Metadata.NamespaceProperty);
        Assert.Equal(["endpoints"], rule.Resources);
        Assert.Equal(["kubernetes"], rule.ResourceNames);
        Assert.Equal(["get"], rule.Verbs);
    }
}
