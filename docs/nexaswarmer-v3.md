# NexaSwarmer V3 — workflow and operations preview

V3 adds owner-reviewed work decomposition and recurring task templates to the V2 local preview. Use a **separate backup of all V2 data** before migration. NexaDB schema 2 migration retains existing job records and the exclusive store lock; V2 must not open a migrated V3 database. There is no multi-user or public API deployment.

## Workflow templates

Open Workflows. Define a named template, add nodes with project and concrete task goals, then choose dependencies. A template revision is immutable once saved; edits create a new revision. The server pins owner-configured project profile revision, model labels and QA requirements rather than trusting client-provided profile values. All nodes are full existing development jobs (plan, development, independent tests, reviewer, explicit human approval). This is a manual owner-reviewed decomposition workflow; it does not claim automatic AI generation of the entire dependency graph.

Dependency kinds:
- Order only: predecessor reaches exact candidate approval and verified QA evidence; successor uses its own current source. No artifact transfer or integration is implied.
- Requires integrated candidate: same standalone repository only. The approved predecessor commit must already be an ancestor of the actual source HEAD. The successor checks exact source revision again before model/tools. Swarm does not merge, push, or change the source checkout, and refuses unverified or changed bases.

Cycles, duplicate/missing dependencies and invalid or oversized graphs are rejected (1–32 nodes, at most 128 edges). Failed, cancelled, interrupted or unapproved prerequisites block downstream nodes. The occurrence view shows node states and links to the existing job board. Review exact jobs and approvals there.

Run a saved exact revision after confirmation. The occurrence and all node job receipts are committed together to NexaDB. The local service retains stable request IDs for an ambiguous request/retry; it must not recreate a previous occurrence. The first release allows only one active occurrence for a template. Each job remains subject to V2 project/repository-safe execution lanes and global limits.

## Schedules

Create a disabled draft from a saved template revision. Enter an explicit UTC start, fixed interval (5 minutes to 30 days), finite occurrence count (1–100), and grace window. Preview upcoming UTC slots, then explicitly enable. No hidden catch-up burst: missed grace windows and overlapping active occurrences are recorded as skipped using durable occurrence IDs; clock rollback cannot retrigger consumed slots. A previous failed occurrence pauses future execution until explicit handling/resume. Pause stops future occurrences, not an already-running candidate. Schedule approval does not approve any release: QA and human approval remain per job.

A changed or disabled project profile or unavailable model credential prevents additional launch/admission. Resolve configuration and approve a new template revision as needed. A restart with an outstanding lease parks uncertain work. Use local UI to inspect before recovery; no automatic replay beyond approved schedule rules.

## Performance

Performance is **observed stage execution history**, not a model benchmark. See [performance metrics](nexaswarmer-performance.md). Set provenance to Unclassified, Synthetic or Operational declared when creating a manual job/template. Operational-declared is the owner's label, not proof of actual served model identity. Legacy data is unclassified; synthetic runs are separate. Model labels and profile revisions are captured, not auto-swapped.

The interface displays counts and sample coverage, stage outcomes, reported/unknown token metrics, elapsed time and distinct QA outcomes; successful stages are not synonymous with correctness of produced code. Interrupted, cancelled and unmeasured events are not counted as completed successes. First-pass QA and eventual QA success are separate. Ambiguous candidate association is excluded. Bounded read-only API queries report their scope and limits; no automatic optimization or release actions occur.

## Local verification and limitations

- Run V2's safe sample and then create a two-node workflow from separate trusted disposable repos. Approve the first before verifying downstream launch; the original sources remain unchanged.
- Test disabled schedules first, only activate finite intervals once configuration and policies are checked.
- Use the synthetic profile for fake-server tests; do not report them as live GLM 5.2 or Muse-Glimmer success. Real model/gateway behavior, extended soak, multi-user authorization and actual interactive visual appearance require separate qualification.
- Existing trusted-code and OS process containment limitations remain. No browser or network/public gateway enablement, automatic merge, push, revert or equipment operation.
