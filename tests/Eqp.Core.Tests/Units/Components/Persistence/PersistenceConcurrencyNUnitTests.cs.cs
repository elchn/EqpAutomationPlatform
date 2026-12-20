using System;
using System.Collections.Generic;
using System.Text;
using Eqp.Core.Engine.Persistence;
using Eqp.Core.Abstractions.Spooling;
using NUnit.Framework;
using System.Text.Json;

namespace Eqp.Core.Tests.Units.Components.Persistence;


[TestFixture]
public sealed class PersistenceConcurrencyNUnitTests : PersistenceTestFixtureBase
{
    [Test]
    public async Task CC01_SqliteSnapshotStore_HandlesHighConcurrencyReadsAndWrites()
    {
        var store = new RelationalDbSnapshotStore<int, string>(
            CreateSqliteConnection, "concurrent_ns", k => k.ToString(), int.Parse);

        var tasks = Enumerable.Range(0, 16).Select(workerId => Task.Run(() =>
        {
            for (int iter = 0; iter < 30; iter++)
            {
                int key = workerId * 100 + iter;
                string val = $"W{workerId}_I{iter}";
                var single = new Dictionary<int, string> { [key] = val };
                store.SaveChanges(single.ToList(), single);

                if (iter % 5 == 0)
                {
                    _ = store.LoadAll();
                }
            }
        }));

        await Task.WhenAll(tasks);

        var finalAll = store.LoadAll();
        Assert.That(finalAll.Count, Is.EqualTo(16 * 30));
    }

    [Test]
    public async Task CC02_SpoolQueueStore_ConcurrentProducerAndConsumer_MaintainsConsistency()
    {
        string dbPath = GetTempFilePath("spool_queue.db");
        string connStr = $"Data Source={dbPath}";

        var queueFactory = new PersistentQueueStoreFactory<SpooledMessageRecord>();
        var queueStore = queueFactory.Create("db", new PersistentQueueStoreContext(
            PrimaryTarget: connStr,
            Namespace: "test_spool_queue",
            DbConnectionFactory: cs => new Microsoft.Data.Sqlite.SqliteConnection(cs)));

        const int totalMessages = 150;
        int acknowledgedCount = 0;

        var producer = Task.Run(() =>
        {
            for (long seq = 1; seq <= totalMessages; seq++)
            {
                queueStore.Enqueue(new SpooledMessageRecord
                {
                    SequenceId = seq,
                    TimestampUtc = DateTime.UtcNow,
                    Stream = 6,
                    Function = 11,
                    SerializedBodyJson = "{}"
                }, maxCapacity: 1000, overwriteOnFull: true, out _);
            }
        });

        var consumer = Task.Run(async () =>
        {
            long nextToAck = 1;
            while (nextToAck <= 80) // 消费确认前 80 条
            {
                var items = queueStore.LoadAll();
                if (items.Any(x => x.SequenceId == nextToAck))
                {
                    queueStore.RemoveHead(nextToAck);
                    nextToAck++;
                    acknowledgedCount++;
                }
                else
                {
                    await Task.Delay(5);
                }
            }
        });

        await Task.WhenAll(producer, consumer);

        var remaining = queueStore.LoadAll();
        Assert.That(acknowledgedCount, Is.EqualTo(80));
        Assert.That(remaining.Count, Is.EqualTo(totalMessages - 80));
        Assert.That(remaining.First().SequenceId, Is.EqualTo(81));
    }

    [Test]
    public void CC03_JsonFileSnapshotStore_ThrowsJsonExceptionOnCorruptedFile()
    {
        string corruptedPath = GetTempFilePath("corrupted.json");
        File.WriteAllText(corruptedPath, "{ \"101\": { \"Id\": 101, \"Name\": \"Broken_Truncated");

        var store = new JsonFileSnapshotStore<uint, TestEcidRecord>(corruptedPath);

        Assert.Throws<JsonException>(() => store.LoadAll());
    }
}
