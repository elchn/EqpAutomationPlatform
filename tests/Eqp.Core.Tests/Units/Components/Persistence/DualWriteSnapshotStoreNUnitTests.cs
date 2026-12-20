using System;
using System.Collections.Generic;
using System.Text;
using Eqp.Core.Engine.Persistence;
using Eqp.Core.Abstractions.Persistence;
using NUnit.Framework;

namespace Eqp.Core.Tests.Units.Components.Persistence;


[TestFixture]
public sealed class DualWriteSnapshotStoreTests : PersistenceTestFixtureBase
{
    private RelationalDbSnapshotStore<string, string> CreatePrimaryDb() =>
        new(CreateSqliteConnection, "dual_ns", k => k, k => k);

    private JsonFileSnapshotStore<string, string> CreateSecondaryJson() =>
        new(GetTempFilePath("legacy_secondary.json"));

    [Test]
    public void DW01_LoadAll_AutoBackfillsLegacyJsonToPrimaryDb()
    {
        var logs = new List<string>();
        var secondary = CreateSecondaryJson();
        var legacyData = new Dictionary<string, string>
        {
            ["Mode"] = "ONLINE_REMOTE",
            ["BaudRate"] = "9600"
        };
        secondary.SaveChanges(legacyData.ToList(), legacyData);

        var primary = CreatePrimaryDb();
        var dualStore = new DualWriteSnapshotStore<string, string>(
            primary, secondary, DualWriteMigrationMode.DualWriteWithAutoBackfill, logger: logs.Add);

        var loaded = dualStore.LoadAll();

        Assert.That(loaded.Count, Is.EqualTo(2));
        Assert.That(loaded["Mode"], Is.EqualTo("ONLINE_REMOTE"));
        // 验证主库 DB 已被自动回填
        Assert.That(primary.LoadAll().Count, Is.EqualTo(2));
        Assert.That(logs.Any(l => l.Contains("[PERSISTENCE MIGRATION]")), Is.True);
    }

    [Test]
    public void DW02_SaveChanges_SynchronizesBothPrimaryAndSecondary()
    {
        var primary = CreatePrimaryDb();
        var secondary = CreateSecondaryJson();
        var dualStore = new DualWriteSnapshotStore<string, string>(primary, secondary);

        var snapshot = new Dictionary<string, string> { ["Recipe"] = "ETCH_01" };
        dualStore.SaveChanges(snapshot.ToList(), snapshot);

        Assert.That(primary.LoadAll()["Recipe"], Is.EqualTo("ETCH_01"));
        Assert.That(secondary.LoadAll()["Recipe"], Is.EqualTo("ETCH_01"));
    }

    [Test]
    public void DW03_LoadAll_DetectsDriftAndPrefersPrimary()
    {
        var logs = new List<string>();
        var primary = CreatePrimaryDb();
        var secondary = CreateSecondaryJson();

        primary.SaveChanges(
            new[] { new KeyValuePair<string, string>("Key1", "PrimaryValue") },
            new Dictionary<string, string> { ["Key1"] = "PrimaryValue" });

        secondary.SaveChanges(
            new[] { new KeyValuePair<string, string>("Key1", "StaleSecondaryValue") },
            new Dictionary<string, string> { ["Key1"] = "StaleSecondaryValue" });

        var dualStore = new DualWriteSnapshotStore<string, string>(primary, secondary, logger: logs.Add);
        var loaded = dualStore.LoadAll();

        Assert.That(loaded["Key1"], Is.EqualTo("PrimaryValue"));
        Assert.That(logs.Any(l => l.Contains("[PERSISTENCE DRIFT]")), Is.True);
    }

    [Test]
    public void DW04_StrictMode_ThrowsWhenSecondaryWriteFails()
    {
        var primary = CreatePrimaryDb();
        var failingSecondary = new FailingSnapshotStoreStub();
        var dualStore = new DualWriteSnapshotStore<string, string>(
            primary, failingSecondary, DualWriteMigrationMode.DualWriteWithAutoBackfill);

        var snapshot = new Dictionary<string, string> { ["K"] = "V" };
        Assert.Throws<IOException>(() => dualStore.SaveChanges(snapshot.ToList(), snapshot));
    }

    [Test]
    public void DW05_ShadowMode_DegradesGracefullyWhenSecondaryWriteFails()
    {
        var logs = new List<string>();
        var primary = CreatePrimaryDb();
        var failingSecondary = new FailingSnapshotStoreStub();
        var dualStore = new DualWriteSnapshotStore<string, string>(
            primary, failingSecondary, DualWriteMigrationMode.PrimaryWithShadowBackup, logger: logs.Add);

        var snapshot = new Dictionary<string, string> { ["K"] = "V" };
        Assert.DoesNotThrow(() => dualStore.SaveChanges(snapshot.ToList(), snapshot));
        Assert.That(primary.LoadAll()["K"], Is.EqualTo("V"));
        Assert.That(logs.Any(l => l.Contains("[PERSISTENCE SHADOW WARN]")), Is.True);
    }

    private sealed class FailingSnapshotStoreStub : IKeyValueSnapshotStore<string, string>
    {
        public IReadOnlyDictionary<string, string> LoadAll() => new Dictionary<string, string>();
        public void SaveChanges(IReadOnlyCollection<KeyValuePair<string, string>> c, IReadOnlyDictionary<string, string> f)
            => throw new IOException("Disk read-only");
    }
}
