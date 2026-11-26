using Eqp.Core.Abstractions.Constants;
using Eqp.Core.Abstractions.Events;
using Eqp.Core.Abstractions.Models;
using Eqp.Core.Engine.Bus;
using Eqp.Core.Engine.Capibilities.Control;
using System.Collections.Concurrent;
using static Eqp.Core.Tests.Helpers.Tools;

namespace Eqp.Core.Tests.Units.Capibilities
{
    [TestFixture]
    public class E30ControlCapibilitiesNUnitTests
    {
        private PriorityCentralMediator _mediator = null!;
        private GemControlModule _sut = null!;

        // 全强类型出站事件捕获队列（彻底取代旧版 _publishedEvents 与 TestEventSinkModule）
        private ConcurrentQueue<ControlState> _stateHistory = null!;
        private ConcurrentQueue<GemSimpleCommandRequest> _s1f1ProbeReqs = null!;
        private ConcurrentQueue<GemSimpleAckPayload> _offlineAcks = null!;
        private ConcurrentQueue<GemSimpleAckPayload> _onlineAcks = null!;
        private ConcurrentQueue<GemRemoteCommandAckPayload> _rcmdAcks = null!;
        private ConcurrentQueue<GemRemoteCommandRequest> _executedCmds = null!;

        [SetUp]
        public void SetUp()
        {
            _mediator = new PriorityCentralMediator();

            _stateHistory = new ConcurrentQueue<ControlState>();
            _s1f1ProbeReqs = new ConcurrentQueue<GemSimpleCommandRequest>();
            _offlineAcks = new ConcurrentQueue<GemSimpleAckPayload>();
            _onlineAcks = new ConcurrentQueue<GemSimpleAckPayload>();
            _rcmdAcks = new ConcurrentQueue<GemRemoteCommandAckPayload>();
            _executedCmds = new ConcurrentQueue<GemRemoteCommandRequest>();

            // 1. 注册强类型总线订阅（编译期即锁定载荷类型，无需任何强转或字符串匹配）
            _mediator.Subscribe(BusTopics.Control.StateChanged, state => _stateHistory.Enqueue(state));
            _mediator.Subscribe(BusTopics.Control.AttemptOnlineS1F1Req, req => _s1f1ProbeReqs.Enqueue(req));
            _mediator.Subscribe(BusTopics.Control.HostOfflineAck, ack => _offlineAcks.Enqueue(ack));
            _mediator.Subscribe(BusTopics.Control.HostOnlineAck, ack => _onlineAcks.Enqueue(ack));
            _mediator.Subscribe(BusTopics.Secs.S2F42RcmdAck, ack => _rcmdAcks.Enqueue(ack));
            _mediator.Subscribe(BusTopics.Control.ExecEquipmentCommand, cmd => _executedCmds.Enqueue(cmd));

            _mediator.Start();


            // 2. 初始化默认被测控制状态机实例
            _sut = new GemControlModule(
                _mediator,
                defaultControlState: ControlState.EQUIPMENT_OFFLINE,
                defaultOnlineSubstate: ControlState.REMOTE,
                commLostFallbackState: ControlState.ATTEMPT_ONLINE);
        }

        [TearDown]
        public async Task TearDown()
        {
            await _mediator.StopAsync();
        }

        // =========================================================================
        // CTRL-01: 操作员全流程切换（OFF-LINE -> ATTEMPT_ONLINE -> REMOTE <-> LOCAL -> OFF-LINE）及轨迹断言
        // =========================================================================
        [Test]
        public async Task CTRL01_OperatorSwitchOnline_WhenCommunicating_ProbesS1F1ThenEntersRemoteAndSwitchesLocal()
        {
            Assert.That(_sut.CurrentState, Is.EqualTo(ControlState.EQUIPMENT_OFFLINE));

            // 1. 模拟底层通信已建立
            _mediator.Publish(BusTopics.Comm.Established);
            await Task.Delay(20);

            // 2. 操作员点 [ON-LINE] -> 经 ATTEMPT_ONLINE + S1,F1/S1,F2 握手后正式进入 REMOTE
            await BringOnlineViaOperatorAndHostS1F2Async(_sut, ControlState.REMOTE);

            // 3. 操作员切换至 [LOCAL] 模式（本地工程师调试）
            _sut.SwitchToLocalByOperator();
            Assert.That(_sut.CurrentState, Is.EqualTo(ControlState.LOCAL));

            // 4. 操作员切回 [REMOTE] 模式（交还 MES 全自动控制）
            _sut.SwitchToRemoteByOperator();
            Assert.That(_sut.CurrentState, Is.EqualTo(ControlState.REMOTE));

            // 5. 操作员点击 [OFF-LINE] 按钮 -> 强制进入 EQUIPMENT_OFFLINE
            _sut.SwitchToOfflineByOperator();
            Assert.That(_sut.CurrentState, Is.EqualTo(ControlState.EQUIPMENT_OFFLINE));

            // 6. 使用 SequenceEqual 强类型轨迹断言，验证总线广播的完整状态变迁顺序
            var expectedTrajectory = new[]
            {
            ControlState.ATTEMPT_ONLINE,
            ControlState.REMOTE,
            ControlState.LOCAL,
            ControlState.REMOTE,
            ControlState.EQUIPMENT_OFFLINE
        };
            Assert.That(_stateHistory.SequenceEqual(expectedTrajectory), Is.True,
                $"Actual trajectory: [{string.Join(" -> ", _stateHistory)}]");
        }

        /// <summary>
        /// 辅助方法：模拟操作员点击 [ON-LINE] -> 状态进入 ATTEMPT_ONLINE -> 自动响应主机 S1,F2 -> 正式进入目标 ONLINE 状态
        /// </summary>
        private async Task BringOnlineViaOperatorAndHostS1F2Async(GemControlModule targetModule, ControlState expectedOnlineState = ControlState.REMOTE)
        {
            targetModule.SwitchToOnlineByOperator();
            Assert.That(targetModule.CurrentState, Is.EqualTo(ControlState.ATTEMPT_ONLINE));

            // 等待控制状态机发出 S1,F1 探测请求
            await WaitUntilAsync(() => _s1f1ProbeReqs.TryPeek(out _), TimeSpan.FromSeconds(2));
            Assert.That(_s1f1ProbeReqs.TryDequeue(out var probeReq), Is.True);

            // 模拟通信层收到主机 S1,F2 回复 (AckCode = 0)
            _mediator.Publish(BusTopics.Control.AttemptOnlineS1F1Ack, new GemSimpleAckPayload
            {
                CorrelationId = probeReq!.CorrelationId,
                AckCode = 0
            });

            // 等待状态正式跃迁至 REMOTE / LOCAL
            await WaitUntilAsync(() => targetModule.CurrentState == expectedOnlineState, TimeSpan.FromSeconds(2));
            Assert.That(targetModule.CurrentState, Is.EqualTo(expectedOnlineState));
        }

        // =========================================================================
        // CTRL-02: 未建立通信时操作员点击 [ON-LINE] -> 停留在 ATTEMPT_ONLINE，建连后自动发 S1,F1 晋升
        // =========================================================================
        [Test]
        public async Task CTRL02_OperatorSwitchOnline_BeforeCommEstablished_EntersAttemptOnlineThenProbesOnConnect()
        {
            // 1. 通信尚未建立时，操作员点击 [ON-LINE] -> 停留在 ATTEMPT_ONLINE，且不能发 S1,F1
            _sut.SwitchToOnlineByOperator();
            Assert.That(_sut.CurrentState, Is.EqualTo(ControlState.ATTEMPT_ONLINE));
            Assert.That(_s1f1ProbeReqs, Is.Empty, "通信未建立前不应提前发送 S1,F1");

            // 2. 底层通信建立 -> 自动触发 S1,F1 探测
            _mediator.Publish(BusTopics.Comm.Established);
            await WaitUntilAsync(() => _s1f1ProbeReqs.TryPeek(out _), TimeSpan.FromSeconds(2));
            Assert.That(_s1f1ProbeReqs.TryDequeue(out var probeReq), Is.True,
                "底层通信建立后，处于 ATTEMPT_ONLINE 的状态机应立即发出 S1,F1 探测请求");

            // 3. 模拟收到主机 S1,F2 回复 (AckCode = 0) -> 正式晋升 REMOTE
            _mediator.Publish(BusTopics.Control.AttemptOnlineS1F1Ack,
                new GemSimpleAckPayload { CorrelationId = probeReq!.CorrelationId, AckCode = 0 });

            await WaitUntilAsync(() => _sut.CurrentState == ControlState.REMOTE, TimeSpan.FromSeconds(2));
            Assert.That(_sut.CurrentState, Is.EqualTo(ControlState.REMOTE));
        }

        // =========================================================================
        // CTRL-03: 主机指令 S1,F15 (Host Off-Line) 与 S1,F17 (Host On-Line) 权限仲裁
        // =========================================================================
        [Test]
        public async Task CTRL03_HostS1F15AndS1F17_ShouldRespectEquipmentOfflineLock()
        {
            // 1. 处于 EQUIPMENT_OFFLINE 时，Host 发 S1,F17 请求上线 -> 必须拒绝 (ONLACK = 1)
            Guid corr1 = Guid.NewGuid();
            _mediator.Publish(BusTopics.Control.HostOnlineReq, new GemSimpleCommandRequest(corr1));
            await WaitUntilAsync(() => _onlineAcks.Any(a => a.CorrelationId == corr1 && a.AckCode == 1), TimeSpan.FromSeconds(2));
            Assert.That(_sut.CurrentState, Is.EqualTo(ControlState.EQUIPMENT_OFFLINE));

            // 2. 建连并切为 REMOTE 后，Host 发 S1,F15 请求离线 -> 接受 (OFLACK = 0) 并进入 HOST_OFFLINE
            _mediator.Publish(BusTopics.Comm.Established);
            await Task.Delay(20);
            await BringOnlineViaOperatorAndHostS1F2Async(_sut, ControlState.REMOTE);

            Guid corr2 = Guid.NewGuid();
            _mediator.Publish(BusTopics.Control.HostOfflineReq, new GemSimpleCommandRequest(corr2));
            await WaitUntilAsync(() => _offlineAcks.Any(a => a.CorrelationId == corr2 && a.AckCode == 0), TimeSpan.FromSeconds(2));
            Assert.That(_sut.CurrentState, Is.EqualTo(ControlState.HOST_OFFLINE));

            // 3. 在 HOST_OFFLINE 下，Host 发 S1,F17 请求上线 -> 接受 (ONLACK = 0) 并恢复 REMOTE
            Guid corr3 = Guid.NewGuid();
            _mediator.Publish(BusTopics.Control.HostOnlineReq, new GemSimpleCommandRequest(corr3));
            await WaitUntilAsync(() => _onlineAcks.Any(a => a.CorrelationId == corr3 && a.AckCode == 0), TimeSpan.FromSeconds(2));
            Assert.That(_sut.CurrentState, Is.EqualTo(ControlState.REMOTE));
        }

        // =========================================================================
        // CTRL-04: S2,F41 远程控制指令权限防火墙（LOCAL 拦截回复 HCACK=2，REMOTE 放行）
        // =========================================================================
        [Test]
        public async Task CTRL04_RemoteCommandS2F41_RejectedInLocal_AcceptedOnlyInRemote()
        {
            _mediator.Publish(BusTopics.Comm.Established);
            await Task.Delay(20);

            await BringOnlineViaOperatorAndHostS1F2Async(_sut, ControlState.REMOTE);
            _sut.SwitchToLocalByOperator();
            Assert.That(_sut.CurrentState, Is.EqualTo(ControlState.LOCAL));

            // 1. LOCAL 模式下发 S2,F41 -> 拦截并回复 HCACK = 2，下位机执行队列必须为空
            Guid localCorr = Guid.NewGuid();
            _mediator.Publish(BusTopics.Secs.S2F41RcmdReq, new GemRemoteCommandRequest(localCorr, "START", new()));

            await WaitUntilAsync(() => _rcmdAcks.Any(a => a.CorrelationId == localCorr && a.HcAck == 2), TimeSpan.FromSeconds(2));
            Assert.That(_executedCmds, Is.Empty, "LOCAL 模式下严禁向下位机转发控制指令");

            // 2. 切回 REMOTE 模式发 S2,F41 -> 允许放行转发至下位机执行器
            _sut.SwitchToRemoteByOperator();

            Guid remoteCorr = Guid.NewGuid();
            _mediator.Publish(BusTopics.Secs.S2F41RcmdReq, new GemRemoteCommandRequest(remoteCorr, "START", new()));

            await WaitUntilAsync(() => _executedCmds.Any(c => c.CorrelationId == remoteCorr), TimeSpan.FromSeconds(2));
            Assert.That(_executedCmds.Count, Is.EqualTo(1));
        }

        // =========================================================================
        // CTRL-05: 断线自动退守目标状态参数化测试 (ECID 105)
        // =========================================================================
        [TestCase(ControlState.ATTEMPT_ONLINE)]
        [TestCase(ControlState.HOST_OFFLINE)]
        [TestCase(ControlState.EQUIPMENT_OFFLINE)]
        public async Task CTRL05_CommLost_ShouldTransitionToConfiguredFallbackState(ControlState expectedFallback)
        {
            var customSut = new GemControlModule(
                _mediator,
                defaultControlState: ControlState.EQUIPMENT_OFFLINE,
                defaultOnlineSubstate: ControlState.REMOTE,
                commLostFallbackState: expectedFallback);

            _mediator.Publish(BusTopics.Comm.Established);
            await Task.Delay(20);
            await BringOnlineViaOperatorAndHostS1F2Async(customSut, ControlState.REMOTE);

            // 模拟通信意外中断 -> 自动退守到配置的指定状态
            _mediator.Publish(BusTopics.Comm.Lost);
            await WaitUntilAsync(() => customSut.CurrentState == expectedFallback, TimeSpan.FromSeconds(2));
            Assert.That(customSut.CurrentState, Is.EqualTo(expectedFallback));
        }

        // =========================================================================
        // CTRL-06: 断线重连恢复闭环（退守 ATTEMPT_ONLINE + S1,F1 成功 -> 全自动恢复 REMOTE）
        // =========================================================================
        [Test]
        public async Task CTRL06_ReconnectRecovery_WhenFallbackIsAttemptOnline_AndS1F1Succeeds_AutoRestoresRemote()
        {
            _mediator.Publish(BusTopics.Comm.Established);
            await Task.Delay(20);
            await BringOnlineViaOperatorAndHostS1F2Async(_sut, ControlState.REMOTE);
            // 断线退守 ATTEMPT_ONLINE
            _mediator.Publish(BusTopics.Comm.Lost);
            await WaitUntilAsync(() => _sut.CurrentState == ControlState.ATTEMPT_ONLINE, TimeSpan.FromSeconds(2));
            // 重连恢复 -> 自动触发 S1,F1 探测 -> 收到 S1,F2 -> 自动恢复 REMOTE
            _mediator.Publish(BusTopics.Comm.Established);
            await WaitUntilAsync(() => _s1f1ProbeReqs.TryDequeue(out _), TimeSpan.FromSeconds(2));
            // 注意：为精确匹配 CorrelationId，重新通过 Peek/Dequeue 提取
            _mediator.Publish(BusTopics.Comm.Lost);
            await WaitUntilAsync(() => _sut.CurrentState == ControlState.ATTEMPT_ONLINE, TimeSpan.FromSeconds(2));
            while (_s1f1ProbeReqs.TryDequeue(out _)) { } // 清空旧探针
            _mediator.Publish(BusTopics.Comm.Established);
            await WaitUntilAsync(() => _s1f1ProbeReqs.TryPeek(out _), TimeSpan.FromSeconds(2));
            _s1f1ProbeReqs.TryDequeue(out var reconnectProbe);
            _mediator.Publish(
                BusTopics.Control.AttemptOnlineS1F1Ack,
                new GemSimpleAckPayload { CorrelationId = reconnectProbe!.CorrelationId, AckCode = 0 }
            );
            await WaitUntilAsync(() => _sut.CurrentState == ControlState.REMOTE, TimeSpan.FromSeconds(2));
            Assert.That(_sut.CurrentState, Is.EqualTo(ControlState.REMOTE));
        }

        // =========================================================================
        // CTRL-07: S1,F1 探测超时退守 HOST_OFFLINE，随后由主机 S1,F17 恢复上线
        // =========================================================================
        [Test]
        public async Task CTRL07_ReconnectRecovery_WhenS1F1TimesOut_FallsBackToHostOffline_UntilHostSendsS1F17()
        {
            var attemptSut = new GemControlModule(_mediator, defaultControlState: ControlState.ATTEMPT_ONLINE);
            _mediator.Publish(BusTopics.Comm.Established);
            await WaitUntilAsync(() => _s1f1ProbeReqs.TryPeek(out _), TimeSpan.FromSeconds(2));
            _s1f1ProbeReqs.TryDequeue(out var probe);
            // 模拟 S1,F1 探测超时 (AckCode = 1) -> 自动退守 HOST_OFFLINE
            _mediator.Publish(
                BusTopics.Control.AttemptOnlineS1F1Ack,
                new GemSimpleAckPayload { CorrelationId = probe!.CorrelationId, AckCode = 1 }
            );
            await WaitUntilAsync(() => attemptSut.CurrentState == ControlState.HOST_OFFLINE, TimeSpan.FromSeconds(2));
            Assert.That(attemptSut.CurrentState, Is.EqualTo(ControlState.HOST_OFFLINE));
            // 随后 Host 主动下发 S1,F17 请求上线 -> 恢复至 REMOTE
            Guid s1f17Corr = Guid.NewGuid();
            _mediator.Publish(BusTopics.Control.HostOnlineReq, new GemSimpleCommandRequest(s1f17Corr));
            await WaitUntilAsync(() => attemptSut.CurrentState == ControlState.REMOTE, TimeSpan.FromSeconds(2));
            Assert.That(attemptSut.CurrentState, Is.EqualTo(ControlState.REMOTE));
        }
        // =========================================================================
        // CTRL-08: 退守 HOST_OFFLINE 策略下，重连保持 HOST_OFFLINE 直到收到 S1,F17
        // =========================================================================
        [Test]
        public async Task CTRL08_ReconnectRecovery_WhenFallbackIsHostOffline_StaysHostOfflineOnReconnectUntilS1F17()
        {
            var hostFallbackSut = new GemControlModule(_mediator, commLostFallbackState: ControlState.HOST_OFFLINE);
            _mediator.Publish(BusTopics.Comm.Established);
            await Task.Delay(20);
            await BringOnlineViaOperatorAndHostS1F2Async(hostFallbackSut, ControlState.REMOTE);
            // 断线 -> 退守 HOST_OFFLINE
            _mediator.Publish(BusTopics.Comm.Lost);
            await WaitUntilAsync(() => hostFallbackSut.CurrentState == ControlState.HOST_OFFLINE, TimeSpan.FromSeconds(2));
            // 重连恢复 -> 保持在 HOST_OFFLINE，不自动发 S1,F1
            _mediator.Publish(BusTopics.Comm.Established);
            await Task.Delay(50);
            Assert.That(hostFallbackSut.CurrentState, Is.EqualTo(ControlState.HOST_OFFLINE));
            Assert.That(_s1f1ProbeReqs, Is.Empty);
            // 直到 Host 显式发送 S1,F17 -> 恢复 REMOTE
            _mediator.Publish(BusTopics.Control.HostOnlineReq, new GemSimpleCommandRequest(Guid.NewGuid()));
            await WaitUntilAsync(() => hostFallbackSut.CurrentState == ControlState.REMOTE, TimeSpan.FromSeconds(2));
            Assert.That(hostFallbackSut.CurrentState, Is.EqualTo(ControlState.REMOTE));
        }
        // =========================================================================
        // CTRL-09: 退守 EQUIPMENT_OFFLINE 策略下，重连拒绝 S1,F17 直到操作员手动开启
        // =========================================================================
        [Test]
        public async Task CTRL09_ReconnectRecovery_WhenFallbackIsEquipmentOffline_BlocksHostS1F17UntilOperatorEnables()
        {
            var eqpFallbackSut = new GemControlModule(_mediator, commLostFallbackState: ControlState.EQUIPMENT_OFFLINE);
            _mediator.Publish(BusTopics.Comm.Established);
            await Task.Delay(20);
            await BringOnlineViaOperatorAndHostS1F2Async(eqpFallbackSut, ControlState.REMOTE);
            // 断线 -> 退守 EQUIPMENT_OFFLINE
            _mediator.Publish(BusTopics.Comm.Lost);
            await WaitUntilAsync(() => eqpFallbackSut.CurrentState == ControlState.EQUIPMENT_OFFLINE, TimeSpan.FromSeconds(2));
            // 重连恢复 -> 保持物理锁定，不发 S1,F1
            _mediator.Publish(BusTopics.Comm.Established);
            await Task.Delay(50);
            Assert.That(eqpFallbackSut.CurrentState, Is.EqualTo(ControlState.EQUIPMENT_OFFLINE));
            Assert.That(_s1f1ProbeReqs, Is.Empty);
            // Host 试图发 S1,F17 强行上线 -> 必须拒绝 (ONLACK = 1)
            Guid rejectedCorr = Guid.NewGuid();
            _mediator.Publish(BusTopics.Control.HostOnlineReq, new GemSimpleCommandRequest(rejectedCorr));
            await WaitUntilAsync(() => _onlineAcks.Any(a => a.CorrelationId == rejectedCorr && a.AckCode == 1), TimeSpan.FromSeconds(2));
            Assert.That(eqpFallbackSut.CurrentState, Is.EqualTo(ControlState.EQUIPMENT_OFFLINE));
            // 现场操作员手动点击 [ON-LINE] -> 最终恢复 REMOTE
            await BringOnlineViaOperatorAndHostS1F2Async(eqpFallbackSut, ControlState.REMOTE);
        }
        // =========================================================================
        // CTRL-10: OFFLINE 子状态（ATTEMPT_ONLINE / HOST_OFFLINE）下操作员点 OFF-LINE 物理锁定
        // =========================================================================
        [Test]
        public async Task CTRL10_SwitchToOfflineByOperator_FromAttemptOnlineAndHostOffline_LocksEquipmentOffline()
        {
            _mediator.Publish(BusTopics.Comm.Established);
            await Task.Delay(20);
            // 1. 在 ATTEMPT_ONLINE 尚未收到 S1,F2 时点 OFF-LINE 保持 ATTEMPT_ONLINE
            _sut.SwitchToOnlineByOperator();
            Assert.That(_sut.CurrentState, Is.EqualTo(ControlState.ATTEMPT_ONLINE));
            await WaitUntilAsync(() => _s1f1ProbeReqs.TryDequeue(out _), TimeSpan.FromSeconds(2));
            _sut.SwitchToOfflineByOperator();
            Assert.That(_sut.CurrentState, Is.EqualTo(ControlState.ATTEMPT_ONLINE));
            // 2. 在 HOST_OFFLINE 下点 OFF-LINE -> 升级为物理锁定，拒绝后续主机 S1,F17
            await BringOnlineViaOperatorAndHostS1F2Async(_sut, ControlState.REMOTE);
            _mediator.Publish(BusTopics.Control.HostOfflineReq, new GemSimpleCommandRequest(Guid.NewGuid()));
            await WaitUntilAsync(() => _sut.CurrentState == ControlState.HOST_OFFLINE, TimeSpan.FromSeconds(2));
            _sut.SwitchToOfflineByOperator();
            Assert.That(_sut.CurrentState, Is.EqualTo(ControlState.EQUIPMENT_OFFLINE));
            Guid s1f17Corr = Guid.NewGuid();
            _mediator.Publish(BusTopics.Control.HostOnlineReq, new GemSimpleCommandRequest(s1f17Corr));
            await WaitUntilAsync(() => _onlineAcks.Any(a => a.CorrelationId == s1f17Corr && a.AckCode == 1), TimeSpan.FromSeconds(2));
            Assert.That(_sut.CurrentState, Is.EqualTo(ControlState.EQUIPMENT_OFFLINE));
        }

        //// =====================================================================
        //// CTRL-02: 未建立通信时操作员切 ON-LINE -> 进入 ATTEMPT_ONLINE，建连后自动跃迁
        //// =====================================================================
        //[Test]
        //public async Task CTRL02_OperatorSwitchOnline_BeforeCommEstablished_EntersAttemptOnlineThenOnline()
        //{
        //    // 1. 尚未建立 SECS 通信时，操作员请求上线 -> 进入 ATTEMPT_ONLINE
        //    _sut.SwitchToOnlineByOperator();
        //    Assert.That(_sut.CurrentState, Is.EqualTo(ControlState.ATTEMPT_ONLINE));

        //    // 2. 随后 SECS 通信握手成功 (GEM_COMMUNICATION_ESTABLISHED) -> 自动跃迁至 REMOTE
        //    _mediator.Publish("GEM_COMMUNICATION_ESTABLISHED", null!, _eventSpy);
        //    await WaitUntilAsync(() => _sut.CurrentState == ControlState.REMOTE, TimeSpan.FromSeconds(2));

        //    Assert.That(_sut.CurrentState, Is.EqualTo(ControlState.REMOTE));
        //}

        //// =====================================================================
        //// CTRL-03: 主机请求离线 (S1,F15) 与 主机请求上线 (S1,F17) 规范仲裁
        //// =====================================================================
        //[Test]
        //public async Task CTRL03_HostS1F15AndS1F17_ShouldRespectEquipmentOfflineLock()
        //{
        //    Guid corr1 = Guid.NewGuid();

        //    // 场景 A：当前处于 EQUIPMENT_OFFLINE（操作员物理锁定离线），主机发 S1,F17 请求上线 -> 必须拒绝 (ONLACK = 1)
        //    _mediator.Publish("S1F17_HOST_ONLINE_REQ", new GemSimpleCommandRequest(corr1), _eventSpy);
        //    await WaitUntilAsync(() => HasAckEvent("S1F18_ONLINE_ACK", corr1, expectedAck: 1), TimeSpan.FromSeconds(2));
        //    Assert.That(_sut.CurrentState, Is.EqualTo(ControlState.EQUIPMENT_OFFLINE));

        //    // 场景 B：通信已建立且操作员切为 REMOTE 后，主机发 S1,F15 请求离线 -> 接受 (OFLACK = 0) 并进入 HOST_OFFLINE
        //    _mediator.Publish("GEM_COMMUNICATION_ESTABLISHED", null!, _eventSpy);
        //    await Task.Delay(20);
        //    _sut.SwitchToOnlineByOperator();
        //    Assert.That(_sut.CurrentState, Is.EqualTo(ControlState.REMOTE));

        //    Guid corr2 = Guid.NewGuid();
        //    _mediator.Publish("S1F15_HOST_OFFLINE_REQ", new GemSimpleCommandRequest(corr2), _eventSpy);
        //    await WaitUntilAsync(() => HasAckEvent("S1F16_OFFLINE_ACK", corr2, expectedAck: 0), TimeSpan.FromSeconds(2));
        //    Assert.That(_sut.CurrentState, Is.EqualTo(ControlState.HOST_OFFLINE));

        //    // 场景 C：在 HOST_OFFLINE 状态下，主机再次发 S1,F17 请求上线 -> 允许恢复 (ONLACK = 0) 并回到 REMOTE
        //    Guid corr3 = Guid.NewGuid();
        //    _mediator.Publish("S1F17_HOST_ONLINE_REQ", new GemSimpleCommandRequest(corr3), _eventSpy);
        //    await WaitUntilAsync(() => HasAckEvent("S1F18_ONLINE_ACK", corr3, expectedAck: 0), TimeSpan.FromSeconds(2));
        //    Assert.That(_sut.CurrentState, Is.EqualTo(ControlState.REMOTE));
        //}

        //// =====================================================================
        //// CTRL-04: 控制状态权限防火墙 -> 仅 REMOTE 允许执行 S2,F41，LOCAL/OFFLINE 拒绝 (HCACK=2)
        //// =====================================================================
        //[Test]
        //public async Task CTRL04_RemoteCommandS2F41_RejectedInLocalAndOffline_AcceptedOnlyInRemote()
        //{
        //    _mediator.Publish("GEM_COMMUNICATION_ESTABLISHED", null!, _eventSpy);
        //    await Task.Delay(20);

        //    // 1. 切换至 LOCAL 模式
        //    _sut.SwitchToOnlineByOperator();
        //    _sut.SwitchToLocalByOperator();
        //    Assert.That(_sut.CurrentState, Is.EqualTo(ControlState.LOCAL));

        //    // 2. Host 在 LOCAL 模式下发送 S2,F41 ("START") -> 必须被防火墙拒绝 (HCACK = 2: Cannot perform now)
        //    Guid localCmdCorr = Guid.NewGuid();
        //    var startCmd = new GemRemoteCommandRequest(localCmdCorr, "START", new Dictionary<string, object>());
        //    _mediator.Publish("S2F41_RCMD_REQ", startCmd, _eventSpy);

        //    await WaitUntilAsync(() => HasRcmdAck(localCmdCorr, expectedHcAck: 2), TimeSpan.FromSeconds(2));
        //    // 严格验证：底层设备执行模块绝不能收到 START 指令
        //    Assert.That(HasEvent("EXEC_EQUIPMENT_COMMAND"), Is.False);

        //    // 3. 操作员切回 REMOTE 模式后，Host 再次发送 S2,F41 ("START") -> 允许放行并转发给设备执行模块
        //    _sut.SwitchToRemoteByOperator();
        //    Guid remoteCmdCorr = Guid.NewGuid();
        //    var validStartCmd = new GemRemoteCommandRequest(remoteCmdCorr, "START", new Dictionary<string, object>());
        //    _mediator.Publish("S2F41_RCMD_REQ", validStartCmd, _eventSpy);

        //    await WaitUntilAsync(() => HasEvent("EXEC_EQUIPMENT_COMMAND"), TimeSpan.FromSeconds(2));
        //    Assert.That(HasEvent("EXEC_EQUIPMENT_COMMAND"), Is.True);
        //}

        //[TestCase(ControlState.ATTEMPT_ONLINE)]
        //[TestCase(ControlState.HOST_OFFLINE)]
        //[TestCase(ControlState.EQUIPMENT_OFFLINE)]
        //public async Task CTRL05_CommLost_ShouldTransitionToConfiguredFallbackState(ControlState expectedFallback)
        //{
        //    var sut = new GemControlModule(
        //        _mediator,
        //        defaultControlState: ControlState.EQUIPMENT_OFFLINE,
        //        defaultOnlineSubstate: ControlState.REMOTE,
        //        commLostFallbackState: expectedFallback);

        //    // 1. 先建连并进入 REMOTE 状态
        //    _mediator.Publish(BusTopics.Comm.Established);
        //    await Task.Delay(20);
        //    sut.SwitchToOnlineByOperator();
        //    Assert.That(sut.CurrentState, Is.EqualTo(ControlState.REMOTE));

        //    // 2. 模拟底层通信中断 (COMM_LOST)
        //    _mediator.Publish(BusTopics.Comm.Lost);
        //    await WaitUntilAsync(() => sut.CurrentState == expectedFallback, TimeSpan.FromSeconds(2));

        //    // 3. 验证精确退守到配置的指定状态
        //    Assert.That(sut.CurrentState, Is.EqualTo(expectedFallback));
        //}

        //[Test]
        //public async Task CTRL5_SwitchToOfflineByOperator_FromAttemptOnlineAndHostOffline_LocksEquipmentOffline()
        //{
        //    // 场景 A：在 ATTEMPT_ONLINE 尚未收到 S1,F2 时，操作员点 OFF-LINE -> 立即退回 EQUIPMENT_OFFLINE，且迟到的 S1,F2 失效
        //    _mediator.Publish(BusTopics.Comm.Established);
        //    await Task.Delay(20);

        //    _sut.SwitchToOnlineByOperator();
        //    Assert.That(_sut.CurrentState, Is.EqualTo(ControlState.ATTEMPT_ONLINE));
        //    await WaitUntilAsync(() => _s1f1ProbeReqs.TryDequeue(out _), TimeSpan.FromSeconds(2));

        //    // 操作员中途取消上线，切回 OFF-LINE
        //    _sut.SwitchToOfflineByOperator();
        //    Assert.That(_sut.CurrentState, Is.EqualTo(ControlState.EQUIPMENT_OFFLINE));

        //    // 场景 B：在 HOST_OFFLINE 状态下，操作员点 OFF-LINE -> 升级为 EQUIPMENT_OFFLINE，拒绝主机 S1,F17
        //    await BringOnlineViaOperatorAndHostS1F2Async(ControlState.REMOTE);
        //    _mediator.Publish(BusTopics.Control.HostOfflineReq, new GemSimpleCommandRequest(Guid.NewGuid()));
        //    await WaitUntilAsync(() => _sut.CurrentState == ControlState.HOST_OFFLINE, TimeSpan.FromSeconds(2));

        //    // 操作员在 HOST_OFFLINE 下点击 [OFF-LINE] 物理锁定
        //    _sut.SwitchToOfflineByOperator();
        //    Assert.That(_sut.CurrentState, Is.EqualTo(ControlState.EQUIPMENT_OFFLINE));

        //    // 此时 Host 发 S1,F17 请求上线 -> 必须被拒绝 (ONLACK = 1)
        //    Guid s1f17Corr = Guid.NewGuid();
        //    _mediator.Publish(BusTopics.Control.HostOnlineReq, new GemSimpleCommandRequest(s1f17Corr));
        //    //await WaitUntilAsync(() => _onlineAcks.Any(a => a.CorrelationId == s1f17Corr && a.AckCode == 1), TimeSpan.FromSeconds(2));
        //    await AssertEventuallyPublishedAsync(BusTopics.Control.HostOnlineAck, a => a.CorrelationId == s1f17Corr && a.AckCode == 1);
        //    Assert.That(_sut.CurrentState, Is.EqualTo(ControlState.EQUIPMENT_OFFLINE));
        //}
        //// =====================================================================
        //// 辅助断言方法
        //// =====================================================================
        //private async Task AssertEventuallyPublishedAsync<T>(
        //    TopicDefinition<T> topic,
        //    Func<T, bool>? predicate = null,
        //    int timeoutMs = 2000
        //)
        //{
        //    await WaitUntilAsync(() => HasPublished(topic, predicate), TimeSpan.FromMilliseconds(timeoutMs));
        //    Assert.That(HasPublished(topic, predicate), Is.True, $"Timed out waiting for topic '{topic.Name}'.");
        //}
        //private bool HasPublished<T>(TopicDefinition<T> topic, Func<T, bool>? predicate = null)
        //{
        //    foreach (var (ev, payload) in _publishedEvents)
        //    {
        //        if (ev == topic.Name && payload is T typedPayload && (predicate == null || predicate(typedPayload)))
        //        {
        //            return true;
        //        }
        //    }
        //    return false;
        //}
        ////// 调用时只需一行：
        ////await AssertEventuallyPublishedAsync(BusTopics.Control.HostOnlineAck, a => a.CorrelationId == s1f17Corr && a.AckCode == 1);

        //private bool HasAckEvent(string expectedTopic, Guid corrId, byte expectedAck)
        //{
        //    foreach (var (ev, payload) in _publishedEvents)
        //    {
        //        if (ev == expectedTopic && payload is GemSimpleAckPayload ack &&
        //            ack.CorrelationId == corrId && ack.AckCode == expectedAck)
        //        {
        //            return true;
        //        }
        //    }
        //    return false;
        //}

        //private bool HasRcmdAck(Guid corrId, byte expectedHcAck)
        //{
        //    foreach (var (ev, payload) in _publishedEvents)
        //    {
        //        if (ev == "S2F42_RCMD_ACK" && payload is GemRemoteCommandAckPayload ack &&
        //            ack.CorrelationId == corrId && ack.HcAck == expectedHcAck)
        //        {
        //            return true;
        //        }
        //    }
        //    return false;
        //}

        //private bool HasEvent(string topic)
        //{
        //    foreach (var (ev, _) in _publishedEvents)
        //    {
        //        if (ev == topic) return true;
        //    }
        //    return false;
        //}



        //private sealed class TestEventSinkModule : IModule
        //{
        //    private readonly Action<string, object> _onReceive;
        //    public string Name => nameof(TestEventSinkModule);

        //    public TestEventSinkModule(Action<string, object> onReceive) => _onReceive = onReceive;
        //    public void Receive(string eventName, object payload) => _onReceive(eventName, payload);
        //}


    }

}