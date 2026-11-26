using Eqp.Core.Abstractions.Interfaces;
using Eqp.Core.Engine.Bus;
using Eqp.Core.Engine.Services;
using Eqp.Core.Engine.Capibilities.Communications;
using Eqp.Core.Engine.Capibilities.Spooling;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Eqp.Core.Engine.Hosting;

/// <summary>
/// 设备软控核心后台宿主服务 (Headless Engine Host)
/// 负责统筹启动中央事件总线、组装模块订阅路由、引导 SEMI E30 状态机初始化以及执行安全优雅停机
/// </summary>
public sealed class EqpAutomationHostedService : IHostedService, IModule
{
    public string Name => "EqpAutomationHostedService";

    private readonly ILogger<EqpAutomationHostedService> _logger;
    private readonly PriorityCentralMediator _mediator;
    private readonly GemCommunicationModule _commModule;
    private readonly EcidOptionsService _ecidService;
    private readonly SpoolingManager _spoolingManager;
    //private readonly OfficialMsemModule _msemModule;
    //private readonly TraceabilityAuditModule _auditModule;

    public void Receive(string eventName, object payload)
    {
        // No-op: EqpAutomationHostedService acts purely as a lifecycle publisher.
    }

    public EqpAutomationHostedService(
        ILogger<EqpAutomationHostedService> logger,
        PriorityCentralMediator mediator,
        GemCommunicationModule commModule,
        EcidOptionsService ecidService,
        SpoolingManager spoolingManager
        //,OfficialMsemModule msemModule,
        //TraceabilityAuditModule auditModule
        )
    {
        _logger = logger;
        _mediator = mediator;
        _commModule = commModule;
        _ecidService = ecidService;
        _spoolingManager = spoolingManager;
        //_msemModule = msemModule;
        //_auditModule = auditModule;
    }

    /// <summary>
    /// 随宿主进程（WPF / WinForms / Windows Service）启动时执行严格有序的引导序列
    /// </summary>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("🚀 [EQP HOST] Starting SEMI SECS/GEM Headless Automation Engine...");

        // 1. 注册全局事件总线订阅路由（确保所有模块在消息流动前已全部就位）
        RegisterBusSubscriptions();

        // 2. 启动优先级中央事件总线后台分发循环
        _mediator.Start();
        _logger.LogInformation("  -> PriorityCentralMediator dispatch loop started.");

        // 3. 广播引擎启动就绪事件（方便溯源模块记录冷启动时间点，UI 刷新初始状态）
        _mediator.Publish("EQP_ENGINE_STARTED", DateTime.UtcNow, this, EventPriority.High);

        // 4. 引导 SEMI E30 通信状态机初始化（默认先进入 DISABLED，若 DefaultCommState == 1 则自动跃迁使能）
        _commModule.InitializeOnStartup();
        _logger.LogInformation("  -> GemCommunicationModule initialized (Current State: {State}).", _commModule.CurrentState);

        return Task.CompletedTask;
    }

    /// <summary>
    /// 宿主进程关闭时执行优雅停机序列（先熔断外部 SECS 通信，再排空内部总线）
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("🛑 [EQP HOST] Shutting down SEMI SECS/GEM Automation Engine...");

        try
        {
            // 1. 立即执行通信硬熔断：状态切为 DISABLED、取消挂起事务并关闭底层 HSMS TCP Socket
            await _commModule.DisableCommunicationsImmediatelyAsync();
            _logger.LogInformation("  -> SECS/HSMS communications disabled and physical socket closed.");

            // 2. 广播停机审计事件
            _mediator.Publish("EQP_ENGINE_STOPPING", DateTime.UtcNow, this, EventPriority.High);

            // 3. 安全排空并停止中央事件总线后台线程
            await _mediator.StopAsync();
            _logger.LogInformation("  -> PriorityCentralMediator stopped gracefully.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error occurred during EqpAutomationHostedService shutdown.");
        }
    }

    /// <summary>
    /// 集中式事件总线路由表（全系统消息拓扑一目了然）
    /// </summary>
    private void RegisterBusSubscriptions()
    {
        // =====================================================================
        // A. GemCommunicationModule 订阅的消息（UI启停、业务ACK回复、主动上报、配置热重载）
        // =====================================================================
        // 1. 本地 UI 操作员通信启停控制
        _mediator.Subscribe("UI_OPERATOR_ENABLE_COMM", _commModule);
        _mediator.Subscribe("UI_OPERATOR_DISABLE_COMM", _commModule);

        // 2. 业务模块处理完毕后的 ACK 响应回传（组装 Secondary 报文回复 Host）
        _mediator.Subscribe("S2F15_WRITE_ACK", _commModule);
        _mediator.Subscribe("S1F3_SVID_QUERY_ACK", _commModule);
        _mediator.Subscribe("S2F13_ECID_QUERY_ACK", _commModule);
        _mediator.Subscribe("S2F41_RCMD_ACK", _commModule);
        _mediator.Subscribe("S1F15_OFFLINE_ACK", _commModule);
        _mediator.Subscribe("S1F17_ONLINE_ACK", _commModule);

        // 3. Spooling 断线缓存补发/清空控制 (S6,F23)
        _mediator.Subscribe("S6F23_SPOOL_TRANSMIT_REQ", _commModule);

        // 4. 设备主动出站上报 (S6,F11 事件报告 / S5,F1 报警)
        _mediator.Subscribe("GEM_SEND_S6F11_PACKET", _commModule);
        _mediator.Subscribe("GEM_S5F1_ALARM_REPORT", _commModule);

        // 5. ECID 参数热重载同步
        _mediator.Subscribe("ECID_CONFIG_RELOADED", _commModule);

        // =====================================================================
        // B. EcidOptionsService 订阅的消息（Host S2,F15 修改与 UI 操作员修改）
        // =====================================================================
        _mediator.Subscribe("S2F15_HOST_WRITE_REQ", _ecidService);
        _mediator.Subscribe("UI_ECID_UPDATE_REQ", _ecidService);

        // =====================================================================
        // C. OfficialMsemModule 订阅的消息（远程控制指令 RCMD、在线状态切换与通信断连联动）
        // =====================================================================
        //_mediator.Subscribe("S2F41_RCMD_REQ", _msemModule);
        //_mediator.Subscribe("S1F15_HOST_OFFLINE_REQ", _msemModule);
        //_mediator.Subscribe("S1F17_HOST_ONLINE_REQ", _msemModule);
        //_mediator.Subscribe("GEM_COMMUNICATION_ESTABLISHED", _msemModule);
        //_mediator.Subscribe("GEM_COMMUNICATION_DISABLED", _msemModule);

        // =====================================================================
        // D. TraceabilityAuditModule 订阅的消息（全链路关键变更与系统生命周期审计）
        // =====================================================================
        //_mediator.Subscribe("ECID_AUDIT_TRAIL", _auditModule);
        //_mediator.Subscribe("GEM_COMMUNICATION_ESTABLISHED", _auditModule);
        //_mediator.Subscribe("GEM_COMMUNICATION_DISABLED", _auditModule);
        //_mediator.Subscribe("EQP_ENGINE_STARTED", _auditModule);
        //_mediator.Subscribe("EQP_ENGINE_STOPPING", _auditModule);
    }
}
