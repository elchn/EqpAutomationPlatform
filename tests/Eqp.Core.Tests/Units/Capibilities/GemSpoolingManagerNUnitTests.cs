using System.Collections.Concurrent;
using Eqp.Core.Abstractions.DataCollection;
using Eqp.Core.Abstractions.Interfaces;
using Eqp.Core.Abstractions.Models;
using Eqp.Core.Abstractions.Persistence;
using Eqp.Core.Abstractions.Spooling;
using Eqp.Core.Engine.Capibilities.DataCollection;
using Eqp.Core.Engine.Capibilities.Spooling;
using Eqp.Core.Engine.Persistence;
using NUnit.Framework;

namespace Eqp.Core.Tests.Units.Capibilities;

[TestFixture]
public sealed class GemSpoolingManagerNUnitTests
{
    private string _tempDir = string.Empty;
    private FakeSecsDriverStack _secsStack = null!;
    private IVariableRegistry _varRegistry = null!;

    [SetUp]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "GemSpoolTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);

        _secsStack = new FakeSecsDriverStack();
        _varRegistry = new VariableRegistry();

        // 预注册 E30 §4.11.2 强制要求的 4 个 Spooling 状态变量 (SV)
        _varRegistry.Register(new VariableMetadata(2001, "SpoolCountActual", VariableClass.SV, "", 0u));
        _varRegistry.Register(new VariableMetadata(2002, "SpoolCountTotal", VariableClass.SV, "", 0u));
        _varRegistry.Register(new VariableMetadata(2003, "SpoolStartTime", VariableClass.SV, "", string.Empty));
        _varRegistry.Register(new VariableMetadata(2004, "SpoolFullTime", VariableClass.SV, "", string.Empty));
    }

    [TearDown]
    public async Task TearDownAsync()
    {
        if (_secsStack != null)
        {
            await _secsStack.DisposeAsync();
        }

        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); }
            catch { /* ignore file lock delay */ }
        }
    }

    private GemSpoolingManager CreateManager(int maxCapacity = 100, bool overwriteOnFull = true)
    {
        var queueFactory = new PersistentQueueStoreFactory<SpooledMessageRecord>();
        var queueStore = queueFactory.Create("json", new PersistentQueueStoreContext(
            Path.Combine(_tempDir, "spool_queue.jsonl")));

        var historyStore = new JsonFileSnapshotStore<string, SpoolHistorySnapshot>(
            Path.Combine(_tempDir, "spool_history.json"));

        return new GemSpoolingManager(
            queueStore: queueStore,
            historyStore: historyStore,
            variableRegistry: _varRegistry,
            maxCapacity: maxCapacity,
            overwriteOnFull: overwriteOnFull);
    }

    private static SecsMessagePacket MakeEventPacket(uint ceid, byte stream = 6, byte function = 11) => new()
    {
        Stream = stream,
        Function = function,
        ReplyExpected = true,
        BodyItems = new Dictionary<string, object>
        {
            ["DATAID"] = 1u,
            ["CEID"] = ceid
        }
    };

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 2000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate())
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"Condition was not satisfied within {timeoutMs} ms.");
            await Task.Delay(10);
        }
    }

    #region 类别 1：Figure 4.11 状态转换 1 ~ 8 全路径测试

    [Test]
    public void SM01_ColdStart_EntersSpoolInactiveAndNotApplicable()
    {
        var mgr = CreateManager();

        Assert.That(mgr.UnloadState, Is.EqualTo(SpoolUnloadState.SpoolInactive));
        Assert.That(mgr.LoadState, Is.EqualTo(SpoolLoadState.NotApplicable));
        Assert.That(mgr.IsSpoolActive, Is.False);
        Assert.That(mgr.SpoolCountActual, Is.EqualTo(0u));
    }

    [Test]
    public void SM02_Transition1_DisconnectActivatesSpoolAndRecordsStartTime()
    {
        var mgr = CreateManager();
        mgr.OnCommunicationStateChanged(isConnected: false);

        Assert.That(mgr.UnloadState, Is.EqualTo(SpoolUnloadState.NoSpoolOutput));
        Assert.That(mgr.LoadState, Is.EqualTo(SpoolLoadState.SpoolNotFull));
        Assert.That(mgr.IsSpoolActive, Is.True);
        Assert.That(mgr.SpoolStartTime, Has.Length.EqualTo(16)); // yyyyMMddHHmmssff
        Assert.That(mgr.SpoolFullTime, Is.Empty);
    }

    [Test]
    public void SM03_Transition1_Guard_DoesNotActivateWhenDisabled()
    {
        var mgr = CreateManager();
        mgr.SpoolingEnabled = false;

        mgr.OnCommunicationStateChanged(isConnected: false);

        Assert.That(mgr.UnloadState, Is.EqualTo(SpoolUnloadState.SpoolInactive));
        Assert.That(mgr.IsSpoolActive, Is.False);
    }

    [Test]
    public void SM04_Transition2_ReachingCapacityTransitionsToSpoolFullAndLocksFirstFullTime()
    {
        var mgr = CreateManager(maxCapacity: 2);
        mgr.OnCommunicationStateChanged(false);

        mgr.TryInterceptAndSpool(MakeEventPacket(1));
        Assert.That(mgr.LoadState, Is.EqualTo(SpoolLoadState.SpoolNotFull));

        // 第 2 条达到容量上限 -> 触发转换 2
        mgr.TryInterceptAndSpool(MakeEventPacket(2));
        Assert.That(mgr.LoadState, Is.EqualTo(SpoolLoadState.SpoolFull));
        string firstFullTime = mgr.SpoolFullTime;
        Assert.That(firstFullTime, Has.Length.EqualTo(16));

        // 第 3 条覆盖写入不应篡改首次满载时间
        mgr.TryInterceptAndSpool(MakeEventPacket(3));
        Assert.That(mgr.SpoolFullTime, Is.EqualTo(firstFullTime));
    }

    [Test]
    public void SM05_Transitions4And3_PurgeClearsQueueAndReturnsToSpoolInactive()
    {
        var mgr = CreateManager();
        mgr.OnCommunicationStateChanged(false);
        mgr.TryInterceptAndSpool(MakeEventPacket(101));
        mgr.TryInterceptAndSpool(MakeEventPacket(102));

        byte rsda = mgr.HandleRequestSpooledData(SpoolDataCommand.Purge, _secsStack);

        Assert.That(rsda, Is.EqualTo(0));
        Assert.That(mgr.UnloadState, Is.EqualTo(SpoolUnloadState.SpoolInactive));
        Assert.That(mgr.LoadState, Is.EqualTo(SpoolLoadState.NotApplicable));
        Assert.That(mgr.SpoolCountActual, Is.EqualTo(0u));
        Assert.That(mgr.SpoolCountTotal, Is.EqualTo(0u));
        Assert.That(mgr.SpoolStartTime, Is.Empty);
    }

    [Test]
    public async Task SM06_Transitions5And3_TransmitAllMessagesReturnsToSpoolInactive()
    {
        var mgr = CreateManager();
        mgr.OnCommunicationStateChanged(false);
        mgr.TryInterceptAndSpool(MakeEventPacket(10));
        mgr.TryInterceptAndSpool(MakeEventPacket(20));
        mgr.TryInterceptAndSpool(MakeEventPacket(30));

        mgr.OnCommunicationStateChanged(true);
        byte rsda = mgr.HandleRequestSpooledData(SpoolDataCommand.Transmit, _secsStack);

        Assert.That(rsda, Is.EqualTo(0));
        await WaitUntilAsync(() => mgr.UnloadState == SpoolUnloadState.SpoolInactive);

        Assert.That(mgr.LoadState, Is.EqualTo(SpoolLoadState.NotApplicable));
        Assert.That(mgr.SpoolCountActual, Is.EqualTo(0u));
        Assert.That(_secsStack.SentPackets.Select(p => Convert.ToUInt32(p.BodyItems!["CEID"])),
            Is.EqualTo(new uint[] { 10, 20, 30 }));
    }

    [Test]
    public async Task SM07_Transition6_DisconnectDuringTransmitSuspendsBackToNoSpoolOutput()
    {
        var mgr = CreateManager(maxCapacity: 2);
        mgr.OnCommunicationStateChanged(false);
        mgr.TryInterceptAndSpool(MakeEventPacket(1));
        mgr.TryInterceptAndSpool(MakeEventPacket(2)); // 触发 SpoolFull

        _secsStack.BlockSendGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        mgr.HandleRequestSpooledData(SpoolDataCommand.Transmit, _secsStack);

        await WaitUntilAsync(() => mgr.UnloadState == SpoolUnloadState.TransmitSpool);

        // 回放阻塞期间再次断线 -> 触发转换 6
        mgr.OnCommunicationStateChanged(false);
        _secsStack.BlockSendGate.SetResult(true);

        Assert.That(mgr.UnloadState, Is.EqualTo(SpoolUnloadState.NoSpoolOutput));
        Assert.That(mgr.LoadState, Is.EqualTo(SpoolLoadState.SpoolFull)); // 保持 SpoolLoad 状态不变
    }

    [Test]
    public void SM08_Transitions7And8_DeepHistoryRestoresExactOrthogonalStatesOnPowerOn()
    {
        var mgr1 = CreateManager(maxCapacity: 2);
        mgr1.OnCommunicationStateChanged(false);
        mgr1.TryInterceptAndSpool(MakeEventPacket(1));
        mgr1.TryInterceptAndSpool(MakeEventPacket(2)); // NoSpoolOutput + SpoolFull

        string savedStartTime = mgr1.SpoolStartTime;
        string savedFullTime = mgr1.SpoolFullTime;

        // 转换 7：断电
        mgr1.PowerOff();
        Assert.That(mgr1.UnloadState, Is.EqualTo(SpoolUnloadState.PowerOff));

        // 转换 8：重新实例化上电，经 H* 深历史恢复
        var mgr2 = CreateManager(maxCapacity: 2);
        Assert.That(mgr2.UnloadState, Is.EqualTo(SpoolUnloadState.NoSpoolOutput));
        Assert.That(mgr2.LoadState, Is.EqualTo(SpoolLoadState.SpoolFull));
        Assert.That(mgr2.SpoolCountActual, Is.EqualTo(2u));
        Assert.That(mgr2.SpoolStartTime, Is.EqualTo(savedStartTime));
        Assert.That(mgr2.SpoolFullTime, Is.EqualTo(savedFullTime));
    }

    [Test]
    public async Task SM09_Transition8_PowerLossDuringTransmitRestoresToNoSpoolOutputAndResumesSafely()
    {
        var mgr1 = CreateManager();
        mgr1.OnCommunicationStateChanged(false);
        mgr1.TryInterceptAndSpool(MakeEventPacket(1));
        mgr1.TryInterceptAndSpool(MakeEventPacket(2));
        mgr1.TryInterceptAndSpool(MakeEventPacket(3));

        // 允许发完第 1 条后阻塞在第 2 条
        _secsStack.BlockAfterSentCount = 1;
        _secsStack.BlockSendGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        mgr1.HandleRequestSpooledData(SpoolDataCommand.Transmit, _secsStack);
        await WaitUntilAsync(() => _secsStack.SentPackets.Count == 1 && mgr1.SpoolCountActual == 2u);

        // 模拟正在 TransmitSpool 时突然断电
        mgr1.PowerOff();

        // 上电重启恢复
        _secsStack.BlockAfterSentCount = int.MaxValue;
        _secsStack.SentPackets.Clear();
        var mgr2 = CreateManager();

        // E30 规范：上电后恢复为 NoSpoolOutput，等待 Host 重新下发 S6,F23
        Assert.That(mgr2.UnloadState, Is.EqualTo(SpoolUnloadState.NoSpoolOutput));
        Assert.That(mgr2.SpoolCountActual, Is.EqualTo(2u));
        mgr2.HandleRequestSpooledData(SpoolDataCommand.Transmit, _secsStack);
        await WaitUntilAsync(() => mgr2.UnloadState == SpoolUnloadState.SpoolInactive);
        Assert.That(_secsStack.SentPackets.Select(p => Convert.ToUInt32(p.BodyItems!["CEID"])),
        Is.EqualTo(new uint[] { 2, 3 }));
    }
    #endregion
    #region 类别 2：S2,F43 过滤规则配置与报文拦截测试
    [Test]
    public void FL01_DefaultRules_SpoolsStream5And6Only()
    {
        var mgr = CreateManager();
        mgr.OnCommunicationStateChanged(false);
        Assert.That(mgr.TryInterceptAndSpool(MakeEventPacket(1, stream: 5, function: 1)), Is.True);
        Assert.That(mgr.TryInterceptAndSpool(MakeEventPacket(2, stream: 6, function: 11)), Is.True);
        Assert.That(mgr.TryInterceptAndSpool(MakeEventPacket(3, stream: 2, function: 15)), Is.False);
        Assert.That(mgr.SpoolCountActual, Is.EqualTo(2u));
    }
    [Test]
    public void FL02_ConfigureSpoolingRules_ValidRulesEnforcedAccurately()
    {
        var mgr = CreateManager();
        byte rspack = mgr.ConfigureSpoolingRules(new[]
        {
new SpoolStreamRule(6, new byte[] { 11 }), // 仅允许 S6,F11
new SpoolStreamRule(10, Array.Empty<byte>()) // 允许 S10 所有 Primary
});
        Assert.That(rspack, Is.EqualTo(0));
        mgr.OnCommunicationStateChanged(false);
        Assert.That(mgr.TryInterceptAndSpool(MakeEventPacket(1, 6, 11)), Is.True);
        Assert.That(mgr.TryInterceptAndSpool(MakeEventPacket(2, 10, 3)), Is.True);
        Assert.That(mgr.TryInterceptAndSpool(MakeEventPacket(3, 6, 1)), Is.False);
        Assert.That(mgr.TryInterceptAndSpool(MakeEventPacket(4, 5, 1)), Is.False);
    }
    [TestCase((byte)1)]
    [TestCase((byte)9)]
    public void FL03_ConfigureSpoolingRules_RejectsForbiddenStreamsAtomically(byte forbiddenStream)
    {
        var mgr = CreateManager();
        byte rspack = mgr.ConfigureSpoolingRules(
            [
            new SpoolStreamRule(6, [11] ),
            new SpoolStreamRule(forbiddenStream, Array.Empty<byte>())
            ]
        );
        Assert.That(rspack, Is.EqualTo(1));
        // 验证原有默认规则（S5, S6）未被破坏
        mgr.OnCommunicationStateChanged(false);
        Assert.That(mgr.TryInterceptAndSpool(MakeEventPacket(1, 5, 1)), Is.True);
    }
    [Test]
    public void FL04_ConfigureSpoolingRules_RejectsEvenSecondaryFunctions()
    {
        var mgr = CreateManager();
        byte rspack = mgr.ConfigureSpoolingRules(
            [
                new SpoolStreamRule(6, new byte[] { 12 }) // F12 为偶数 Secondary 报文
            ]
        );
        Assert.That(rspack, Is.EqualTo(1));
    }

    [Test]
    public void FL05_SpoolInactive_PassesThroughWithoutSpooling()
    {
        var mgr = CreateManager();
        bool intercepted = mgr.TryInterceptAndSpool(MakeEventPacket(1, 6, 11));
        Assert.That(intercepted, Is.False);
        Assert.That(mgr.SpoolCountActual, Is.EqualTo(0u));
        Assert.That(mgr.SpoolCountTotal, Is.EqualTo(0u));
    }

    [Test]
    public void FL06_ReconnectDoesNotExitSpoolActive_ContinuesSpoolingUntilHostUnloads()
    {
        var mgr = CreateManager();
        mgr.OnCommunicationStateChanged(false);
        mgr.TryInterceptAndSpool(MakeEventPacket(1));
        // 通信恢复重连，但主机尚未发送 S6,F23
        mgr.OnCommunicationStateChanged(true);
        Assert.That(mgr.IsSpoolActive, Is.True);
        Assert.That(mgr.UnloadState, Is.EqualTo(SpoolUnloadState.NoSpoolOutput));
        Assert.That(mgr.TryInterceptAndSpool(MakeEventPacket(2)), Is.True);
        Assert.That(mgr.SpoolCountActual, Is.EqualTo(2u));
    }
    #endregion
    #region 类别 3：容量上限与溢出策略测试
    [Test]
    public async Task OV01_OverwriteOnFull_EvictsOldestAndKeepsLatestMessages()
    {
        var mgr = CreateManager(maxCapacity: 3, overwriteOnFull: true);
        mgr.OnCommunicationStateChanged(false);
        for (uint i = 1; i <= 5; i++)
            Assert.That(mgr.TryInterceptAndSpool(MakeEventPacket(i)), Is.True);
        Assert.That(mgr.SpoolCountActual, Is.EqualTo(3u));
        Assert.That(mgr.SpoolCountTotal, Is.EqualTo(5u));
        Assert.That(mgr.LoadState, Is.EqualTo(SpoolLoadState.SpoolFull));
        mgr.HandleRequestSpooledData(SpoolDataCommand.Transmit, _secsStack);
        await WaitUntilAsync(() => mgr.UnloadState == SpoolUnloadState.SpoolInactive);
        Assert.That(_secsStack.SentPackets.Select(p => Convert.ToUInt32(p.BodyItems!["CEID"])),
        Is.EqualTo(new uint[] { 3, 4, 5 }));
    }
    [Test]
    public async Task OV02_DiscardOnFull_DropsNewMessagesAndKeepsOldestMessages()
    {
        var mgr = CreateManager(maxCapacity: 3, overwriteOnFull: false);
        mgr.OnCommunicationStateChanged(false);
        for (uint i = 1; i <= 5; i++)
            Assert.That(mgr.TryInterceptAndSpool(MakeEventPacket(i)), Is.True);
        Assert.That(mgr.SpoolCountActual, Is.EqualTo(3u));
        Assert.That(mgr.SpoolCountTotal, Is.EqualTo(5u));
        mgr.HandleRequestSpooledData(SpoolDataCommand.Transmit, _secsStack);
        await WaitUntilAsync(() => mgr.UnloadState == SpoolUnloadState.SpoolInactive);
        Assert.That(_secsStack.SentPackets.Select(p => Convert.ToUInt32(p.BodyItems!["CEID"])),
        Is.EqualTo(new uint[] { 1, 2, 3 }));
    }
    #endregion
    #region 类别 4：S6,F23 回放流控与异常容错测试
    [Test]
    public void UL01_RequestSpooledData_WhenInactive_ReturnsNoDataAvailable2()
    {
        var mgr = CreateManager();
        byte rsda = mgr.HandleRequestSpooledData(SpoolDataCommand.Transmit, _secsStack);
        Assert.That(rsda, Is.EqualTo(2));
    }
    [Test]
    public async Task UL02_RequestSpooledData_WhenAlreadyInSpoolOutput_ReturnsBusy1()
    {
        var mgr = CreateManager();
        mgr.OnCommunicationStateChanged(false);
        mgr.TryInterceptAndSpool(MakeEventPacket(1));
        _secsStack.BlockSendGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.That(mgr.HandleRequestSpooledData(SpoolDataCommand.Transmit, _secsStack), Is.EqualTo(0));
        await WaitUntilAsync(() => mgr.UnloadState == SpoolUnloadState.TransmitSpool);
        // 忙碌期间再次请求
        Assert.That(mgr.HandleRequestSpooledData(SpoolDataCommand.Transmit, _secsStack), Is.EqualTo(1));
        Assert.That(mgr.HandleRequestSpooledData(SpoolDataCommand.Purge, _secsStack), Is.EqualTo(1));
        _secsStack.BlockSendGate.SetResult(true);
        await WaitUntilAsync(() => mgr.UnloadState == SpoolUnloadState.SpoolInactive);
    }
    [Test]
    public void UL03_RequestSpooledData_WhenActiveWithZeroMessages_TransitionsDirectlyToInactive()
    {
        var mgr = CreateManager();
        mgr.OnCommunicationStateChanged(false);
        Assert.That(mgr.SpoolCountActual, Is.EqualTo(0u));
        byte rsda = mgr.HandleRequestSpooledData(SpoolDataCommand.Transmit, _secsStack);
        Assert.That(rsda, Is.EqualTo(0));
        Assert.That(mgr.UnloadState, Is.EqualTo(SpoolUnloadState.SpoolInactive));
    }
    [Test]
    public async Task UL04_MaxSpoolTransmit_ThrottlesBatchesViaTransition6UntilEmpty()
    {
        var mgr = CreateManager();
        mgr.MaxSpoolTransmit = 2;
        mgr.OnCommunicationStateChanged(false);
        for (uint i = 1; i <= 5; i++)
            mgr.TryInterceptAndSpool(MakeEventPacket(i));
        // 第 1 批：发 2 条后触发转换 6 暂停退回 NoSpoolOutput
        mgr.HandleRequestSpooledData(SpoolDataCommand.Transmit, _secsStack);
        await WaitUntilAsync(() => mgr.UnloadState == SpoolUnloadState.NoSpoolOutput && mgr.SpoolCountActual == 3u);
        // 第 2 批：再发 2 条退回 NoSpoolOutput
        mgr.HandleRequestSpooledData(SpoolDataCommand.Transmit, _secsStack);
        await WaitUntilAsync(() => mgr.UnloadState == SpoolUnloadState.NoSpoolOutput && mgr.SpoolCountActual == 1u);
        // 第 3 批：发完最后 1 条触发转换 3 回到 SpoolInactive
        mgr.HandleRequestSpooledData(SpoolDataCommand.Transmit, _secsStack);
        await WaitUntilAsync(() => mgr.UnloadState == SpoolUnloadState.SpoolInactive);
        Assert.That(_secsStack.SentPackets.Select(p => Convert.ToUInt32(p.BodyItems!["CEID"])),
        Is.EqualTo(new uint[] { 1, 2, 3, 4, 5 }));
    }
    [Test]
    public async Task UL05_HostNonZeroAck_SuspendsViaTransition6AndRetainsUnackedMessage()
    {
        var mgr = CreateManager();
        mgr.OnCommunicationStateChanged(false);
        mgr.TryInterceptAndSpool(MakeEventPacket(1));
        mgr.TryInterceptAndSpool(MakeEventPacket(2));
        mgr.TryInterceptAndSpool(MakeEventPacket(3));
        // 第 1 条返回 ACKC6=0，第 2 条返回 ACKC6=1 拒收
        _secsStack.AckCodesQueue.Enqueue(0);
        _secsStack.AckCodesQueue.Enqueue(1);
        mgr.HandleRequestSpooledData(SpoolDataCommand.Transmit, _secsStack);
        await WaitUntilAsync(() => mgr.UnloadState == SpoolUnloadState.NoSpoolOutput);
        Assert.That(mgr.SpoolCountActual, Is.EqualTo(2u)); // 第 1 条已移除，第 2、3 条保留
    }
    [Test]
    public async Task UL06_SendTimeoutException_SuspendsViaTransition6WithoutDataLoss()
    {
        var mgr = CreateManager();
        mgr.OnCommunicationStateChanged(false);
        mgr.TryInterceptAndSpool(MakeEventPacket(1));
        mgr.TryInterceptAndSpool(MakeEventPacket(2));
        _secsStack.ThrowOnSendIndex = 1; // 发送第 2 条（索引 1）时抛 TimeoutException
        mgr.HandleRequestSpooledData(SpoolDataCommand.Transmit, _secsStack);
        await WaitUntilAsync(() => mgr.UnloadState == SpoolUnloadState.NoSpoolOutput);
        Assert.That(mgr.SpoolCountActual, Is.EqualTo(1u)); // 第 2 条仍在队列
    }
    [Test]
    public async Task UL07_ComplexNestedSecsBody_PreservesIntReportKeysAndDataTypes()
    {
        var mgr = CreateManager();
        mgr.OnCommunicationStateChanged(false);
        var complexPacket = new SecsMessagePacket
        {
            Stream = 6,
            Function = 11,
            ReplyExpected = true,
            BodyItems = new Dictionary<string, object>
            {
                ["DATAID"] = 100u,
                ["CEID"] = 5001u,
                ["REPORTS"] = new Dictionary<int, object>
                {
                    [10] = new List<object> { "WAFER_01", true, 36.5 }
                }
            }
        };
        mgr.TryInterceptAndSpool(complexPacket);
        mgr.HandleRequestSpooledData(SpoolDataCommand.Transmit, _secsStack);
        await WaitUntilAsync(() => mgr.UnloadState == SpoolUnloadState.SpoolInactive);
        var sent = _secsStack.SentPackets.Single();
        Assert.That(sent.BodyItems!["DATAID"], Is.EqualTo(100u));
        Assert.That(sent.BodyItems["REPORTS"], Is.InstanceOf<Dictionary<int, object>>());
        var reports = (Dictionary<int, object>)sent.BodyItems["REPORTS"];
        Assert.That(reports.ContainsKey(10), Is.True);
        var rptItems = (List<object>)reports[10];
        Assert.That(rptItems[0], Is.EqualTo("WAFER_01"));
        Assert.That(rptItems[1], Is.EqualTo(true));
        Assert.That(rptItems[2], Is.EqualTo(36.5));
    }
    #endregion
    #region 类别 5：正交并发与强制 SV 同步测试
    [Test]
    public async Task OC01_OrthogonalConcurrency_NewMessagesSpooledDuringTransmitAreFlushedInOrder()
    {
        var mgr = CreateManager();
        mgr.OnCommunicationStateChanged(false);
        mgr.TryInterceptAndSpool(MakeEventPacket(1));
        mgr.TryInterceptAndSpool(MakeEventPacket(2));
        _secsStack.BlockSendGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        mgr.HandleRequestSpooledData(SpoolDataCommand.Transmit, _secsStack);
        await WaitUntilAsync(() => mgr.UnloadState == SpoolUnloadState.TransmitSpool);
        // 正在回放 Msg1 阻塞期间，工艺侧正交并发产生 Msg3
        Assert.That(mgr.TryInterceptAndSpool(MakeEventPacket(3)), Is.True);
        _secsStack.BlockSendGate.SetResult(true);
        await WaitUntilAsync(() => mgr.UnloadState == SpoolUnloadState.SpoolInactive);
        Assert.That(_secsStack.SentPackets.Select(p => Convert.ToUInt32(p.BodyItems!["CEID"])),
        Is.EqualTo(new uint[] { 1, 2, 3 }));
    }

    [Test]
    public async Task OC02_OrthogonalRegions_LoadRegionTransitionsToFullWhileUnloadIsTransmitting()
    {
        var mgr = CreateManager(maxCapacity: 2);
        mgr.OnCommunicationStateChanged(false);
        mgr.TryInterceptAndSpool(MakeEventPacket(1));

        _secsStack.BlockSendGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        mgr.HandleRequestSpooledData(SpoolDataCommand.Transmit, _secsStack);

        await WaitUntilAsync(() => mgr.UnloadState == SpoolUnloadState.TransmitSpool);
        Assert.That(mgr.LoadState, Is.EqualTo(SpoolLoadState.SpoolNotFull));

        // Msg1 已出队正在发送中（当前队列剩余 0 条），并发追加 Msg2（队列=1）和 Msg3（队列=2，达到容量上限）
        mgr.TryInterceptAndSpool(MakeEventPacket(2));
        Assert.That(mgr.LoadState, Is.EqualTo(SpoolLoadState.SpoolFull));

        mgr.TryInterceptAndSpool(MakeEventPacket(3));
        Assert.That(mgr.UnloadState, Is.EqualTo(SpoolUnloadState.TransmitSpool));
        Assert.That(mgr.LoadState, Is.EqualTo(SpoolLoadState.SpoolFull));

        _secsStack.BlockSendGate.SetResult(true);
        await WaitUntilAsync(() => mgr.UnloadState == SpoolUnloadState.SpoolInactive);
    }

    [Test]
    public async Task OC03_StatusVariables_SyncedWithVariableRegistryAcrossLifecycle()
    {
        var mgr = CreateManager(maxCapacity: 1);
        mgr.OnCommunicationStateChanged(false);
        mgr.TryInterceptAndSpool(MakeEventPacket(1));
        Assert.That(_varRegistry.GetValue(2001), Is.EqualTo(1u)); // SpoolCountActual
        Assert.That(_varRegistry.GetValue(2002), Is.EqualTo(1u)); // SpoolCountTotal
        Assert.That(_varRegistry.GetValue(2003), Is.EqualTo(mgr.SpoolStartTime));
        Assert.That(_varRegistry.GetValue(2004), Is.EqualTo(mgr.SpoolFullTime));
        mgr.HandleRequestSpooledData(SpoolDataCommand.Transmit, _secsStack);
        await WaitUntilAsync(() => mgr.UnloadState == SpoolUnloadState.SpoolInactive);
        Assert.That(_varRegistry.GetValue(2001), Is.EqualTo(0u));
        Assert.That(_varRegistry.GetValue(2002), Is.EqualTo(0u));
        Assert.That(_varRegistry.GetValue(2003), Is.EqualTo(string.Empty));
        Assert.That(_varRegistry.GetValue(2004), Is.EqualTo(string.Empty));
    }
    #endregion
    #region 类别 6：多线程高并发压力测试
    [Test]
    public async Task TS01_HighConcurrencyProducersAndPeriodicTransmit_NoLostOrCorruptedMessages()
    {
        var mgr = CreateManager(maxCapacity: 5000);
        mgr.MaxSpoolTransmit = 25; // 每批最多回放 25 条，强制经历多轮 TransmitSpool <-> NoSpoolOutput 切换
        mgr.OnCommunicationStateChanged(false);

        const int producerCount = 8;
        const int msgsPerProducer = 25;
        uint nextCeid = 0;

        // 阶段 1：8 个线程高并发同时向 Spool 写入 200 条消息
        var producers = Enumerable.Range(0, producerCount).Select(_ => Task.Run(async () =>
        {
            for (int i = 0; i < msgsPerProducer; i++)
            {
                uint id = Interlocked.Increment(ref nextCeid);
                Assert.That(mgr.TryInterceptAndSpool(MakeEventPacket(id)), Is.True);
                if (i % 5 == 0) await Task.Delay(2);
            }
        })).ToArray();

        await Task.WhenAll(producers);
        Assert.That(mgr.SpoolCountActual, Is.EqualTo((uint)(producerCount * msgsPerProducer)));

        // 阶段 2：模拟通信恢复，Host 周期性下发 S6,F23 分批回放（同时验证并发追加）
        while (mgr.IsSpoolActive)
        {
            if (mgr.UnloadState == SpoolUnloadState.NoSpoolOutput)
            {
                byte rsda = mgr.HandleRequestSpooledData(SpoolDataCommand.Transmit, _secsStack);
                Assert.That(rsda, Is.EqualTo(0));
            }
            await Task.Delay(5);
        }

        Assert.That(mgr.UnloadState, Is.EqualTo(SpoolUnloadState.SpoolInactive));
        Assert.That(_secsStack.SentPackets.Count, Is.EqualTo(producerCount * msgsPerProducer));
        Assert.That(mgr.SpoolCountActual, Is.EqualTo(0u));
    }

    #endregion
    #region 测试桩 (Test Doubles)
    private sealed class FakeSecsDriverStack : ISecsDriverStack
    {
        public ConcurrentQueue<SecsMessagePacket> SentPackets { get; } = new();
        public ConcurrentQueue<byte> AckCodesQueue { get; } = new();
        public TaskCompletionSource<bool>? BlockSendGate { get; set; }
        public int BlockAfterSentCount { get; set; } = 0;
        public int ThrowOnSendIndex { get; set; } = -1;
        private int _attemptCounter;
        public event Action<SecsMessagePacket>? OnPrimaryMessageReceived;
        public event Action<bool>? OnHsmsConnectionStateChanged;
        public Task EnableLinkAsync(CancellationToken ct)
        {
            OnHsmsConnectionStateChanged?.Invoke(true);
            return Task.CompletedTask;
        }
        public Task DisableAndFlushLinkAsync()
        {
            OnHsmsConnectionStateChanged?.Invoke(false);
            return Task.CompletedTask;
        }
        public Task SendPrimaryAsync(SecsMessagePacket message, CancellationToken ct)
        {
            SentPackets.Enqueue(message);
            return Task.CompletedTask;
        }
        public Task SendReplyAsync(SecsMessagePacket primaryMessage, SecsMessagePacket replyMessage, CancellationToken ct)
        {
            return Task.CompletedTask;
        }
        public async Task<SecsMessagePacket> SendPrimaryAndWaitReplyAsync(SecsMessagePacket packet, CancellationToken ct)
        {
            int index = Interlocked.Increment(ref _attemptCounter) - 1;
            if (BlockSendGate != null && index >= BlockAfterSentCount)
                await BlockSendGate.Task.WaitAsync(ct);
            if (index == ThrowOnSendIndex)
                throw new TimeoutException("Simulated T3 reply timeout.");
            SentPackets.Enqueue(packet);
            byte ack = AckCodesQueue.TryDequeue(out byte customAck) ? customAck : (byte)0;
            return new SecsMessagePacket
            {
                Stream = packet.Stream,
                Function = (byte)(packet.Function + 1),
                ReplyExpected = false,
                BodyItems = new Dictionary<string, object> { ["ACKC6"] = ack }
            };
        }
        public ValueTask DisposeAsync()
        {
            BlockSendGate?.TrySetCanceled();
            return ValueTask.CompletedTask;
        }
    }
    #endregion
}