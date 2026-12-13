using System.Globalization;
using ILD.Core.Services.Interfaces;
using ILD.Data;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;

namespace ILD.Core.Services.Implementations;

public sealed class GlobalVariableRequestService : IGlobalVariableRequestService
{
    private readonly IRequestAsker _requests;
    private readonly IGlobalVariableStore _variables;
    private readonly ISchedulerSettingsService _settings;

    public GlobalVariableRequestService(IRequestAsker requests, IGlobalVariableStore variables, ISchedulerSettingsService settings)
    {
        _requests = requests;
        _variables = variables;
        _settings = settings;
    }

    public async Task<GlobalVariableRequestResult> AskAsync(
        AgentGlobalVariableProposalRequest request, AgentProposer proposer, CancellationToken ct)
    {
        var name = (request.Name ?? string.Empty).Trim();
        if (!PromptPlaceholderRegistry.IsValidVariableName(name))
            return Invalid("A name is a letter followed by up to 127 letters, digits or underscores, e.g. review_rules.");
        if (request.Value is null)
            return Invalid("Suggest a value: the complete new text, which may be empty.");
        // Checked as they will be stored: the save drops NUL characters.
        var value = AppDbContext.WithoutNul(request.Value);
        var rationale = AppDbContext.WithoutNul(request.Rationale ?? string.Empty).Trim();
        if (rationale.Length == 0)
            return Invalid("Give a rationale: why the variable should say this.");
        var limit = await _settings.GetGlobalVariableMaxLengthAsync(ct);
        if (value.Length > limit)
            return Invalid(string.Create(CultureInfo.InvariantCulture,
                $"The value is {value.Length:N0} / {limit:N0} characters; consolidate it and suggest it again."));

        var normalized = GlobalVariable.Normalize(name);
        var current = await _variables.GetByNameAsync(normalized, ct);
        var created = await _requests.AskAsync(
            RequestKinds.GlobalVariable, null, RequestTargets.GlobalVariable(normalized),
            new RequestPayloads.GlobalVariable(name, value, rationale).ToJson(),
            new RequestPayloads.GlobalVariableSnapshot(current is not null, current?.Value, current?.UpdatedAt).ToJson(),
            proposer, ct);
        return created.Request is { } stored
            ? new(GlobalVariableRequestOutcome.Created, stored)
            : new(GlobalVariableRequestOutcome.TooManyPending);
    }

    private static GlobalVariableRequestResult Invalid(string error) => new(GlobalVariableRequestOutcome.Invalid, Error: error);
}
