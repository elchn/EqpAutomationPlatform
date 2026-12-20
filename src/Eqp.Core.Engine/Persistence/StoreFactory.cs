using Eqp.Core.Abstractions.Persistence;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Text;

namespace Eqp.Core.Engine.Persistence;

/// <summary>
/// 泛型可扩展快照存储工厂上下文参数
/// </summary>
public sealed record SnapshotStoreContext<TKey>(
    string PrimaryTarget,
    string Namespace,
    Func<TKey, string> KeyFormatter,
    Func<string, TKey> KeyParser,
    string? SecondaryTarget = null,
    Func<string, DbConnection>? DbConnectionFactory = null,
    DualWriteMigrationMode MigrationMode = DualWriteMigrationMode.DualWriteWithAutoBackfill,
    Action<string>? Logger = null,
    IReadOnlyDictionary<string, string>? ExtraOptions = null);

/// <summary>
/// 泛型可扩展快照存储工厂：支持运行期注册任意新后端（如 Redis / Etcd / Memory），并自动支持双写组合
/// </summary>
public sealed class SnapshotStoreFactory<TKey, TRecord> where TKey : notnull
{
    private readonly ConcurrentDictionary<string, Func<SnapshotStoreContext<TKey>, IKeyValueSnapshotStore<TKey, TRecord>>> _providers =
        new(StringComparer.OrdinalIgnoreCase);

    public SnapshotStoreFactory()
    {
        RegisterBuiltInProviders();
    }

    private void RegisterBuiltInProviders()
    {
        RegisterProvider("json", ctx => new JsonFileSnapshotStore<TKey, TRecord>(ctx.PrimaryTarget));

        RegisterProvider("db", ctx =>
        {
            if (ctx.DbConnectionFactory == null)
                throw new ArgumentNullException(nameof(ctx.DbConnectionFactory));

            return new RelationalDbSnapshotStore<TKey, TRecord>(
                () => ctx.DbConnectionFactory(ctx.PrimaryTarget),
                ctx.Namespace,
                ctx.KeyFormatter,
                ctx.KeyParser);
        });

        RegisterProvider("dual-write", ctx =>
        {
            string primaryType = ctx.ExtraOptions?.GetValueOrDefault("PrimaryProvider") ?? "db";
            string secondaryType = ctx.ExtraOptions?.GetValueOrDefault("SecondaryProvider") ?? "json";

            var primary = Create(primaryType, ctx);
            var secondary = Create(secondaryType, ctx with
            {
                PrimaryTarget = ctx.SecondaryTarget ?? $"{ctx.Namespace}.json"
            });

            return new DualWriteSnapshotStore<TKey, TRecord>(
                primaryStore: primary,
                secondaryStore: secondary,
                mode: ctx.MigrationMode,
                logger: ctx.Logger);
        });
    }

    public void RegisterProvider(
        string providerName,
        Func<SnapshotStoreContext<TKey>, IKeyValueSnapshotStore<TKey, TRecord>> creator,
        bool overwrite = false)
    {
        if (overwrite)
        {
            _providers[providerName] = creator;
            return;
        }

        if (!_providers.TryAdd(providerName, creator))
            throw new InvalidOperationException($"Provider '{providerName}' is already registered.");
    }

    public IKeyValueSnapshotStore<TKey, TRecord> Create(string providerName, SnapshotStoreContext<TKey> context)
    {
        if (!_providers.TryGetValue(providerName, out var creator))
            throw new NotSupportedException($"Unsupported provider '{providerName}'.");

        return creator(context);
    }
}

/// <summary>
/// 队列持久化工厂上下文参数
/// </summary>
public sealed record PersistentQueueStoreContext(
    string PrimaryTarget,                      // 主存储目标：JSON 模式为文件路径；DB / Dual-Write 模式为数据库连接字符串
    string Namespace = "default_queue",        // DB 表名或业务命名空间
    string? SecondaryTarget = null,            // 仅 Dual-Write 模式需要：旧 JSONL 文件路径（用于首次启动自动迁移）
    Func<string, IDbConnection>? DbConnectionFactory = null);

/// <summary>
/// 通用 FIFO 队列持久化统一工厂（支持 "json" | "db" | "dual-write" 三种模式）
/// </summary>
public sealed class PersistentQueueStoreFactory<TItem>
{
    public IPersistentQueueStore<TItem> Create(string mode, PersistentQueueStoreContext ctx)
    {
        return mode.Trim().ToLowerInvariant() switch
        {
            "json" => new JsonlFilePersistentQueueStore<TItem>(ctx.PrimaryTarget),

            "db" => CreateDbStore(ctx),

            "dual-write" => CreateDualWriteStore(ctx),

            _ => throw new ArgumentException($"Unsupported queue store mode: '{mode}'. Expected 'json', 'db', or 'dual-write'.", nameof(mode))
        };
    }

    private static RelationalDbPersistentQueueStore<TItem> CreateDbStore(PersistentQueueStoreContext ctx)
    {
        if (ctx.DbConnectionFactory == null)
            throw new ArgumentNullException(nameof(ctx.DbConnectionFactory), "DbConnectionFactory is required for 'db' or 'dual-write' mode.");

        return new RelationalDbPersistentQueueStore<TItem>(
            connectionFactory: () => ctx.DbConnectionFactory(ctx.PrimaryTarget),
            tableName: ctx.Namespace);
    }

    private static IPersistentQueueStore<TItem> CreateDualWriteStore(PersistentQueueStoreContext ctx)
    {
        if (string.IsNullOrWhiteSpace(ctx.SecondaryTarget))
            throw new ArgumentException("SecondaryTarget (legacy JSONL path) is required for 'dual-write' mode.", nameof(ctx));

        var primaryDb = CreateDbStore(ctx);
        var secondaryJsonl = new JsonlFilePersistentQueueStore<TItem>(ctx.SecondaryTarget);
        return new DualWritePersistentQueueStore<TItem>(primaryDb, secondaryJsonl);
    }
}


