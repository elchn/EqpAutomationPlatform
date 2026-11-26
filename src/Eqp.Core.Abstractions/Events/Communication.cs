namespace Eqp.Core.Abstractions.Events;

// 用于 S1F3 / S2F13 批量查询变量的回复
public record GemVidQueryAckPayload(Guid CorrelationId, List<object> Values);

// 用于 S2F41 远程控制指令 (RCMD) 的回复
public record GemRemoteCommandAckPayload(
    Guid CorrelationId,
    byte HcAck,
    Dictionary<string, byte> RejectedParams // Key: 参数名 CPNAME, Value: CPACK 错误码
)
{
    public GemRemoteCommandAckPayload()
        : this(default!, default, default!) { }
};

// 用于 S1F15 / S1F17 / S2F31 / S10F3 等单字节 ACK 回复
public record GemSimpleAckPayload(Guid CorrelationId, byte AckCode)
{
    public GemSimpleAckPayload()
        : this(default!, default) { }
};
