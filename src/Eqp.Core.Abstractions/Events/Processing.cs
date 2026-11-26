namespace Eqp.Core.Abstractions.Events;


public sealed record ProcessingStateChangedPayload(
    string PreviousFullPath,
    string CurrentFullPath,
    uint Ceid);

public sealed record GemCollectionEventPayload(
    uint Ceid,
    string Description,
    Dictionary<uint, object>? AttachedVariables = null);
