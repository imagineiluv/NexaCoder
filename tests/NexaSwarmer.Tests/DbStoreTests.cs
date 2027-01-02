using System;
using System.IO;
using System.Text.Json;
using NexaSwarmer.Core;
using Xunit;

namespace NexaSwarmer.Tests
{
    public sealed class DbStoreTests : IDisposable
    {
        readonly string root = Path.Combine(Path.GetTempPath(), "swarm-db-tests-" + Guid.NewGuid().ToString("N"));
        public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }
        [Fact]
        public void TransactionFailureParksStoreWithoutPublishingJob()
        {
            Directory.CreateDirectory(root);
            using (var store = new JobStore(root))
            {
                var query=new PerformanceQuery{FromUtc=DateTimeOffset.UtcNow.AddDays(-1),ToUtc=DateTimeOffset.UtcNow.AddDays(1)};
                Assert.Empty(store.PerformanceRuns(query).Rows);
                Assert.Empty(store.ListPage(0).Jobs);
                var cs = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = Path.Combine(root, "jobs.db"), Pooling = false };
                using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(cs.ConnectionString))
                {
                    connection.Open();
                    using var command = connection.CreateCommand();
                    command.CommandText = "CREATE TRIGGER fail_write BEFORE INSERT ON swarm_jobs BEGIN SELECT RAISE(ABORT,'fault injection'); END";
                    command.ExecuteNonQuery();
                }
                Assert.ThrowsAny<Exception>(() => store.Create("p", "must not exist"));
                Assert.Throws<InvalidOperationException>(() => store.List());
                Assert.Throws<InvalidOperationException>(() => store.PerformanceRuns(query));
                Assert.Throws<InvalidOperationException>(() => store.ListPage(0));
            }
            using var reopened = new JobStore(root);
            Assert.Empty(reopened.List());
        }

        [Fact]
        public void MissingMigratedDatabaseNeverFallsBackToOldJson()
        {
            Directory.CreateDirectory(root);
            var path = Path.Combine(root,"legacy.job.json");
            File.WriteAllText(path, JsonSerializer.Serialize(new Job { Id = "legacy", ProjectId = "p", Goal = "seed", Stage = Stage.Plan }, JobStore.Json));
            using (var store = new JobStore(root)) store.Cancel("legacy");
            File.Delete(Path.Combine(root,"jobs.db"));
            Assert.Throws<InvalidDataException>(() => { using var ignored = new JobStore(root); });
        }

        [Fact]
        public void EmptyMigratedDatabaseRefusesLegacyReplay()
        {
            Directory.CreateDirectory(root);
            var path = Path.Combine(root, "legacy.job.json");
            var legacy = JsonSerializer.Serialize(new Job { Id = "legacy", ProjectId = "p", Goal = "seed", Stage = Stage.Plan }, JobStore.Json);
            File.WriteAllText(path, legacy);
            using (var store = new JobStore(root))
            {
                store.Cancel("legacy");
                store.Create("p", "created after migration");
            }
            var database = Path.Combine(root, "jobs.db");
            File.WriteAllBytes(database, Array.Empty<byte>());
            Assert.Throws<InvalidDataException>(() => { using var ignored = new JobStore(root); });
            Assert.Equal(0, new FileInfo(database).Length);
            Assert.Equal(legacy, File.ReadAllText(path));
        }
        [Theory]
        [InlineData("DROP TABLE swarm_jobs")]
        [InlineData("DELETE FROM swarm_metadata WHERE name='schema'")]
        public void MissingMigratedSchemaRefusesRepair(string damage)
        {
            Directory.CreateDirectory(root);
            using (var store = new JobStore(root)) store.Create("p", "must be restored");
            var cs = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = Path.Combine(root, "jobs.db"), Pooling = false };
            using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(cs.ConnectionString))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = damage;
                command.ExecuteNonQuery();
            }
            Assert.Throws<InvalidDataException>(() => { using var ignored = new JobStore(root); });
        }
        [Fact]
        public void PageFiltersAndBoundsResults()
        {
            using var store = new JobStore(root);
            store.Create("alpha", "search needle");
            store.Create("alpha", "search needle");
            store.Create("beta", "search needle");
            store.Create("alpha", "other");
            var page = store.ListPage(1, 1, "alpha", Stage.Plan, "NEEDLE");
            Assert.Equal(2, page.Total);
            Assert.Single(page.Jobs);
            Assert.Equal("alpha", page.Jobs[0].ProjectId);
            Assert.Throws<ArgumentOutOfRangeException>(() => store.ListPage(0, 101));
        }

        [Fact]
        public void BoardCountsAreGlobalWhilePagedStatusAndSearchAreExact()
        {
            using var store = new JobStore(root);
            var alpha=store.Create("alpha", "needle one");
            var leased=store.ClaimNext()!;
            store.Cancel(leased.Id);
            var beta=store.Create("beta", "needle two");
            store.Create("gamma", "other one");
            var page=store.ListPage(0,1, status:"queued",boardSearch:"needle Plan",compact:true);
            Assert.Equal(1,page.Total); Assert.Equal(3,page.AllTotal);
            Assert.True(page.Compact);
            Assert.Equal(2,page.Counts.Queued); Assert.Equal(1,page.Counts.Cancelling);
            Assert.Equal(beta.Id,Assert.Single(page.Jobs).Id);
            Assert.Empty(store.ListPage(0,10,stage:Stage.Cancelled,status:"queued").Jobs);
            Assert.Single(store.ListPage(0,10,status:"cancelling").Jobs);
            store.ReleaseCancelled(alpha.Id,leased.Lease!);
            var next=store.ListPage(0,10,status:"cancelled",compact:true);
            Assert.Equal(1,next.Counts.Cancelled); Assert.Equal(0,next.Counts.Cancelling);
            Assert.Empty(Assert.Single(next.Jobs).History);
            Assert.NotEmpty(store.Get(alpha.Id).History);
            Assert.Empty(store.ListPage(0,10,search:"needle Plan").Jobs);
            Assert.Throws<ArgumentException>(()=>store.ListPage(0,10,status:"unknown"));
        }

        [Fact]
        public void ParallelClaimsParkAfterAnUncertainLeaseAndRestart()
        {
            string firstId, secondId;
            using (var store = new JobStore(root))
            {
                store.Create("p", "first");
                store.Create("q", "second");
                store.Create("z", "third");
                string Repo(string p) => @"C:\repo-" + p;
                var first = store.ClaimNext(2, Repo)!;
                var second = store.ClaimNext(2, Repo)!;
                firstId = first.Id;
                secondId = second.Id;
                store.Interrupt(first.Id, first.Lease!, "unexpected");
                Assert.Null(store.ClaimNext(3, Repo));
            }
            using var reopened = new JobStore(root);
            Assert.Equal(Stage.Interrupted, reopened.Get(firstId).Stage);
            Assert.Equal(Stage.Interrupted, reopened.Get(secondId).Stage);
            Assert.Null(reopened.ClaimNext(3, p => @"C:\repo-" + p));
        }

        [Fact]
        public void LegacySnapshotChangeAfterMigrationIsRejected()
        {
            Directory.CreateDirectory(root);
            var path = Path.Combine(root,"legacy.job.json");
            var job = new Job { Id = "legacy", ProjectId = "p", Goal = "seed", Stage = Stage.Plan };
            File.WriteAllText(path, JsonSerializer.Serialize(job, JobStore.Json));
            using (var store = new JobStore(root)) Assert.Single(store.List());
            job.Goal = "edited by old binary";
            File.WriteAllText(path, JsonSerializer.Serialize(job, JobStore.Json));
            Assert.Throws<InvalidDataException>(() => { using var ignored = new JobStore(root); });
        }

        [Fact]
        public void RepositoryIdentityRejectsLinkedWorktreeAndFindsStandaloneRoot()
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, ".git"), "gitdir: somewhere");
            Assert.Null(RepositoryLane.TryGetStandaloneKey(root));
            File.Delete(Path.Combine(root, ".git"));
            Directory.CreateDirectory(Path.Combine(root, ".git"));
            string? lane = RepositoryLane.TryGetStandaloneKey(root);
            Assert.False(string.IsNullOrEmpty(lane));
            Assert.Equal(lane, RepositoryLane.TryGetStandaloneKey(root + Path.DirectorySeparatorChar + "."));
        }

        [Fact]
        public void CorruptLegacyFileDoesNotCommitPartialMigration()
        {
            Directory.CreateDirectory(root);
            var path = Path.Combine(root,"first.job.json");
            File.WriteAllText(path, JsonSerializer.Serialize(new Job { Id = "first", ProjectId = "p", Goal = "seed", Stage = Stage.Plan }, JobStore.Json));
            var bad = Path.Combine(root,"other.job.json");
            File.WriteAllText(bad,"{");
            Assert.ThrowsAny<Exception>(() => new JobStore(root));
            File.WriteAllText(bad, JsonSerializer.Serialize(new Job { Id = "other", ProjectId = "p", Goal = "second", Stage = Stage.Plan }, JobStore.Json));
            using var store = new JobStore(root);
            Assert.Equal(2, store.List().Count);
        }
        [Fact]
        public void ParallelClaimCapsAndSharesRepositoryLane()
        {
            using var store = new JobStore(root);
            var first = store.Create("p", "seed");
            store.Create("P", "same project");
            store.Create("q", "same repo");
            var second = store.Create("z", "other repo");
            string Repository(string p) => p == "z" ? @"C:\z" : @"C:\repo";
            var a = store.ClaimNext(2, Repository)!;
            var b = store.ClaimNext(2, Repository)!;
            Assert.True(a.Id == second.Id || b.Id == second.Id);
            Assert.Null(store.ClaimNext(2, Repository));
        }
        [Fact]
        public void NestedOrUnverifiedRepositoryNeverSharesParallelLane()
        {
            using var store = new JobStore(root);
            store.Create("p", "seed");
            store.Create("q", "nested");
            store.Create("z", "unknown");
            string? Repository(string p) => p == "p" ? @"C:\repo" : p == "q" ? @"C:\repo\nested" : null;
            Assert.NotNull(store.ClaimNext(3, Repository));
            Assert.Null(store.ClaimNext(3, Repository));
        }

        [Fact]
        public void LegacyMigrationKeepsOriginalAndNeverReimportsIt()
        {
            Directory.CreateDirectory(root);
            var path = Path.Combine(root,"legacy.job.json");
            var job = new Job { Id = "legacy", ProjectId = "p", Goal = "seed", Stage = Stage.Plan, CreatedUtc = DateTimeOffset.UtcNow };
            var original = JsonSerializer.Serialize(job, JobStore.Json);
            File.WriteAllText(path, original);
            using (var store = new JobStore(root))
            {
                Assert.True(File.Exists(Path.Combine(root,"jobs.db")));
                Assert.Equal("seed", store.Get("legacy").Goal);
                store.Cancel("legacy");
            }
            Assert.Equal(original, File.ReadAllText(path));
            using var reopened = new JobStore(root);
            Assert.Equal(Stage.Cancelled, reopened.Get("legacy").Stage);
            Assert.Single(reopened.List());
        }
    }
}





