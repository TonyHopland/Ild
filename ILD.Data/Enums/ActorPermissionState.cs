using System.Text.Json;
using System.Text.Json.Serialization;

namespace ILD.Data.Enums;

/// <summary>
/// What an actor (a chat or an external-agent grant) may do under one actor permission (ADR-0047): not even ask,
/// ask a person, or act. Stored and sent as <c>"off"</c>, <c>"ask"</c> and <c>"allow"</c>.
/// </summary>
[JsonConverter(typeof(ActorPermissionStateConverter))]
public enum ActorPermissionState
{
    Off = 0,
    Ask = 1,
    Allow = 2,
}

public sealed class ActorPermissionStateConverter : JsonStringEnumConverter<ActorPermissionState>
{
    public ActorPermissionStateConverter() : base(JsonNamingPolicy.CamelCase, allowIntegerValues: false) { }
}

/// <summary>Which work items an actor's acts follow the item's permissions on (ADR-0047). Stored and sent as <c>"own"</c>, <c>"selected"</c> and <c>"all"</c>.</summary>
[JsonConverter(typeof(ActorScopeConverter))]
public enum ActorScope
{
    /// <summary>The items the actor created.</summary>
    Own = 0,

    /// <summary>The items the actor created and the ones on its selected list.</summary>
    Selected = 1,

    All = 2,
}

public sealed class ActorScopeConverter : JsonStringEnumConverter<ActorScope>
{
    public ActorScopeConverter() : base(JsonNamingPolicy.CamelCase, allowIntegerValues: false) { }
}
