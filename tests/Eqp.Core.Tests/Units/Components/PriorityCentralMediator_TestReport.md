# 中央事件总线 (`PriorityCentralMediator`) 单元测试验证报告

## 1. 测试概述
* **被测组件**：`Eqp.Core.Engine.Bus.PriorityCentralMediator`、`Eqp.Core.Engine.Bus.MediatorTypedExtensions`
* **测试套件**：`Eqp.Core.Tests.Units.Components.PriorityCentralMediatorNUnitTests`
* **测试框架**：NUnit
* **架构定位**：半导体精密量测设备（如垂直式汞探针 MCV / 非接触式 CV/QV/SPV 平台）三级非对称优先级中央事件总线：
  * **`High` 通道**：无界队列 + 绝对抢占（EMO 急停、防撞/漏汞/过压联锁、控制与工艺状态机跃迁、Host `S2,F41` 指令）。
  * **`Normal` 通道**：有界队列（20,000）+ `Wait` 背压零丢包（GEM `S6,F11` 事件报告、点位电学/沾污最终量测结果、WaferMap、FOUP 自动化流程）。
  * **`Low` 通道**：有界队列（1,000）+ `DropOldest` 丢旧保新（SPV/CV 高速原始采样波形、实时热力图预览、气隙/调平高频传感器刷新）。

---

## 2. 完整测试用例清单（13 大核心场景）

### 一、 基础发布/订阅与路由机制（Basic Pub/Sub & Routing）
1. **`BUS01_PublishAndSubscribe_DeliversOnlyToMatchingTopicSubscribers`**
   * **验证点**：向某个 Topic 发布消息时，所有订阅了该 Topic 的模块都能准确收到对应的 `eventName` 和 `payload`；未订阅该 Topic 的模块不会收到干扰。
2. **`BUS02_SenderSelfExclusion_SkipsSenderModuleWhileDeliveringToPeers`**
   * **验证点**：模块在发布消息时传入 `sender: this`，验证总线严格跳过发布者自身（防止事件回环死循环），同时确保订阅同一 Topic 的其他模块正常接收。
3. **`BUS03_DuplicateSubscription_SameModuleAndTopic_ReceivesOnlyOnce`**
   * **验证点**：同一个模块实例对同一个 Topic 重复调用 `Subscribe` 多次，发布一次消息时该模块只收到 **1 次**通知（验证订阅幂等去重，避免重复初始化导致事件倍增）。

### 二、 核心优先级调度引擎（Priority Scheduling）
4. **`BUS04_AbsolutePreemption_DrainsAllHighEventsBeforeSingleNormalEvent`**
   * **验证点**：在 `Start()` 前依次积压多条 `Normal` 与 `High` 消息，启动调度后验证总线严格排空全部 `High` 事件后再消费 `Normal` 事件，且同优先级内部严格保持先进先出（FIFO）顺序。
5. **`BUS05_ShuntingPreemption_HighInjectedDuringNormalBatch_PreemptsRemainingNormals`**
   * **验证点**：在连续消费多条 `Normal` 消息的中途（第 1 条 `Normal` 正在执行时）注入一条紧急 `High` 消息，验证分流调度器在完成当前单条 `Normal` 后立刻转向抢占执行 `High`，随后再继续处理剩余 `Normal` 消息。

### 三、 强类型扩展与泛型路由（Strong-Typed Extensions）
6. **`BUS06_TypedExtensions_SupportsRecordAndBusUnit_AndIsolatesCastMismatch`**
   * **验证点**：使用 `TopicDefinition<T>` 强类型记录载荷与 `TopicDefinition<BusUnit>` 无载荷事件（含 `null` 载荷兜底）进行发布与订阅，验证 `TypedDelegateModule<T>` 准确解包；同时验证当有人向同名字符串 Topic 误投递错误类型触发 `InvalidCastException` 时，总线能将其安全隔离吞并，不影响后续合法消息。

### 四、 故障隔离与容错能力（Fault Isolation）
7. **`BUS07_FaultIsolation_SubscriberExceptionDoesNotCrashLoopOrBlockPeers`**
   * **验证点**：订阅者 A 在 `Receive` 中抛出未捕获异常（`InvalidOperationException`），验证总线调度线程不会崩溃退出，且同一条消息的并行订阅者 B 以及后续新消息仍能正常执行。

### 五、 高并发与多线程安全（Concurrency & Thread Safety）
8. **`BUS08_HighConcurrencyAndBackpressure_PreservesAllMessagesAndHighPriorityBypass`**
   * **验证点**：启动 5 个并发生产者线程同时灌入 `20,500` 条 `Normal` 消息（超出 `20,000` 有界通道容量，触发异步 `WriteAsync` 背压限流），验证后发的 `High` 急停指令能毫秒级绕过积压优先执行，且最终全部 `20,500` 条 `Normal` 消息零丢失、零损坏消费完毕。
9. **`BUS09_ConcurrentSubscribeDuringHighSpeedDispatch_IsThreadSafeAndIsolated`**
   * **验证点**：在后台高速派发 `2,000` 条突发消息的同时，并发从多个线程向同一 Topic 动态注册 `50` 个新订阅者，验证基于 `_subLock` 与订阅者列表快照（`new List<IModule>(modules)`）的隔离机制不会抛出集合修改异常，且新旧订阅者均准确收到后续广播。

### 六、 极端洪峰与背压防崩溃（Burst Flood & Anti-OOM）
10. **`BUS10_LowPriorityFlood_DropsOldestKeepsLatest_AndYieldsToHighAndNormal`**
    * **验证点**：向容量为 `1,000` 的 `Low` 通道瞬间灌入 `5,000` 帧高频波形，验证 `DropOldest` 策略无阻塞丢弃前 `4,000` 帧旧数据、精确保留最新 `4001..5000` 共 `1,000` 帧防 OOM；同时验证后发的 `High` 与 `Normal` 消息完全抢占在所有积压的 `Low` 帧之前执行。

### 七、 生命周期管理与停机防护（Lifecycle & Shutdown Safety）
11. **`BUS11_StopAsync_CompletesCleanlyEvenWhenIdle`**
    * **验证点**：后台调度线程进入 `Task.WhenAny` 空闲异步挂起状态后，调用 `StopAsync()` 能在规定超时窗口内干净取消并退出，不发生线程死锁。
12. **`BUS12_LifecycleGuards_StopWithoutStartIsSafe_AndRestartAfterStopThrows`**
    * **验证点**：在未调用 `Start()` 时直接调用 `StopAsync()` 以及连续多次重复调用 `StopAsync()` 均安全幂等不报错；已停机的总线实例再次调用 `Start()` 会明确抛出 `InvalidOperationException` 防止误用。
13. **`BUS13_PublishAfterStopAsync_SilentlyDropsWithoutChannelClosedException`**
    * **验证点**：在 `StopAsync()` 完成停机后，后台残留硬件回调继续发布 `High`、`Low` 以及超出有界容量的 `20,500` 条 `Normal` 消息时，总线通过 `_isStopped` 守卫静默安全丢弃，绝不向 `TaskScheduler.UnobservedTaskException` 泄漏 `ChannelClosedException`。

---

## 3. 验证结论
* **覆盖率评估**：完整覆盖三级队列调度策略（Unbounded Preempt / Bounded Wait / Bounded DropOldest）、强类型路由契约、锁与快照并发安全、异常边界隔离及全生命周期启停防护，共 **13/13 项** 核心场景全部闭环。