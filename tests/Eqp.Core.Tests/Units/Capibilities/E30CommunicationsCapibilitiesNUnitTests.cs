using Eqp.Core.Abstractions.Interfaces;
using Eqp.Core.Abstractions.Models;
using Eqp.Core.Engine.Bus;
using Eqp.Core.Engine.Capibilities.Communications;
using Eqp.Core.Engine.Capibilities.Spooling;
using Microsoft.Extensions.Options;
using NSubstitute;
using System.Collections.Concurrent;

namespace Eqp.Core.Tests.Units.Capibilities;

[TestFixture]
public class E30CommunicationsCapibilitiesNUnitTests
{
    private string _spoolDir = null!;
    private PriorityCentralMediator _mediator = null!;
    private ISecsDriverStack _secsStack = null!;
    private SpoolingManager _spoolingManager = null!;
    private IOptionsMonitor<GemEcidOptions> _ecidMonitor = null!;
    private GemEcidOptions _currentOptions = null!;
    private GemCommunicationModule _sut = null!;

    private sealed class TestEventSinkModule(Action<string, object> onReceive) : IModule
    {
        public string Name => nameof(TestEventSinkModule);
        public void Receive(string eventName, object payload) => onReceive(eventName, payload);
    }

    [SetUp]
    public void SetUp()
    {
        _spoolDir = Path.Combine(Path.GetTempPath(), "eqp_spool_tests", Guid.NewGuid().ToString("N"));
        _mediator = new PriorityCentralMediator();

        _mediator.Start();
        _secsStack = Substitute.For<ISecsDriverStack>();
        _spoolingManager = new SpoolingManager(_spoolDir);
        _ecidMonitor = Substitute.For<IOptionsMonitor<GemEcidOptions>>();

        _currentOptions = new GemEcidOptions
        {
            DefaultCommState = 0,
            EstablishCommunicationsTimeoutMs = 500
        };
        _ecidMonitor.CurrentValue.Returns(_ => _currentOptions);

        _sut = new GemCommunicationModule(_mediator, _secsStack, _spoolingManager, _ecidMonitor);
    }

    [TearDown]
    public void TearDown()
    {
        _sut?.Dispose();

        if (_mediator is IAsyncDisposable asyncMediator)
        {
            asyncMediator.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        else if (_mediator is IDisposable disposableMediator)
        {
            disposableMediator.Dispose();
        }

        if (_secsStack is IAsyncDisposable asyncStack)
        {
            asyncStack.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        else if (_secsStack is IDisposable disposableStack)
        {
            disposableStack.Dispose();
        }

        if (!string.IsNullOrEmpty(_spoolDir) && Directory.Exists(_spoolDir))
        {
            try
            {
                Directory.Delete(_spoolDir, recursive: true);
            }
            catch
            {
                // Ignore cleanup errors on locked temp files
            }
        }
    }

    // -------------------------------------------------------------------------
    // E30-CM-01: DISABLED 状态与立即停用
    // -------------------------------------------------------------------------

    [Test]
    public async Task CM01_InitialStateIsDisabled_AndImmediateDisableStopsSessionAndFlushesLink()
    {
        // 针对 SEMI E30 通信状态机（GemCommunicationModule）的硬熔断与防火墙单元测试，核心目标是验证：操作员在任何时刻点击 DISABLED 时，系统能瞬间切断所有挂起的异步握手、关闭底层 Socket，并形成绝对防火墙拦截后续的入站与出站报文

        // 初始状态断言
        Assert.That(_sut.CurrentState, Is.EqualTo(CommunicationsState.DISABLED));

        // 制造挂起事务，模拟网络卡死或主机迟迟不回复的“半挂起（In-flight）”状态
        var blockingReply = new TaskCompletionSource<SecsMessagePacket>(TaskCreationOptions.RunContinuationsAsynchronously);
        _secsStack
            .SendPrimaryAndWaitReplyAsync(Arg.Any<SecsMessagePacket>(), Arg.Any<CancellationToken>())
            .Returns(_ => blockingReply.Task);

        await _sut.EnableCommunicationsAsync();
        Assert.That(_sut.CurrentState, Is.EqualTo(CommunicationsState.NOT_COMMUNICATING));

        // 订阅广播并执行熔断
        var events = new ConcurrentQueue<string>();
        _mediator.Subscribe("GEM_COMMUNICATION_DISABLED", new TestEventSinkModule((ev, _) => events.Enqueue(ev)));

        await _sut.DisableCommunicationsImmediatelyAsync();

        // 断言熔断效果
        Assert.That(_sut.CurrentState, Is.EqualTo(CommunicationsState.DISABLED)); // 主状态机瞬间回退至 DISABLED
        Assert.That(events, Does.Contain("GEM_COMMUNICATION_DISABLED")); // 总线广播了停用通知，供界面刷新指示灯
        await _secsStack.Received(1).DisableAndFlushLinkAsync(); // 底层驱动精确调用了 1 次 DisableAndFlushLinkAsync() 关闭 TCP 连接并清空发送队列

        // 清空历史调用记录后，模拟底层网卡在关闭瞬间收到一条残留的 S1,F13 建连请求
        _secsStack.ClearReceivedCalls();
        _secsStack.OnPrimaryMessageReceived += Raise.Event<Action<SecsMessagePacket>>(
            new SecsMessagePacket
            {
                Stream = 1,
                Function = 13,
                ReplyExpected = true,
                SystemBytes = 0x01020304
            });

        // 模拟业务层出站请求，试图在停用状态下发送事件报告
        _sut.Receive("GEM_SEND_S6F11_PACKET", new SecsMessagePacket { Stream = 6, Function = 11 });

        // 等待 50ms 后，严格断言底层驱动 _secsStack 既没有发出任何 Primary 报文（SendPrimaryAsync），也没有发出任何 Secondary 回复（SendReplyAsync）
        await Task.Delay(50);
        await _secsStack.DidNotReceive().SendPrimaryAsync(Arg.Any<SecsMessagePacket>(), Arg.Any<CancellationToken>());
        await _secsStack.DidNotReceive().SendReplyAsync(Arg.Any<SecsMessagePacket>(), Arg.Any<SecsMessagePacket>(), Arg.Any<CancellationToken>());
    }

    // -------------------------------------------------------------------------
    // E30-CM-02: ENABLED 子状态与默认启动配置
    // -------------------------------------------------------------------------

    [TestCase(0, CommunicationsState.DISABLED)]
    [TestCase(2, CommunicationsState.DISABLED)]
    public void CM02_InitializeOnStartup_WhenDefaultCommStateNotOne_RemainsDisabled(byte defaultCommState, CommunicationsState expected)
    {
        _currentOptions = new GemEcidOptions
        {
            DefaultCommState = defaultCommState,
            EstablishCommunicationsTimeoutMs = 500
        };

        _sut.InitializeOnStartup();

        Assert.That(_sut.CurrentState, Is.EqualTo(expected));
        _secsStack.DidNotReceive().EnableLinkAsync(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task CM02_InitializeOnStartup_WhenDefaultCommStateIsOne_EntersNotCommunicatingAndPublishesEvent()
    {
        _currentOptions = new GemEcidOptions
        {
            DefaultCommState = 1,
            EstablishCommunicationsTimeoutMs = 500
        };

        var waitingEvent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediator.Subscribe("GEM_COMMUNICATION_ENABLED_WAITING", new TestEventSinkModule((_, _) => waitingEvent.TrySetResult(true)));

        _secsStack
            .SendPrimaryAndWaitReplyAsync(Arg.Any<SecsMessagePacket>(), Arg.Any<CancellationToken>())
            .Returns(_ => new TaskCompletionSource<SecsMessagePacket>().Task);

        _sut.InitializeOnStartup();

        Assert.That(await waitingEvent.Task.WaitAsync(TimeSpan.FromSeconds(2)), Is.True);
        Assert.That(_sut.CurrentState, Is.EqualTo(CommunicationsState.NOT_COMMUNICATING));
        await _secsStack.Received(1).EnableLinkAsync(Arg.Any<CancellationToken>());
    }

    // -------------------------------------------------------------------------
    // E30-CM-03: NOT COMMUNICATING 出入站守卫
    // -------------------------------------------------------------------------

    [Test]
    public async Task CM03_InNotCommunicating_OutboundNonHandshakeMessagesAreInterceptedBySpooling()
    {
        // 验证设备在 NOT_COMMUNICATING（未建立通信/断线）状态下，出站业务报文（如 S6,F11 事件报告）会被 SpoolingManager 自动拦截并持久化到本地磁盘缓存文件，而不会尝试发往网络的单元测试

        // 阻塞轨道 A 握手
        _secsStack
            .SendPrimaryAndWaitReplyAsync(Arg.Any<SecsMessagePacket>(), Arg.Any<CancellationToken>())
            .Returns(_ => new TaskCompletionSource<SecsMessagePacket>().Task);

        await _sut.EnableCommunicationsAsync();
        Assert.That(_sut.CurrentState, Is.EqualTo(CommunicationsState.NOT_COMMUNICATING));

        // Activate spooling via CommLost so S6F11 is spooled instead of sent directly
        _spoolingManager.OnCommunicationStateChanged(false);
        Assert.That(_spoolingManager.CurrentState, Is.EqualTo(SpoolState.SpoolNotFull));

        // 模拟业务层出站 S6, F11 事件报告
        var s6f11Packet = new SecsMessagePacket
        {
            Stream = 6,
            Function = 11,
            ReplyExpected = true,
            BodyItems = new Dictionary<string, object>
            {
                ["CEID"] = 2001u,
                ["REPORTS"] = new Dictionary<int, object> { [1] = "TEST_DATA" }
            }
        };
        _sut.Receive("GEM_SEND_S6F11_PACKET", s6f11Packet);
        await Task.Delay(50);

        // 底层驱动 _secsStack 没有调用 SendPrimaryAsync 发送 S6,F11
        await _secsStack.DidNotReceive().SendPrimaryAsync(
            Arg.Is<SecsMessagePacket>(p => p.Stream == 6 && p.Function == 11),
            Arg.Any<CancellationToken>());

        // 磁盘持久化断言
        Assert.That(File.Exists(Path.Combine(_spoolDir, "eqp_spool_buffer.jsonl")), Is.True);
    }

    [Test]
    public async Task CM03_InNotCommunicating_InboundNonS1F13TriggersStream9ErrorAndRemainsNotCommunicating()
    {
        _secsStack
            .SendPrimaryAndWaitReplyAsync(Arg.Any<SecsMessagePacket>(), Arg.Any<CancellationToken>())
            .Returns(_ => new TaskCompletionSource<SecsMessagePacket>().Task);

        var s9PacketTcs = new TaskCompletionSource<SecsMessagePacket>(TaskCreationOptions.RunContinuationsAsynchronously);
        _secsStack
            .SendPrimaryAsync(
                Arg.Is<SecsMessagePacket>(p => p.Stream == 9 && !p.ReplyExpected),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                s9PacketTcs.TrySetResult(callInfo.Arg<SecsMessagePacket>());
                return Task.CompletedTask;
            });

        await _sut.EnableCommunicationsAsync();

        _secsStack.OnPrimaryMessageReceived += Raise.Event<Action<SecsMessagePacket>>(
            new SecsMessagePacket
            {
                Stream = 1,
                Function = 1,
                ReplyExpected = true,
                SystemBytes = 0xAABBCCDD
            });

        var s9 = await s9PacketTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.That(s9.Stream, Is.EqualTo(9));
        Assert.That(s9.BodyItems["MHEAD"], Is.TypeOf<byte[]>());
        Assert.That(((byte[])s9.BodyItems["MHEAD"]).Length, Is.EqualTo(10));
        Assert.That(_sut.CurrentState, Is.EqualTo(CommunicationsState.NOT_COMMUNICATING));
    }

    // -------------------------------------------------------------------------
    // E30-CM-04: 设备主动建连 (S1F13 -> S1F14) 与 CommDelay 重试
    // -------------------------------------------------------------------------

    [Test]
    public async Task CM04_EquipInitiatedS1F13_WhenCommAckIsZero_TransitionsToCommunicating()
    {
        // 验证设备启用通信后，主动发出 S1,F13 且收到 Host 回复 S1,F14 (COMMACK = 0) 时，主状态机立即跃迁进入 COMMUNICATING 并广播建连成功事件

        // 订阅总线建连事件
        var establishedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);  // 用于精确捕获状态机进入 COMMUNICATING 的瞬间
        _mediator.Subscribe("GEM_COMMUNICATION_ESTABLISHED", new TestEventSinkModule((_, _) => establishedTcs.TrySetResult(true)));

        // 配置成功握手桩
        _secsStack
            .SendPrimaryAndWaitReplyAsync(
                Arg.Is<SecsMessagePacket>(p => p.Stream == 1 && p.Function == 13 && p.ReplyExpected),
                Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(new SecsMessagePacket
            {
                Stream = 1,
                Function = 14,
                BodyItems = new Dictionary<string, object> { ["COMMACK"] = (byte)0 }
            })); // 当收到设备发出的 S1,F13 (ReplyExpected == true) 时，立即模拟返回 S1,F14 且字典中包含 COMMACK = (byte)0（表示主机接受建立通信）

        // 激活并断言
        await _sut.EnableCommunicationsAsync();

        Assert.That(await establishedTcs.Task.WaitAsync(TimeSpan.FromSeconds(2)), Is.True); // 调用 EnableCommunicationsAsync() 后，等待不超过 2 秒确认收到 GEM_COMMUNICATION_ESTABLISHED 广播
        Assert.That(_sut.CurrentState, Is.EqualTo(CommunicationsState.COMMUNICATING));
    }

    [Test]
    public async Task CM04_EquipInitiatedS1F13_WhenRejectedOrTimeout_RetriesAfterCommDelayUntilAccepted()
    {
        // 验证设备主动建连遭遇 Host 明确拒绝（COMMACK = 1） 和 网络 T3 回复超时（TimeoutException） 时，轨道 A 不会崩溃退出，而是严格执行 WAIT_CRA → WAIT_DELAY（等待 EstablishCommunicationsTimeoutMs）→ WAIT_CRA 的循环退避重试，直到第 3 次收到 COMMACK = 0 成功建连

        // 原子计数器与多阶段信号
        var attempt = 0;
        var secondAttemptStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var establishedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        _mediator.Subscribe("GEM_COMMUNICATION_ESTABLISHED", new TestEventSinkModule((_, _) => establishedTcs.TrySetResult(true)));

        _secsStack
            .SendPrimaryAndWaitReplyAsync(
                Arg.Is<SecsMessagePacket>(p => p.Stream == 1 && p.Function == 13),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var current = Interlocked.Increment(ref attempt);
                if (current == 1)
                {
                    return Task.FromResult(new SecsMessagePacket
                    {
                        Stream = 1,
                        Function = 14,
                        BodyItems = new Dictionary<string, object> { ["COMMACK"] = (byte)1 }
                    });
                }

                if (current == 2)
                {
                    secondAttemptStarted.TrySetResult(true);
                    return Task.FromException<SecsMessagePacket>(new TimeoutException("T3 timeout"));
                }

                return Task.FromResult(new SecsMessagePacket
                {
                    Stream = 1,
                    Function = 14,
                    BodyItems = new Dictionary<string, object> { ["COMMACK"] = (byte)0 }
                });
            });

        await _sut.EnableCommunicationsAsync();

        // 依次等待 secondAttemptStarted 和 establishedTcs 在 3 秒内完成，并断言最终状态为 COMMUNICATING 且总尝试次数 attempt >= 3
        Assert.That(await secondAttemptStarted.Task.WaitAsync(TimeSpan.FromSeconds(3)), Is.True);
        Assert.That(await establishedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3)), Is.True);

        Assert.That(_sut.CurrentState, Is.EqualTo(CommunicationsState.COMMUNICATING));
        Assert.That(attempt, Is.GreaterThanOrEqualTo(3));
    }

    // -------------------------------------------------------------------------
    // E30-CM-05: Host 主动建连与双轨并发竞态
    // -------------------------------------------------------------------------

    [Test]
    public async Task CM05_HostInitiatedS1F13_RepliesS1F14CommAckZeroAndTransitionsToCommunicating()
    {
        _secsStack
            .SendPrimaryAndWaitReplyAsync(Arg.Any<SecsMessagePacket>(), Arg.Any<CancellationToken>())
            .Returns(_ => new TaskCompletionSource<SecsMessagePacket>().Task);

        var replySentTcs = new TaskCompletionSource<(SecsMessagePacket Primary, SecsMessagePacket Reply)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var establishedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        _mediator.Subscribe("GEM_COMMUNICATION_ESTABLISHED", new TestEventSinkModule((_, _) => establishedTcs.TrySetResult(true)));

        _secsStack
            .SendReplyAsync(
                Arg.Any<SecsMessagePacket>(),
                Arg.Is<SecsMessagePacket>(r => r.Stream == 1 && r.Function == 14 && !r.ReplyExpected),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                replySentTcs.TrySetResult((
                    callInfo.ArgAt<SecsMessagePacket>(0),
                    callInfo.ArgAt<SecsMessagePacket>(1)));
                return Task.CompletedTask;
            });

        await _sut.EnableCommunicationsAsync();

        var hostS1F13 = new SecsMessagePacket
        {
            Stream = 1,
            Function = 13,
            ReplyExpected = true,
            SystemBytes = 0x10203040
        };

        _secsStack.OnPrimaryMessageReceived += Raise.Event<Action<SecsMessagePacket>>(hostS1F13);

        var (_, s1f14Reply) = await replySentTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.That(await establishedTcs.Task.WaitAsync(TimeSpan.FromSeconds(2)), Is.True);

        Assert.That(_sut.CurrentState, Is.EqualTo(CommunicationsState.COMMUNICATING));
        Assert.That(s1f14Reply.BodyItems["COMMACK"], Is.EqualTo((byte)0));
    }

    [Test]
    public async Task CM05_ConcurrentEquipAndHostS1F13_TransitionsOnlyOnceWithoutDuplicateEstablishedEvent()
    {
        var equipS1F13Sent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var equipReplyGate = new TaskCompletionSource<SecsMessagePacket>(TaskCreationOptions.RunContinuationsAsynchronously);

        _secsStack
            .SendPrimaryAndWaitReplyAsync(
                Arg.Is<SecsMessagePacket>(p => p.Stream == 1 && p.Function == 13),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                equipS1F13Sent.TrySetResult(true);
                return equipReplyGate.Task;
            });

        var establishedCount = 0;
        var firstEstablishedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediator.Subscribe("GEM_COMMUNICATION_ESTABLISHED", new TestEventSinkModule((_, _) =>
        {
            Interlocked.Increment(ref establishedCount);
            firstEstablishedTcs.TrySetResult(true);
        }));

        await _sut.EnableCommunicationsAsync();
        await equipS1F13Sent.Task.WaitAsync(TimeSpan.FromSeconds(2));

        _secsStack.OnPrimaryMessageReceived += Raise.Event<Action<SecsMessagePacket>>(
            new SecsMessagePacket
            {
                Stream = 1,
                Function = 13,
                ReplyExpected = true,
                SystemBytes = 0x55667788
            });

        equipReplyGate.TrySetResult(new SecsMessagePacket
        {
            Stream = 1,
            Function = 14,
            BodyItems = new Dictionary<string, object> { ["COMMACK"] = (byte)0 }
        });

        await firstEstablishedTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(80);

        Assert.That(_sut.CurrentState, Is.EqualTo(CommunicationsState.COMMUNICATING));
        Assert.That(establishedCount, Is.EqualTo(1));
    }

    // -------------------------------------------------------------------------
    // E30-CM-06: 链路中断与恢复
    // -------------------------------------------------------------------------

    [Test]
    public async Task CM06_DisconnectInCommunicating_DropsToNotCommunicatingAndReconnectsOnNewS1F13()
    {
        var connectAttempt = 0;
        var secondCycleGate = new TaskCompletionSource<SecsMessagePacket>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondCycleStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        _secsStack
            .SendPrimaryAndWaitReplyAsync(
                Arg.Is<SecsMessagePacket>(p => p.Stream == 1 && p.Function == 13),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var n = Interlocked.Increment(ref connectAttempt);
                if (n == 1)
                {
                    return Task.FromResult(new SecsMessagePacket
                    {
                        Stream = 1,
                        Function = 14,
                        BodyItems = new Dictionary<string, object> { ["COMMACK"] = (byte)0 }
                    });
                }

                secondCycleStarted.TrySetResult(true);
                return secondCycleGate.Task;
            });

        var establishedEvents = 0;
        var firstEstablished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEstablished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        _mediator.Subscribe("GEM_COMMUNICATION_ESTABLISHED", new TestEventSinkModule((_, _) =>
        {
            var count = Interlocked.Increment(ref establishedEvents);
            if (count == 1) firstEstablished.TrySetResult(true);
            else if (count == 2) secondEstablished.TrySetResult(true);
        }));

        await _sut.EnableCommunicationsAsync();
        await firstEstablished.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.That(_sut.CurrentState, Is.EqualTo(CommunicationsState.COMMUNICATING));

        _secsStack.OnHsmsConnectionStateChanged += Raise.Event<Action<bool>>(false);
        await secondCycleStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.That(_sut.CurrentState, Is.EqualTo(CommunicationsState.NOT_COMMUNICATING));

        secondCycleGate.TrySetResult(new SecsMessagePacket
        {
            Stream = 1,
            Function = 14,
            BodyItems = new Dictionary<string, object> { ["COMMACK"] = (byte)0 }
        });

        await secondEstablished.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.That(_sut.CurrentState, Is.EqualTo(CommunicationsState.COMMUNICATING));
        Assert.That(establishedEvents, Is.EqualTo(2));
    }
}
