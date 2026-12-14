using System.Globalization;
using ILD.Core.Services.Interfaces;
using ILD.Data;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.Logging;

namespace ILD.Core.Services.Implementations;

public sealed class GlobalVariableRequestService : IGlobalVariableRequestService
{
    private readonly IRequestAsker _requests;
    private readonly IRequestEvents _events;
    private readonly IGlobalVariableStore _variables;
    private readonly ISchedulerSettingsService _settings;
    private readonly ILogger<GlobalVariableRequestService>? _logger;

    public GlobalVariableRequestService(
        IRequestAsker requests, IRequestEvents events, IGlobalVariableStore variables, ISchedulerSettingsService settings,
        ILogger<GlobalVariableRequestService>? logger = null)
    {
        _requests = requests;
        _events = events;
        _variables = variables;
        _settings = settings;
        _logger = logger;
    }

    public async Task<GlobalVariableRequestResult> AskAsync(
        AgentGlobalVariableRequest request, AgentRequester proposer, CancellationToken ct)
    {
        var (change, refused) = await CheckAsync(request, ct);
        if (change is not { } checkedChange)
            return refused!;

        var current = await _variables.GetByNameAsync(checkedChange.Normalized, ct);
        var created = await _requests.AskAsync(
            RequestKinds.GlobalVariable, null, RequestTargets.GlobalVariable(checkedChange.Normalized),
            new RequestPayloads.GlobalVariable(checkedChange.Name, checkedChange.Value, checkedChange.Rationale).ToJson(),
            new RequestPayloads.GlobalVariableSnapshot(current is not null, current?.Value, current?.UpdatedAt).ToJson(),
            proposer, ct);
        return created.Request is { } stored
            ? new(GlobalVariableRequestOutcome.Created, stored)
            : new(GlobalVariableRequestOutcome.TooManyPending);
    }

    public async Task<GlobalVariableRequestResult> ChangeAsync(AgentGlobalVariableRequest request, AgentRequester? changedBy, CancellationToken ct)
    {
        var (change, refused) = await CheckAsync(request, ct);
        if (change is not { } checkedChange)
            return refused!;

        // Written only if the variable is still as it was read a moment ago, so two changes made at the same moment cannot both
        // win silently; a change made after the agent last read the variable is not detected, and the last change stands.
        var current = await _variables.GetByNameAsync(checkedChange.Normalized, ct);
        var write = await _variables.WriteAsync(checkedChange.Name, checkedChange.Value, current?.UpdatedAt, ct);
        if (!write.Written)
            return new(GlobalVariableRequestOutcome.Conflict, Error: "The variable changed while you were changing it; read it again with get_global_variables and send your change again.");
        foreach (var staled in write.Staled)
            await _events.DecidedAsync(staled);
        await RecordDirectChangeAsync(checkedChange, current, changedBy, ct);
        _logger?.LogInformation("Global variable {Name} changed by {ChangedBy}: {Rationale}", checkedChange.Name, changedBy?.Describe() ?? "an unknown session", checkedChange.Rationale);
        return new(GlobalVariableRequestOutcome.Changed, Variable: await _variables.GetByNameAsync(checkedChange.Normalized, ct));
    }

    /// <summary>Keeps who changed the variable and why where an approved request is shown; best-effort, the variable is already written.</summary>
    private async Task RecordDirectChangeAsync(VariableChange change, GlobalVariable? before, AgentRequester? changedBy, CancellationToken ct)
    {
        if (changedBy is not { } requester)
            return;
        try
        {
            await _requests.RecordApprovedAsync(
                RequestKinds.GlobalVariable, null, RequestTargets.GlobalVariable(change.Normalized),
                new RequestPayloads.GlobalVariable(change.Name, change.Value, change.Rationale).ToJson(),
                new RequestPayloads.GlobalVariableSnapshot(before is not null, before?.Value, before?.UpdatedAt).ToJson(),
                requester, DirectChangeOutcome, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogWarning(ex, "Global variable {Name} was changed, but who changed it could not be recorded", change.Name);
        }
    }

    /// <summary>What the record of a change made without asking says it came to.</summary>
    public const string DirectChangeOutcome = "Changed directly (Allow)";  // ends with DirectChange.Marker

    private readonly record struct VariableChange(string Name, string Normalized, string Value, string Rationale);

    /// <summary>The rules of a change to a variable, whichever way it is made.</summary>
    private async Task<(VariableChange? Change, GlobalVariableRequestResult? Refused)> CheckAsync(AgentGlobalVariableRequest request, CancellationToken ct)
    {
        var name = (request.Name ?? string.Empty).Trim();
        if (!PromptPlaceholderRegistry.IsValidVariableName(name))
            return (null, Invalid("A name is a letter followed by up to 127 letters, digits or underscores, e.g. review_rules."));
        if (request.Value is null)
            return (null, Invalid("Give a value: the complete new text, which may be empty."));
        // Checked as they will be stored: the save drops NUL characters.
        var value = AppDbContext.WithoutNul(request.Value);
        var rationale = AppDbContext.WithoutNul(request.Rationale ?? string.Empty).Trim();
        if (rationale.Length == 0)
            return (null, Invalid("Give a rationale: why the variable should say this."));
        var limit = await _settings.GetGlobalVariableMaxLengthAsync(ct);
        if (value.Length > limit)
            return (null, Invalid(string.Create(CultureInfo.InvariantCulture,
                $"The value is {value.Length:N0} / {limit:N0} characters; consolidate it and send it again.")));
        return (new VariableChange(name, GlobalVariable.Normalize(name), value, rationale), null);
    }

    private static GlobalVariableRequestResult Invalid(string error) => new(GlobalVariableRequestOutcome.Invalid, Error: error);
}
