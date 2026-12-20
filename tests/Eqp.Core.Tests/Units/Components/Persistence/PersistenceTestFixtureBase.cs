using System;
using System.Collections.Generic;
using System.Text;


using System.Data.Common;
using Microsoft.Data.Sqlite;
using NUnit.Framework;


namespace Eqp.Core.Tests.Units.Components.Persistence;

/// <summary>
/// 通用持久化测试隔离基类：为每个测试用例分配独立的临时目录与物理 SQLite 数据库，彻底避免跨测试污染与连接关闭销毁问题
/// </summary>
public abstract class PersistenceTestFixtureBase
{
    protected string TempDirectory { get; private set; } = string.Empty;
    protected string SqliteDbPath { get; private set; } = string.Empty;
    protected string SqliteConnectionString { get; private set; } = string.Empty;

    [SetUp]
    public virtual void BaseSetUp()
    {
        TempDirectory = Path.Combine(Path.GetTempPath(), "EqpPersistenceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(TempDirectory);

        SqliteDbPath = Path.Combine(TempDirectory, "gem_test.db");
        // 设置 Default Timeout=5 以支持并发测试中的 SQLite 锁等待
        SqliteConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = SqliteDbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 5
        }.ToString();
    }

    [TearDown]
    public virtual void BaseTearDown()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(TempDirectory))
        {
            try
            {
                Directory.Delete(TempDirectory, recursive: true);
            }
            catch
            {
                // 忽略临时目录清理中的系统句柄延迟释放
            }
        }
    }

    protected DbConnection CreateSqliteConnection() => new SqliteConnection(SqliteConnectionString);

    protected string GetTempFilePath(string fileName) => Path.Combine(TempDirectory, fileName);
}
