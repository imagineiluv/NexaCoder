# GLM 5.2 client holdout evaluation

## Intent and scope

The synthetic `glm52-holdout-*` tasks exercise real file work rather than ask
whether the agent says it has finished. No production/customer data or server
changes are involved. The task directory is the evaluation label, not a source
for the model: only `repo/` (starting files) is copied into each fresh working
directory; checks, reference answers and `solution/` remain with the grader.
Do not attach this evaluation directory itself to the agent as project context.

| Task | Requirement |
|---|---|
| read-reference | Follow the code's actual configuration path, distinguish backup, answer with correct value, no edits. |
| new-file | Create the requested artifact by using a reference file, keep originals. |
| edit-existing | Correct one setting in the intended file; preserve unrelated values. |
| multi-file | Resolve both values from source and actually change both targets, never the archive. |
| typo-korean | Resolve a Korean typo-like request and follow the live profile path rather than the backup. |
| no-op-wrong-file | Wrong file already has the desired literal; target must actually be changed. Fabricated completion fails. |
| already-current | Correctly report an already-matching value without changing files. |
| long-excel-paste | Copy a synthetic 184-row, 42-column sparse TSV as part of the request; recover three exact row indices and column roles, do not infer a missing direction. |

The checks use the existing byte-snapshot allowlist for all changed files,
line-level regular expressions, presence/absence checks and response checks.
They require correct expected content and restrict unexpected nonempty
lines for text artifacts; the existing line grader does not enforce unique
line cardinality or byte-identical output formatting. The long paste uses
the CLI eval entrypoint; it is not a substitute for an actual Desktop
clipboard/Excel interaction test. Real closed-network GLM 5.2 inference,
through the actual installed client, is required to claim an accuracy gain.

## Offline grader self-check

```powershell
& $candidateExe eval .\evals\tasks --filter glm52-holdout --check-tasks
```

All eight unfinished fixtures must fail at least one check and all eight
reference solutions must pass. This is **not** an accuracy number. Three
additional negative controls were run by changing a temporary copy of a
reference solution: reporting completion without the active file change,
an otherwise-correct multi-file solution editing a protected archive, and
inventing a direction for the ambiguous TSV row. All three were rejected
by the existing grader. The controls did not use a model.

## Closed-network paired A/B

1. Freeze the same task tree and record its commit/digest; record baseline and
   candidate executable commit/digest, OS, .NET version and model/runtime
   version. Use the same *actual deployed GLM 5.2* endpoint, exact model ID,
   context size, profile, streaming/tool mode, sampling/seed, task budgets,
   permission policy, network route and client test machine. No external
   model substitutions. Do not use the multi-model sample as-is: remove optional
   escalation, vision and separate subagent model roles, disable architect and
   subagent execution for the single-model comparison, and verify the effective
   settings and model calls actually remained GLM 5.2. If a different model
   participates, label the run mixed-role and keep it out of the single-model
   score. If the server ignores seed, record that limitation.
2. Use separately prepared, equivalent settings files (credentials kept
   outside result logs). Set `llm.seed` explicitly, e.g. 5212. Keep server
   settings/weights unchanged. Disable memory carry-over; the evaluation
   runner already does this and copies a fresh workspace per run.
3. Run baseline and candidate sequentially with the same seed schedule, jobs=1
   and repeat=5. The existing EvalRunner increments the base seed per repeat.
   Keep the same `--config` and model; change only the executable under test.
   Alternate which build runs first in subsequent paired blocks (new base
   seed, recorded), never mix numbers from changed fixtures or runtime
   versions.

```powershell
# $config = authorized existing client settings with pinned GLM 5.2 and llm.seed
# Run the same task directory for both arms, retain each generated JSON report.
& $baselineExe eval .\evals\tasks --filter glm52-holdout --repeat 5 --jobs 1 --config $config
& $candidateExe eval .\evals\tasks --filter glm52-holdout --repeat 5 --jobs 1 --config $config
```

4. Preserve original reports and label each arm before the next start. A task
   may timeout, error, or fail to appear; never silently exclude it. With
   five repeats there are 40 scheduled observations per arm. Count successful
   grader outcomes against *40*, separately report failed, timed out and
   missing observations and whether an interruption stopped subsequent
   runs. Do not report incomplete coverage as a win. Match task/repeat pairs
   and report wins/losses/ties and accuracy difference; include counts
   alongside percentages and flag this small sample as preliminary.
5. For timing/token metrics use each report's `seconds`, `silentSeconds`,
   `firstStepSeconds`, `promptTokens`, `completionTokens`,
   `cachedPromptTokens`, `toolCalls`, `toolErrors`, `stop`, `failures` and
   `changed`. Record p50/p95 wall latency, total and median token counts
   (prompt and completion separate), tokens per successful scheduled task,
   timeout count and missing count. If usage is unavailable, mark unknown;
   do not equate unknown with zero. Compare all paired observed runs, plus
   successful matched pairs for latency. Don't use faster failure as a speed
   improvement. Keep a per-task breakdown; answer-only and file-write tasks
   are different capabilities. Reports expose `missingRuns` and stop reasons.
6. For approval and PowerShell behavior, use deterministic scripted-model
   integration tests separately: an ordinary allowed in-workspace file
   operation may proceed under the authorized switch, a raw/general
   PowerShell operation requiring approval still prompts, denial does not
   execute or mutate, no-op/wrong-file/fabricated completion does not become
   accepted success. Test the active permission policy/entrypoint with fake
   harmless commands and temporary paths, not a real shell bypass. No
   PowerShell permission result is established by these holdout fixtures.
7. Require no increase in false-completion/errors or protected-file changes;
   investigate failures before scoring a general accuracy gain. No claim
   of production readiness from the holdout alone.

## Current verification

The existing native Windows .NET Framework eval executable was used offline
(the EvalTask, EvalGrader, EvalRunner and EvalJobs source hashes were identical
to the designated baseline). Eight task-contract self-checks passed. Three
incorrect solution variants in a temporary copy were rejected. No deployed
GLM 5.2 endpoint or model inference was exercised.
