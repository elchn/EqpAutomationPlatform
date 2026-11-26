namespace Eqp.Core.Abstractions.Commands;

// 1. 中立的底层配置修改命令（不带任何 Host 或 UI 偏见）
public record EcidUpdateCommand(uint Ecid, object NewValue);

// 2. Host 专用请求载体（额外携带 SECS 事务追踪的 CorrelationId）
public record HostEcidWriteRequest(uint Ecid, object NewValue, Guid CorrelationId)
    : EcidUpdateCommand(Ecid, NewValue);

// 3. 本地 UI 专用请求载体（额外携带当前操作员账号，用于 Traceability 审计日志）
public record OperatorEcidUpdateRequest(uint Ecid, object NewValue, string OperatorId)
    : EcidUpdateCommand(Ecid, NewValue);

/// <summary>
/// ECID 写入结果响应载体（不可变 record 类型）
/// 用于通知 StatlessCommModel 回复 Host S2F16 或通知本地 UI 刷新状态
/// </summary>
public record GemWriteAckPayload
{
    /// <summary>
    /// 目标设备常量 ID (ECID / VID)
    /// </summary>
    public uint Vid { get; init; }

    /// <summary>
    /// 写入与校验是否成功
    /// </summary>
    public bool Success { get; init; }

    /// <summary>
    /// SEMI E5 标准 EAC (Equipment Acknowledge Code):
    /// 0 = OK (接受)
    /// 1 = Parameter does not exist (ECID 不存在)
    /// 2 = Busy / Cannot perform now (当前控制状态或设备忙，禁止修改)
    /// 3 = Value out of range (超出合法范围或类型转换失败)
    /// </summary>
    public byte EacCode { get; init; }

    /// <summary>
    /// 事务追踪 ID：
    /// 有值 (Guid) = 请求来自 Host S2F15，通信层需据此匹配 SystemBytes 回复 S2F16
    /// 为 null = 请求来自本地 UI 操作员，仅需通知界面更新提示
    /// </summary>
    public Guid? CorrelationId { get; init; }

    /// <summary>
    /// 可选：具体的错误描述信息（主要用于本地 UI 弹窗提示失败原因）
    /// </summary>
    public string? ErrorMessage { get; init; }
}