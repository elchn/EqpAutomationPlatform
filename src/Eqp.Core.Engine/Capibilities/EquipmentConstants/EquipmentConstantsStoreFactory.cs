using System;
using System.Collections.Generic;
using System.Text;
using Eqp.Core.Abstractions.EquipmentConstants;
using System.Collections.Concurrent;
using System.Data.Common;

namespace Eqp.Core.Engine.Capibilities.EquipmentConstants;

/// <summary>
/// 存储实例创建上下文（统一封装不同存储后端所需的连接参数、工厂委托与扩展属性）
/// </summary>
public sealed record StoreCreationContext(
    string PrimaryTarget,
    string? SecondaryTarget = null,
    Func<string, DbConnection>? DbConnectionFactory = null,
    DualWriteMigrationMode MigrationMode = DualWriteMigrationMode.DualWriteWithAutoBackfill,
    Action<string>? Logger = null,
    IReadOnlyDictionary<string, string>? ExtraOptions = null);

/// <summary>
/// 可扩展的设备常量持久化工厂（支持运行期动态注册新存储提供者，完全符合开闭原则）
/// </summary>
public sealed class EquipmentConstantStoreFactory
{
    private readonly ConcurrentDictionary<string, Func<StoreCreationContext, IEquipmentConstantsStore>> _providers =
        new(StringComparer.OrdinalIgnoreCase);

    public EquipmentConstantStoreFactory()
    {
        RegisterBuiltInProviders();
    }

    private void RegisterBuiltInProviders()
    {
        // 1. 本地 JSON 原子文件存储
        RegisterProvider("json", ctx => new JsonFileEquipmentConstantsStore(ctx.PrimaryTarget));

        // 2. 关系型数据库存储 (SQLite / PostgreSQL / SQL Server)
        RegisterProvider("db", ctx =>
        {
            if (ctx.DbConnectionFactory == null)
                throw new ArgumentNullException(nameof(ctx.DbConnectionFactory), "DbConnectionFactory is required for 'db' provider.");

            return new RelationalDbEquipmentConstantsStore(() => ctx.DbConnectionFactory(ctx.PrimaryTarget));
        });

        // 3. 数据库迁移双写平滑过渡适配器 (递归复用工厂创建主备存储，支持任意存储组合双写！)
        RegisterProvider("dual-write", ctx =>
        {
            string primaryProvider = ctx.ExtraOptions?.GetValueOrDefault("PrimaryProvider") ?? "db";
            string secondaryProvider = ctx.ExtraOptions?.GetValueOrDefault("SecondaryProvider") ?? "json";

            var primaryStore = Create(primaryProvider, ctx);
            var secondaryStore = Create(secondaryProvider, ctx with
            {
                PrimaryTarget = ctx.SecondaryTarget ?? "gem_ecid.json"
            });

            return new DualWriteEquipmentConstantsStore(
                primaryStore: primaryStore,
                secondaryStore: secondaryStore,
                mode: ctx.MigrationMode,
                diagnosticLogger: ctx.Logger);
        });
    }

    /// <summary>
    /// 外部扩展入口：注册新的持久化提供者（如 "redis"、"etcd"、"memory"）
    /// </summary>
    public void RegisterProvider(string providerName, Func<StoreCreationContext, IEquipmentConstantsStore> creator, bool overwrite = false)
    {
        if (string.IsNullOrWhiteSpace(providerName))
            throw new ArgumentException("Provider name cannot be empty.", nameof(providerName));

        if (overwrite)
        {
            _providers[providerName] = creator;
            return;
        }

        if (!_providers.TryAdd(providerName, creator))
            throw new InvalidOperationException($"Persistence provider '{providerName}' is already registered.");
    }

    /// <summary>
    /// 根据配置名称创建对应的 IEquipmentConstantStore 实例
    /// </summary>
    public IEquipmentConstantsStore Create(string providerName, StoreCreationContext context)
    {
        if (!_providers.TryGetValue(providerName, out var creator))
        {
            var available = string.Join(", ", _providers.Keys.OrderBy(k => k));
            throw new NotSupportedException($"Unsupported persistence provider '{providerName}'. Registered providers: [{available}]");
        }

        return creator(context);
    }
}
