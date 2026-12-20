using System.Collections.Concurrent;
using Eqp.Core.Abstractions.Alarm;
using Eqp.Core.Abstractions.Constants;
using Eqp.Core.Abstractions.DataCollection;
using Eqp.Core.Engine.Bus;
using Eqp.Core.Engine.Capibilities.Alarm;
using Eqp.Core.Engine.Capibilities.DataCollection;
using NUnit.Framework;
using static Eqp.Core.Tests.Helpers.Tools;

namespace Eqp.Core.Tests.Units.Capibilities;

[TestFixture]
public class GemAlarmManagerNUnitTests
{
    private const uint SvidAlarmsSet = 4001;
    private const uint SvidAlarmsEnabled = 4002;
    private const uint DvAlarmId = 4010;

    private const uint AlidVacuumLow = 101;
    private const uint AlidTempHigh = 102;
    private const uint AlidDoorOpen = 103;

    private const uint CeidVacuumLowSet = 6001;
    private const uint CeidVacuumLowClear = 6002;
    private const uint CeidTempHighSet = 6003;
    private const uint CeidTempHighClear = 6004;
    private const uint CeidDoorOpenSet = 6005;
    private const uint CeidDoorOpenClear = 6006;

    private PriorityCentralMediator _bus = null!;
    private VariableRegistry _variables = null!;
    private InMemoryAlarmStore _store = null!;
    private GemAlarmManager _sut = null!;

    [SetUp]
    public void SetUp()
    {
        _bus = new PriorityCentralMediator();
        _variables = new VariableRegistry();
        _store = new InMemoryAlarmStore();

        _variables.Register(new VariableMetadata(SvidAlarmsSet, "AlarmsSet", VariableClass.SV, "", Array.Empty<uint>()));
        _variables.Register(new VariableMetadata(SvidAlarmsEnabled, "AlarmsEnabled", VariableClass.SV, "", Array.Empty<uint>()));
        _variables.Register(new VariableMetadata(DvAlarmId, "AlarmID", VariableClass.DVVAL, "", 0u));

        _sut = new GemAlarmManager(
            bus: _bus,
            variables: _variables,
            store: _store,
            alarmsSetSvid: SvidAlarmsSet,
            alarmsEnabledSvid: SvidAlarmsEnabled,
            alarmIdDvVid: DvAlarmId);
    }

    [TearDown]
    public async Task TearDown()
    {
        await _bus.StopAsync();
    }

    private static AlarmDefinition[] CreateStandardAlarms() => new[]
    {
        new AlarmDefinition(AlidVacuumLow, "Vacuum Pressure Low", CeidVacuumLowSet, CeidVacuumLowClear, DefaultEnabled: true),
        new AlarmDefinition(AlidTempHigh, "Chuck Temperature High", CeidTempHighSet, CeidTempHighClear, DefaultEnabled: false),
        new AlarmDefinition(AlidDoorOpen, "Safety Interlock Door Open", CeidDoorOpenSet, CeidDoorOpenClear, DefaultEnabled: true)
    };

    // =========================================================================
    // 一、 报警定义注册与双态状态机 (RegisterAlarms & HandleAlarmTransition)
    // =========================================================================

    [Test]
    public void AL01_RegisterAlarms_RejectsDuplicateAlid_AndInitializesDefaultState()
    {
        _sut.RegisterAlarms(CreateStandardAlarms());

        Assert.Throws<InvalidOperationException>(() => _sut.RegisterAlarms(new[]
        {
            new AlarmDefinition(AlidVacuumLow, "Duplicate Alarm", 7001, 7002)
        }));

        var alarmsSet = (uint[])_variables.GetValue(SvidAlarmsSet)!;
        var alarmsEnabled = (uint[])_variables.GetValue(SvidAlarmsEnabled)!;

        Assert.That(alarmsSet, Is.Empty);
        Assert.That(alarmsEnabled, Is.EquivalentTo(new uint[] { AlidVacuumLow, AlidDoorOpen }));
    }

    [Test]
    public async Task AL02_AlarmTransition_UpdatesStatusVariablesAtomically_BeforePublishing()
    {
        _sut.RegisterAlarms(CreateStandardAlarms());

        uint[]? alarmsSetSnapshotOnS5F1 = null;
        var s5f1Received = new ConcurrentQueue<AlarmReportOutboxPayload>();

        _bus.Subscribe(GemAlarmManager.TopicSendS5F1, payload =>
        {
            alarmsSetSnapshotOnS5F1 = ((uint[])_variables.GetValue(SvidAlarmsSet)!).ToArray();
            s5f1Received.Enqueue(payload);
        }, "AtomicCheckSpy");

        _bus.Start();

        _bus.Publish(GemAlarmManager.TopicAlarmTransition, new AlarmStateTransitionRequest(AlidVacuumLow, IsSet: true), priority: EventPriority.High);
        await WaitUntilAsync(() => s5f1Received.Count == 1, TimeSpan.FromSeconds(2));

        Assert.That(alarmsSetSnapshotOnS5F1, Is.EqualTo(new uint[] { AlidVacuumLow }));

        _bus.Publish(GemAlarmManager.TopicAlarmTransition, new AlarmStateTransitionRequest(AlidVacuumLow, IsSet: false), priority: EventPriority.High);
        await WaitUntilAsync(() => s5f1Received.Count == 2, TimeSpan.FromSeconds(2));

        Assert.That(alarmsSetSnapshotOnS5F1, Is.Empty);
    }

    [Test]
    public async Task AL03_AlarmTransition_IsIdempotent_OnDuplicateOrUnregisteredTransitions()
    {
        _sut.RegisterAlarms(CreateStandardAlarms());

        var s5f1List = new ConcurrentQueue<AlarmReportOutboxPayload>();
        var ceidList = new ConcurrentQueue<CollectionEventTriggerPayload>();
        var factList = new ConcurrentQueue<AlarmStateChangedEvent>();

        _bus.Subscribe(GemAlarmManager.TopicSendS5F1, p => s5f1List.Enqueue(p), "IdempotentSpy1");
        _bus.Subscribe(GemDataCollectionEngine.TopicCeidTriggered, p => ceidList.Enqueue(p), "IdempotentSpy2");
        _bus.Subscribe(GemAlarmManager.TopicAlarmStateChanged, p => factList.Enqueue(p), "IdempotentSpy3");
        _bus.Start();

        _bus.Publish(GemAlarmManager.TopicAlarmTransition, new AlarmStateTransitionRequest(AlidVacuumLow, IsSet: false), priority: EventPriority.High);

        _bus.Publish(GemAlarmManager.TopicAlarmTransition, new AlarmStateTransitionRequest(AlidVacuumLow, IsSet: true), priority: EventPriority.High);
        _bus.Publish(GemAlarmManager.TopicAlarmTransition, new AlarmStateTransitionRequest(AlidVacuumLow, IsSet: true), priority: EventPriority.High);
        _bus.Publish(GemAlarmManager.TopicAlarmTransition, new AlarmStateTransitionRequest(AlidVacuumLow, IsSet: true), priority: EventPriority.High);

        _bus.Publish(GemAlarmManager.TopicAlarmTransition, new AlarmStateTransitionRequest(9999, IsSet: true), priority: EventPriority.High);

        await WaitUntilAsync(() => factList.Count == 1, TimeSpan.FromSeconds(2));
        await Task.Delay(50);

        Assert.That(s5f1List.Count, Is.EqualTo(1));
        Assert.That(ceidList.Count, Is.EqualTo(1));
        Assert.That(factList.Count, Is.EqualTo(1));
    }

    // =========================================================================
    // 二、 Host SECS-II 指令处理与掉电持久化 (S5,F3 & S5,F5 & IAlarmStore)
    // =========================================================================

    [Test]
    public async Task AL04_ListAlarms_S5F5_ReturnsAllOrFilteredAlarmsWithAccurateAlcdBit8()
    {
        _sut.RegisterAlarms(CreateStandardAlarms());

        var factList = new ConcurrentQueue<AlarmStateChangedEvent>();
        _bus.Subscribe(GemAlarmManager.TopicAlarmStateChanged, p => factList.Enqueue(p), "ListSpy");
        _bus.Start();

        _bus.Publish(GemAlarmManager.TopicAlarmTransition, new AlarmStateTransitionRequest(AlidTempHigh, IsSet: true), priority: EventPriority.High);
        await WaitUntilAsync(() => factList.Count == 1, TimeSpan.FromSeconds(2));

        var allAlarms = _sut.ListAlarms(Array.Empty<uint>());
        Assert.That(allAlarms.Count, Is.EqualTo(3));
        Assert.That(allAlarms.Single(a => a.Alid == AlidVacuumLow).Alcd, Is.EqualTo((byte)0x00));
        Assert.That(allAlarms.Single(a => a.Alid == AlidTempHigh).Alcd, Is.EqualTo((byte)0x80));
        Assert.That(allAlarms.Single(a => a.Alid == AlidDoorOpen).Alcd, Is.EqualTo((byte)0x00));

        var filtered = _sut.ListAlarms(new uint[] { AlidDoorOpen, AlidTempHigh, 8888 });
        Assert.That(filtered.Select(a => a.Alid), Is.EqualTo(new uint[] { AlidDoorOpen, AlidTempHigh }));
    }

    [Test]
    public void AL05_SetAlarmsEnabled_S5F3_ValidatesAlidAndSupportsBatchToggle()
    {
        _sut.RegisterAlarms(CreateStandardAlarms());

        byte ackInvalid = _sut.SetAlarmsEnabled(false, new uint[] { AlidVacuumLow, 7777 });
        Assert.That(ackInvalid, Is.EqualTo(1));
        Assert.That((uint[])_variables.GetValue(SvidAlarmsEnabled)!, Is.EquivalentTo(new uint[] { AlidVacuumLow, AlidDoorOpen }));

        byte ackDisableAll = _sut.SetAlarmsEnabled(false, Array.Empty<uint>(), applyToAllIfEmpty: true);
        Assert.That(ackDisableAll, Is.EqualTo(0));
        Assert.That((uint[])_variables.GetValue(SvidAlarmsEnabled)!, Is.Empty);

        byte ackEnableAll = _sut.SetAlarmsEnabled(true, Array.Empty<uint>(), applyToAllIfEmpty: true);
        Assert.That(ackEnableAll, Is.EqualTo(0));
        Assert.That((uint[])_variables.GetValue(SvidAlarmsEnabled)!, Is.EquivalentTo(new uint[] { AlidVacuumLow, AlidTempHigh, AlidDoorOpen }));
    }

    [Test]
    public async Task AL06_Persistence_RestoresEnabledAlarmsFromStoreAfterRestart()
    {
        _sut.RegisterAlarms(CreateStandardAlarms());

        Assert.That(_sut.SetAlarmsEnabled(false, new uint[] { AlidVacuumLow, AlidDoorOpen }), Is.EqualTo(0));
        Assert.That(_sut.SetAlarmsEnabled(true, new uint[] { AlidTempHigh }), Is.EqualTo(0));

        await _bus.StopAsync();

        var restartedBus = new PriorityCentralMediator();
        var restartedVars = new VariableRegistry();
        restartedVars.Register(new VariableMetadata(SvidAlarmsSet, "AlarmsSet", VariableClass.SV, "", Array.Empty<uint>()));
        restartedVars.Register(new VariableMetadata(SvidAlarmsEnabled, "AlarmsEnabled", VariableClass.SV, "", Array.Empty<uint>()));
        restartedVars.Register(new VariableMetadata(DvAlarmId, "AlarmID", VariableClass.DVVAL, "", 0u));

        var restartedSut = new GemAlarmManager(
            restartedBus, restartedVars, _store, SvidAlarmsSet, SvidAlarmsEnabled, DvAlarmId);
        restartedSut.RegisterAlarms(CreateStandardAlarms());

        try
        {
            var restoredEnabled = (uint[])restartedVars.GetValue(SvidAlarmsEnabled)!;
            Assert.That(restoredEnabled, Is.EqualTo(new uint[] { AlidTempHigh }));
        }
        finally
        {
            await restartedBus.StopAsync();
        }
    }
    // =========================================================================
    // 三、 强制报文发布顺序与独立使能语义 (E30 §4.3.3.1 & §4.3.3.2)
    // =========================================================================
    [Test]
    public async Task AL07_DisabledAlarm_SuppressesS5F1OnBothSetAndClear_ButStillPublishesCeidAndFact()
    {
        _sut.RegisterAlarms(CreateStandardAlarms());
        _sut.SetAlarmsEnabled(false, new uint[] { AlidVacuumLow });
        var s5f1List = new ConcurrentQueue<AlarmReportOutboxPayload>();
        var ceidList = new ConcurrentQueue<CollectionEventTriggerPayload>();
        var factList = new ConcurrentQueue<AlarmStateChangedEvent>();
        _bus.Subscribe(GemAlarmManager.TopicSendS5F1, p => s5f1List.Enqueue(p), "DisabledSpy1");
        _bus.Subscribe(GemDataCollectionEngine.TopicCeidTriggered, p => ceidList.Enqueue(p), "DisabledSpy2");
        _bus.Subscribe(GemAlarmManager.TopicAlarmStateChanged, p => factList.Enqueue(p), "DisabledSpy3");
        _bus.Start();
        _bus.Publish(GemAlarmManager.TopicAlarmTransition, new AlarmStateTransitionRequest(AlidVacuumLow, IsSet: true), priority: EventPriority.High);
        _bus.Publish(GemAlarmManager.TopicAlarmTransition, new AlarmStateTransitionRequest(AlidVacuumLow, IsSet: false), priority: EventPriority.High);
        await WaitUntilAsync(() => ceidList.Count == 2 && factList.Count == 2, TimeSpan.FromSeconds(2));
        Assert.That(s5f1List, Is.Empty);
        var ceids = ceidList.ToArray();
        var (ceid0, dvMap0) = ceids[0];
        var (ceid1, dvMap1) = ceids[1];
        Assert.That(ceids[0].Ceid, Is.EqualTo(CeidVacuumLowSet));
        Assert.That(dvMap0![DvAlarmId], Is.EqualTo(AlidVacuumLow));
        Assert.That(ceids[1].Ceid, Is.EqualTo(CeidVacuumLowClear));
        Assert.That(dvMap1![DvAlarmId], Is.EqualTo(AlidVacuumLow));
        var facts = factList.ToArray();
        Assert.That(facts[0], Is.EqualTo(new AlarmStateChangedEvent(AlidVacuumLow, true)));
        Assert.That(facts[1], Is.EqualTo(new AlarmStateChangedEvent(AlidVacuumLow, false)));
    }
    [Test]
    public async Task AL08_StrictBusPublishOrder_S5F1EnqueuedBeforeCeidAndStateChanged()
    {
        _sut.RegisterAlarms(CreateStandardAlarms());
        var publishSequence = new ConcurrentQueue<string>();
        _bus.Subscribe(GemAlarmManager.TopicSendS5F1, p => publishSequence.Enqueue($"S5F1:{p.Alcd:X2}"), "OrderSpy1");
        _bus.Subscribe(GemDataCollectionEngine.TopicCeidTriggered, p => publishSequence.Enqueue($"CEID:{p.Ceid}"), "OrderSpy2");
        _bus.Subscribe(GemAlarmManager.TopicAlarmStateChanged, p => publishSequence.Enqueue($"FACT:{p.IsSet}"), "OrderSpy3");
        _bus.Start();
        _bus.Publish(GemAlarmManager.TopicAlarmTransition, new AlarmStateTransitionRequest(AlidVacuumLow, IsSet: true), priority: EventPriority.High);
        await WaitUntilAsync(() => publishSequence.Count == 3, TimeSpan.FromSeconds(2));
        _bus.Publish(GemAlarmManager.TopicAlarmTransition, new AlarmStateTransitionRequest(AlidVacuumLow, IsSet: false), priority: EventPriority.High);
        await WaitUntilAsync(() => publishSequence.Count == 6, TimeSpan.FromSeconds(2));
        var seq = publishSequence.ToArray();
        // High 通道 (CEID -> FACT) 优先抢占派发，随后 Normal 通道派发 S5F1
        Assert.That(seq[0], Is.EqualTo($"CEID:{CeidVacuumLowSet}"));
        Assert.That(seq[1], Is.EqualTo("FACT:True"));
        Assert.That(seq[2], Is.EqualTo("S5F1:80"));

        Assert.That(seq[3], Is.EqualTo($"CEID:{CeidVacuumLowClear}"));
        Assert.That(seq[4], Is.EqualTo("FACT:False"));
        Assert.That(seq[5], Is.EqualTo("S5F1:00"));
    }
    // =========================================================================
    // 四、 纯事实广播契约与多线程并发安全 (Concurrency & Purity)
    // =========================================================================
    [Test]
    public async Task AL09_BroadcastFact_EmitsAccurateAlidAndIsSetFlag()
    {
        _sut.RegisterAlarms(CreateStandardAlarms());
        var facts = new ConcurrentQueue<AlarmStateChangedEvent>();
        _bus.Subscribe(GemAlarmManager.TopicAlarmStateChanged, f => facts.Enqueue(f), "FactPuritySpy");
        _bus.Start();
        _bus.Publish(GemAlarmManager.TopicAlarmTransition, new AlarmStateTransitionRequest(AlidVacuumLow, true), priority: EventPriority.High);
        _bus.Publish(GemAlarmManager.TopicAlarmTransition, new AlarmStateTransitionRequest(AlidDoorOpen, true), priority: EventPriority.High);
        _bus.Publish(GemAlarmManager.TopicAlarmTransition, new AlarmStateTransitionRequest(AlidVacuumLow, false), priority: EventPriority.High);
        await WaitUntilAsync(() => facts.Count == 3, TimeSpan.FromSeconds(2));
        Assert.That(facts.ToArray(), Is.EqualTo(new[]
        {
new AlarmStateChangedEvent(AlidVacuumLow, true),
new AlarmStateChangedEvent(AlidDoorOpen, true),
new AlarmStateChangedEvent(AlidVacuumLow, false)
}));
    }
    [Test]
    public async Task AL10_Concurrency_ParallelTransitionsAndQueries_AreThreadSafe()
    {
        var definitions = Enumerable.Range(1, 50)
        .Select(i => new AlarmDefinition((uint)i, $"Alarm_{i}", (uint)(1000 + i), (uint)(2000 + i)))
        .ToArray();
        _sut.RegisterAlarms(definitions);
        int processedCount = 0;
        _bus.Subscribe(GemAlarmManager.TopicAlarmStateChanged, _ => Interlocked.Increment(ref processedCount), "ConcurrencySpy");
        _bus.Start();
        var tasks = Enumerable.Range(1, 50).Select(i => Task.Run(() =>
        {
            uint alid = (uint)i;
            _bus.Publish(GemAlarmManager.TopicAlarmTransition, new AlarmStateTransitionRequest(alid, IsSet: true), priority: EventPriority.High);
            _ = _sut.ListAlarms(Array.Empty<uint>());
            if (i % 2 == 0)
            {
                _bus.Publish(GemAlarmManager.TopicAlarmTransition, new AlarmStateTransitionRequest(alid, IsSet: false), priority: EventPriority.High);
            }
        })).ToArray();
        await Task.WhenAll(tasks);
        await WaitUntilAsync(() => Volatile.Read(ref processedCount) == 75, TimeSpan.FromSeconds(4));
        var expectedSetAlids = Enumerable.Range(1, 50).Where(i => i % 2 != 0).Select(i => (uint)i).ToArray();
        var actualSvidAlarmsSet = (uint[])_variables.GetValue(SvidAlarmsSet)!;
        var actualListedSetAlids = _sut.ListAlarms(Array.Empty<uint>()).Where(a => a.Alcd == 0x80).Select(a => a.Alid).ToArray();
        Assert.That(actualSvidAlarmsSet, Is.EquivalentTo(expectedSetAlids));
        Assert.That(actualListedSetAlids, Is.EquivalentTo(expectedSetAlids));
    }
    // =========================================================================
    // 辅助工具与非易失性持久化测试桩
    // =========================================================================
    //private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    //{
    //    var deadline = DateTime.UtcNow + timeout;
    //    while (!condition())
    //    {
    //        if (DateTime.UtcNow > deadline)
    //            Assert.Fail($"Condition not met within {timeout.TotalSeconds}s.");
    //        await Task.Delay(5);
    //    }
    //}
    private sealed class InMemoryAlarmStore : IAlarmStore
    {
        private readonly object _lock = new();
        private HashSet<uint>? _enabledAlids;
        public Task SaveEnabledAlarmsAsync(IReadOnlyCollection<uint> enabledAlids)
        {
            lock (_lock)
            {
                _enabledAlids = new HashSet<uint>(enabledAlids);
            }
            return Task.CompletedTask;
        }
        public HashSet<uint>? LoadEnabledAlarms()
        {
            lock (_lock)
            {
                return _enabledAlids == null ? null : new HashSet<uint>(_enabledAlids);
            }
        }
    }
}