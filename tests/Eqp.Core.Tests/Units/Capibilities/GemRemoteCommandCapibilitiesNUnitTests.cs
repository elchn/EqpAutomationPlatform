using System;
using System.Collections.Generic;
using System.Text;
using Eqp.Core.Abstractions.RemoteControl;
using Eqp.Core.Engine.Capibilities.RemoteCommand;
using NUnit.Framework;
using System.Collections.Concurrent;

namespace Eqp.Core.Tests.Units.Capibilities;


[TestFixture]
public class GemRemoteCommandNUnitTests
{
    private FakeControlStateProvider _controlState = null!;
    private GemRemoteCommandEngine _sut = null!;

    [SetUp]
    public void SetUp()
    {
        _controlState = new FakeControlStateProvider
        {
            CurrentControlState = GemControlState.OnlineRemote
        };
        _sut = new GemRemoteCommandEngine(_controlState);
    }

    // =========================================================================
    // 一、 指令注册与字典检索 (RegisterCommand & RCMD Lookup)
    // =========================================================================

    [Test]
    public void RC01_RegisterCommand_RejectsEmptyOrDuplicateRcmd()
    {
        // 1. 空字符串或空白字符必须抛出 ArgumentException
        Assert.Throws<ArgumentException>(() => _sut.RegisterCommand(
            new RemoteCommandDefinition("", Array.Empty<CommandParameterSpec>(), _ => 0)));

        Assert.Throws<ArgumentException>(() => _sut.RegisterCommand(
            new RemoteCommandDefinition("   ", Array.Empty<CommandParameterSpec>(), _ => 0)));

        // 2. 合法注册后，重复注册相同 RCMD 必须抛出 InvalidOperationException
        _sut.RegisterCommand(new RemoteCommandDefinition("START", Array.Empty<CommandParameterSpec>(), _ => 0));

        Assert.Throws<InvalidOperationException>(() => _sut.RegisterCommand(
            new RemoteCommandDefinition("START", Array.Empty<CommandParameterSpec>(), _ => 4)));

        // 3. 大小写敏感（Ordinal）："start" 与 "START" 视为不同指令可正常注册
        Assert.DoesNotThrow(() => _sut.RegisterCommand(
            new RemoteCommandDefinition("start", Array.Empty<CommandParameterSpec>(), _ => 0)));
    }

    [Test]
    public void RC02_ExecuteHostCommand_ReturnsHcack1_WhenRcmdDoesNotExist()
    {
        _sut.RegisterCommand(new RemoteCommandDefinition("START", Array.Empty<CommandParameterSpec>(), _ => 0));

        var response = _sut.ExecuteHostCommand(new HostCommandRequest(
            Rcmd: "UNKNOWN_CMD",
            Parameters: new Dictionary<string, object> { ["LOT_ID"] = "LOT_001" }));

        Assert.That(response.Hcack, Is.EqualTo((byte)1));
        Assert.That(response.InvalidParameters, Is.Empty);
    }

    // =========================================================================
    // 二、 控制状态门控拦截 (Offline / OnlineLocal vs OnlineRemote)
    // =========================================================================

    [TestCase(GemControlState.Offline)]
    [TestCase(GemControlState.OnlineLocal)]
    public void RC03_ExecuteHostCommand_ReturnsHcack2AndBlocksHandler_WhenOfflineOrOnlineLocal(GemControlState nonRemoteState)
    {
        int handlerExecutionCount = 0;
        _sut.RegisterCommand(new RemoteCommandDefinition(
            Rcmd: "START",
            Parameters: new[] { new CommandParameterSpec("LOT_ID", typeof(string), IsRequired: true) },
            Handler: _ =>
            {
                Interlocked.Increment(ref handlerExecutionCount);
                return 0;
            }));

        _controlState.CurrentControlState = nonRemoteState;

        var response = _sut.ExecuteHostCommand(new HostCommandRequest(
            Rcmd: "START",
            Parameters: new Dictionary<string, object> { ["LOT_ID"] = "LOT_001" }));

        // E30 §4.4.1: 非 ONLINE_REMOTE 状态下必须返回 HCACK = 2 且 Handler 绝对不被执行
        Assert.That(response.Hcack, Is.EqualTo((byte)2));
        Assert.That(response.InvalidParameters, Is.Empty);
        Assert.That(handlerExecutionCount, Is.EqualTo(0));
    }

    // =========================================================================
    // 三、 两阶段参数全量预检与原子性 (CPACK 1 / 2 / 3 & Atomicity)
    // =========================================================================

    [Test]
    public void RC04_ParameterValidation_ReturnsCpack1_ForUnknownOrMissingRequiredParameters()
    {
        bool handlerCalled = false;
        _sut.RegisterCommand(new RemoteCommandDefinition(
            Rcmd: "PP-SELECT",
            Parameters: new[]
            {
                new CommandParameterSpec("PPID", typeof(string), IsRequired: true),
                new CommandParameterSpec("LOT_ID", typeof(string), IsRequired: false)
            },
            Handler: _ =>
            {
                handlerCalled = true;
                return 0;
            }));

        // 漏传必填参数 "PPID"，并多传未定义参数 "EXTRA_PARAM"
        var response = _sut.ExecuteHostCommand(new HostCommandRequest(
            Rcmd: "PP-SELECT",
            Parameters: new Dictionary<string, object> { ["EXTRA_PARAM"] = 123 }));

        Assert.That(handlerCalled, Is.False);
        Assert.That(response.Hcack, Is.EqualTo((byte)3));
        Assert.That(response.InvalidParameters, Is.EquivalentTo(new[]
        {
            new InvalidParameterAck("EXTRA_PARAM", Cpack: 1),
            new InvalidParameterAck("PPID", Cpack: 1)
        }));
    }

    [Test]
    public void RC05_ParameterValidation_ReturnsCpack3_WhenParameterTypeMismatches()
    {
        bool validatorCalled = false;
        _sut.RegisterCommand(new RemoteCommandDefinition(
            Rcmd: "SET_TEMP",
            Parameters: new[]
            {
                new CommandParameterSpec("TARGET_TEMP", typeof(double), IsRequired: true, v =>
                {
                    validatorCalled = true;
                    return (double)v is >= 20.0 and <= 150.0;
                }),
                new CommandParameterSpec("CYCLE_COUNT", typeof(uint), IsRequired: true)
            },
            Handler: _ => 0));

        // 传入错误数据类型：string 而非 double，int 而非 uint
        var response = _sut.ExecuteHostCommand(new HostCommandRequest(
            Rcmd: "SET_TEMP",
            Parameters: new Dictionary<string, object>
            {
                ["TARGET_TEMP"] = "85.5",
                ["CYCLE_COUNT"] = -5
            }));

        Assert.That(validatorCalled, Is.False, "类型不匹配时不应进入 CustomValidator，避免强转异常");
        Assert.That(response.Hcack, Is.EqualTo((byte)3));
        Assert.That(response.InvalidParameters, Is.EquivalentTo(new[]
        {
            new InvalidParameterAck("TARGET_TEMP", Cpack: 3),
            new InvalidParameterAck("CYCLE_COUNT", Cpack: 3)
        }));
    }

    [Test]
    public void RC06_ParameterValidation_ReturnsCpack2_WhenValueFailsCustomValidator()
    {
        _sut.RegisterCommand(new RemoteCommandDefinition(
            Rcmd: "START",
            Parameters: new[]
            {
                new CommandParameterSpec("WAFER_COUNT", typeof(uint), IsRequired: true, v => (uint)v is >= 1 and <= 25),
                new CommandParameterSpec("MODE", typeof(string), IsRequired: true, v => (string)v is "AUTO" or "MANUAL")
            },
            Handler: _ => 0));

        var response = _sut.ExecuteHostCommand(new HostCommandRequest(
            Rcmd: "START",
            Parameters: new Dictionary<string, object>
            {
                ["WAFER_COUNT"] = 30u,   // 越界 -> CPACK = 2
                ["MODE"] = "DEBUG"       // 非法枚举值 -> CPACK = 2
            }));

        Assert.That(response.Hcack, Is.EqualTo((byte)3));
        Assert.That(response.InvalidParameters, Is.EquivalentTo(new[]
        {
            new InvalidParameterAck("WAFER_COUNT", Cpack: 2),
            new InvalidParameterAck("MODE", Cpack: 2)
        }));
    }

    [Test]
    public void RC07_TwoPhaseValidation_CollectsAllMixedErrorsAtomically_WithoutExecutingHandler()
    {
        bool handlerExecuted = false;
        _sut.RegisterCommand(new RemoteCommandDefinition(
            Rcmd: "COMPLEX_CMD",
            Parameters: new[]
            {
                new CommandParameterSpec("REQ_ID", typeof(string), IsRequired: true),
                new CommandParameterSpec("VOLTAGE", typeof(double), IsRequired: true),
                new CommandParameterSpec("SLOT", typeof(uint), IsRequired: true, v => (uint)v is >= 1 and <= 25)
            },
            Handler: _ =>
            {
                handlerExecuted = true;
                return 0;
            }));

        // 单次请求同时混合 4 种错误：
        // 1. 未知参数 "UNKNOWN_ARG" -> CPACK = 1
        // 2. 类型错误 "VOLTAGE" = "HIGH" -> CPACK = 3
        // 3. 越界值 "SLOT" = 99u -> CPACK = 2
        // 4. 缺失必填参数 "REQ_ID" -> CPACK = 1
        var response = _sut.ExecuteHostCommand(new HostCommandRequest(
            Rcmd: "COMPLEX_CMD",
            Parameters: new Dictionary<string, object>
            {
                ["UNKNOWN_ARG"] = 1,
                ["VOLTAGE"] = "HIGH",
                ["SLOT"] = 99u
            }));

        Assert.That(handlerExecuted, Is.False);
        Assert.That(response.Hcack, Is.EqualTo((byte)3));
        Assert.That(response.InvalidParameters.Count, Is.EqualTo(4));
        Assert.That(response.InvalidParameters, Is.EquivalentTo(new[]
        {
            new InvalidParameterAck("UNKNOWN_ARG", Cpack: 1),
            new InvalidParameterAck("VOLTAGE", Cpack: 3),
            new InvalidParameterAck("SLOT", Cpack: 2),
            new InvalidParameterAck("REQ_ID", Cpack: 1)
        }));
    }

    [Test]
    public void RC08_ParameterValidation_AllowsOmittedOptionalParameters()
    {
        IReadOnlyDictionary<string, object>? capturedParams = null;
        _sut.RegisterCommand(new RemoteCommandDefinition(
            Rcmd: "START",
            Parameters: new[]
            {
                new CommandParameterSpec("LOT_ID", typeof(string), IsRequired: true),
                new CommandParameterSpec("PRIORITY", typeof(uint), IsRequired: false, v => (uint)v <= 10)
            },
            Handler: p =>
            {
                capturedParams = p;
                return 4;
            }));

        // 仅传入必填参数 LOT_ID，省略可选参数 PRIORITY
        var response = _sut.ExecuteHostCommand(new HostCommandRequest(
            Rcmd: "START",
Parameters: new Dictionary<string, object> { ["LOT_ID"] = "LOT_2026_A" }));
        Assert.That(response.Hcack, Is.EqualTo((byte)4));
        Assert.That(response.InvalidParameters, Is.Empty);
        Assert.That(capturedParams, Is.Not.Null);
        Assert.That(capturedParams!["LOT_ID"], Is.EqualTo("LOT_2026_A"));
    }
    // =========================================================================
    // 四、 合法指令分发与 HCACK 结果透传 (Sync / Async / Rejected)
    // =========================================================================
    [TestCase((byte)0, TestName = "RC09a_PropagatesHcack0_SyncPerformed")]
    [TestCase((byte)2, TestName = "RC09b_PropagatesHcack2_CannotPerformNowByInterlock")]
    [TestCase((byte)4, TestName = "RC09c_PropagatesHcack4_AsyncWillPerformLater")]
    [TestCase((byte)5, TestName = "RC09d_PropagatesHcack5_AlreadyInDesiredCondition")]
    public void RC09_ExecuteHostCommand_PassesValidatedParametersAndPropagatesHcackCodes(byte expectedHcack)
    {
        IReadOnlyDictionary<string, object>? received = null;
        _sut.RegisterCommand(new RemoteCommandDefinition(
        Rcmd: "PROCESS_CTRL",
        Parameters: new[] { new CommandParameterSpec("ACTION", typeof(string), IsRequired: true) },
        Handler: p =>
        {
            received = p;
            return expectedHcack;
        }));
        var inputParams = new Dictionary<string, object> { ["ACTION"] = "START" };
        var response = _sut.ExecuteHostCommand(new HostCommandRequest("PROCESS_CTRL", inputParams));
        Assert.That(response.Hcack, Is.EqualTo(expectedHcack));
        Assert.That(response.InvalidParameters, Is.Empty);
        Assert.That(received, Is.SameAs(inputParams));
    }
    [Test]
    public void RC10_ExecuteHostCommand_SucceedsWithEmptyParameterSpec_WhenNoParamsRequired()
    {
        int pauseCount = 0;
        _sut.RegisterCommand(new RemoteCommandDefinition(
        Rcmd: "PAUSE",
        Parameters: Array.Empty<CommandParameterSpec>(),
        Handler: _ =>
        {
            pauseCount++;
            return 0;
        }));
        // 1. 传入空参数字典 -> 正常执行
        var okResponse = _sut.ExecuteHostCommand(new HostCommandRequest("PAUSE", new Dictionary<string, object>()));
        Assert.That(okResponse.Hcack, Is.EqualTo((byte)0));
        Assert.That(pauseCount, Is.EqualTo(1));
        // 2. 无参指令收到多余参数 -> 拒绝执行并返回 HCACK = 3, CPACK = 1
        var badResponse = _sut.ExecuteHostCommand(new HostCommandRequest(
        "PAUSE",
        new Dictionary<string, object> { ["UNEXPECTED"] = true }));
        Assert.That(badResponse.Hcack, Is.EqualTo((byte)3));
        Assert.That(badResponse.InvalidParameters, Is.EqualTo(new[] { new InvalidParameterAck("UNEXPECTED", Cpack: 1) }));
        Assert.That(pauseCount, Is.EqualTo(1));
    }
    // =========================================================================
    // 五、 多线程并发安全 (Concurrency)
    // =========================================================================
    [Test]
    public async Task RC11_Concurrency_ParallelCommandExecutions_AreThreadSafe()
    {
        for (int i = 0; i < 10; i++)
        {
            int cmdIndex = i;
            _sut.RegisterCommand(new RemoteCommandDefinition(
                Rcmd: $"CMD_{cmdIndex}", 
                Parameters: new[]
                {
                new CommandParameterSpec("VAL", typeof(uint), IsRequired: true, v => (uint)v <= 100)
                },
                Handler: _ => 0));
        }

        var results = new ConcurrentBag<byte>();

        // 并发发起 60 个请求：20 个合法(HCACK=0)，20 个越界(HCACK=3)，20 个未知指令(HCACK=1)
        var tasks = Enumerable.Range(0, 60).Select(i => Task.Run(() =>
        {
            HostCommandRequest req = (i % 3) switch
            {
                0 => new HostCommandRequest($"CMD_{i % 10}", new Dictionary<string, object> { ["VAL"] = 50u }),  // 合法 uint 值 (<= 100)
                1 => new HostCommandRequest($"CMD_{i % 10}", new Dictionary<string, object> { ["VAL"] = 999u }), // 越界 uint 值 (> 100)
                _ => new HostCommandRequest("NON_EXISTENT", new Dictionary<string, object>())
            };

            var ack = _sut.ExecuteHostCommand(req);
            results.Add(ack.Hcack);
        })).ToArray();

        await Task.WhenAll(tasks);

        Assert.That(results.Count, Is.EqualTo(60));
        Assert.That(results.Count(c => c == 0), Is.EqualTo(20));
        Assert.That(results.Count(c => c == 3), Is.EqualTo(20));
        Assert.That(results.Count(c => c == 1), Is.EqualTo(20));
    }

    // =========================================================================
    // 测试桩 (Test Double)
    // =========================================================================
    private sealed class FakeControlStateProvider : IControlStateProvider
    {
        public GemControlState CurrentControlState { get; set; } = GemControlState.OnlineRemote;
    }
}