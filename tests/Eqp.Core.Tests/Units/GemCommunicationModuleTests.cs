using Eqp.Core.Abstractions.Interfaces;
using Eqp.Core.Abstractions.Models;
using Eqp.Core.Engine.Bus;
using Eqp.Core.Engine.Capibilities.Communications;
using Eqp.Core.Engine.Capibilities.Spooling;
using Microsoft.Extensions.Options;
using Moq;
using Secs4Net;
using System.Net;
using System.Net.Sockets;

namespace Eqp.Core.Tests.Units;

[TestFixture]
public class GemCommunicationModuleTests
{
    private int _testPort;
    private string _tempDir = null!;

    private PriorityCentralMediator _eqpMediator = null!;
    private Mock<ISecsDriverStack> _mockSecsStack = null!;
    private SpoolingManager _spoolingManager = null!;
    private GemCommunicationModule _sut = null!;
    private CancellationTokenSource _testCts = null!;

    [SetUp]
    public void SetUp()
    {
        _testPort = GetAvailableTcpPort();
        _tempDir = Path.Combine(Path.GetTempPath(), $"EqpSpoolTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _testCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        _spoolingManager = new SpoolingManager(_tempDir, maxCapacity: 100, overwriteOnFull: true);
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
        _mockSecsStack = new Mock<ISecsDriverStack>();
        _eqpMediator = new PriorityCentralMediator();
        _eqpMediator.Start();

        var mockEcidMonitor = new Mock<IOptionsMonitor<GemEcidOptions>>();
        mockEcidMonitor.Setup(m => m.CurrentValue).Returns(new GemEcidOptions
        {
            DefaultCommState = 0,
            EstablishCommunicationsTimeoutMs = 1500
        });

        _sut = new GemCommunicationModule(
                 _eqpMediator,
                 _mockSecsStack.Object,
                 _spoolingManager,
                 mockEcidMonitor.Object);

        // 注册通信模块接收 S6F11 上报与 S6F23 补发控制指令
        _eqpMediator.Subscribe("GEM_SEND_S6F11_PACKET", _sut);
        _eqpMediator.Subscribe("S6F23_SPOOL_TRANSMIT_REQ", _sut);
        _eqpMediator.Start();
    }
    private static int GetAvailableTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    [TearDown]
    public async Task TearDown()
    {
        _testCts.Cancel();
        await _sut.DisableCommunicationsImmediatelyAsync();
        _sut.Dispose();
        await _eqpMediator.StopAsync();

        _testCts.Dispose();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    // =====================================================================
    // 1. 初始状态测试
    // =====================================================================
    [Test]
    public void Constructor_ShouldInitializeInDisabledState()
    {
        Assert.That(_sut.CurrentState, Is.EqualTo(CommunicationsState.DISABLED));
        Assert.That(_sut.Name, Is.EqualTo("GemCommunicationModule"));
    }

    // =====================================================================
    // 2. 使能通信测试 (DISABLED -> ENABLED -> NOT_COMMUNICATING)
    // =====================================================================
    [Test]
    public async Task EnableCommunicationsAsync_WhenDisabled_ShouldTransitionToNotCommunicating_AndEnableDriverLink()
    {
        // Arrange: 监控总线是否收到使能等待事件
        var waitingEventFired = new TaskCompletionSource<bool>();
        var mockSubscriber = new Mock<IModule>();
        mockSubscriber
            .Setup(m => m.Receive("GEM_COMMUNICATION_ENABLED_WAITING", It.IsAny<object>()))
            .Callback(() => waitingEventFired.TrySetResult(true));
        _eqpMediator.Subscribe("GEM_COMMUNICATION_ENABLED_WAITING", mockSubscriber.Object);

        // Act
        await _sut.EnableCommunicationsAsync();

        // Assert: 验证自动通过 InitialTransition 进入层2子状态 NOT_COMMUNICATING
        Assert.That(_sut.CurrentState, Is.EqualTo(CommunicationsState.NOT_COMMUNICATING));

        // 验证底层协议栈 EnableLinkAsync 被调用一次
        _mockSecsStack.Verify(s => s.EnableLinkAsync(It.IsAny<CancellationToken>()), Times.Once);

        // 验证内部总线已广播状态事件
        bool received = await waitingEventFired.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.That(received, Is.True);
    }

    [Test]
    public async Task EnableCommunicationsAsync_WhenAlreadyEnabled_ShouldBeIdempotent()
    {
        // Arrange: 先使能一次
        await _sut.EnableCommunicationsAsync();
        Assert.That(_sut.CurrentState, Is.EqualTo(CommunicationsState.NOT_COMMUNICATING));

        // Act: 重复调用 Enable
        await _sut.EnableCommunicationsAsync();

        // Assert: 底层驱动不应被重复启动
        _mockSecsStack.Verify(s => s.EnableLinkAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    // =====================================================================
    // 3. 禁用通信硬熔断测试 (ENABLED -> DISABLED)
    // =====================================================================
    [Test]
    public async Task DisableCommunicationsImmediatelyAsync_WhenEnabled_ShouldTransitionToDisabled_CancelToken_AndFlushDriver()
    {
        // Arrange: 捕获传入 EnableLinkAsync 的 CancellationToken，验证 Disable 时是否被立刻取消
        CancellationToken capturedToken = default;
        _mockSecsStack
            .Setup(s => s.EnableLinkAsync(It.IsAny<CancellationToken>()))
            .Callback<CancellationToken>(ct => capturedToken = ct)
            .Returns(Task.CompletedTask);

        var disabledEventFired = new TaskCompletionSource<bool>();
        var mockSubscriber = new Mock<IModule>();
        mockSubscriber
            .Setup(m => m.Receive("GEM_COMMUNICATION_DISABLED", It.IsAny<object>()))
            .Callback(() => disabledEventFired.TrySetResult(true));
        _eqpMediator.Subscribe("GEM_COMMUNICATION_DISABLED", mockSubscriber.Object);

        await _sut.EnableCommunicationsAsync();
        Assert.That(capturedToken.IsCancellationRequested, Is.False);

        // Act: 执行强制禁用
        await _sut.DisableCommunicationsImmediatelyAsync();

        // Assert
        Assert.That(_sut.CurrentState, Is.EqualTo(CommunicationsState.DISABLED));
        Assert.That(capturedToken.IsCancellationRequested, Is.True, "Active session CancellationToken must be cancelled immediately.");
        _mockSecsStack.Verify(s => s.DisableAndFlushLinkAsync(), Times.Once);

        bool received = await disabledEventFired.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.That(received, Is.True);
    }

    // =====================================================================
    // 4. 异常处理与安全回滚测试（例如端口被占用导致 EnableLinkAsync 抛出异常）
    // =====================================================================
    [Test]
    public async Task EnableCommunicationsAsync_WhenDriverThrowsException_ShouldRollbackToDisabledState()
    {
        // Arrange: 模拟底层 TCP 端口绑定失败抛出异常
        _mockSecsStack
            .Setup(s => s.EnableLinkAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Port 5000 is already in use."));

        // Act
        await _sut.EnableCommunicationsAsync();

        // Assert: 状态机必须安全回滚到 DISABLED，且调用了清理方法
        Assert.That(_sut.CurrentState, Is.EqualTo(CommunicationsState.DISABLED));
        _mockSecsStack.Verify(s => s.DisableAndFlushLinkAsync(), Times.Once);
    }

    // =====================================================================
    // 5. IModule.Receive 事件总线分发测试
    // =====================================================================
    [Test]
    public async Task Receive_ValidOperatorCommands_ShouldTriggerStateTransitions()
    {
        // Act 1: 模拟收到 UI 使能事件
        _sut.Receive("UI_OPERATOR_ENABLE_COMM", null!);
        await Task.Delay(50); // 等待内部异步状态切换完成
        Assert.That(_sut.CurrentState, Is.EqualTo(CommunicationsState.NOT_COMMUNICATING));

        // Act 2: 模拟收到 UI 禁用事件
        _sut.Receive("UI_OPERATOR_DISABLE_COMM", null!);
        await Task.Delay(50);
        Assert.That(_sut.CurrentState, Is.EqualTo(CommunicationsState.DISABLED));
    }

    [Test]
    public void Receive_UnknownEventName_ShouldThrowArgumentException()
    {
        Assert.Throws<ArgumentException>(() => _sut.Receive("UNKNOWN_INVALID_EVENT", null!));
    }
}

