
using Eqp.Core.Abstractions.Interfaces;
using Eqp.Core.Abstractions.Models;
using Eqp.Core.Engine.Bus;
using Eqp.Core.Engine.Capibilities.Communications;
using Eqp.Core.Engine.Capibilities.Spooling;
using global::Eqp.Drivers.Secs4Net;
using Microsoft.Extensions.Options;
using Moq;
using Secs4Net;
using System.Net;
using System.Net.Sockets;
using static Secs4Net.Item;

namespace Eqp.Core.Tests.Integration;

[TestFixture]
public class SpoolingLoopbackIntegrationTests
{
    private int _testPort;
    private string _tempDir = null!;

    private PriorityCentralMediator _eqpMediator = null!;
    private Secs4NetDriverAdapter _eqpDriver = null!;
    private SpoolingManager _spoolingManager = null!;
    private GemCommunicationModule _eqpCommModule = null!;
    private CancellationTokenSource _testCts = null!;

    [SetUp]
    public void SetUp()
    {
        _testPort = GetAvailableTcpPort();
        _tempDir = Path.Combine(Path.GetTempPath(), $"EqpSpoolTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _testCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var eqpOptions = new SecsGemOptions
        {
            DeviceId = 0,
            IsActive = false, // 设备端作为 Passive
            IpAddress = "127.0.0.1",
            Port = _testPort,
            T3 = 5000,
            T5 = 500,
            T6 = 5000,
            T7 = 5000,
            T8 = 5000
        };

        _eqpMediator = new PriorityCentralMediator();
        _eqpDriver = new Secs4NetDriverAdapter(eqpOptions);
        _spoolingManager = new SpoolingManager(_tempDir, maxCapacity: 100, overwriteOnFull: true);

        var mockEcidMonitor = new Mock<IOptionsMonitor<GemEcidOptions>>();
        mockEcidMonitor.Setup(m => m.CurrentValue).Returns(new GemEcidOptions
        {
            DefaultCommState = 0,
            EstablishCommunicationsTimeoutMs = 1500
        });

        _eqpCommModule = new GemCommunicationModule(
            _eqpMediator,
            _eqpDriver,
            _spoolingManager,
            mockEcidMonitor.Object);

        // 注册通信模块接收 S6F11 上报与 S6F23 补发控制指令
        _eqpMediator.Subscribe("GEM_SEND_S6F11_PACKET", _eqpCommModule);
        _eqpMediator.Subscribe("S6F23_SPOOL_TRANSMIT_REQ", _eqpCommModule);
        _eqpMediator.Start();
    }

    [TearDown]
    public async Task TearDown()
    {
        _testCts.Cancel();
        await _eqpCommModule.DisableCommunicationsImmediatelyAsync();
        _eqpCommModule.Dispose();
        await _eqpDriver.DisposeAsync();
        await _eqpMediator.StopAsync();

        _testCts.Dispose();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Test]
    public async Task Disconnect_ShouldSpoolS6F11ToDisk_AndTransmitInFifoOrderOnReconnect()
    {
        // =================================================================
        // 阶段 1：初始建连 -> 进入 COMMUNICATING
        // =================================================================
        await _eqpCommModule.EnableCommunicationsAsync();

        var (hostHsms1, hostGem1) = await StartAndHandshakeHostAsync(_testPort, _testCts.Token);
        await WaitUntilAsync(() => _eqpCommModule.CurrentState == CommunicationsState.COMMUNICATING, TimeSpan.FromSeconds(3));
        Assert.That(_eqpCommModule.CurrentState, Is.EqualTo(CommunicationsState.COMMUNICATING));
        Assert.That(_spoolingManager.CurrentState, Is.EqualTo(SpoolState.SpoolInactive));

        // =================================================================
        // 阶段 2：模拟工厂网络意外断开 -> 设备跌回 NOT_COMMUNICATING 并激活 Spooling
        // =================================================================
        hostGem1.Dispose();
        await hostHsms1.DisposeAsync();

        // 等待设备端检测到 TCP 断开并退回 NOT_COMMUNICATING
        await WaitUntilAsync(() => _eqpCommModule.CurrentState == CommunicationsState.NOT_COMMUNICATING, TimeSpan.FromSeconds(3));
        Assert.That(_eqpCommModule.CurrentState, Is.EqualTo(CommunicationsState.NOT_COMMUNICATING));
        Assert.That(_spoolingManager.CurrentState, Is.EqualTo(SpoolState.SpoolNotFull));

        // 断网期间，业务层连续产出 3 条关键晶圆加工事件报告 (CEID = 1001, 1002, 1003)
        uint[] expectedCeids = { 1001, 1002, 1003 };
        var mockProcessModule = new Mock<IModule>().Object;
        foreach (uint ceid in expectedCeids)
        {
            var s6f11Packet = new SecsMessagePacket
            {
                Stream = 6,
                Function = 11,
                ReplyExpected = true,
                BodyItems = new Dictionary<string, object>
                {
                    ["CEID"] = ceid,
                    ["REPORTS"] = new Dictionary<int, object> { [1] = $"WAFER_{ceid}" }
                }
            };
            _eqpMediator.Publish("GEM_SEND_S6F11_PACKET", s6f11Packet, mockProcessModule);
        }

        // 验证 3 条报文均已安全落盘写入 eqp_spool_buffer.jsonl
        string spoolFile = Path.Combine(_tempDir, "eqp_spool_buffer.jsonl");
        await WaitUntilAsync(() => File.Exists(spoolFile) && File.ReadAllLines(spoolFile).Length == 3, TimeSpan.FromSeconds(3));
        Assert.That(File.ReadAllLines(spoolFile).Length, Is.EqualTo(3), "All 3 offline S6F11 messages must be persisted to disk.");

        // =================================================================
        // 阶段 3：网络恢复重连 -> Host 发送 S6,F23 (RSDC=0) -> 顺序接收全部补发
        // =================================================================
        var receivedCeids = new List<uint>();
        var allThreeReceivedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var (hostHsms2, hostGem2) = await StartAndHandshakeHostAsync(_testPort, _testCts.Token);
        try
        {
            await WaitUntilAsync(() => _eqpCommModule.CurrentState == CommunicationsState.COMMUNICATING, TimeSpan.FromSeconds(3));

            // 启动 Host 后台监听，接收设备补发过来的 S6,F11 并回复 S6,F12 (ACKC6 = 0)
            using var hostReceiveCts = CancellationTokenSource.CreateLinkedTokenSource(_testCts.Token);
            var hostListenTask = Task.Run(async () =>
            {
                await foreach (var wrapper in hostGem2.GetPrimaryMessageAsync(hostReceiveCts.Token))
                {
                    using (wrapper.PrimaryMessage)
                    {
                        if (wrapper.PrimaryMessage.S == 6 && wrapper.PrimaryMessage.F == 11)
                        {
                            // 提取 S6F11 结构 L,3 { U4 DATAID, U4 CEID, L Reports } 中的 CEID
                            uint ceid = wrapper.PrimaryMessage.SecsItem!.Items[1].FirstValue<uint>();
                            receivedCeids.Add(ceid);

                            // 回复 S6,F12 (ACKC6 = 0 Accepted)
                            using var s6f12 = new SecsMessage(6, 12, replyExpected: false) { SecsItem = B(0) };
                            await wrapper.TryReplyAsync(s6f12, hostReceiveCts.Token);

                            if (receivedCeids.Count == 3)
                            {
                                allThreeReceivedTcs.TrySetResult();
                            }
                        }
                    }
                }
            }, hostReceiveCts.Token);

            // Host 发送 S6,F23 (RSDC = 0: Transmit Spool)
            using var s6f23 = new SecsMessage(6, 23, replyExpected: true) { SecsItem = U1(0) };
            using var s6f24 = await hostGem2.SendAsync(s6f23, _testCts.Token);

            Assert.That(s6f24.S, Is.EqualTo(6));
            Assert.That(s6f24.F, Is.EqualTo(24));
            Assert.That(s6f24.SecsItem!.FirstValue<byte>(), Is.EqualTo(0), "RSDA should be 0 (Acknowledge).");

            // 等待 Host 收齐全部 3 条补发报文
            await allThreeReceivedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));


            // 严格断言：顺序必须 100% 为 FIFO (1001 -> 1002 -> 1003)
            Assert.That(receivedCeids, Is.EqualTo(expectedCeids));

            // 验证设备端本地缓存已清空，且状态机恢复为 SpoolInactive
            await WaitUntilAsync(() => _spoolingManager.CurrentState == SpoolState.SpoolInactive, TimeSpan.FromSeconds(3));
            Assert.That(_spoolingManager.CurrentState, Is.EqualTo(SpoolState.SpoolInactive));
            Assert.That(File.Exists(spoolFile), Is.False, "Spool file on disk should be deleted after complete drain.");

            hostReceiveCts.Cancel();
        }
        finally
        {
            hostGem2.Dispose();
            await hostHsms2.DisposeAsync();
        }
    }

    // =====================================================================
    // 辅助方法：启动模拟 Host 并完成 Select + S1F13/S1F14 建连握手
    // =====================================================================
    private static async Task<(HsmsConnection, SecsGem)> StartAndHandshakeHostAsync(int port, CancellationToken ct)
    {
        var hostOptions = Options.Create(new SecsGemOptions
        {
            DeviceId = 0,
            IsActive = true,
            IpAddress = "127.0.0.1",
            Port = port,
            T3 = 5000,
            T5 = 300,
            T6 = 5000,
            T7 = 5000,
            T8 = 5000
        });
        var logger = new ConsoleSecsLogger();
        var hsms = new HsmsConnection(hostOptions, logger);
        var gem = new SecsGem(hostOptions, hsms, logger);
        var selectedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hsms.ConnectionChanged += (_, state) =>
        {
            if (state == ConnectionState.Selected) selectedTcs.TrySetResult();
        };

        hsms.Start(ct);
        await selectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var s1f13 = new SecsMessage(1, 13, replyExpected: true)
        {
            SecsItem = L(A("HOST_MES"), A("2.0.0"))
        };
        using var s1f14 = await gem.SendAsync(s1f13, ct);
        Assert.That(s1f14.SecsItem![0].FirstValue<byte>(), Is.EqualTo(0));

        return (hsms, gem);
    }
    private static int GetAvailableTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(25);
        }
    }
}
