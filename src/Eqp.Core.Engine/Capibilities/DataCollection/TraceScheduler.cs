using System.Collections.Concurrent;
using Eqp.Core.Abstractions.Constants;
using Eqp.Core.Abstractions.DataCollection;
using Eqp.Core.Engine.Bus;

namespace Eqp.Core.Engine.Capibilities.DataCollection;

/// <summary>
/// 实现 SEMI E30 §4.2.3 Trace Data Collection：
/// 支持 >=4 路并发 TRID 周期采样、同 TRID 覆盖重初始化、TOTSMP=0 提前终止及 REPGSZ 分组上报 (S6,F1)
/// </summary>
public sealed class TraceScheduler : IDisposable
{
	public static readonly TopicDefinition<TraceDataOutboxPayload> TopicSendS6F1 = new("GEM_OUTBOX_S6F1");

	private readonly IVariableRegistry _registry;
	private readonly PriorityCentralMediator _bus;
	private readonly ConcurrentDictionary<uint, TraceJobContext> _activeJobs = new();
	private volatile bool _isDisposed;

	public int ActiveTraceCount => _activeJobs.Count;

	public TraceScheduler(IVariableRegistry registry, PriorityCentralMediator bus)
	{
		_registry = registry;
		_bus = bus;
	}

	/// <summary>
	/// 响应 Host S2,F23 (Trace Initialize Send)，返回 TIAACK 确认码（0 = Accepted, 2 = Invalid SVID, 3 = Invalid Parameter）
	/// </summary>
	public byte InitializeOrTerminateTrace(TraceInitializeRequest request)
	{
		if (_isDisposed) return 3;

		// 1. E30 §4.2.3.3: 若 TOTSMP == 0，表示提前终止并删除指定 TRID
		if (request.TotalSamples == 0)
		{
			CancelAndRemoveJob(request.Trid);
			return 0; // TIAACK = 0: Acknowledge premature termination
		}

		// 2. 参数合法性校验（周期必须大于 0，REPGSZ 必须大于 0 且能整除 TOTSMP）
		if (request.SamplePeriod <= TimeSpan.Zero ||
			request.ReportingGroupSize == 0 ||
			request.TotalSamples % request.ReportingGroupSize != 0 ||
			request.Svids.Count == 0)
		{
			return 3; // TIAACK = 3: Invalid parameter
		}

		// 3. E30 §4.2.3.4: 校验所有请求的 SVID 均已注册且属于 SV 类型
		foreach (var svid in request.Svids)
		{
			if (!_registry.TryGetMetadata(svid, out var meta) || meta.Class != VariableClass.SV)
			{
				return 2; // TIAACK = 2: Invalid SVID
			}
		}

		// 4. E30 §4.2.3.3: 若同 TRID 已存在，先终止旧任务再重新初始化新任务
		CancelAndRemoveJob(request.Trid);

		var job = new TraceJobContext(request);
		if (_activeJobs.TryAdd(request.Trid, job))
		{
			job.WorkerTask = Task.Run(() => RunTraceLoopAsync(job));
		}

		return 0; // TIAACK = 0: Acknowledge, trace initiated
	}

	private async Task RunTraceLoopAsync(TraceJobContext job)
	{
		using var timer = new PeriodicTimer(job.Request.SamplePeriod);
		var groupBuffer = new List<IReadOnlyList<object>>((int)job.Request.ReportingGroupSize);
		uint sampleSequence = 0;

		try
		{
			while (sampleSequence < job.Request.TotalSamples &&
				   await timer.WaitForNextTickAsync(job.Cts.Token))
			{
				sampleSequence++;

				// 在当前周期点瞬间采集所有指定的 SVID 快照
				var singleSample = new object[job.Request.Svids.Count];
				for (int i = 0; i < job.Request.Svids.Count; i++)
				{
					singleSample[i] = _registry.GetValue(job.Request.Svids[i]);
				}
				groupBuffer.Add(singleSample);

				// 攒够 REPGSZ 组样本后，打包一帧 S6,F1 投递至总线 Normal 通道
				if (groupBuffer.Count == job.Request.ReportingGroupSize)
				{
					var payload = new TraceDataOutboxPayload(
						Trid: job.Request.Trid,
						LastSampleNumber: sampleSequence,
						SampleTimestamp: DateTimeOffset.UtcNow,
						SampleGroups: groupBuffer.ToArray());

					_bus.Publish(TopicSendS6F1, payload, priority: EventPriority.Normal);
					groupBuffer.Clear();
				}
			}
		}
		catch (OperationCanceledException)
		{
			// 被同 TRID 重置、TOTSMP=0 提前终止或系统停机取消，安全退出
		}
		finally
		{
			// E30 §4.2.3.3: 全部报文发送完毕或终止后自动删除 Trace 定义
			_activeJobs.TryRemove(new KeyValuePair<uint, TraceJobContext>(job.Request.Trid, job));
			job.Cts.Dispose();
		}
	}

	private void CancelAndRemoveJob(uint trid)
	{
		if (_activeJobs.TryRemove(trid, out var existing))
		{
			existing.Cts.Cancel();
		}
	}

	public void Dispose()
	{
		if (_isDisposed) return;
		_isDisposed = true;

		foreach (var trid in _activeJobs.Keys)
		{
			CancelAndRemoveJob(trid);
		}
	}

	private sealed class TraceJobContext
	{
		public TraceInitializeRequest Request { get; }
		public CancellationTokenSource Cts { get; } = new();
		public Task? WorkerTask { get; set; }

		public TraceJobContext(TraceInitializeRequest request) => Request = request;
	}
}
