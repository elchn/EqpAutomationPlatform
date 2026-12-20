using System;
using System.Collections.Generic;
using System.Text;


using Eqp.Core.Abstractions.Persistence;
using Eqp.Core.Abstractions.Spooling;
using Eqp.Core.Engine.Persistence;
using NUnit.Framework;

namespace Eqp.Core.Tests.Units.Components.Persistence;

[TestFixture("jsonl")]
[TestFixture("sqlite")]
public sealed class SpoolQueueStoreContractTests : PersistenceTestFixtureBase
{
    private readonly string _backendType;

    public SpoolQueueStoreContractTests(string backendType)
    {
        _backendType = backendType;
    }

    private IPersistentQueueStore<SpooledMessageRecord> CreateQueueStore()
    {
        var queueFactory = new PersistentQueueStoreFactory<SpooledMessageRecord>();
        return _backendType switch
        {
            "jsonl" => queueFactory.Create("json", new PersistentQueueStoreContext(
                GetTempFilePath("spool_queue.jsonl"))),

            "sqlite" => queueFactory.Create("db", new PersistentQueueStoreContext(
                PrimaryTarget: $"Data Source={GetTempFilePath("spool_queue.db")}",
                Namespace: "contract_spool_queue",
                DbConnectionFactory: cs => new Microsoft.Data.Sqlite.SqliteConnection(cs))),

            _ => throw new NotSupportedException(_backendType)
        };
    }

    private static SpooledMessageRecord MakeRecord(long seq, byte s = 6, byte f = 11) => new()
    {
        SequenceId = seq,
        TimestampUtc = DateTime.UtcNow,
        Stream = s,
        Function = f,
        SerializedBodyJson = $"{{\"CEID\":{seq}}}"
    };

    [Test]
    public void SQ01_EnqueueAndReload_MaintainsStrictFifoOrder()
    {
        var store = CreateQueueStore();
        store.Enqueue(MakeRecord(1), 100, true, out _);
        store.Enqueue(MakeRecord(2), 100, true, out _);
        store.Enqueue(MakeRecord(3), 100, true, out _);

        var reloaded = CreateQueueStore().LoadAll();
        Assert.That(reloaded.Select(r => r.SequenceId), Is.EqualTo(new long[] { 1, 2, 3 }));
        Assert.That(reloaded[0].SerializedBodyJson, Is.EqualTo("{\"CEID\":1}"));
    }

    [Test]
    public void SQ02_EnqueueWithinCapacity_NeverEvicts()
    {
        var store = CreateQueueStore();
        for (long i = 1; i <= 3; i++)
        {
            store.Enqueue(MakeRecord(i), maxCapacity: 3, overwriteOnFull: true, out bool evicted);
            Assert.That(evicted, Is.False);
        }

        Assert.That(CreateQueueStore().LoadAll().Count, Is.EqualTo(3));
    }

    [Test]
    public void SQ03_EnqueueWhenFull_OverwriteMode_EvictsOldestPersistently()
    {
        var store = CreateQueueStore();
        store.Enqueue(MakeRecord(1), 3, true, out _);
        store.Enqueue(MakeRecord(2), 3, true, out _);
        store.Enqueue(MakeRecord(3), 3, true, out _);

        // 第 4 条触发环形淘汰
        store.Enqueue(MakeRecord(4), 3, overwriteOnFull: true, out bool evicted);
        Assert.That(evicted, Is.True);

        // 模拟重启加载：Seq 1 必须彻底消失，仅剩 2, 3, 4
        var reloaded = CreateQueueStore().LoadAll();
        Assert.That(reloaded.Select(r => r.SequenceId), Is.EqualTo(new long[] { 2, 3, 4 }));
    }

    [Test]
    public void SQ04_EnqueueWhenFull_DiscardMode_DropsNewItemPersistently()
    {
        var store = CreateQueueStore();
        store.Enqueue(MakeRecord(1), 3, false, out _);
        store.Enqueue(MakeRecord(2), 3, false, out _);
        store.Enqueue(MakeRecord(3), 3, false, out _);

        store.Enqueue(MakeRecord(4), 3, overwriteOnFull: false, out bool evicted);
        Assert.That(evicted, Is.False);

        var reloaded = CreateQueueStore().LoadAll();
        Assert.That(reloaded.Select(r => r.SequenceId), Is.EqualTo(new long[] { 1, 2, 3 }));
    }

    [Test]
    public void SQ05_RemoveHead_PreventsDuplicateDeliveryAfterRestart()
    {
        var store = CreateQueueStore();
        store.Enqueue(MakeRecord(10), 100, true, out _);
        store.Enqueue(MakeRecord(11), 100, true, out _);
        store.Enqueue(MakeRecord(12), 100, true, out _);

        // 模拟 Host ACK 确认了 Seq 10，随后断电重启
        store.RemoveHead(10);

        var reloaded = CreateQueueStore().LoadAll();
        Assert.That(reloaded.Select(r => r.SequenceId), Is.EqualTo(new long[] { 11, 12 }));
    }

    [Test]
    public void SQ06_JsonlCompactionThreshold_MaintainsExactCountOnRestart()
    {
        if (_backendType != "jsonl") Assert.Ignore("JSONL compaction threshold specific test");

        var store = CreateQueueStore();
        for (long i = 1; i <= 150; i++)
            store.Enqueue(MakeRecord(i), 500, true, out _);

        // 连续确认删除前 120 条（跨越 50 次压缩阈值）
        for (long i = 1; i <= 120; i++)
            store.RemoveHead(i);

        var reloaded = CreateQueueStore().LoadAll();
        Assert.That(reloaded.Count, Is.EqualTo(30));
        Assert.That(reloaded.First().SequenceId, Is.EqualTo(121));
        Assert.That(reloaded.Last().SequenceId, Is.EqualTo(150));
    }

    [Test]
    public void SQ07_Clear_RemovesAllRecordsPersistently()
    {
        var store = CreateQueueStore();
        for (long i = 1; i <= 5; i++)
            store.Enqueue(MakeRecord(i), 100, true, out _);

        store.Clear();

        Assert.That(CreateQueueStore().LoadAll(), Is.Empty);
    }

    [Test]
    public void SQ08_JsonlAtomicUpdate_LeavesNoTempFilesAndFiltersSingleDeleteOnRestart()
    {
        if (_backendType != "jsonl") Assert.Ignore("JSONL atomic persistence specific test");

        var store = CreateQueueStore();
        // 1. 入队 3 条
        store.Enqueue(MakeRecord(101), 100, true, out _);
        store.Enqueue(MakeRecord(102), 100, true, out _);
        store.Enqueue(MakeRecord(103), 100, true, out _);

        // 2. 删除 1 条（触发原子重写）
        store.RemoveHead(101);

        // 3. 验证目录中绝无残余的 .tmp 临时文件
        var tmpFiles = Directory.GetFiles(TempDirectory, "*.tmp");
        Assert.That(tmpFiles, Is.Empty, "Atomic update must not leave any .tmp files behind.");

        // 4. 模拟断电重启后重新加载：101 必须已清除，仅剩 102, 103
        var restartedStore = CreateQueueStore();
        var reloaded = restartedStore.LoadAll();
        Assert.That(reloaded.Select(r => r.SequenceId), Is.EqualTo(new long[] { 102, 103 }));

        // 5. 重启后继续入队新消息 104，验证顺序与持久化正常
        restartedStore.Enqueue(MakeRecord(104), 100, true, out _);
        var finalReload = CreateQueueStore().LoadAll();
        Assert.That(finalReload.Select(r => r.SequenceId), Is.EqualTo(new long[] { 102, 103, 104 }));
    }
}
