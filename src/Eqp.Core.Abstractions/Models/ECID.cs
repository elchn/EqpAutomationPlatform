using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace Eqp.Core.Abstractions.Models;

public class GemEcidOptions
{
    // ECID 100: 开机默认通信状态 (0 = Disabled, 1 = Enabled)
    [Range(0, 1)]
    public byte DefaultCommState { get; set; } = 1;

    // ECID 101: 建立通信重试延迟 (ms)
    [Range(1000, 60000)]
    public int EstablishCommunicationsTimeoutMs { get; set; } = 5000;

    // ECID 102: 汞针最大下压安全超时时间 (ms)
    [Range(500, 10000)]
    public int ProbeDownTimeoutMs { get; set; } = 3000;

    // =========================================================================
    // Control State Model 标准 ECID 参数 (ECID 103 ~ 105)
    // =========================================================================

    // ECID 103: 开机默认控制状态 (0 = Equipment Off-Line, 1 = Attempt On-Line, 2 = Host Off-Line)
    [Range(0, 2)]
    public byte DefaultControlState { get; set; } = 0;

    // ECID 104: Control State Model进入 ON-LINE 后的默认子状态 (0 = Local, 1 = Remote)
    [Range(0, 1)]
    public byte DefaultOnlineSubstate { get; set; } = 1;

    // ECID 105: 通信中断 (COMM_LOST) 时Control State Model的自动退守目标状态
    // (0 = Equipment Off-Line, 1 = Host Off-Line)
    [Range(0, 1)]
    public byte CommLostFallbackState { get; set; } = 1;

    // ECID 106: ATTEMPT_ONLINE 暂态最大等待超时时间 (ms)
    [Range(500, 60000)]
    public int AttemptOnlineTimeoutMs { get; set; } = 5000;
    // =========================================================================
    // 强类型领域状态映射属性（忽略 JSON 序列化，供 GemControlModule 直接读取）
    // =========================================================================

    [JsonIgnore]
    public ControlState InitialControlState => DefaultControlState switch
    {
        1 => ControlState.ATTEMPT_ONLINE,
        2 => ControlState.HOST_OFFLINE,
        _ => ControlState.EQUIPMENT_OFFLINE
    };

    [JsonIgnore]
    public ControlState OnlineSubstate => DefaultOnlineSubstate == 0
        ? ControlState.LOCAL
        : ControlState.REMOTE;

    [JsonIgnore]
    public ControlState FallbackControlState => CommLostFallbackState == 0
        ? ControlState.EQUIPMENT_OFFLINE
        : ControlState.HOST_OFFLINE;
}
