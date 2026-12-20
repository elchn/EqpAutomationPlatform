using System;
using System.Collections.Generic;
using System.Text;

namespace Eqp.Core.Abstractions.Spooling;


/// <summary>
/// 严格对应 SEMI E30 Figure 4.11 上半区 (SPOOL UNLOAD) 及顶层状态
/// </summary>
public enum SpoolUnloadState
{
    PowerOff = 0,       // POWER OFF
    SpoolInactive = 1,  // POWER ON 默认初始态：SPOOL INACTIVE
    SpoolActive = 2,    // 超状态：SPOOL ACTIVE
    NoSpoolOutput = 3,  // SPOOL UNLOAD 子状态：NO SPOOL OUTPUT
    SpoolOutput = 4,    // SPOOL UNLOAD 超状态：SPOOL OUTPUT (包裹 Purge 与 Transmit)
    PurgeSpool = 5,     // SPOOL OUTPUT 子状态：PURGE SPOOL
    TransmitSpool = 6   // SPOOL OUTPUT 子状态：TRANSMIT SPOOL
}

/// <summary>
/// 严格对应 SEMI E30 Figure 4.11 下半区 (SPOOL LOAD)
/// </summary>
public enum SpoolLoadState
{
    NotApplicable = 0,  // SPOOL INACTIVE 或 POWER OFF 期间
    SpoolNotFull = 1,   // SPOOL LOAD 子状态：SPOOL NOT FULL
    SpoolFull = 2       // SPOOL LOAD 子状态：SPOOL FULL
}

/// <summary>
/// 严格对应 Figure 4.11 中的转换编号 1 ~ 8
/// </summary>
public enum SpoolTransitionTrigger
{
    T1_ActivateSpool = 1,        // 1: SPOOL INACTIVE -> SPOOL ACTIVE
    T2_SpoolBecameFull = 2,      // 2: SPOOL NOT FULL -> SPOOL FULL
    T3_UnloadCompleted = 3,      // 3: SPOOL OUTPUT (Purge/Transmit) -> SPOOL INACTIVE
    T4_HostPurgeRequest = 4,     // 4: NO SPOOL OUTPUT -> PURGE SPOOL
    T5_HostTransmitRequest = 5,  // 5: NO SPOOL OUTPUT -> TRANSMIT SPOOL
    T6_TransmitSuspended = 6,    // 6: TRANSMIT SPOOL -> NO SPOOL OUTPUT
    T7_PowerOff = 7,             // 7: POWER ON -> POWER OFF
    T8_PowerOnRestoreHistory = 8 // 8: POWER OFF -> H* (Deep History)
}

/// <summary>
/// S2,F43 单条 Stream 与 Function 过滤规则（Functions 为空表示允许该 Stream 下所有 Primary Function）
/// </summary>
public sealed record SpoolStreamRule(
    byte Stream,
    IReadOnlyCollection<byte> Functions);

/// <summary>
/// S6,F23 请求指令枚举 (RSDC)
/// </summary>
public enum SpoolDataCommand : byte
{
    Transmit = 0,
    Purge = 1
}

/// <summary>
/// 假脱机缓存的单条 SECS-II 主报文实体
/// </summary>
public sealed class SpooledMessageRecord
{
    public long SequenceId { get; set; }
    public DateTime TimestampUtc { get; set; }
    public byte Stream { get; set; }
    public byte Function { get; set; }
    public string SerializedBodyJson { get; set; } = string.Empty;
}

/// <summary>
/// H* 深历史状态、S2,F43 规则及 E30 §4.11.2 强制统计变量持久化快照
/// </summary>
public sealed record SpoolHistorySnapshot(
    SpoolUnloadState LastUnloadState,
    SpoolLoadState LastLoadState,
    IReadOnlyList<SpoolStreamRule> Rules,
    uint SpoolCountTotal,
    string SpoolStartTime,
    string SpoolFullTime);
