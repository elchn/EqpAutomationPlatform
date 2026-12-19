using Eqp.Core.Abstractions.Constants;

namespace Eqp.Core.Abstractions.DataCollection;

public enum VariableClass { SV, ECV, DVVAL }

public sealed record VariableMetadata(
	uint Vid,
	string Name,
	VariableClass Class,
	string Units,
	object DefaultValue);

/// <summary>
/// 业务模块/状态机向总线发布的 Collection Event 载荷（含事件发生瞬间的离散 DVVAL 快照）
/// </summary>
public sealed record CollectionEventTriggerPayload(
	uint Ceid,
	IReadOnlyDictionary<uint, object>? DiscreteDvValues = null);

/// <summary>
/// 组装完成、准备交由 HSMS 协议层发送的 S6,F11 事件报告载荷
/// </summary>
public sealed record EventReportOutboxPayload(
	uint DataId,
	uint Ceid,
	IReadOnlyList<ReportDataBlock> Reports);

public sealed record ReportDataBlock(uint Rptid, IReadOnlyList<object> Values);

/// <summary>
/// 限值定义与死区配置（E30 §4.2.4.2）
/// </summary>
public sealed record VariableLimitSpec(
	uint LimitId,
	double LimitMin,
	double LimitMax,
	double? LowerDb, // 若 LowerDb 与 UpperDb 均为 null，表示该 LimitId 处于 DISABLED
	double? UpperDb);

public enum LimitZoneState { Disabled, NoZone, BelowLimit, AboveLimit }

/// <summary>
/// 接收 Host S2,F23 (Trace Initialize Send) 的配置请求模型
/// </summary>
public sealed record TraceInitializeRequest(
	uint Trid,                  // Trace Request ID
	TimeSpan SamplePeriod,      // DSPER: 采样周期
	uint TotalSamples,          // TOTSMP: 总采样次数（0 表示提前终止该 TRID）
	uint ReportingGroupSize,    // REPGSZ: 每帧 S6,F1 包含的样本组数
	IReadOnlyList<uint> Svids); // 待采样的 SVID 列表

/// <summary>
/// 组装完成、交由 HSMS 层发送的 S6,F1 (Trace Data Send) 报告载荷
/// </summary>
public sealed record TraceDataOutboxPayload(
	uint Trid,
	uint LastSampleNumber,                  // SMPLN: 当前帧最后一条样本的全局序号
	DateTimeOffset SampleTimestamp,         // STIME: 采样时间戳
	IReadOnlyList<IReadOnlyList<object>> SampleGroups); // 包含 REPGSZ 组样本，每组包含所有 SVID 的瞬时值

/// <summary>
/// 统一变量注册表接口（E30 强制要求 SV / ECV / DVVAL 共享全局唯一 VID 空间）
/// </summary>
public interface IVariableRegistry
{
	void Register(VariableMetadata metadata);
	void UpdateValue(uint vid, object value);
	object GetValue(uint vid);
	bool TryGetMetadata(uint vid, out VariableMetadata metadata);
	event Action<uint, object>? VariableValueChanged;
}

/// <summary>
/// 非易失性持久化存储接口（E30 §4.2.1.2.4 & §4.2.4.4 强制要求掉电保存）
/// </summary>
public interface IDataCollectionStore
{
	Task SaveReportConfigAsync(ReportConfigSnapshot snapshot);
	ReportConfigSnapshot LoadReportConfig();
	Task SaveLimitsConfigAsync(IReadOnlyDictionary<uint, List<VariableLimitSpec>> limits);
	Dictionary<uint, List<VariableLimitSpec>> LoadLimitsConfig();
}

public sealed record ReportConfigSnapshot(
	Dictionary<uint, List<uint>> ReportDefinitions, // RPTID -> List<VID>
	Dictionary<uint, List<uint>> EventReportLinks,  // CEID -> List<RPTID>
	HashSet<uint> EnabledCeids);                    // EventsEnabled
