using Eqp.Core.Abstractions.Constants;
using Eqp.Core.Abstractions.DataCollection;
using Eqp.Core.Abstractions.Persistence;
using Eqp.Core.Engine.Bus;
using Eqp.Core.Engine.Capibilities.DataCollection;
using Eqp.Core.Engine.Persistence;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using System.Collections.Concurrent;
using static Eqp.Core.Tests.Helpers.Tools;

namespace Eqp.Core.Tests.Units.Capibilities;

[TestFixture(false)] // JSON atomic file backend
[TestFixture(true)]  // SQLite relational database backend
public class GemDataCollectionNUnitTests
{
    private const uint SvidTemp = 1001;
    private const uint SvidPressure = 1002;
    private const uint EcidTimeout = 2001;
    private const uint DvWaferId = 3001;
    private const uint DvCapacitance = 3002;
    private const uint DvLimitVariable = 3010;
    private const uint DvEventLimit = 3011;
    private const uint DvTransitionType = 3012;

    private const uint CeidWaferMeasured = 5001;
    private const uint CeidTempLimitZoneChanged = 5002;

    private readonly bool _useSqlite;
    private string _tempDir = string.Empty;
    private string _sqliteConnStr = string.Empty;

    private PriorityCentralMediator _bus = null!;
    private IKeyValueSnapshotStore<string, ReportConfigSnapshot> _reportStore = null!;
    private IKeyValueSnapshotStore<uint, List<VariableLimitSpec>> _limitsStore = null!;
    private GemDataCollectionEngine _sut = null!;

    public GemDataCollectionNUnitTests(bool useSqlite)
    {
        _useSqlite = useSqlite;
    }

    [SetUp]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "GemDataCollectionTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);

        string dbPath = Path.Combine(_tempDir, "dc_test.db");
        _sqliteConnStr = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 5
        }.ToString();

        _bus = new PriorityCentralMediator();
        (_reportStore, _limitsStore) = CreateStores();

        _sut = CreateEngine();
        RegisterStandardVariables(_sut.Variables);
    }

    [TearDown]
    public async Task TearDown()
    {
        _sut.Dispose();
        await _bus.StopAsync();

        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); }
            catch { /* ignore temp cleanup delay */ }
        }
    }

    private (IKeyValueSnapshotStore<string, ReportConfigSnapshot>, IKeyValueSnapshotStore<uint, List<VariableLimitSpec>>) CreateStores()
    {
        if (_useSqlite)
        {
            return (
                new RelationalDbSnapshotStore<string, ReportConfigSnapshot>(
                    () => new SqliteConnection(_sqliteConnStr), "dc_reports", k => k, k => k),
                new RelationalDbSnapshotStore<uint, List<VariableLimitSpec>>(
                    () => new SqliteConnection(_sqliteConnStr), "dc_limits", k => k.ToString(), uint.Parse)
            );
        }

        return (
            new JsonFileSnapshotStore<string, ReportConfigSnapshot>(Path.Combine(_tempDir, "dc_reports.json")),
            new JsonFileSnapshotStore<uint, List<VariableLimitSpec>>(Path.Combine(_tempDir, "dc_limits.json"))
        );
    }

    private GemDataCollectionEngine CreateEngine()
    {
        var limitCeidMap = new Dictionary<uint, uint>
        {
            [SvidTemp] = CeidTempLimitZoneChanged
        };

        return new GemDataCollectionEngine(
            bus: _bus,
            reportSnapshotStore: _reportStore,
            limitsSnapshotStore: _limitsStore,
            vidToLimitCeidMap: limitCeidMap,
            limitVariableVid: DvLimitVariable,
            eventLimitVid: DvEventLimit,
            transitionTypeVid: DvTransitionType);
    }

    private static void RegisterStandardVariables(IVariableRegistry registry)
    {
        registry.Register(new VariableMetadata(SvidTemp, "ChuckTemp", VariableClass.SV, "C", 25.0));
        registry.Register(new VariableMetadata(SvidPressure, "VacuumPressure", VariableClass.SV, "Torr", 0.01));
        registry.Register(new VariableMetadata(EcidTimeout, "CommTimeout", VariableClass.ECV, "sec", 10));
        registry.Register(new VariableMetadata(DvWaferId, "WaferId", VariableClass.DVVAL, "", string.Empty));
        registry.Register(new VariableMetadata(DvCapacitance, "MeasuredCapacitance", VariableClass.DVVAL, "pF", 0.0));
        registry.Register(new VariableMetadata(DvLimitVariable, "LimitVariable", VariableClass.DVVAL, "", 0u));
        registry.Register(new VariableMetadata(DvEventLimit, "EventLimit", VariableClass.DVVAL, "", Array.Empty<uint>()));
        registry.Register(new VariableMetadata(DvTransitionType, "TransitionType", VariableClass.DVVAL, "", (byte)0));
    }

    // =========================================================================
    // 一、 全局变量字典与瞬时快照 (VariableRegistry)
    // =========================================================================

    [Test]
    public void DC01_VariableRegistry_EnforcesGlobalUniqueVidAcrossAllClasses()
    {
        var duplicateMeta = new VariableMetadata(SvidTemp, "ConflictEcv", VariableClass.ECV, "ms", 100);
        Assert.Throws<InvalidOperationException>(() => _sut.Variables.Register(duplicateMeta));
    }

    [Test]
    public void DC02_VariableRegistry_UpdatesAndFiresChangeNotification()
    {
        uint notifiedVid = 0;
        object? notifiedVal = null;
        _sut.Variables.VariableValueChanged += (vid, val) =>
        {
            notifiedVid = vid;
            notifiedVal = val;
        };

        _sut.Variables.UpdateValue(SvidTemp, 85.5);

        Assert.That(_sut.Variables.GetValue(SvidTemp), Is.EqualTo(85.5));
        Assert.That(notifiedVid, Is.EqualTo(SvidTemp));
        Assert.That(notifiedVal, Is.EqualTo(85.5));

        Assert.Throws<KeyNotFoundException>(() => _sut.Variables.UpdateValue(99999, 123));
        Assert.Throws<KeyNotFoundException>(() => _sut.Variables.GetValue(99999));
    }

    // =========================================================================
    // 二、 动态事件报告配置与 S6,F11 / S6,F19 (DynamicReportManager)
    // =========================================================================

    [Test]
    public void DC03_DynamicReport_S2F33_DefineAndDeleteReports_ValidatesVids()
    {
        byte drackOk = _sut.Reports.DefineReports(
            new Dictionary<uint, List<uint>> { [100] = new List<uint> { SvidTemp, EcidTimeout } },
            deleteAllIfEmpty: false);
        Assert.That(drackOk, Is.EqualTo(0));

        byte drackInvalidVid = _sut.Reports.DefineReports(
            new Dictionary<uint, List<uint>> { [101] = new List<uint> { SvidTemp, 88888 } },
            deleteAllIfEmpty: false);
        Assert.That(drackInvalidVid, Is.EqualTo(4));

        _sut.Reports.LinkEventReports(new Dictionary<uint, List<uint>> { [CeidWaferMeasured] = new List<uint> { 100 } });
        byte drackDeleteOne = _sut.Reports.DefineReports(
            new Dictionary<uint, List<uint>> { [100] = new List<uint>() },
            deleteAllIfEmpty: false);
        Assert.That(drackDeleteOne, Is.EqualTo(0));
        Assert.That(_sut.Reports.QueryIndividualReport(100), Is.Null);
    }

    [Test]
    public void DC04_DynamicReport_S2F35_LinkEventReports_RequiresDefinedRptids()
    {
        _sut.Reports.DefineReports(
            new Dictionary<uint, List<uint>> { [100] = new List<uint> { SvidTemp } },
            deleteAllIfEmpty: false);

        byte lrackMissing = _sut.Reports.LinkEventReports(
            new Dictionary<uint, List<uint>> { [CeidWaferMeasured] = new List<uint> { 999 } });
        Assert.That(lrackMissing, Is.EqualTo(4));

        byte lrackOk = _sut.Reports.LinkEventReports(
            new Dictionary<uint, List<uint>> { [CeidWaferMeasured] = new List<uint> { 100 } });
        Assert.That(lrackOk, Is.EqualTo(0));
    }

    [Test]
    public void DC05_DynamicReport_S2F37_EnableAndDisableCeids_ControlsReportGeneration()
    {
        _sut.Reports.DefineReports(
            new Dictionary<uint, List<uint>> { [100] = new List<uint> { SvidTemp } },
            deleteAllIfEmpty: false);
        _sut.Reports.LinkEventReports(
            new Dictionary<uint, List<uint>> { [CeidWaferMeasured] = new List<uint> { 100 } });

        var trigger = new CollectionEventTriggerPayload(CeidWaferMeasured);

        Assert.That(_sut.Reports.BuildEventReportOnTrigger(trigger), Is.Null);

        byte erackEnable = _sut.Reports.SetEventReportingEnabled(true, new uint[] { CeidWaferMeasured }, applyToAllIfEmpty: false);
        Assert.That(erackEnable, Is.EqualTo(0));

        var report1 = _sut.Reports.BuildEventReportOnTrigger(trigger);
        var report2 = _sut.Reports.BuildEventReportOnTrigger(trigger);
        Assert.That(report1, Is.Not.Null);
        Assert.That(report2, Is.Not.Null);
        Assert.That(report2!.DataId, Is.GreaterThan(report1!.DataId));

        _sut.Reports.SetEventReportingEnabled(false, Array.Empty<uint>(), applyToAllIfEmpty: true);
        Assert.That(_sut.Reports.BuildEventReportOnTrigger(trigger), Is.Null);
    }

    [Test]
    public void DC06_EventSnapshot_CapturesInstantValues_BeforeSubsequentUpdates()
    {
        _sut.Reports.DefineReports(
            new Dictionary<uint, List<uint>> { [100] = new List<uint> { SvidTemp, DvWaferId, DvCapacitance } },
            deleteAllIfEmpty: false);
        _sut.Reports.LinkEventReports(
            new Dictionary<uint, List<uint>> { [CeidWaferMeasured] = new List<uint> { 100 } });
        _sut.Reports.SetEventReportingEnabled(true, new uint[] { CeidWaferMeasured }, applyToAllIfEmpty: false);

        _sut.Variables.UpdateValue(SvidTemp, 25.0);
        var dvSnapshot = new Dictionary<uint, object>
        {
            [DvWaferId] = "WAFER_01",
            [DvCapacitance] = 12.34
        };
        var report = _sut.Reports.BuildEventReportOnTrigger(
        new CollectionEventTriggerPayload(CeidWaferMeasured, dvSnapshot));
        _sut.Variables.UpdateValue(SvidTemp, 99.9);
        Assert.That(report, Is.Not.Null);
        var values = report!.Reports[0].Values;
        Assert.That(values[0], Is.EqualTo(25.0));
        Assert.That(values[1], Is.EqualTo("WAFER_01"));
        Assert.That(values[2], Is.EqualTo(12.34));
    }
    [Test]
    public void DC07_IndividualReportQuery_S6F19_ReturnsLiveSvAndZeroLengthForUnavailableDv()
    {
        _sut.Reports.DefineReports(
        new Dictionary<uint, List<uint>> { [100] = new List<uint> { SvidTemp, EcidTimeout, DvWaferId } },
        deleteAllIfEmpty: false);
        _sut.Variables.UpdateValue(SvidTemp, 42.0);
        var block = _sut.Reports.QueryIndividualReport(100);
        Assert.That(block, Is.Not.Null);
        Assert.That(block!.Values[0], Is.EqualTo(42.0));
        Assert.That(block.Values[1], Is.EqualTo(10));
        Assert.That(block.Values[2], Is.InstanceOf<Array>());
        Assert.That(((Array)block.Values[2]).Length, Is.EqualTo(0));
    }
    // =========================================================================
    // 三、 非易失性持久化恢复 (统一持久化原语 JSON / SQLite 真实掉电模拟)
    // =========================================================================
    [Test]
    public async Task DC08_Persistence_RestoresReportsLinksEnabledCeidsAndLimitsAfterRestart()
    {
        var outboxReports = new ConcurrentQueue<EventReportOutboxPayload>();
        _bus.Subscribe(GemDataCollectionEngine.TopicSendS6F11, rpt => outboxReports.Enqueue(rpt), "RestartSpy");
        _bus.Start();
        _sut.Reports.DefineReports(
        new Dictionary<uint, List<uint>>
        {
            [100] = new List<uint> { SvidTemp },
            [200] = new List<uint> { DvLimitVariable, DvEventLimit, DvTransitionType }
        },
        deleteAllIfEmpty: false);
        _sut.Reports.LinkEventReports(
        new Dictionary<uint, List<uint>>
        {
            [CeidWaferMeasured] = new List<uint> { 100 },
            [CeidTempLimitZoneChanged] = new List<uint> { 200 }
        });
        _sut.Reports.SetEventReportingEnabled(
        true,
        new uint[] { CeidWaferMeasured, CeidTempLimitZoneChanged },
        applyToAllIfEmpty: false);
        _sut.Limits.DefineLimits(SvidTemp, new VariableLimitSpec[]
        {
new VariableLimitSpec(LimitId: 1, LimitMin: 0, LimitMax: 200, LowerDb: 98.0, UpperDb: 100.0)
        });
        // 模拟设备彻底断电并重新实例化存储与引擎
        _sut.Dispose();
        (_reportStore, _limitsStore) = CreateStores();
        using var restartedEngine = CreateEngine();
        RegisterStandardVariables(restartedEngine.Variables);
        // 1. 验证报告定义与事件使能已恢复
        restartedEngine.Variables.UpdateValue(SvidTemp, 77.5);
        var report = restartedEngine.Reports.BuildEventReportOnTrigger(
        new CollectionEventTriggerPayload(CeidWaferMeasured));
        Assert.That(report, Is.Not.Null);
        Assert.That(report!.Reports[0].Values[0], Is.EqualTo(77.5));
        // 2. 验证限值监控阈值已恢复：升温越过 100.0 应自动触发越限事件报告
        restartedEngine.Variables.UpdateValue(SvidTemp, 102.0);
        await WaitUntilAsync(() => outboxReports.Count == 1, TimeSpan.FromSeconds(3));
        Assert.That(outboxReports.TryDequeue(out var limitReport), Is.True);
        Assert.That(limitReport!.Ceid, Is.EqualTo(CeidTempLimitZoneChanged));
    }
    // =========================================================================
    // 四、 死区限值监控与状态机 (LimitsMonitor - E30 §4.2.4)
    // =========================================================================
    [Test]
    public void DC09_LimitsMonitor_S2F45_ValidatesBoundariesAndPairedDeadband()
    {
        Assert.That(_sut.Limits.DefineLimits(SvidTemp, new VariableLimitSpec[]
        {
new VariableLimitSpec(1, LimitMin: 0, LimitMax: 200, LowerDb: 105.0, UpperDb: 100.0)
        }), Is.False);
        Assert.That(_sut.Limits.DefineLimits(SvidTemp, new VariableLimitSpec[]
        {
new VariableLimitSpec(1, LimitMin: 0, LimitMax: 200, LowerDb: 100.0, UpperDb: 210.0)
        }), Is.False);
        Assert.That(_sut.Limits.DefineLimits(SvidTemp, new VariableLimitSpec[]
        {
new VariableLimitSpec(1, LimitMin: 0, LimitMax: 200, LowerDb: 98.0, UpperDb: null)
        }), Is.False);
        Assert.That(_sut.Limits.DefineLimits(SvidTemp, new VariableLimitSpec[]
        {
new VariableLimitSpec(1, LimitMin: 0, LimitMax: 200, LowerDb: null, UpperDb: null)
        }), Is.True);
    }
    [Test]
    public void DC10_LimitsMonitor_DeadbandHysteresis_PreventsChatteringInDeadband()
    {
        var events = new List<(uint Vid, IReadOnlyList<uint> Limits, byte Type)>();
        using var monitor = new LimitsMonitor(_sut.Variables, _limitsStore, (v, l, t) => events.Add((v, l, t)));
        _sut.Variables.UpdateValue(SvidTemp, 99.0);
        monitor.DefineLimits(SvidTemp, new VariableLimitSpec[]
        {
new VariableLimitSpec(LimitId: 1, LimitMin: 0, LimitMax: 200, LowerDb: 98.0, UpperDb: 100.0)
        });
        Assert.That(events, Is.Empty);
        _sut.Variables.UpdateValue(SvidTemp, 100.5);
        Assert.That(events.Count, Is.EqualTo(1));
        Assert.That(events[0].Type, Is.EqualTo(0));
        _sut.Variables.UpdateValue(SvidTemp, 99.5);
        _sut.Variables.UpdateValue(SvidTemp, 98.2);
        _sut.Variables.UpdateValue(SvidTemp, 100.8);
        Assert.That(events.Count, Is.EqualTo(1), "死区滞回保护必须拦截临界震荡重复报警");
        _sut.Variables.UpdateValue(SvidTemp, 97.8);
        Assert.That(events.Count, Is.EqualTo(2));
        Assert.That(events[1].Type, Is.EqualTo(1));
    }
    [Test]
    public void DC11_LimitsMonitor_MultiLimitSimultaneousCrossing_BatchesEventLimitIds()
    {
        var events = new List<(uint Vid, IReadOnlyList<uint> Limits, byte Type)>();
        using var monitor = new LimitsMonitor(_sut.Variables, _limitsStore, (v, l, t) => events.Add((v, l, t)));
        var sevenLimits = Enumerable.Range(1, 7).Select(id =>
        new VariableLimitSpec((uint)id, LimitMin: 0, LimitMax: 300, LowerDb: 90.0 + id, UpperDb: 100.0 + id)).ToList();
        _sut.Variables.UpdateValue(SvidTemp, 80.0);
        Assert.That(monitor.DefineLimits(SvidTemp, sevenLimits), Is.True);
        _sut.Variables.UpdateValue(SvidTemp, 103.5);
        Assert.That(events.Count, Is.EqualTo(1), "单次采样同时跨越多个限值应合并为一次越限通知");
        Assert.That(events[0].Limits, Is.EqualTo(new uint[] { 1, 2, 3 }));
        Assert.That(events[0].Type, Is.EqualTo(0));
    }
    // =========================================================================
    // 五、 周期性追踪采样 (TraceScheduler - E30 §4.2.3)
    // =========================================================================
    [Test]
    public void DC12_TraceScheduler_S2F23_ValidatesParametersAndInvalidSvids()
    {
        byte ackInvalidSvid = _sut.Traces.InitializeOrTerminateTrace(new TraceInitializeRequest(
        Trid: 1, SamplePeriod: TimeSpan.FromMilliseconds(20), TotalSamples: 4, ReportingGroupSize: 2,
        Svids: new uint[] { SvidTemp, DvWaferId }));
        Assert.That(ackInvalidSvid, Is.EqualTo(2));
        byte ackInvalidParam = _sut.Traces.InitializeOrTerminateTrace(new TraceInitializeRequest(
        Trid: 1, SamplePeriod: TimeSpan.FromMilliseconds(20), TotalSamples: 5, ReportingGroupSize: 2,
        Svids: new uint[] { SvidTemp }));
        Assert.That(ackInvalidParam, Is.EqualTo(3));
    }
    [Test]
    public async Task DC13_TraceScheduler_GroupsSamplesByRepgszAndAutoDeletesUponCompletion()
    {
        var receivedFrames = new ConcurrentQueue<TraceDataOutboxPayload>();
        _bus.Subscribe(TraceScheduler.TopicSendS6F1, frame => receivedFrames.Enqueue(frame), "TestSpy");
        _bus.Start();
        _sut.Variables.UpdateValue(SvidTemp, 50.0);
        _sut.Variables.UpdateValue(SvidPressure, 0.05);
        byte ack = _sut.Traces.InitializeOrTerminateTrace(new TraceInitializeRequest(
        Trid: 1,
        SamplePeriod: TimeSpan.FromMilliseconds(15),
        TotalSamples: 6,
        ReportingGroupSize: 2,
        Svids: new uint[] { SvidTemp, SvidPressure }));
        Assert.That(ack, Is.EqualTo(0));
        await WaitUntilAsync(() => receivedFrames.Count == 3 && _sut.Traces.ActiveTraceCount == 0, TimeSpan.FromSeconds(3));
        var frames = receivedFrames.ToArray();
        Assert.That(frames.Length, Is.EqualTo(3));
        Assert.That(frames.Select(f => f.LastSampleNumber), Is.EqualTo(new uint[] { 2, 4, 6 }));
        Assert.That(frames[0].SampleGroups.Count, Is.EqualTo(2));
        Assert.That(frames[0].SampleGroups[0], Is.EqualTo(new object[] { 50.0, 0.05 }));
        Assert.That(_sut.Traces.ActiveTraceCount, Is.EqualTo(0), "采样达到 TOTSMP 后必须自动删除 Trace 任务");
    }
    [Test]
    public async Task DC14_TraceScheduler_FourConcurrentTraces_RunIndependentlyOnSameSvids()
    {
        var framesByTrid = new ConcurrentDictionary<uint, ConcurrentBag<TraceDataOutboxPayload>>();
        _bus.Subscribe(TraceScheduler.TopicSendS6F1, frame =>
        {
            framesByTrid.GetOrAdd(frame.Trid, _ => new ConcurrentBag<TraceDataOutboxPayload>()).Add(frame);
        }, "ConcurrentTraceSpy");
        _bus.Start();
        for (uint trid = 1; trid <= 4; trid++)
        {
            byte ack = _sut.Traces.InitializeOrTerminateTrace(new TraceInitializeRequest(
            Trid: trid,
            SamplePeriod: TimeSpan.FromMilliseconds(15),
            TotalSamples: 4,
            ReportingGroupSize: 2,
            Svids: new uint[] { SvidTemp }));
            Assert.That(ack, Is.EqualTo(0));
        }
        Assert.That(_sut.Traces.ActiveTraceCount, Is.EqualTo(4));
        await WaitUntilAsync(
        () => framesByTrid.Count == 4 && framesByTrid.Values.All(b => b.Count == 2) && _sut.Traces.ActiveTraceCount == 0,
        TimeSpan.FromSeconds(4));
        for (uint trid = 1; trid <= 4; trid++)
        {
            Assert.That(framesByTrid[trid].Count, Is.EqualTo(2));
        }
    }
    [Test]
    public async Task DC15_TraceScheduler_ReinitExistingTridAndPrematureTermination_TotsmpZero()
    {
        var receivedFrames = new ConcurrentQueue<TraceDataOutboxPayload>();
        _bus.Subscribe(TraceScheduler.TopicSendS6F1, frame => receivedFrames.Enqueue(frame), "TerminationSpy");
        _bus.Start();
        _sut.Traces.InitializeOrTerminateTrace(new TraceInitializeRequest(
        Trid: 10,
        SamplePeriod: TimeSpan.FromMilliseconds(20),
        TotalSamples: 100,
        ReportingGroupSize: 1,
        Svids: new uint[] { SvidTemp }));
        Assert.That(_sut.Traces.ActiveTraceCount, Is.EqualTo(1));
        _sut.Traces.InitializeOrTerminateTrace(new TraceInitializeRequest(
        Trid: 10,
        SamplePeriod: TimeSpan.FromMilliseconds(15),
        TotalSamples: 2,
        ReportingGroupSize: 1,
        Svids: new uint[] { SvidTemp }));
        await WaitUntilAsync(() => _sut.Traces.ActiveTraceCount == 0, TimeSpan.FromSeconds(3));
        Assert.That(receivedFrames.Count, Is.LessThanOrEqualTo(3), "同 TRID 覆盖后旧任务必须立即停止");
        _sut.Traces.InitializeOrTerminateTrace(new TraceInitializeRequest(
        Trid: 20,
        SamplePeriod: TimeSpan.FromMilliseconds(50),
        TotalSamples: 50,
        ReportingGroupSize: 1,
        Svids: new uint[] { SvidTemp }));
        Assert.That(_sut.Traces.ActiveTraceCount, Is.EqualTo(1));
        byte stopAck = _sut.Traces.InitializeOrTerminateTrace(new TraceInitializeRequest(
        Trid: 20,
        SamplePeriod: TimeSpan.Zero,
        TotalSamples: 0,
        ReportingGroupSize: 0,
        Svids: Array.Empty<uint>()));
        Assert.That(stopAck, Is.EqualTo(0));
        await WaitUntilAsync(() => _sut.Traces.ActiveTraceCount == 0, TimeSpan.FromSeconds(2));
    }
    // =========================================================================
    // 六、 端到端总线联动与全量级联清空 (E2E & S2,F33 Wipe)
    // =========================================================================
    [Test]
    public async Task DC16_EndToEnd_VariableLimitExceed_TriggersHighCeidAndPublishesS6F11Report()
    {
        var outboxReports = new ConcurrentQueue<EventReportOutboxPayload>();
        _bus.Subscribe(GemDataCollectionEngine.TopicSendS6F11, rpt => outboxReports.Enqueue(rpt), "SecsOutboxSpy");
        _bus.Start();
        _sut.Reports.DefineReports(
        new Dictionary<uint, List<uint>> { [200] = new List<uint> { DvLimitVariable, DvEventLimit, DvTransitionType } },
        deleteAllIfEmpty: false);
        _sut.Reports.LinkEventReports(
        new Dictionary<uint, List<uint>> { [CeidTempLimitZoneChanged] = new List<uint> { 200 } });
        _sut.Reports.SetEventReportingEnabled(true, new uint[] { CeidTempLimitZoneChanged }, applyToAllIfEmpty: false);
        _sut.Limits.DefineLimits(SvidTemp, new VariableLimitSpec[]
        {
new VariableLimitSpec(LimitId: 1, LimitMin: 0, LimitMax: 200, LowerDb: 95.0, UpperDb: 100.0)
        });
        _sut.Variables.UpdateValue(SvidTemp, 102.5);
        await WaitUntilAsync(() => outboxReports.Count == 1, TimeSpan.FromSeconds(3));
        Assert.That(outboxReports.TryDequeue(out var s6f11), Is.True);
        Assert.That(s6f11!.Ceid, Is.EqualTo(CeidTempLimitZoneChanged));
        Assert.That(s6f11.Reports.Count, Is.EqualTo(1));
        var vals = s6f11.Reports[0].Values;
        Assert.That(vals[0], Is.EqualTo(SvidTemp));
        Assert.That(vals[1], Is.EqualTo(new uint[] { 1 }));
        Assert.That(vals[2], Is.EqualTo((byte)0));
    }
    [Test]
    public void DC17_DynamicReport_S2F33_DeleteAllReports_CascadesToClearEventLinks()
    {
        _sut.Reports.DefineReports(
        new Dictionary<uint, List<uint>> { [100] = new List<uint> { SvidTemp }, [101] = new List<uint> { SvidPressure } },
        deleteAllIfEmpty: false);
        _sut.Reports.LinkEventReports(
        new Dictionary<uint, List<uint>> { [CeidWaferMeasured] = new List<uint> { 100, 101 } });
        _sut.Reports.SetEventReportingEnabled(true, new uint[] { CeidWaferMeasured }, applyToAllIfEmpty: false);
        // S2,F33 传入空字典且 deleteAllIfEmpty = true -> 必须全量清空报告并级联解除所有事件关联
        byte drack = _sut.Reports.DefineReports(new Dictionary<uint, List<uint>>(), deleteAllIfEmpty: true);
        Assert.That(drack, Is.EqualTo(0));
        Assert.That(_sut.Reports.QueryIndividualReport(100), Is.Null);
        Assert.That(_sut.Reports.QueryIndividualReport(101), Is.Null);
        var payload = _sut.Reports.BuildEventReportOnTrigger(new CollectionEventTriggerPayload(CeidWaferMeasured));
        Assert.That(payload, Is.Not.Null);
        Assert.That(payload!.Reports, Is.Empty, "全量删除报告后事件报告块必须为空");
    }
}