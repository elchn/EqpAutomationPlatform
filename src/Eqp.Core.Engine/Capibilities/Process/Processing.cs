//using System;
//using System.Collections.Generic;
//using System.Text;


//using Eqp.Core.Abstractions.Alarm;
//using Eqp.Core.Abstractions.Constants;
//using Eqp.Core.Abstractions.Interfaces;
//using Eqp.Core.Engine.Bus;
//using Eqp.Core.Engine.Capibilities.Alarm;
//using Eqp.Core.Engine.StateMachine;

//namespace Eqp.Core.Engine.Capibilities.Process;


//public enum E30ProcessState { IDLE, PROCESS_GROUP, SETUP, EXECUTING, PAUSED, ABORTING }
//public enum E30ProcessTrigger { START, SETUP_DONE, PAUSE, RESUME, COMPLETE, ABORT, ABORT_DONE }

//public sealed class InterlockedE30ProcessMachine : CompositeStateMachine<E30ProcessState, E30ProcessTrigger>, IModule
//{
//    public static readonly TopicDefinition<BusUnit> TopicCmdHwSafeRetract = new("CMD_HW_SAFE_RETRACT");
//    public static readonly TopicDefinition<BusUnit> TopicEvtHwSafeRetracted = new("EVT_HW_SAFE_RETRACTED");

//    private readonly PriorityCentralMediator _bus;
//    private readonly IAlarmInterlockProvider _alarmInterlock;

//    public override string NodeName => nameof(InterlockedE30ProcessMachine);
//    public string Name => NodeName;

//    public InterlockedE30ProcessMachine(
//        PriorityCentralMediator bus,
//        IAlarmInterlockProvider alarmInterlock) : base(E30ProcessState.IDLE)
//    {
//        _bus = bus;
//        _alarmInterlock = alarmInterlock;

//        // 1. 订阅报警安全联锁事件：自动执行抑制动作（PAUSE 或 ABORT -> ABORTING）
//        _bus.Subscribe(GemAlarmManager.TopicAlarmInterlockTriggered, action =>
//        {
//            switch (action)
//            {
//                case AlarmInterlockAction.PauseProcess:
//                    Fire(E30ProcessTrigger.PAUSE);
//                    break;

//                case AlarmInterlockAction.AbortProcess:
//                    Fire(E30ProcessTrigger.ABORT);
//                    break;
//            }
//        }, subscriberName: Name);

//        // 2. 订阅底层硬件安全收口到位反馈事件
//        _bus.Subscribe(TopicEvtHwSafeRetracted, () =>
//        {
//            Fire(E30ProcessTrigger.ABORT_DONE);
//        }, subscriberName: Name);

//        EnableDeepHistory(E30ProcessState.PROCESS_GROUP, defaultLowestLeaf: E30ProcessState.EXECUTING);

//        // 3. 启动互锁：只要存在任何未清除的联锁报警，严格禁止从 IDLE 启动
//        Machine.Configure(E30ProcessState.IDLE)
//            .PermitIf(E30ProcessTrigger.START, E30ProcessState.SETUP,
//                () => !_alarmInterlock.HasActiveInterlockAlarms,
//                guardDescription: "Cannot START while interlock alarms are active.");

//        Machine.Configure(E30ProcessState.PROCESS_GROUP)
//            .Permit(E30ProcessTrigger.PAUSE, E30ProcessState.PAUSED)
//            .Permit(E30ProcessTrigger.ABORT, E30ProcessState.ABORTING);

//        Machine.Configure(E30ProcessState.SETUP)
//            .SubstateOf(E30ProcessState.PROCESS_GROUP)
//            .Permit(E30ProcessTrigger.SETUP_DONE, E30ProcessState.EXECUTING);

//        Machine.Configure(E30ProcessState.EXECUTING)
//            .SubstateOf(E30ProcessState.PROCESS_GROUP)
//            .Permit(E30ProcessTrigger.COMPLETE, E30ProcessState.IDLE);

//        // 4. 恢复互锁：处于 PAUSED 时，只有当所有联锁报警均已清除后，才允许 RESUME 恢复
//        Machine.Configure(E30ProcessState.PAUSED)
//            .PermitDynamicIf(E30ProcessTrigger.RESUME,
//                () => GetSavedLowestLeaf(E30ProcessState.PROCESS_GROUP),
//                () => !_alarmInterlock.HasActiveInterlockAlarms,
//                guardDescription: "Cannot RESUME while interlock alarms are active.")
//            .Permit(E30ProcessTrigger.ABORT, E30ProcessState.ABORTING);

//        // 5. ABORTING 异步安全收口态：发送 High 优先级硬件复位指令，等待硬件到位后再回 IDLE
//        Machine.Configure(E30ProcessState.ABORTING)
//            .OnEntry(() =>
//            {
//                _bus.Publish(TopicCmdHwSafeRetract, sender: this, priority: EventPriority.High);
//            })
//            .Permit(E30ProcessTrigger.ABORT_DONE, E30ProcessState.IDLE);
//    }

//    public void Receive(string eventName, object payload) { }

//    protected override bool IsPauseTrigger(E30ProcessTrigger trigger) =>
//        trigger is E30ProcessTrigger.PAUSE or E30ProcessTrigger.ABORT;
//}

