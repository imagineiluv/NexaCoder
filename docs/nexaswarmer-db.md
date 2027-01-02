# NexaSwarmer durable local queue (NexaDB)

The job store uses **NexaDB.Aggregate 0.1.0-local.20261215**, whose netstandard2.0 assembly works with .NET Framework 4.8. Its source is pinned to NexaDB commit `f45b1f5523b937a4b01297747e84449a327a894c`. The aggregate is an opt-in distribution from the NexaDB source repository; do not substitute an unrelated NuGet package or mix the individual NexaDB provider packages with the aggregate. The actual persistence operations use NexaDB's `SqliteQueryExecutor` and `SqliteTransactionManager`.

## Restore/build
From the NexaCoder checkout, prepare the local feed with either the previously verified package (the script checks its SHA-256) or a clean, exact NexaDB checkout:

```powershell
.\scripts\Prepare-NexaSwarmerDb.ps1 -PackagePath C:\ApprovedPackages\NexaDB.Aggregate.0.1.0-local.20261215.nupkg
# Or: clone your NexaDB repository separately, then checkout:
# git checkout --detach f45b1f5523b937a4b01297747e84449a327a894c
.\scripts\Prepare-NexaSwarmerDb.ps1 -NexaDbCheckout C:\Dev\NexaDB -DotnetPath C:\Path\To\dotnet.exe
```

Source pack requires the NexaDB-pinned .NET 10 SDK in addition to the normal NexaCoder .NET Framework build. The source mode verifies the commit and resulting package manifest, builds both framework variants and records the exact output SHA256 (archives may differ by SDK/build metadata). Use `-OfflineFeed` for approved offline NexaDB source restore. The supplied package mode only accepts the known archive SHA256 `8446A3A3CB937081738AC5602CC907DCAA14CBF4AE9219633D454A172F02C62C`. The script writes into ignored `dist/nexadb-feed`, not a global feed. Restore other pinned NuGet dependencies from the approved feed/cache. A clean offline restore can explicitly set `/p:RestoreSources=<approved-feed>` and `/p:RestorePackagesPath=<isolated-package-cache>`. Do not use a package with an unverified origin.

Swarmer builds default to x64, and an explicit `/p:Platform=x86 /p:PlatformTarget=x86` selects x86 with the corresponding pinned native SQLite library. Build architectures to different output directories; do not mix their binaries. The other NexaCoder projects retain their existing platform defaults.

## Migration and recovery

Stop the old preview and back up the entire existing Swarmer data directory (profiles, jobs, runs, token). On first new server launch, all valid legacy job JSON snapshots import together in a single NexaDB transaction. Original JSON is left **unchanged as backup**, never updated again, and a migration manifest prevents re-import and detects edits by a stale binary. Follow current job state through the server/UI, not the legacy files. Never use old Swarmer against a migrated data directory; use an independent data directory for old previews. Do not remove legacy snapshots or `database.receipt`. A missing database after migration or a mismatched legacy manifest stops startup rather than reviving old jobs. Corrupt legacy JSON stops migration atomically. Do not delete or reset the database to recover; stop the server and preserve evidence first.

SQLite holds the durable domain snapshot/lease. Storage failure parks the store; uncertain leases are marked Interrupted on restart and require explicit inspection/retirement. There is no automatic replay or distributed execution guarantee. Back up the whole data directory only after stopping the server; a shared network path is not a supported database deployment.

## Parallelism and filtering

`server.json` field `maxParallelJobs` defaults to 1; integer range 1–4. Only confirmed distinct standalone local Git checkout roots can share lanes; same project, same canonical repository (drive aliases/short path names), nested paths, linked worktrees and unknown identities are blocked from concurrent execution. An uncertain execution parks admission globally. Already active workers still require explicit inspection and completion, not automatic replay. The job query endpoint `GET /api/v1/jobs/page?offset=0&limit=50&projectId=...&stage=...&search=...` returns filtered jobs plus total/offset/limit; limit 1–100 and search up to 256 characters. The original jobs endpoint remains compatible.

This is a single-host, single-owner store with an exclusive lock and bounded local concurrency, not yet an intranet multi-tenant distributed database or OS sandbox.

