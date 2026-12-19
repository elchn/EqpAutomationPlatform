namespace Eqp.Core.Abstractions.RemoteControl;

/// <summary>
/// 设备当前通信与控制状态（E30 §3.2）
/// </summary>
public enum GemControlState
{
    Offline = 0,
    OnlineLocal = 1,
    OnlineRemote = 2
}

/// <summary>
/// 控制状态提供者（由 GEM 通信状态机实现并注入）
/// </summary>
public interface IControlStateProvider
{
    GemControlState CurrentControlState { get; }
}

/// <summary>
/// 单个指令参数的合法性约束规格
/// </summary>
public sealed record CommandParameterSpec(
    string CpName,
    Type ExpectedType,
    bool IsRequired = true,
    Func<object, bool>? CustomValidator = null); // 可选范围/枚举自定义校验器

/// <summary>
/// 远程指令元数据定义（与具体工艺状态机解耦）
/// </summary>
public sealed record RemoteCommandDefinition(
    string Rcmd,
    IReadOnlyList<CommandParameterSpec> Parameters,
    Func<IReadOnlyDictionary<string, object>, byte> Handler); // 返回 HCACK (0, 2, 4, 5)

/// <summary>
/// 主机下发的 S2,F41 远程控制指令请求载荷
/// </summary>
public sealed record HostCommandRequest(
    string Rcmd,
    IReadOnlyDictionary<string, object> Parameters);

/// <summary>
/// S2,F42 响应中的单个非法参数错误明细
/// </summary>
public sealed record InvalidParameterAck(
    string CpName,
    byte Cpack); // 1 = 未知参数名, 2 = 参数值越界/非法, 3 = 参数格式类型错误

/// <summary>
/// S2,F42 远程控制指令确认响应载荷
/// </summary>
public sealed record HostCommandAckResponse(
    byte Hcack,
    IReadOnlyList<InvalidParameterAck> InvalidParameters);
