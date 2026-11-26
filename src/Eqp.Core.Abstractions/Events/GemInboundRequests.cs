namespace Eqp.Core.Abstractions.Events;

public record GemSimpleCommandRequest(Guid CorrelationId);
public record GemVidQueryRequest(Guid CorrelationId, List<uint> VidList);
public record GemTimeSyncRequest(Guid CorrelationId, string TimeString);
public record GemRemoteCommandRequest(Guid CorrelationId, string Command, Dictionary<string, object> Parameters);
public record GemSpoolControlRequest(Guid CorrelationId, byte Rsdc);
public record GemTerminalDisplayRequest(Guid CorrelationId, byte TerminalId, string Text);
public record GemRawBodyRequest(Guid CorrelationId, Dictionary<string, object> BodyItems);
