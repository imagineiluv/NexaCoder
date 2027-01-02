using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using NexaDB.Data.Abstractions.Models;
using NexaDB.Data.Sqlite;

namespace NexaSwarmer.Core
{
    // NexaDB owns both the provider query execution and the transaction boundary.
    // The JSON payload is a versioned domain snapshot, not a second independent job store.
    internal sealed class NexaDbJobPersistence
    {
        readonly DatabaseEndpoint endpoint;
        readonly SqliteQueryExecutor query = new SqliteQueryExecutor();
        readonly SqliteTransactionManager transactions = new SqliteTransactionManager();

        public NexaDbJobPersistence(string root)
        {
            string file = Path.Combine(root, "jobs.db");
            if (File.Exists(file) && (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Unsafe job database path.");
            var connection = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            { DataSource = file, Pooling = false, DefaultTimeout = 5 };
            endpoint = new DatabaseEndpoint("nexaswarmer-jobs", DatabaseProviderKind.Sqlite, connection.ConnectionString);
        }

        public (IReadOnlyDictionary<string,string> Jobs, IReadOnlyList<WorkflowRecord> Workflows) Initialize(Func<IReadOnlyDictionary<string,string>> readLegacy, bool allowInitialImport)
        {
            return transactions.ExecuteInTransaction(endpoint, (connection, transaction) =>
            {
                int Execute(string sql, params QueryParameter[] args) => query.ExecuteNonQuery(connection, transaction, new QueryRequest(sql, args));
                QueryResult Read(string sql) => query.ExecuteReader(connection, transaction, new QueryRequest(sql));
                // Migration marker and all imported rows commit together; never overwrite original JSON.
                var legacy = readLegacy();
                string fingerprint = LegacyFingerprint(legacy);
                // An existing migration receipt means the store must already have
                // both tables and schema metadata. Never recreate a lost table.
                if (allowInitialImport)
                {
                    Execute("CREATE TABLE IF NOT EXISTS swarm_metadata (name TEXT PRIMARY KEY NOT NULL, value TEXT NOT NULL)");
                    Execute("CREATE TABLE IF NOT EXISTS swarm_jobs (id TEXT PRIMARY KEY NOT NULL, payload TEXT NOT NULL)");
                }
                else if (Read("SELECT name FROM sqlite_master WHERE type='table' AND name IN ('swarm_metadata','swarm_jobs')").Rows.Count != 2)
                    throw new InvalidDataException("Migrated job database schema missing; restore verified backup.");
                var meta = Read("SELECT value FROM swarm_metadata WHERE name='schema'");
                if (meta.Rows.Count == 0)
                {
                    if (!allowInitialImport) throw new InvalidDataException("Migrated job database schema marker missing; restore verified backup.");
                    if (Read("SELECT id FROM swarm_jobs LIMIT 1").Rows.Count != 0)
                        throw new InvalidDataException("Unversioned nonempty job database.");
                    foreach (var row in legacy)
                        Execute("INSERT INTO swarm_jobs(id,payload) VALUES(@id,@payload)", new QueryParameter("@id", row.Key), new QueryParameter("@payload", row.Value));
                    Execute("INSERT INTO swarm_metadata(name,value) VALUES('schema','1')");
                    Execute("INSERT INTO swarm_metadata(name,value) VALUES('legacyDigest',@digest)", new QueryParameter("@digest", fingerprint));
                }
                else if (meta.Rows.Count != 1 || (!Equals(meta.Rows[0]["value"], "1") && !Equals(meta.Rows[0]["value"], "2")))
                    throw new InvalidDataException("Unsupported job database schema.");
                var imported = Read("SELECT value FROM swarm_metadata WHERE name='legacyDigest'");
                if (imported.Rows.Count != 1 || !Equals(imported.Rows[0]["value"], fingerprint))
                    throw new InvalidDataException("Legacy jobs changed after migration; preserve both stores and inspect.");
                var result = new Dictionary<string,string>(StringComparer.Ordinal);
                foreach (var row in Read("SELECT id,payload FROM swarm_jobs").Rows)
                    result.Add((string)row["id"]!, (string)row["payload"]!);
                // Schema2 extension commits in the same migration transaction. On schema2
                // reopen a missing table is corruption, never silently recreate it.
                bool hasWorkflowTable = Read("SELECT name FROM sqlite_master WHERE type='table' AND name='swarm_workflows'").Rows.Count == 1;
                if (meta.Rows.Count == 0 || Equals(meta.Rows[0]["value"], "1"))
                {
                    if (hasWorkflowTable) throw new InvalidDataException("Unexpected workflow table in schema1.");
                    Execute("CREATE TABLE swarm_workflows (kind TEXT NOT NULL,id TEXT NOT NULL,payload TEXT NOT NULL,PRIMARY KEY(kind,id))");
                    Execute("UPDATE swarm_metadata SET value='2' WHERE name='schema'");
                }
                else if (!hasWorkflowTable) throw new InvalidDataException("Migrated workflow schema missing.");
                var workflows = Read("SELECT kind,id,payload FROM swarm_workflows").Rows.Select(row =>
                    new WorkflowRecord((string)row["kind"]!, (string)row["id"]!, (string)row["payload"]!)).ToArray();
                return (Jobs: (IReadOnlyDictionary<string,string>)result, Workflows: (IReadOnlyList<WorkflowRecord>)workflows);
            });
        }

        static string LegacyFingerprint(IReadOnlyDictionary<string,string> jobs)
        {
            using var sha = SHA256.Create();
            var manifest = new StringBuilder();
            foreach (var row in jobs.OrderBy(p => p.Key, StringComparer.Ordinal))
                manifest.Append(row.Key).Append(':').Append(Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(row.Value)))).Append('\n');
            return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(manifest.ToString())));
        }

        public void SaveWorkflowBatch(IReadOnlyList<WorkflowRecord> records, IReadOnlyDictionary<string,string> insertedJobs)
        {
            transactions.ExecuteInTransaction(endpoint, (connection, transaction) =>
            {
                foreach (var record in records)
                {
                    string sql = record.Update
                        ? "UPDATE swarm_workflows SET payload=@payload WHERE kind=@kind AND id=@id"
                        : "INSERT INTO swarm_workflows(kind,id,payload) VALUES(@kind,@id,@payload)";
                    int rows = query.ExecuteNonQuery(connection, transaction, new QueryRequest(sql,
                        new[] { new QueryParameter("@kind", record.Kind), new QueryParameter("@id", record.Key), new QueryParameter("@payload", record.Payload) }));
                    if (rows != 1) throw new IOException("Workflow record count mismatch.");
                }
                foreach (var job in insertedJobs)
                {
                    int rows = query.ExecuteNonQuery(connection, transaction, new QueryRequest(
                        "INSERT INTO swarm_jobs(id,payload) VALUES(@id,@payload)",
                        new[] { new QueryParameter("@id", job.Key), new QueryParameter("@payload", job.Value) }));
                    if (rows != 1) throw new IOException("Workflow job insert count mismatch.");
                }
                return true;
            });
        }


        public void Save(string id, string payload)
        {
            transactions.ExecuteInTransaction(endpoint, (connection, transaction) =>
            {
                int rows = query.ExecuteNonQuery(connection, transaction, new QueryRequest(
                    "INSERT INTO swarm_jobs(id,payload) VALUES(@id,@payload) ON CONFLICT(id) DO UPDATE SET payload=excluded.payload",
                    new[] { new QueryParameter("@id", id), new QueryParameter("@payload", payload) }));
                if (rows != 1) throw new IOException("Job database did not persist exactly one row.");
                return rows;
            });
        }
    }
}


