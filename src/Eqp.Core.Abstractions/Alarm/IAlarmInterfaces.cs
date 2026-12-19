namespace Eqp.Core.Abstractions.Alarm;

/// <summary>
/// 报警静态元数据定义（纯 SEMI E30 §4.3.4 规范模型，无任何工艺耦合）
/// </summary>
public sealed record AlarmDefinition(
    uint Alid,
    string Altx,          // 报警简短文本描述
    uint SetCeid,         // Alarm_n Detected 对应的 CEID
    uint ClearCeid,       // Alarm_n Cleared 对应的 CEID
    bool DefaultEnabled = true);

/// <summary>
/// 硬件/驱动层向总线发布的报警状态变更请求
/// </summary>
public sealed record AlarmStateTransitionRequest(
    uint Alid,
    bool IsSet);          // true = 置位 (ALARM_CLEAR -> ALARM_SET), false = 清除 (ALARM_SET -> ALARM_CLEAR)

/// <summary>
/// GEM 报警引擎向总线广播的纯客观状态变更事实（供上层各子系统自主订阅决策）
/// </summary>
public sealed record AlarmStateChangedEvent(
    uint Alid,
    bool IsSet);

/// <summary>
/// 准备交由 HSMS 协议层发送的 S5,F1 (Alarm Report Send) 载荷
/// </summary>
public sealed record AlarmReportOutboxPayload(
    byte Alcd,            // Bit 8 = 1 (SET) / 0 (CLEAR), Bits 1-7 = 0
    uint Alid,
    string Altx);

/// <summary>
/// 响应 Host S5,F5 (List Alarms Request) 返回的单条报警数据
/// </summary>
public sealed record AlarmInfoItem(
    byte Alcd,
    uint Alid,
    string Altx);

/// <summary>
/// 报警使能状态非易失性持久化契约（E30 §4.3.4 要求掉电保存）
/// </summary>
public interface IAlarmStore
{
    Task SaveEnabledAlarmsAsync(IReadOnlyCollection<uint> enabledAlids);
    HashSet<uint>? LoadEnabledAlarms(); // 返回 null 表示首次启动，使用 AlarmDefinition.DefaultEnabled
}
