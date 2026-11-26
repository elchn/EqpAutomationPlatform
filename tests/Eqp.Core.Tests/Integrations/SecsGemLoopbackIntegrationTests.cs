
using Eqp.Core.Abstractions.Commands;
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
public class SecsGemLoopbackIntegrationTests
{
    private int _testPort;
    private string _tempDir = null!;

    // 被测设备端 (Equipment - Passive Mode) 组件
    private PriorityCentralMediator _eqpMediator = null!;
    private Secs4NetDriverAdapter _eqpDriver = null!;
    private SpoolingManager _spoolingManager = null!;
    private GemCommunicationModule _eqpCommModule = null!;
    private Mock<IModule> _mockEcidHandler = null!;

    // 模拟工厂 Host 端 (Host - Active Mode) 组件
    private HsmsConnection _hostHsms = null!;
    private SecsGem _hostSecsGem = null!;
    private CancellationTokenSource _testCts = null!;

    [SetUp]
    public void SetUp()
    {
        _testPort = GetAvailableTcpPort();
        _tempDir = Path.Combine(Path.GetTempPath(), $"EqpLoopbackTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _testCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        // 1. 初始化被测设备端 (Passive 监听本地端口)
        var eqpOptions = new SecsGemOptions
        {
            DeviceId = 0,
            IsActive = false, // Passive
            IpAddress = "127.0.0.1",
            Port = _testPort,
            T3 = 5000,
            T5 = 1000,
            T6 = 5000,
            T7 = 5000,
            T8 = 5000
        };

        _eqpMediator = new PriorityCentralMediator();
        _eqpDriver = new Secs4NetDriverAdapter(eqpOptions);
        _spoolingManager = new SpoolingManager(_tempDir);
        _spoolingManager = new SpoolingManager(_tempDir);

        var mockEcidMonitor = new Mock<IOptionsMonitor<GemEcidOptions>>();
        mockEcidMonitor.Setup(m => m.CurrentValue).Returns(new GemEcidOptions
        {
            DefaultCommState = 0,
            EstablishCommunicationsTimeoutMs = 2000
        });

        _eqpCommModule = new GemCommunicationModule(
            _eqpMediator,
            _eqpDriver,
            _spoolingManager,
            mockEcidMonitor.Object);

        // 模拟业务层 ECID 服务接收 S2F15 请求并回复 S2F16 ACK
        _mockEcidHandler = new Mock<IModule>();
        _mockEcidHandler
            .Setup(m => m.Receive("S2F15_HOST_WRITE_REQ", It.IsAny<object>()))
            .Callback<string, object>((_, payload) =>
            {
                if (payload is HostEcidWriteRequest req)
                {
                    // 模拟校验通过，发布 S2F15_WRITE_ACK (EAC = 0 Accepted)
                    _eqpMediator.Publish(
                        "S2F15_WRITE_ACK",
                        new GemWriteAckPayload
                        {
                            Vid = (uint)req.Ecid,
                            Success = true,
                            EacCode = 0,
                            CorrelationId = req.CorrelationId
                        },
                        _mockEcidHandler.Object);
                }
            });

        // 注册总线订阅
        _eqpMediator.Subscribe("S2F15_HOST_WRITE_REQ", _mockEcidHandler.Object);
        _eqpMediator.Subscribe("S2F15_WRITE_ACK", _eqpCommModule);
        _eqpMediator.Start();

        // 2. 初始化模拟 Host 端 (Active 主动连接本地端口)
        var hostOptions = Options.Create(new SecsGemOptions
        {
            DeviceId = 0,
            IsActive = true, // Active
            IpAddress = "127.0.0.1",
            Port = _testPort,
            T3 = 5000,
            T5 = 500, // 快速重连
            T6 = 5000,
            T7 = 5000,
            T8 = 5000
        });

        var hostLogger = new ConsoleSecsLogger();
        _hostHsms = new HsmsConnection(hostOptions, hostLogger);
        _hostSecsGem = new SecsGem(hostOptions, _hostHsms, hostLogger);
    }

    [TearDown]
    public async Task TearDown()
    {
        _testCts?.Cancel();
        _hostSecsGem?.Dispose();
        if (_hostHsms != null) await _hostHsms.DisposeAsync();

        if (_eqpCommModule != null)
        {
            await _eqpCommModule.DisableCommunicationsImmediatelyAsync();
            _eqpCommModule.Dispose();
        }
        if (_eqpDriver != null) await _eqpDriver.DisposeAsync();
        if (_eqpMediator != null) await _eqpMediator.StopAsync();

        _testCts?.Dispose();
        if (!string.IsNullOrEmpty(_tempDir) && Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Test]
    public async Task EndToEnd_Loopback_HandshakeAndS2F15Write_ShouldSucceed()
    {
        // =================================================================
        // 阶段 1：启动设备端 Enable -> 进入 NOT_COMMUNICATING 等待连接
        // =================================================================
        await _eqpCommModule.EnableCommunicationsAsync();
        Assert.That(_eqpCommModule.CurrentState, Is.EqualTo(CommunicationsState.NOT_COMMUNICATING));

        // =================================================================
        // 阶段 2：启动 Host Active 连接 -> TCP Select 握手 -> Host 发送 S1,F13
        // =================================================================
        var hostSelectedTcs = new TaskCompletionSource<bool>();
        _hostHsms.ConnectionChanged += (_, state) =>
        {
            if (state == ConnectionState.Selected) hostSelectedTcs.TrySetResult(true);
        };

        _hostHsms.Start(_testCts.Token);
        bool isSelected = await hostSelectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(isSelected, Is.True, "Host and Equipment should complete HSMS Select handshake.");

        // Host 主动发送 S1,F13 (Establish Communications Request)
        using var s1f13 = new SecsMessage(1, 13, replyExpected: true)
        {
            SecsItem = L(A("HOST_MES"), A("2.0.0"))
        };
        using var s1f14 = await _hostSecsGem.SendAsync(s1f13, _testCts.Token);

        // 验证 Host 收到 S1,F14 且 COMMACK == 0
        Assert.That(s1f14.S, Is.EqualTo(1));
        Assert.That(s1f14.F, Is.EqualTo(14));
        Assert.That(s1f14.SecsItem![0].FirstValue<byte>(), Is.EqualTo(0), "COMMACK should be 0 (Accepted).");

        // 验证设备端主状态机已成功跃迁至 COMMUNICATING
        await WaitUntilAsync(() => _eqpCommModule.CurrentState == CommunicationsState.COMMUNICATING, TimeSpan.FromSeconds(3));
        Assert.That(_eqpCommModule.CurrentState, Is.EqualTo(CommunicationsState.COMMUNICATING));

        // =================================================================
        // 阶段 3：在 COMMUNICATING 状态下，Host 下发 S2,F15 修改 ECID = 101
        // =================================================================
        HostEcidWriteRequest? capturedWriteReq = null;
        _mockEcidHandler
            .Setup(m => m.Receive("S2F15_HOST_WRITE_REQ", It.IsAny<object>()))
            .Callback<string, object>((_, payload) =>
            {
                capturedWriteReq = (HostEcidWriteRequest)payload;
                _eqpMediator.Publish(
                    "S2F15_WRITE_ACK",
                     new GemWriteAckPayload
                     {
                         Vid = (uint)capturedWriteReq.Ecid,
                         Success = true,
                         EacCode = 0,
                         CorrelationId = capturedWriteReq.CorrelationId
                     },
                    _mockEcidHandler.Object);
            });

        using var s2f15 = new SecsMessage(2, 15, replyExpected: true)
        {
            SecsItem = L(
                L(U4(101), F8(42.5)) // 修改 ECID 101 为 42.5
            )
        };
        using var s2f16 = await _hostSecsGem.SendAsync(s2f15, _testCts.Token);

        // 验证 Host 收到 S2,F16 且 EAC == 0 (Accepted)
        Assert.That(s2f16.S, Is.EqualTo(2));
        Assert.That(s2f16.F, Is.EqualTo(16));
        Assert.That(s2f16.SecsItem!.FirstValue<byte>(), Is.EqualTo(0), "EAC should be 0 (Accepted).");

        // 验证设备端领域模型收到了精准解包后的参数值
        Assert.That(capturedWriteReq, Is.Not.Null);
        Assert.That(capturedWriteReq!.Ecid, Is.EqualTo(101));
        Assert.That(capturedWriteReq.NewValue, Is.EqualTo(42.5).Within(0.001));
    }

    // =====================================================================
    // 辅助方法：自动获取本机空闲 TCP 端口（防止 CI 并发测试端口冲突）
    // =====================================================================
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
            await Task.Delay(20);
        }
    }
}
