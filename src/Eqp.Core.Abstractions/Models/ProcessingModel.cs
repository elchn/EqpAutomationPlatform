namespace Eqp.Core.Abstractions.Models;

/// <summary>
/// SEMI E30 标准工艺状态枚举 (Processing State Model)
/// </summary>
public enum ProcessingState
{
    INIT,               // 设备上电初始化
    IDLE,               // 空闲就绪，等待工艺启动
    PROCESSING_ACTIVE,  // 抽象父状态：工艺激活中（统一响应 STOP / ABORT）
    PROCESS,            // 抽象父状态：正常工艺执行组（启用深历史 H* 记忆）
    SETUP,              // 工艺准备（传片、晶圆对准、配方预加载）
    EXECUTING,          // 核心工艺执行（支持通过 AttachSubMachine 继续嵌套子状态机）
    PAUSING,            // 正在安全停顿（等待硬件原子动作安全挂起，如抬起汞针）
    PAUSED,             // 已暂停（保留完整现场，等待 RESUME 还原至暂停前最底层子状态）
    STOPPING,           // 正在受控停止（完成当前晶圆后回 IDLE）
    ABORTING            // 正在紧急中止（立即中断动作并安全复位回 IDLE）
}

/// <summary>
/// 工艺状态机标准触发器
/// </summary>
public enum ProcessingTrigger
{
    INIT_COMPLETE,      // 初始化完成 -> IDLE
    START,              // Host S2,F41 START 或本地启动 -> SETUP
    SETUP_COMPLETE,     // 准备就绪 -> EXECUTING
    PAUSE,              // Host S2,F41 PAUSE 或本地暂停 -> PAUSING
    PAUSE_COMPLETE,     // 硬件安全停顿动作完成 -> PAUSED
    RESUME,             // Host S2,F41 RESUME 或本地恢复 -> 深历史还原至 Previous PROCESS Substate
    PROCESS_COMPLETE,   // 工艺正常结束 / 停止或中止收尾完成 -> IDLE
    STOP,               // 受控停止 -> STOPPING
    ABORT               // 紧急中止 -> ABORTING
}
