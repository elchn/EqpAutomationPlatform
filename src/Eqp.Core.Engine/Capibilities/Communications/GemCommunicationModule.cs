using Eqp.Core.Abstractions.Commands;
using Eqp.Core.Abstractions.Events;
using Eqp.Core.Abstractions.Interfaces;
using Eqp.Core.Abstractions.Models;
using Eqp.Core.Engine.Bus;
using Eqp.Core.Engine.Capibilities.Spooling;
using Microsoft.Extensions.Options;
using Stateless;

namespace Eqp.Core.Engine.Capibilities.Communications;

public partial class GemCommunicationModule : IModule
{
    public string Name => "GemCommunicationModule";

    public void Receive(string eventName, object payload)
    {
        switch (eventName)
        {
            // 1. 本地 UI 通信启停控制
            case "UI_OPERATOR_ENABLE_COMM":
                _ = EnableCommunicationsAsync();
                break;
            case "UI_OPERATOR_DISABLE_COMM":
                _ = DisableCommunicationsImmediatelyAsync();
                break;

            // 2. 业务响应回传 -> 组装 Secondary 报文回复 Host 并清理事务
            case "S2F15_WRITE_ACK" when payload is GemWriteAckPayload ecidAck:
                _ = ReplyAndCleanupAsync(ecidAck.CorrelationId, replyStream: 2, replyFunction: 16,
                    new Dictionary<string, object> { ["EAC"] = ecidAck.EacCode });
                break;

            case "S1F3_SVID_QUERY_ACK" when payload is GemVidQueryAckPayload svidAck:
                _ = ReplyAndCleanupAsync(svidAck.CorrelationId, replyStream: 1, replyFunction: 4,
                    new Dictionary<string, object> { ["SV_LIST"] = svidAck.Values });
                break;

            case "S2F13_ECID_QUERY_ACK" when payload is GemVidQueryAckPayload ecidQueryAck:
                _ = ReplyAndCleanupAsync(ecidQueryAck.CorrelationId, replyStream: 2, replyFunction: 14,
                    new Dictionary<string, object> { ["ECV_LIST"] = ecidQueryAck.Values });
                break;

            case "S2F41_RCMD_ACK" when payload is GemRemoteCommandAckPayload rcmdAck:
                _ = ReplyAndCleanupAsync(rcmdAck.CorrelationId, replyStream: 2, replyFunction: 42,
                    new Dictionary<string, object>
                    {
                        ["HCACK"] = rcmdAck.HcAck, // 0=OK, 1=Invalid cmd, 2=Cannot perform now, 3=Param invalid
                        ["CP_ERR_LIST"] = rcmdAck.RejectedParams
                    });
                break;

            case "S1F15_OFFLINE_ACK" when payload is GemSimpleAckPayload offlineAck:
                _ = ReplyAndCleanupAsync(offlineAck.CorrelationId, replyStream: 1, replyFunction: 16,
                    new Dictionary<string, object> { ["OFLACK"] = offlineAck.AckCode });
                break;

            case "S1F17_ONLINE_ACK" when payload is GemSimpleAckPayload onlineAck:
                _ = ReplyAndCleanupAsync(onlineAck.CorrelationId, replyStream: 1, replyFunction: 18,
                    new Dictionary<string, object> { ["ONLACK"] = onlineAck.AckCode });
                break;

            // 3. 设备主动出站上报 (Primary 报文：S6F11 事件报告 / S5F1 报警)
            case ("GEM_SEND_S6F11_PACKET" or "GEM_S5F1_ALARM_REPORT") when payload is SecsMessagePacket primaryPacket:
                _ = SendPrimaryAsync(primaryPacket);
                break;

            //// 4. 收到 Host S6,F23 (Transmit or Purge Spool) 指令
            //case "S6F23_SPOOL_TRANSMIT_REQ" when payload is GemSpoolControlRequest spoolReq:
            //    FireAndForgetSafe(() => HandleS6F23SpoolControlAsync(spoolReq), "HandleS6F23");
            //    break;

            case "ECID_CONFIG_RELOADED" when payload is GemEcidOptions reloadedOptions:
                ApplyUpdatedEcidOptions(reloadedOptions);
                break;

            default:
                throw new ArgumentException($"Unknown event name: {eventName}");
        }
    }
    // 进阶安全封装：既不阻塞总线线程，又能统一捕获并记录未处理异常
    private void FireAndForgetSafe(Func<Task> asyncAction, string operationName)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await asyncAction();
            }
            catch (OperationCanceledException)
            {
                // 正常取消（如操作员点击 DISABLED）
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ASYNC TASK ERROR] Unhandled exception in {operationName}: {ex}");
            }
        });
    }

    public GemCommunicationModule(PriorityCentralMediator priorityCentralMediator, ISecsDriverStack secsStack, SpoolingManager spoolingManager,
        IOptionsMonitor<GemEcidOptions> ecidOptionsMonitor)
    {
        _mediator = priorityCentralMediator;
        _secsStack = secsStack;
        _secsStack.OnPrimaryMessageReceived += HandleInboundPrimaryMessage;
        _secsStack.OnHsmsConnectionStateChanged += HandleHsmsConnectionChanged;

        _machine = new StateMachine<CommunicationsState, CommunicationsTrigger>(_defaultState);
        ConfigureGemCommunicationModel();

        _spoolingManager = spoolingManager;
        _ecidOptionsMonitor = ecidOptionsMonitor;

        // 1. 初始化加载启动时的 ECID 参数
        EstablishCommunicationsTimeoutMs = _ecidOptionsMonitor.CurrentValue.EstablishCommunicationsTimeoutMs;

        // 2. 注册 IOptionsMonitor 热重载回调（当 gem_ecid.json 被原子替换时自动触发）
        _optionsChangeSubscription = _ecidOptionsMonitor.OnChange(ApplyUpdatedEcidOptions);

        RegisterStrongTypedSubscriptions();
    }

    /// <summary>
    /// 开机引导方法：根据 DefaultCommState 决定上电后停留在 DISABLED 还是自动使能
    /// </summary>
    public void InitializeOnStartup()
    {
        if (_ecidOptionsMonitor.CurrentValue.DefaultCommState == 1)
        {
            _ = EnableCommunicationsAsync();
        }
    }

    public void Dispose()
    {
        _optionsChangeSubscription?.Dispose();
        _secsStack.OnPrimaryMessageReceived -= HandleInboundPrimaryMessage;
        _secsStack.OnHsmsConnectionStateChanged -= HandleHsmsConnectionChanged;
        _enabledCts.Dispose();
    }


}
