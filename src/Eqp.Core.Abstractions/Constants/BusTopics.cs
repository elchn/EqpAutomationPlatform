using Eqp.Core.Abstractions.Commands;
using Eqp.Core.Abstractions.Events;
using Eqp.Core.Abstractions.Models;

namespace Eqp.Core.Abstractions.Constants;

/// <summary>
/// 用于无载荷（通知型）事件的占位单元类型
/// </summary>
public readonly record struct BusUnit
{
    public static readonly BusUnit Value = new();
}

/// <summary>
/// 强类型总线主题描述符：将事件名与载荷类型 TPayload 在编译期绑定
/// </summary>
public sealed record TopicDefinition<TPayload>(string Name)
{
    public override string ToString() => Name;
}

/// <summary>
/// 全局强类型事件主题目录 (Single Source of Truth)
/// </summary>
public static partial class BusTopics
{
    public static class Ui
    {
        public static readonly TopicDefinition<BusUnit> EnableComm = new("UI_OPERATOR_ENABLE_COMM");
        public static readonly TopicDefinition<BusUnit> DisableComm = new("UI_OPERATOR_DISABLE_COMM");
    }
    public static class Comm
    {
        public static readonly TopicDefinition<bool> HsmsLinkStateChanged = new("HSMS_LINK_STATE_CHANGED");
        public static readonly TopicDefinition<BusUnit> EnabledWaiting = new("GEM_COMMUNICATION_ENABLED_WAITING");
        public static readonly TopicDefinition<BusUnit> Established = new("GEM_COMMUNICATION_ESTABLISHED");
        public static readonly TopicDefinition<BusUnit> Lost = new("GEM_COMMUNICATION_LOST");
        public static readonly TopicDefinition<BusUnit> Disabled = new("GEM_COMMUNICATION_DISABLED");
    }

    public static class Control
    {
        public static readonly TopicDefinition<ControlState> StateChanged = new("GEM_CONTROL_STATE_CHANGED");
        public static readonly TopicDefinition<GemSimpleCommandRequest> HostOfflineReq = new("S1F15_HOST_OFFLINE_REQ");
        public static readonly TopicDefinition<GemSimpleAckPayload> HostOfflineAck = new("S1F16_OFFLINE_ACK");
        public static readonly TopicDefinition<GemSimpleCommandRequest> HostOnlineReq = new("S1F17_HOST_ONLINE_REQ");
        public static readonly TopicDefinition<GemSimpleAckPayload> HostOnlineAck = new("S1F18_ONLINE_ACK");
        public static readonly TopicDefinition<GemRemoteCommandRequest> ExecEquipmentCommand = new("EXEC_EQUIPMENT_COMMAND");

        // ATTEMPT_ONLINE 阶段的 S1,F1(Are You There) 探测请求与结果回传
        public static readonly TopicDefinition<GemSimpleCommandRequest> AttemptOnlineS1F1Req = new("CONTROL_ATTEMPT_ONLINE_S1F1_REQ");
        public static readonly TopicDefinition<GemSimpleAckPayload> AttemptOnlineS1F1Ack = new("CONTROL_ATTEMPT_ONLINE_S1F1_ACK");
    }

    public static class Processing
    {
        // 工艺状态变更广播（供 UI 刷新与 SVID 更新）
        public static readonly TopicDefinition<ProcessingStateChangedPayload> StateChanged = new("GEM_PROCESSING_STATE_CHANGED");

        // 本地 UI 发起的工艺控制指令（受 ControlGuard 本地门禁保护）
        public static readonly TopicDefinition<string> UiProcessingCommandReq = new("UI_PROCESSING_COMMAND_REQ");

        public static readonly TopicDefinition<GemRawBodyRequest> StartProcessingReq = new("START_PROCESSING_REQ");
    }

    public static class Secs
    {
        // --- Stream 1 & 2 变量读写 ---
        public static readonly TopicDefinition<GemVidQueryRequest> S1F3SvidQueryReq = new("S1F3_SVID_QUERY_REQ");
        public static readonly TopicDefinition<GemVidQueryAckPayload> S1F3SvidQueryAck = new("S1F3_SVID_QUERY_ACK");

        public static readonly TopicDefinition<GemVidQueryRequest> S2F13EcidQueryReq = new("S2F13_ECID_QUERY_REQ");
        public static readonly TopicDefinition<GemVidQueryAckPayload> S2F13EcidQueryAck = new("S2F13_ECID_QUERY_ACK");

        public static readonly TopicDefinition<HostEcidWriteRequest> S2F15HostWriteReq = new("S2F15_HOST_WRITE_REQ");
        public static readonly TopicDefinition<GemWriteAckPayload> S2F15WriteAck = new("S2F15_WRITE_ACK");

        // --- Stream 2 时钟同步与动态事件报告 ---
        public static readonly TopicDefinition<GemTimeSyncRequest> S2F31TimeSyncReq = new("S2F31_TIME_SYNC_REQ");
        public static readonly TopicDefinition<GemRawBodyRequest> S2F33DefineReportReq = new("S2F33_DEFINE_REPORT_REQ");
        public static readonly TopicDefinition<GemRawBodyRequest> S2F35LinkEventReq = new("S2F35_LINK_EVENT_REQ");
        public static readonly TopicDefinition<GemRawBodyRequest> S2F37EnableEventReq = new("S2F37_ENABLE_EVENT_REQ");

        // --- Stream 2 远程指令 ---
        public static readonly TopicDefinition<GemRemoteCommandRequest> S2F41RcmdReq = new("S2F41_RCMD_REQ");
        public static readonly TopicDefinition<GemRemoteCommandAckPayload> S2F42RcmdAck = new("S2F42_RCMD_ACK");

        // --- Stream 5 报警管理 ---
        public static readonly TopicDefinition<GemRawBodyRequest> S5F3AlarmMgmtReq = new("S5F3_ALARM_MGMT_REQ");
        public static readonly TopicDefinition<GemRawBodyRequest> S5F5AlarmMgmtReq = new("S5F5_ALARM_MGMT_REQ");

        // --- Stream 6 & 5 设备主动上报 ---
        public static readonly TopicDefinition<SecsMessagePacket> SendS6F11Packet = new("GEM_SEND_S6F11_PACKET");
        public static readonly TopicDefinition<SecsMessagePacket> SendS5F1AlarmReport = new("GEM_S5F1_ALARM_REPORT");

        // --- Stream 7 工艺配方管理 ---
        public static readonly TopicDefinition<GemRawBodyRequest> S7F1RecipeReq = new("S7F1_RECIPE_REQ");
        public static readonly TopicDefinition<GemRawBodyRequest> S7F3RecipeReq = new("S7F3_RECIPE_REQ");
        public static readonly TopicDefinition<GemRawBodyRequest> S7F5RecipeReq = new("S7F5_RECIPE_REQ");
        public static readonly TopicDefinition<GemRawBodyRequest> S7F17RecipeReq = new("S7F17_RECIPE_REQ");
        public static readonly TopicDefinition<GemRawBodyRequest> S7F19RecipeReq = new("S7F19_RECIPE_REQ");

        // --- Stream 10 终端屏幕显示 ---
        public static readonly TopicDefinition<GemTerminalDisplayRequest> S10F3TerminalDisplayReq = new("S10F3_TERMINAL_DISPLAY_REQ");

        // --- 配置热重载 ---
        public static readonly TopicDefinition<GemEcidOptions> EcidConfigReloaded = new("ECID_CONFIG_RELOADED");
    }
}
