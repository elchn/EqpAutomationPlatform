using Eqp.Core.Engine.StateMachine;
using System.Collections.Concurrent;

namespace Eqp.Core.Tests.Units.Components;

[TestFixture]
public class CompositeStateMachineNUnitTests
{
    private RootProcessMachine _root = null!;
    private ProbeStageSubMachine _level2Probe = null!;
    private MercuryContactSubMachine _level3Contact = null!;
    private ConcurrentQueue<string> _pathHistory = null!;

    [SetUp]
    public void SetUp()
    {
        _pathHistory = new ConcurrentQueue<string>();

        // 1. 实例化 3 个独立层级的状态机
        _level3Contact = new MercuryContactSubMachine();
        _level2Probe = new ProbeStageSubMachine();
        _root = new RootProcessMachine();

        // 2. 流式组装为 3 层嵌套复合状态机：
        // Root (EXECUTING) -> ProbeStage (PROBING) -> MercuryContact (CAPACITANCE_SAMPLING)
        _level2Probe.AttachSubMachine(ProbeState.PROBING, _level3Contact);
        _root.AttachSubMachine(RootState.EXECUTING, _level2Probe);

        // 3. 监听顶层冒泡路径变更事件
        _root.StatePathChanged += path => _pathHistory.Enqueue(path);
    }

    // =========================================================================
    // CSM-01: 基础合法与非法触发隔离
    // =========================================================================
    [Test]
    public void CSM01_BasicTransition_ValidAndInvalidTriggers_BehavesCorrectly()
    {
        Assert.That(_root.CurrentState, Is.EqualTo(RootState.IDLE));
        Assert.That(_root.GetFullStatePath(), Is.EqualTo("IDLE"));

        // IDLE 下不允许直接 PAUSE 或 RESUME
        Assert.That(_root.Fire(RootTrigger.PAUSE), Is.False);
        Assert.That(_root.Fire(RootTrigger.RESUME), Is.False);
        Assert.That(_root.CurrentState, Is.EqualTo(RootState.IDLE));

        // 合法触发 START -> 进入 SETUP
        Assert.That(_root.Fire(RootTrigger.START), Is.True);
        Assert.That(_root.CurrentState, Is.EqualTo(RootState.SETUP));
        Assert.That(_root.GetFullStatePath(), Is.EqualTo("SETUP"));
    }

    // =========================================================================
    // CSM-02: 3 层嵌套激活、全路径动态拼接与正常完成级联重置
    // =========================================================================
    [Test]
    public void CSM02_ThreeLevelNesting_ActivateAndComplete_CascadesLifecycleAndFullPath()
    {
        // 1. 推进第 1 层进入 EXECUTING -> 自动唤醒第 2 层进入 ALIGNING
        _root.Fire(RootTrigger.START);
        _root.Fire(RootTrigger.SETUP_DONE);
        Assert.That(_root.GetFullStatePath(), Is.EqualTo("EXECUTING/ALIGNING"));

        // 2. 推进第 2 层进入 PROBING -> 自动唤醒第 3 层进入 NEEDLE_LOWERING
        _level2Probe.Fire(ProbeTrigger.ALIGN_DONE);
        Assert.That(_root.GetFullStatePath(), Is.EqualTo("EXECUTING/PROBING/NEEDLE_LOWERING"));

        // 3. 推进第 3 层进入最底层叶子 CAPACITANCE_SAMPLING
        _level3Contact.Fire(ContactTrigger.CONTACT_STABLE);
        Assert.That(_root.GetFullStatePath(), Is.EqualTo("EXECUTING/PROBING/CAPACITANCE_SAMPLING"));

        // 4. 第 1 层正常完成 COMPLETE -> 回到 IDLE，且第 2、3 层自动级联重置回 DORMANT
        _root.Fire(RootTrigger.COMPLETE);
        Assert.That(_root.GetFullStatePath(), Is.EqualTo("IDLE"));
        Assert.That(_level2Probe.CurrentState, Is.EqualTo(ProbeState.DORMANT));
        Assert.That(_level3Contact.CurrentState, Is.EqualTo(ContactState.DORMANT));
    }

    // =========================================================================
    // CSM-03: 单层多分支深历史记忆（区分 SETUP 暂停 vs EXECUTING 暂停）
    // =========================================================================
    [Test]
    public void CSM03_DeepHistory_SingleLevel_RestoresExactPreviousSubstate()
    {
        // 场景 A：在 SETUP 阶段暂停 -> 恢复时必须精准回到 SETUP
        _root.Fire(RootTrigger.START);
        Assert.That(_root.CurrentState, Is.EqualTo(RootState.SETUP));

        _root.Fire(RootTrigger.PAUSE);
        Assert.That(_root.CurrentState, Is.EqualTo(RootState.PAUSED));

        _root.Fire(RootTrigger.RESUME);
        Assert.That(_root.CurrentState, Is.EqualTo(RootState.SETUP));

        // 场景 B：推进到 EXECUTING 后再暂停 -> 恢复时必须精准回到 EXECUTING
        _root.Fire(RootTrigger.SETUP_DONE);
        Assert.That(_root.CurrentState, Is.EqualTo(RootState.EXECUTING));

        _root.Fire(RootTrigger.PAUSE);
        Assert.That(_root.CurrentState, Is.EqualTo(RootState.PAUSED));

        _root.Fire(RootTrigger.RESUME);
        Assert.That(_root.CurrentState, Is.EqualTo(RootState.EXECUTING));
    }

    // =========================================================================
    // CSM-04: 3 层递归深历史恢复（在最底层第 3 层叶子暂停，恢复后全路径 100% 还原）
    // =========================================================================
    [Test]
    public void CSM04_DeepHistory_ThreeLevelRecursive_PauseAtLowestLeafAndResume_RestoresEntirePath()
    {
        // 1. 深入推进至第 3 层最底层叶子节点
        _root.Fire(RootTrigger.START);
        _root.Fire(RootTrigger.SETUP_DONE);
        _level2Probe.Fire(ProbeTrigger.ALIGN_DONE);
        _level3Contact.Fire(ContactTrigger.CONTACT_STABLE);

        const string deepestPath = "EXECUTING/PROBING/CAPACITANCE_SAMPLING";
        Assert.That(_root.GetFullStatePath(), Is.EqualTo(deepestPath));

        // 2. 顶层触发 PAUSE -> 递归挂起所有子状态机并保存 3 层深历史快照
        Assert.That(_root.Fire(RootTrigger.PAUSE), Is.True);
        Assert.That(_root.GetFullStatePath(), Is.EqualTo("PAUSED"));
        Assert.That(_level2Probe.CurrentState, Is.EqualTo(ProbeState.SUSPENDED));
        Assert.That(_level3Contact.CurrentState, Is.EqualTo(ContactState.SUSPENDED));

        // 3. 顶层触发 RESUME -> 第 1 层还原 EXECUTING，自动唤醒第 2 层还原 PROBING，第 3 层还原 CAPACITANCE_SAMPLING
        Assert.That(_root.Fire(RootTrigger.RESUME), Is.True);
        Assert.That(_root.GetFullStatePath(), Is.EqualTo(deepestPath),
            "深历史恢复必须逐层递归还原至暂停前的最底层叶子状态");
    }

    // =========================================================================
    // CSM-05: 暂停后执行 ABORT 强制中止 -> 彻底清空深历史快照，下一轮从头全新启动
    // =========================================================================
    [Test]
    public void CSM05_AbortAfterPause_ClearsHistorySnapshot_NextRunStartsFresh()
    {
        // 1. 推进至第 3 层最底层并 PAUSE（生成快照）
        _root.Fire(RootTrigger.START);
        _root.Fire(RootTrigger.SETUP_DONE);
        _level2Probe.Fire(ProbeTrigger.ALIGN_DONE);
        _level3Contact.Fire(ContactTrigger.CONTACT_STABLE);
        _root.Fire(RootTrigger.PAUSE);
        Assert.That(_root.CurrentState, Is.EqualTo(RootState.PAUSED));

        // 2. 在 PAUSED 状态下执行 ABORT -> 回到 IDLE，所有子机重置并销毁快照
        Assert.That(_root.Fire(RootTrigger.ABORT), Is.True);
        Assert.That(_root.GetFullStatePath(), Is.EqualTo("IDLE"));
        Assert.That(_level2Probe.CurrentState, Is.EqualTo(ProbeState.DORMANT));
        Assert.That(_level3Contact.CurrentState, Is.EqualTo(ContactState.DORMANT));

        // 3. 开启新一轮工艺 -> 必须从 SETUP -> EXECUTING/ALIGNING 重新开始
        _root.Fire(RootTrigger.START);
        _root.Fire(RootTrigger.SETUP_DONE);
        Assert.That(_root.GetFullStatePath(), Is.EqualTo("EXECUTING/ALIGNING"));
    }

    // =========================================================================
    // CSM-06: 事件冒泡轨迹验证、_transitionDepth 收口去重与非活跃子机隔离
    // =========================================================================
    [Test]
    public void CSM06_EventBubbling_TransitionDepthDeduplicates_AndInactiveSubMachineIsIgnored()
    {
        // 1. 顶层处于 IDLE 时，第 2/3 层处于 DORMANT，即使误发内部触发器也不应冒泡污染顶层
        Assert.That(_level2Probe.Fire(ProbeTrigger.ALIGN_DONE), Is.False);
        Assert.That(_pathHistory, Is.Empty);

        // 2. 正常推进全流程，验证 _transitionDepth 收口屏障保证每次跃迁只发布唯一一次最终稳定路径
        _root.Fire(RootTrigger.START);                             // 1: SETUP
        _root.Fire(RootTrigger.SETUP_DONE);                        // 2: EXECUTING/ALIGNING
        _level2Probe.Fire(ProbeTrigger.ALIGN_DONE);                // 3: EXECUTING/PROBING/NEEDLE_LOWERING
        _level3Contact.Fire(ContactTrigger.CONTACT_STABLE);        // 4: EXECUTING/PROBING/CAPACITANCE_SAMPLING
        _root.Fire(RootTrigger.PAUSE);                             // 5: PAUSED
        _root.Fire(RootTrigger.RESUME);                            // 6: EXECUTING/PROBING/CAPACITANCE_SAMPLING
        _root.Fire(RootTrigger.COMPLETE);                          // 7: IDLE

        var expectedTrajectory = new[]
        {
            "SETUP",
            "EXECUTING/ALIGNING",
            "EXECUTING/PROBING/NEEDLE_LOWERING",
            "EXECUTING/PROBING/CAPACITANCE_SAMPLING",
            "PAUSED",
            "EXECUTING/PROBING/CAPACITANCE_SAMPLING",
            "IDLE"
        };

        Assert.That(_pathHistory.ToArray(), Is.EqualTo(expectedTrajectory));
    }

    // =========================================================================
    // CSM-07: 非法时机触发 PAUSE 不破坏历史状态 & 重复挂载防呆
    // =========================================================================
    [Test]
    public void CSM07_InvalidPauseAndDuplicateAttachment_BehavesSafely()
    {
        // 1. 重复挂载同一个宿主状态应抛出 InvalidOperationException
        Assert.Throws<InvalidOperationException>(() =>
            _root.AttachSubMachine(RootState.EXECUTING, new ProbeStageSubMachine()));

        // 2. 已经处于 PAUSED 时再次重复触发 PAUSE 应返回 false，且不破坏之前保存的 EXECUTING 快照
        _root.Fire(RootTrigger.START);
        _root.Fire(RootTrigger.SETUP_DONE);
        _root.Fire(RootTrigger.PAUSE);
        Assert.That(_root.CurrentState, Is.EqualTo(RootState.PAUSED));

        Assert.That(_root.Fire(RootTrigger.PAUSE), Is.False);
        Assert.That(_root.Fire(RootTrigger.RESUME), Is.True);
        Assert.That(_root.CurrentState, Is.EqualTo(RootState.EXECUTING));
    }

    // =========================================================================
    // CSM-08: 多线程并发触发顶层与底层跃迁 -> 无 AB-BA 互锁死锁
    // =========================================================================
    [Test]
    public async Task CSM08_ConcurrentTopAndBottomTriggers_NoDeadlockOrException()
    {
        var workerTask = Task.Run(() =>
        {
            for (int i = 0; i < 200; i++)
            {
                _root.Fire(RootTrigger.START);
                _root.Fire(RootTrigger.SETUP_DONE);
                _level2Probe.Fire(ProbeTrigger.ALIGN_DONE);
                _level3Contact.Fire(ContactTrigger.CONTACT_STABLE);
                _root.Fire(RootTrigger.PAUSE);
                _root.Fire(RootTrigger.RESUME);
                _root.Fire(RootTrigger.COMPLETE);
                _ = _root.GetFullStatePath();
            }
        });
        var observerTask = Task.Run(() =>
        {
            for (int i = 0; i < 400; i++)
            {
                _ = _root.GetFullStatePath();
                _ = _root.CurrentState;
            }
        });
        var allTasks = Task.WhenAll(workerTask, observerTask);
        var completed = await Task.WhenAny(allTasks, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.That(completed, Is.SameAs(allTasks), "并发执行复合状态机流转与路径查询不应发生死锁");
        await allTasks;
        Assert.That(_root.CurrentState, Is.EqualTo(RootState.IDLE));
    }
    // =========================================================================
    // 测试桩定义：3 层嵌套复合状态机体系
    // =========================================================================
    private enum RootState { IDLE, PROCESS_GROUP, SETUP, EXECUTING, PAUSED }
    private enum RootTrigger { START, SETUP_DONE, PAUSE, RESUME, COMPLETE, ABORT }
    private sealed class RootProcessMachine : CompositeStateMachine<RootState, RootTrigger>
    {
        public override string NodeName => nameof(RootProcessMachine);
        public RootProcessMachine() : base(RootState.IDLE)
        {
            EnableDeepHistory(RootState.PROCESS_GROUP, defaultLowestLeaf: RootState.EXECUTING);
            Machine.Configure(RootState.IDLE)
            .Permit(RootTrigger.START, RootState.SETUP);
            Machine.Configure(RootState.PROCESS_GROUP)
            .Permit(RootTrigger.PAUSE, RootState.PAUSED)
            .Permit(RootTrigger.ABORT, RootState.IDLE);
            Machine.Configure(RootState.SETUP)
            .SubstateOf(RootState.PROCESS_GROUP)
            .Permit(RootTrigger.SETUP_DONE, RootState.EXECUTING);
            Machine.Configure(RootState.EXECUTING)
            .SubstateOf(RootState.PROCESS_GROUP)
            .Permit(RootTrigger.COMPLETE, RootState.IDLE);
            Machine.Configure(RootState.PAUSED)
            .PermitDynamic(RootTrigger.RESUME, () => GetSavedLowestLeaf(RootState.PROCESS_GROUP))
            .Permit(RootTrigger.ABORT, RootState.IDLE);
        }
        protected override bool IsPauseTrigger(RootTrigger trigger) => trigger == RootTrigger.PAUSE;
    }
    private enum ProbeState { DORMANT, ACTIVE_GROUP, ALIGNING, PROBING, SUSPENDED }
    private enum ProbeTrigger { ACTIVATE, ALIGN_DONE, SUSPEND, RESTORE, RESET }
    private sealed class ProbeStageSubMachine : CompositeStateMachine<ProbeState, ProbeTrigger>
    {
        public override string NodeName => nameof(ProbeStageSubMachine);
        public ProbeStageSubMachine() : base(ProbeState.DORMANT)
        {
            EnableDeepHistory(ProbeState.ACTIVE_GROUP, defaultLowestLeaf: ProbeState.ALIGNING);
            Machine.Configure(ProbeState.DORMANT)
            .Permit(ProbeTrigger.ACTIVATE, ProbeState.ALIGNING);
            Machine.Configure(ProbeState.ACTIVE_GROUP)
            .Permit(ProbeTrigger.SUSPEND, ProbeState.SUSPENDED)
            .Permit(ProbeTrigger.RESET, ProbeState.DORMANT);
            Machine.Configure(ProbeState.ALIGNING)
            .SubstateOf(ProbeState.ACTIVE_GROUP)
            .Permit(ProbeTrigger.ALIGN_DONE, ProbeState.PROBING);
            Machine.Configure(ProbeState.PROBING)
            .SubstateOf(ProbeState.ACTIVE_GROUP);
            Machine.Configure(ProbeState.SUSPENDED)
            .PermitDynamic(ProbeTrigger.RESTORE, () => GetSavedLowestLeaf(ProbeState.ACTIVE_GROUP))
            .Permit(ProbeTrigger.RESET, ProbeState.DORMANT);
        }
        protected override bool IsPauseTrigger(ProbeTrigger trigger) => trigger == ProbeTrigger.SUSPEND;
        protected override void OnActivateFresh() { if (Machine.CanFire(ProbeTrigger.ACTIVATE)) Machine.Fire(ProbeTrigger.ACTIVATE); }
        protected override void OnSaveSnapshotAndSuspend() { if (Machine.CanFire(ProbeTrigger.SUSPEND)) Machine.Fire(ProbeTrigger.SUSPEND); }
        protected override void OnRestoreFromSnapshot() { if (Machine.CanFire(ProbeTrigger.RESTORE)) Machine.Fire(ProbeTrigger.RESTORE); }
        protected override void OnResetToDormant() { if (Machine.CanFire(ProbeTrigger.RESET)) Machine.Fire(ProbeTrigger.RESET); }
    }
    private enum ContactState { DORMANT, ACTIVE_GROUP, NEEDLE_LOWERING, CAPACITANCE_SAMPLING, SUSPENDED }
    private enum ContactTrigger { ACTIVATE, CONTACT_STABLE, SUSPEND, RESTORE, RESET }
    private sealed class MercuryContactSubMachine : CompositeStateMachine<ContactState, ContactTrigger>
    {
        public override string NodeName => nameof(MercuryContactSubMachine);
        public MercuryContactSubMachine() : base(ContactState.DORMANT)
        {
            EnableDeepHistory(ContactState.ACTIVE_GROUP, defaultLowestLeaf: ContactState.NEEDLE_LOWERING);
            Machine.Configure(ContactState.DORMANT)
            .Permit(ContactTrigger.ACTIVATE, ContactState.NEEDLE_LOWERING);
            Machine.Configure(ContactState.ACTIVE_GROUP)
            .Permit(ContactTrigger.SUSPEND, ContactState.SUSPENDED)
            .Permit(ContactTrigger.RESET, ContactState.DORMANT);
            Machine.Configure(ContactState.NEEDLE_LOWERING)
            .SubstateOf(ContactState.ACTIVE_GROUP)
            .Permit(ContactTrigger.CONTACT_STABLE, ContactState.CAPACITANCE_SAMPLING);
            Machine.Configure(ContactState.CAPACITANCE_SAMPLING)
            .SubstateOf(ContactState.ACTIVE_GROUP);
            Machine.Configure(ContactState.SUSPENDED)
            .PermitDynamic(ContactTrigger.RESTORE, () => GetSavedLowestLeaf(ContactState.ACTIVE_GROUP))
            .Permit(ContactTrigger.RESET, ContactState.DORMANT);
        }
        protected override bool IsPauseTrigger(ContactTrigger trigger) => trigger == ContactTrigger.SUSPEND;
        protected override void OnActivateFresh() { if (Machine.CanFire(ContactTrigger.ACTIVATE)) Machine.Fire(ContactTrigger.ACTIVATE); }
        protected override void OnSaveSnapshotAndSuspend() { if (Machine.CanFire(ContactTrigger.SUSPEND)) Machine.Fire(ContactTrigger.SUSPEND); }
        protected override void OnRestoreFromSnapshot() { if (Machine.CanFire(ContactTrigger.RESTORE)) Machine.Fire(ContactTrigger.RESTORE); }
        protected override void OnResetToDormant() { if (Machine.CanFire(ContactTrigger.RESET)) Machine.Fire(ContactTrigger.RESET); }
    }
}