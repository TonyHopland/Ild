using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using Microsoft.AspNetCore.Mvc;

namespace ILD.Api.Controllers;

[ApiController]
[Route("api/v1/[controller]")]
public class AgentAdaptersController : ControllerBase
{
    private readonly IAgentAdapterRegistry _registry;

    public AgentAdaptersController(IAgentAdapterRegistry registry)
    {
        _registry = registry;
    }

    /// <summary>
    /// Every registered provider type with what its adapter declares about a
    /// model selector and how its CLI signs in, so the AI Providers form can say that
    /// a type needs a model, and show its login note, before a provider of it exists.
    /// </summary>
    [HttpGet]
    public IActionResult GetSupportedProviderTypes()
    {
        var adapters = _registry.GetAllSupportedProviderTypes()
            .Select(type =>
            {
                var traits = _registry.GetTraits(type);
                // What a provider with no key and no URL would use says whether ILD keeps a login of the CLI's own.
                var canSignIn = _registry.GetCredentialPath(new AiProvider { Type = type }) is not null;
                return new AgentAdapterDescriptor(type, _registry.GetModelSupport(type), traits.DisplayName, traits.CliAuth, canSignIn);
            })
            .ToArray();
        return Ok(adapters);
    }

    [HttpGet("{providerType}/config-schema")]
    public IActionResult GetConfigSchema(string providerType)
    {
        var fakeProvider = new AiProvider { Type = providerType };
        try
        {
            var factory = _registry.ResolveForProvider(fakeProvider);
            var adapter = factory();
            return Ok(adapter.ConfigSchema);
        }
        catch (InvalidOperationException)
        {
            return NotFound($"No adapter registered for provider type '{providerType}'");
        }
    }
}
