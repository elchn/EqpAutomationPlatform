using System;
using System.Collections.Generic;
using System.Text;
using Eqp.Core.Abstractions.Persistence;
using NUnit.Framework;
using Eqp.Core.Engine.Persistence;

namespace Eqp.Core.Tests.Units.Components.Persistence;


public sealed record TestAuditEntry(DateTime OccurredAtUtc, string Actor, string Action);

[TestFixture]
public sealed class AppendLogAndFactoryNUnitTests : PersistenceTestFixtureBase
{
    [Test]
    public void AL01_AppendAndQuery_FiltersByTimeWindowAndOrdersDescending()
    {
        var store = new RelationalDbAppendLogStore<TestAuditEntry>(
            CreateSqliteConnection, "ecid_audit", e => e.OccurredAtUtc);

        var baseTime = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
        store.Append(new TestAuditEntry(baseTime.AddHours(-2), "Host", "OldChange"));
        store.Append(new TestAuditEntry(baseTime.AddHours(-1), "Local", "MidChange"));
        store.Append(new TestAuditEntry(baseTime, "Host", "LatestChange"));

        var results = store.Query(baseTime.AddMinutes(-90), baseTime);

        Assert.That(results.Count, Is.EqualTo(2));
        Assert.That(results[0].Action, Is.EqualTo("LatestChange"));
        Assert.That(results[1].Action, Is.EqualTo("MidChange"));
    }

    [Test]
    public void AL02_AppendLog_IsolatesByCategory()
    {
        var ecidLog = new RelationalDbAppendLogStore<TestAuditEntry>(
            CreateSqliteConnection, "cat_ecid", e => e.OccurredAtUtc);
        var alarmLog = new RelationalDbAppendLogStore<TestAuditEntry>(
            CreateSqliteConnection, "cat_alarm", e => e.OccurredAtUtc);

        var now = DateTime.UtcNow;
        ecidLog.Append(new TestAuditEntry(now, "Host", "ECID_MOD"));
        alarmLog.Append(new TestAuditEntry(now, "Eqp", "ALARM_SET"));

        var ecidResults = ecidLog.Query(now.AddMinutes(-5), now.AddMinutes(5));
        Assert.That(ecidResults.Count, Is.EqualTo(1));
        Assert.That(ecidResults[0].Action, Is.EqualTo("ECID_MOD"));
    }

    [Test]
    public void AL03_Query_RespectsLimitParameter()
    {
        var store = new RelationalDbAppendLogStore<TestAuditEntry>(
            CreateSqliteConnection, "limit_cat", e => e.OccurredAtUtc);

        var baseTime = DateTime.UtcNow.AddMinutes(-30);
        for (int i = 0; i < 20; i++)
            store.Append(new TestAuditEntry(baseTime.AddSeconds(i), "Host", $"Action_{i}"));

        var top5 = store.Query(baseTime.AddMinutes(-1), baseTime.AddMinutes(5), limit: 5);
        Assert.That(top5.Count, Is.EqualTo(5));
        Assert.That(top5[0].Action, Is.EqualTo("Action_19"));
    }

    [Test]
    public void AL04_AppendLog_NormalizesNonUtcOffsetsAccurately()
    {
        var store = new RelationalDbAppendLogStore<TestAuditEntry>(
            CreateSqliteConnection, "tz_cat", e => e.OccurredAtUtc);

        var utcTime = new DateTime(2026, 12, 20, 8, 0, 0, DateTimeKind.Utc);
        // 传入带 +08:00 偏移的本地时间（等价于 UTC 08:00）
        var localTime = new DateTimeOffset(2026, 12, 20, 16, 0, 0, TimeSpan.FromHours(8)).LocalDateTime;

        store.Append(new TestAuditEntry(localTime, "Operator", "OffsetTest"));

        var queried = store.Query(utcTime.AddMinutes(-1), utcTime.AddMinutes(1));
        Assert.That(queried.Count, Is.EqualTo(1));
        Assert.That(queried[0].Action, Is.EqualTo("OffsetTest"));
    }

    [Test]
    public void FC01_And_FC02_FactoryCreatesBuiltInJsonDbAndDualWriteStores()
    {
        var factory = new SnapshotStoreFactory<string, string>();

        var jsonCtx = new SnapshotStoreContext<string>(GetTempFilePath("f.json"), "ns1", k => k, k => k);
        Assert.That(factory.Create("json", jsonCtx), Is.InstanceOf<JsonFileSnapshotStore<string, string>>());

        var dbCtx = new SnapshotStoreContext<string>(
            SqliteConnectionString, "ns1", k => k, k => k,
            DbConnectionFactory: _ => CreateSqliteConnection());
        Assert.That(factory.Create("db", dbCtx), Is.InstanceOf<RelationalDbSnapshotStore<string, string>>());

        var dualCtx = dbCtx with { SecondaryTarget = GetTempFilePath("f_sec.json") };
        Assert.That(factory.Create("dual-write", dualCtx), Is.InstanceOf<DualWriteSnapshotStore<string, string>>());
    }

    [Test]
    public void FC03_And_FC04_FactorySupportsCustomProviderRegistrationAndGuardsDuplicates()
    {
        var factory = new SnapshotStoreFactory<string, string>();

        factory.RegisterProvider("custom-mem", _ => new JsonFileSnapshotStore<string, string>(GetTempFilePath("c.json")));
        var created = factory.Create("custom-mem", new SnapshotStoreContext<string>("", "ns", k => k, k => k));
        Assert.That(created, Is.Not.Null);

        // 重复注册抛 InvalidOperationException
        Assert.Throws<InvalidOperationException>(() =>
            factory.RegisterProvider("custom-mem", _ => created, overwrite: false));

        // 未知类型抛 NotSupportedException
        Assert.Throws<NotSupportedException>(() =>
            factory.Create("non-existent-provider", new SnapshotStoreContext<string>("", "ns", k => k, k => k)));
    }
}
