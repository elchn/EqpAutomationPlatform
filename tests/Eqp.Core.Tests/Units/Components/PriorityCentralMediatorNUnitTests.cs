using Eqp.Core.Abstractions.Constants;
using Eqp.Core.Abstractions.Interfaces;
using Eqp.Core.Engine.Bus;
using System.Collections.Concurrent;
using static Eqp.Core.Tests.Helpers.Tools;

namespace Eqp.Core.Tests.Units.Components;

[TestFixture]
public class PriorityCentralMediatorNUnitTests
{
    private PriorityCentralMediator _sut = null!;

    [SetUp]
    public void SetUp()
    {
        _sut = new PriorityCentralMediator();
    }

    [TearDown]
    public async Task TearDown()
    {
        await _sut.StopAsync();
    }

    #region 基础发布/订阅与路由机制（Basic Pub/Sub & Routing）
    // =========================================================================
    // BUS-01: 基础发布/订阅路由（多订阅者广播与主题隔离）
    // =========================================================================
    [Test]
    public async Task BUS01_PublishAndSubscribe_DeliversOnlyToMatchingTopicSubscribers()
    {
        var receivedA = new ConcurrentQueue<object>();
        var receivedB = new ConcurrentQueue<object>();
        var receivedOther = new ConcurrentQueue<object>();

        _sut.Subscribe("TOPIC_ALPHA", new SpyModule("ModA", (_, p) => receivedA.Enqueue(p)));
        _sut.Subscribe("TOPIC_ALPHA", new SpyModule("ModB", (_, p) => receivedB.Enqueue(p)));
        _sut.Subscribe("TOPIC_BETA", new SpyModule("ModOther", (_, p) => receivedOther.Enqueue(p)));

        _sut.Start();
        _sut.Publish("TOPIC_ALPHA", "Payload_123");

        await WaitUntilAsync(() => receivedA.Count == 1 && receivedB.Count == 1, TimeSpan.FromSeconds(2));

        Assert.That(receivedA.TryPeek(out var pA) && (string)pA == "Payload_123", Is.True);
        Assert.That(receivedB.TryPeek(out var pB) && (string)pB == "Payload_123", Is.True);
        Assert.That(receivedOther, Is.Empty, "未订阅 TOPIC_ALPHA 的模块不应收到消息");
    }

    // =========================================================================
    // BUS-02: 发送者自排除机制 (if (module == envelope.Sender) continue;)
    // =========================================================================
    [Test]
    public async Task BUS02_SenderSelfExclusion_SkipsSenderModuleWhileDeliveringToPeers()
    {
        var selfReceived = new ConcurrentQueue<object>();
        var peerReceived = new ConcurrentQueue<object>();

        var senderModule = new SpyModule("SenderMod", (_, p) => selfReceived.Enqueue(p));
        var peerModule = new SpyModule("PeerMod", (_, p) => peerReceived.Enqueue(p));

        _sut.Subscribe("SHARED_TOPIC", senderModule);
        _sut.Subscribe("SHARED_TOPIC", peerModule);

        _sut.Start();
        _sut.Publish("SHARED_TOPIC", "Ping", sender: senderModule);

        await WaitUntilAsync(() => peerReceived.Count == 1, TimeSpan.FromSeconds(2));
        await Task.Delay(30);

        Assert.That(peerReceived.Count, Is.EqualTo(1));
        Assert.That(selfReceived, Is.Empty, "发布者自身传入 sender 后不应收到回环事件");
    }

    // =========================================================================
    // BUS-03: 重复订阅幂等性（同一个模块多次订阅同一个 Topic 只会收到 1 次通知）
    // =========================================================================
    [Test]
    public async Task BUS03_DuplicateSubscription_SameModuleAndTopic_ReceivesOnlyOnce()
    {
        int receiveCount = 0;
        var module = new SpyModule("IdempotentMod", (_, _) => Interlocked.Increment(ref receiveCount));
        _sut.Subscribe("IDEMPOTENT_TOPIC", module);
        _sut.Subscribe("IDEMPOTENT_TOPIC", module);
        _sut.Subscribe("IDEMPOTENT_TOPIC", module);
        _sut.Start();
        _sut.Publish("IDEMPOTENT_TOPIC", "SingleShot");
        await WaitUntilAsync(() => Volatile.Read(ref receiveCount) >= 1, TimeSpan.FromSeconds(2));
        await Task.Delay(30);
        Assert.That(receiveCount, Is.EqualTo(1), "同一个模块重复订阅同一事件不应导致消息被消费多次");
    }
    #endregion

    #region 核心优先级调度引擎（Priority Scheduling）
    // =========================================================================
    // BUS-04: 绝对优先级抢占与同级 FIFO (High 通道全部排空后才消费 Normal 通道)
    // =========================================================================
    [Test]
    public async Task BUS04_AbsolutePreemption_DrainsAllHighEventsBeforeSingleNormalEvent()
    {
        var executionOrder = new ConcurrentQueue<string>();

        _sut.Subscribe("PRIO_TEST", new SpyModule("Consumer", (_, p) => executionOrder.Enqueue(p.ToString()!)));

        _sut.Publish("PRIO_TEST", "Normal_1", priority: EventPriority.Normal);
        _sut.Publish("PRIO_TEST", "Normal_2", priority: EventPriority.Normal);
        _sut.Publish("PRIO_TEST", "Normal_3", priority: EventPriority.Normal);

        _sut.Publish("PRIO_TEST", "High_1", priority: EventPriority.High);
        _sut.Publish("PRIO_TEST", "High_2", priority: EventPriority.High);
        _sut.Publish("PRIO_TEST", "High_3", priority: EventPriority.High);

        _sut.Start();

        await WaitUntilAsync(() => executionOrder.Count == 6, TimeSpan.FromSeconds(2));

        var expected = new[] { "High_1", "High_2", "High_3", "Normal_1", "Normal_2", "Normal_3" };
        Assert.That(executionOrder.ToArray(), Is.EqualTo(expected));
    }

    // =========================================================================
    // BUS-05: 分流插队机制 (Strategy 2: 每消费 1 条 Normal 后立刻重新检查 High 通道)
    // =========================================================================
    [Test]
    public async Task BUS05_ShuntingPreemption_HighInjectedDuringNormalBatch_PreemptsRemainingNormals()
    {
        var executionOrder = new ConcurrentQueue<string>();
        var firstNormalStarted = new ManualResetEventSlim(false);
        var allowFirstNormalFinish = new ManualResetEventSlim(false);

        _sut.Subscribe("SHUNT_TEST", new SpyModule("Consumer", (_, p) =>
        {
            var msg = p.ToString()!;
            executionOrder.Enqueue(msg);
            if (msg == "Normal_1")
            {
                firstNormalStarted.Set();
                allowFirstNormalFinish.Wait(TimeSpan.FromSeconds(2));
            }
        }));

        _sut.Publish("SHUNT_TEST", "Normal_1", priority: EventPriority.Normal);
        _sut.Publish("SHUNT_TEST", "Normal_2", priority: EventPriority.Normal);
        _sut.Publish("SHUNT_TEST", "Normal_3", priority: EventPriority.Normal);

        _sut.Start();

        Assert.That(firstNormalStarted.Wait(TimeSpan.FromSeconds(2)), Is.True);
        _sut.Publish("SHUNT_TEST", "Emergency_High", priority: EventPriority.High);
        allowFirstNormalFinish.Set();

        await WaitUntilAsync(() => executionOrder.Count == 4, TimeSpan.FromSeconds(2));

        var expected = new[] { "Normal_1", "Emergency_High", "Normal_2", "Normal_3" };
        Assert.That(executionOrder.ToArray(), Is.EqualTo(expected));
    }
    #endregion

    #region 强类型扩展与泛型路由（Strong-Typed Extensions）
    // =========================================================================
    // BUS-06: 强类型扩展与运行时类型失配隔离 (MediatorTypedExtensions)
    // =========================================================================
    [Test]
    public async Task BUS06_TypedExtensions_SupportsRecordAndBusUnit_AndIsolatesCastMismatch()
    {
        var recordTopic = new TopicDefinition<TestRecordPayload>("TYPED_RECORD");
        var unitTopic = new TopicDefinition<BusUnit>("TYPED_UNIT");

        var receivedRecords = new ConcurrentQueue<TestRecordPayload>();
        int unitTriggeredCount = 0;

        _sut.Subscribe(recordTopic, payload => receivedRecords.Enqueue(payload));
        _sut.Subscribe(unitTopic, () => Interlocked.Increment(ref unitTriggeredCount));

        _sut.Start();

        // 1. 正常强类型发布与无载荷 BusUnit 发布（含 null 载荷兜底兼容）
        _sut.Publish(recordTopic, new TestRecordPayload(42, "OK"));
        _sut.Publish(unitTopic);
        _sut.Publish(unitTopic.Name, null!);

        // 2. 故意向 recordTopic 投递错误类型（触发 InvalidCastException，验证总线隔离吞并）
        _sut.Publish(recordTopic.Name, "WrongStringType");

        // 3. 异常后继续投递合法消息，验证强类型订阅者依然健康工作
        _sut.Publish(recordTopic, new TestRecordPayload(99, "Recovered"));

        await WaitUntilAsync(() => receivedRecords.Count == 2 && Volatile.Read(ref unitTriggeredCount) == 2, TimeSpan.FromSeconds(2));

        var arr = receivedRecords.ToArray();
        Assert.That(arr[0], Is.EqualTo(new TestRecordPayload(42, "OK")));
        Assert.That(arr[1], Is.EqualTo(new TestRecordPayload(99, "Recovered")));
        Assert.That(unitTriggeredCount, Is.EqualTo(2));
    }
    #endregion

    #region 故障隔离与容错能力（Fault Isolation）
    // =========================================================================
    // BUS-07: 故障隔离 (订阅者抛异常不能阻断同消息其他订阅者，也不能崩溃调度线程)
    // =========================================================================
    [Test]
    public async Task BUS07_FaultIsolation_SubscriberExceptionDoesNotCrashLoopOrBlockPeers()
    {
        var healthyCount = 0;

        _sut.Subscribe("FAULT_TOPIC", new SpyModule("BuggyMod", (_, _) => throw new InvalidOperationException("Boom!")));
        _sut.Subscribe("FAULT_TOPIC", new SpyModule("HealthyMod", (_, _) => Interlocked.Increment(ref healthyCount)));

        _sut.Start();
        _sut.Publish("FAULT_TOPIC", "Msg_1");
        _sut.Publish("FAULT_TOPIC", "Msg_2");

        await WaitUntilAsync(() => Volatile.Read(ref healthyCount) == 2, TimeSpan.FromSeconds(2));
        Assert.That(healthyCount, Is.EqualTo(2));
    }
    #endregion

    #region 高并发与多线程安全（Concurrency & Thread Safety）
    // =========================================================================
    // BUS-08: 多线程高并发吞吐与背压测试 (验证 20,000 有界队列满载时的背压与高优插队)
    // =========================================================================
    [Test]
    public async Task BUS08_HighConcurrencyAndBackpressure_PreservesAllMessagesAndHighPriorityBypass()
    {
        int normalProcessed = 0;
        var highProcessed = new ConcurrentQueue<string>();

        _sut.Subscribe("TELEMETRY_STREAM", new SpyModule("TelemetrySink", (_, _) => Interlocked.Increment(ref normalProcessed)));
        _sut.Subscribe("EMERGENCY_STOP", new SpyModule("SafetySink", (_, p) => highProcessed.Enqueue(p.ToString()!)));

        const int totalNormal = 20500;
        var publishTasks = Enumerable.Range(0, 5).Select(worker => Task.Run(() =>
        {
            for (int i = 0; i < totalNormal / 5; i++)
            {
                _sut.Publish("TELEMETRY_STREAM", i, priority: EventPriority.Normal);
            }
        }));
        await Task.WhenAll(publishTasks);

        _sut.Publish("EMERGENCY_STOP", "EMO_TRIGGERED", priority: EventPriority.High);

        _sut.Start();

        await WaitUntilAsync(() => highProcessed.Count == 1, TimeSpan.FromSeconds(2));
        Assert.That(highProcessed.TryPeek(out var emo) && (string)emo == "EMO_TRIGGERED", Is.True);

        await WaitUntilAsync(() => Volatile.Read(ref normalProcessed) == totalNormal, TimeSpan.FromSeconds(5));
        Assert.That(normalProcessed, Is.EqualTo(totalNormal));
    }

    // =========================================================================
    // BUS-09: 运行时并发 Subscribe 线程安全测试（验证高速派发期间动态注册的快照隔离安全性）
    // =========================================================================
    [Test]
    public async Task BUS09_ConcurrentSubscribeDuringHighSpeedDispatch_IsThreadSafeAndIsolated()
    {
        const string topic = "HOT_RELOAD_TOPIC";
        const int burstMessages = 2000;
        const int dynamicSubscriberCount = 50;
        int anchorReceivedCount = 0;
        int dynamicReceivedTotal = 0;
        var dispatchExceptions = new ConcurrentBag<Exception>();
        _sut.Subscribe(topic, new SpyModule("AnchorModule", (_, _) =>
        {
            Interlocked.Increment(ref anchorReceivedCount);
        }));
        _sut.Start();
        var publishTask = Task.Run(() =>
        {
            try
            {
                for (int i = 0; i < burstMessages; i++)
                {
                    _sut.Publish(topic, i, priority: EventPriority.Normal);
                }
            }
            catch (Exception ex)
            {
                dispatchExceptions.Add(ex);
            }
        });
        var subscribeTasks = Enumerable.Range(1, dynamicSubscriberCount).Select(id => Task.Run(() =>
        {
            try
            {
                _sut.Subscribe(topic, new SpyModule($"DynamicMod{id}", (_, _) =>
                {
                    Interlocked.Increment(ref dynamicReceivedTotal);
                }));
            }
            catch (Exception ex)
            {
                dispatchExceptions.Add(ex);
            }
        }));
        await Task.WhenAll(subscribeTasks.Append(publishTask));
        await WaitUntilAsync(() => Volatile.Read(ref anchorReceivedCount) == burstMessages, TimeSpan.FromSeconds(5));
        int beforeFinalRollCall = Volatile.Read(ref dynamicReceivedTotal);
        _sut.Publish(topic, "FINAL_ROLL_CALL", priority: EventPriority.High);
        await WaitUntilAsync(
        () => Volatile.Read(ref anchorReceivedCount) == burstMessages + 1 &&
        Volatile.Read(ref dynamicReceivedTotal) == beforeFinalRollCall + dynamicSubscriberCount,
        TimeSpan.FromSeconds(2));

        Assert.That(dispatchExceptions, Is.Empty, "高速派发期间并发调用 Subscribe 不应抛出集合修改异常");
        Assert.That(anchorReceivedCount, Is.EqualTo(burstMessages + 1), "常驻订阅者应 100% 收到全部消息");
        Assert.That(Volatile.Read(ref dynamicReceivedTotal) - beforeFinalRollCall, Is.EqualTo(dynamicSubscriberCount),
        "动态挂载的 50 个模块均应成功接收最终点名广播");
    }
    #endregion

    #region 极端洪峰与背压防崩溃（Burst Flood &Anti - OOM）
    // =========================================================================
    // BUS-10: Low 通道 DropOldest 抗洪峰测试（保留最新1000帧、零阻塞、且被 High/Normal 完全抢占）
    // =========================================================================
    [Test]
    public async Task BUS10_LowPriorityFlood_DropsOldestKeepsLatest_AndYieldsToHighAndNormal()
    {
        var executionOrder = new ConcurrentQueue<string>();
        var lowReceivedIds = new ConcurrentQueue<int>();
        _sut.Subscribe("SPV_WAVEFORM", new SpyModule("WaveformPlotter", (_, p) =>
        {
            int sampleId = (int)p;
            lowReceivedIds.Enqueue(sampleId);
            executionOrder.Enqueue($"LOW_{sampleId}");
        }));
        _sut.Subscribe("GEM_EVENT", new SpyModule("GemReporter", (_, p) =>
        {
            executionOrder.Enqueue($"NORMAL_{p}");
        }));
        _sut.Subscribe("COLLISION_GUARD", new SpyModule("SafetyGuard", (_, p) =>
        {
            executionOrder.Enqueue($"HIGH_{p}");
        }));
        for (int i = 1; i <= 5000; i++)
        {
            _sut.Publish("SPV_WAVEFORM", i, priority: EventPriority.Low);
        }
        _sut.Publish("GEM_EVENT", "S6F11_WAFER_DONE", priority: EventPriority.Normal);
        _sut.Publish("COLLISION_GUARD", "PROXIMITY_STOP", priority: EventPriority.High);
        _sut.Start();
        await WaitUntilAsync(() => executionOrder.Count == 1002, TimeSpan.FromSeconds(3));
        var ordered = executionOrder.ToArray();
        Assert.That(ordered[0], Is.EqualTo("HIGH_PROXIMITY_STOP"));
        Assert.That(ordered[1], Is.EqualTo("NORMAL_S6F11_WAFER_DONE"));
        var receivedSamples = lowReceivedIds.ToArray();
        Assert.That(receivedSamples.Length, Is.EqualTo(1000));
        Assert.That(receivedSamples.First(), Is.EqualTo(4001));
        Assert.That(receivedSamples.Last(), Is.EqualTo(5000));
    }
    #endregion

    #region 生命周期管理与停机防护（Lifecycle & Shutdown Safety）
    // =========================================================================
    // BUS-11: 优雅停机测试 (StopAsync 干净退出不死锁)
    // =========================================================================
    [Test]
    public async Task BUS11_StopAsync_CompletesCleanlyEvenWhenIdle()
    {
        _sut.Start();
        await Task.Delay(30);
        var stopTask = _sut.StopAsync();
        var completed = await Task.WhenAny(stopTask, Task.Delay(TimeSpan.FromSeconds(2)));
        Assert.That(completed, Is.SameAs(stopTask), "StopAsync() 在空闲等待状态下应在 2 秒内正常返回，不能死锁");
    }

    // =========================================================================
    // BUS-12: 未调用 Start() 直接调用 StopAsync()（以及重复 StopAsync / 停机后禁止重启）
    // =========================================================================
    [Test]
    public void BUS12_LifecycleGuards_StopWithoutStartIsSafe_AndRestartAfterStopThrows()
    {
        Assert.DoesNotThrowAsync(async () =>
        {
            await _sut.StopAsync();
            await _sut.StopAsync();
        });
        Assert.Throws<InvalidOperationException>(() => _sut.Start(), "已停机的总线实例不应允许再次调用 Start()");

    }
    // =========================================================================
    // BUS-13: 停机后残留回调调用 Publish（含高并发背压溢出）不会抛出 ChannelClosedException
    // =========================================================================
    [Test]
    public async Task BUS13_PublishAfterStopAsync_SilentlyDropsWithoutChannelClosedException()
    {
        var unobservedExceptions = new ConcurrentBag<Exception>();
        void Handler(object? _, UnobservedTaskExceptionEventArgs e)
        {
            unobservedExceptions.Add(e.Exception);
            e.SetObserved();
        }
        TaskScheduler.UnobservedTaskException += Handler;
        try
        {
            _sut.Start();
            await _sut.StopAsync();
            Assert.DoesNotThrow(() =>
            {
                _sut.Publish("POST_STOP_HIGH", "Alert", priority: EventPriority.High);
                _sut.Publish("POST_STOP_LOW", "Wave", priority: EventPriority.Low);
                for (int i = 0; i < 20500; i++)
                {
                    _sut.Publish("POST_STOP_NORMAL", i, priority: EventPriority.Normal);
                }
            });
            await Task.Delay(50);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Assert.That(unobservedExceptions, Is.Empty, "停机后发布消息不应产生任何未观察到的后台任务异常");
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Handler;
        }
    }
    #endregion

    #region 辅助工具
    // =========================================================================
    // 测试辅助桩与模型
    // =========================================================================
    private sealed record TestRecordPayload(int Code, string Status);
    private sealed class SpyModule : IModule
    {
        private readonly Action<string, object> _onReceive;
        public string Name { get; }
        public SpyModule(string name, Action<string, object> onReceive)
        {
            Name = name;
            _onReceive = onReceive;
        }
        public void Receive(string eventName, object payload) => _onReceive(eventName, payload);
    }
    #endregion
}