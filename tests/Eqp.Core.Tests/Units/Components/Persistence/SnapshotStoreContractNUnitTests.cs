using System;
using System.Collections.Generic;
using System.Text;
using Eqp.Core.Engine.Persistence;
using Eqp.Core.Abstractions.Persistence;
using NUnit.Framework;

namespace Eqp.Core.Tests.Units.Components.Persistence;


public sealed record TestEcidRecord(uint Id, string Name, double Value, string Units);

[TestFixture("json")]
[TestFixture("sqlite")]
public sealed class SnapshotStoreContractTests : PersistenceTestFixtureBase
{
    private readonly string _backendType;

    public SnapshotStoreContractTests(string backendType)
    {
        _backendType = backendType;
    }

    private IKeyValueSnapshotStore<uint, TestEcidRecord> CreateStore(string ns = "ecid")
    {
        return _backendType switch
        {
            "json" => new JsonFileSnapshotStore<uint, TestEcidRecord>(GetTempFilePath($"{ns}.json")),
            "sqlite" => new RelationalDbSnapshotStore<uint, TestEcidRecord>(
                CreateSqliteConnection,
                ns,
                id => id.ToString(),
                uint.Parse),
            _ => throw new NotSupportedException(_backendType)
        };
    }

    [Test]
    public void KV01_LoadAll_WhenEmpty_ReturnsEmptyDictionaryWithoutThrowing()
    {
        var store = CreateStore();
        var loaded = store.LoadAll();

        Assert.That(loaded, Is.Not.Null);
        Assert.That(loaded.Count, Is.EqualTo(0));
    }

    [Test]
    public void KV02_SaveChanges_AndReloadInNewInstance_PreservesAllRecords()
    {
        var store1 = CreateStore();
        var snapshot = new Dictionary<uint, TestEcidRecord>
        {
            [101] = new(101, "T3Timeout", 45.5, "sec"),
            [102] = new(102, "MaxSpoolCapacity", 10000, "msgs"),
            [103] = new(103, "HeartbeatInterval", 15.0, "sec")
        };

        store1.SaveChanges(snapshot.ToList(), snapshot);

        var store2 = CreateStore();
        var reloaded = store2.LoadAll();

        Assert.That(reloaded.Count, Is.EqualTo(3));
        Assert.That(reloaded[101], Is.EqualTo(snapshot[101]));
        Assert.That(reloaded[102], Is.EqualTo(snapshot[102]));
        Assert.That(reloaded[103], Is.EqualTo(snapshot[103]));
    }

    [Test]
    public void KV03_SaveChanges_PartialUpdate_RetainsUnmodifiedRecords()
    {
        var store = CreateStore();
        var full = new Dictionary<uint, TestEcidRecord>
        {
            [101] = new(101, "T3Timeout", 45.0, "sec"),
            [102] = new(102, "T5Timeout", 10.0, "sec"),
            [103] = new(103, "T6Timeout", 5.0, "sec")
        };
        store.SaveChanges(full.ToList(), full);

        // 仅修改 102
        var updated102 = new TestEcidRecord(102, "T5Timeout", 25.0, "sec");
        full[102] = updated102;
        store.SaveChanges(new[] { new KeyValuePair<uint, TestEcidRecord>(102, updated102) }, full);

        var reloaded = CreateStore().LoadAll();
        Assert.That(reloaded.Count, Is.EqualTo(3));
        Assert.That(reloaded[101].Value, Is.EqualTo(45.0));
        Assert.That(reloaded[102].Value, Is.EqualTo(25.0));
        Assert.That(reloaded[103].Value, Is.EqualTo(5.0));
    }

    [Test]
    public void KV04_MultipleNamespaces_AreStrictlyIsolated()
    {
        var ecidStore = CreateStore("ns_ecid");
        var alarmStore = CreateStore("ns_alarm");

        var recA = new TestEcidRecord(1, "EcidOne", 10, "A");
        var recB = new TestEcidRecord(1, "AlarmOne", 99, "B");

        ecidStore.SaveChanges(
            new[] { new KeyValuePair<uint, TestEcidRecord>(1, recA) },
            new Dictionary<uint, TestEcidRecord> { [1] = recA });

        alarmStore.SaveChanges(
            new[] { new KeyValuePair<uint, TestEcidRecord>(1, recB) },
            new Dictionary<uint, TestEcidRecord> { [1] = recB });

        Assert.That(CreateStore("ns_ecid").LoadAll()[1].Name, Is.EqualTo("EcidOne"));
        Assert.That(CreateStore("ns_alarm").LoadAll()[1].Name, Is.EqualTo("AlarmOne"));
    }

    [Test]
    public void KV05_JsonStore_AtomicWrite_LeavesNoTempFiles()
    {
        if (_backendType != "json") Assert.Ignore("JSON backend specific test");

        var store = CreateStore("atomic_test");
        var dict = new Dictionary<uint, TestEcidRecord>();

        for (uint i = 1; i <= 20; i++)
        {
            dict[i] = new TestEcidRecord(i, $"Param_{i}", i * 1.5, "mm");
            store.SaveChanges(new[] { new KeyValuePair<uint, TestEcidRecord>(i, dict[i]) }, dict);
        }

        var tmpFiles = Directory.GetFiles(TempDirectory, "*.tmp");
        Assert.That(tmpFiles, Is.Empty);
        Assert.That(File.Exists(GetTempFilePath("atomic_test.json")), Is.True);
    }

    [Test]
    public void KV06_SqliteStore_TransactionRollback_OnFailure()
    {
        if (_backendType != "sqlite") Assert.Ignore("SQLite transaction specific test");

        // 构造一个格式化键时在第 2 条抛异常的 Store，验证事务原子回滚
        var faultyStore = new RelationalDbSnapshotStore<uint, TestEcidRecord>(
            CreateSqliteConnection,
            "tx_rollback",
            id => id == 2 ? throw new InvalidOperationException("Simulated failure on key 2") : id.ToString(),
            uint.Parse);

        var batch = new Dictionary<uint, TestEcidRecord>
        {
            [1] = new(1, "First", 1, "u"),
            [2] = new(2, "Second", 2, "u")
        };

        Assert.Throws<InvalidOperationException>(() => faultyStore.SaveChanges(batch.ToList(), batch));

        // 正常 Store 查询该命名空间应为空（第 1 条也已回滚）
        var verifyStore = CreateStore("tx_rollback");
        Assert.That(verifyStore.LoadAll(), Is.Empty);
    }
}

