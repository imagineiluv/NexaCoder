# Executable recipe result checks (v1)

The original project and agent recipes give the model advice. Executable recipe checks are different: C# evaluates a reviewed JSON definition directly on local result artifacts. A recipe is read-only, never calls an LLM or MCP, never runs a command, and cannot write a file or contact an equipment endpoint.

From the repository root:

```powershell
nexacoder recipe check docs/recipes/examples/verify-workflow.json
```

The synthetic completed example contains a CSV with an explicitly unconfirmed direction and a JSON draft. The command returns JSON with a recipe digest, ordered step receipts, observed artifact hashes, attempt counts, and the exact asserted scope. Exit 0 means all required predicates passed, exit 1 means failed or unavailable, and invalid CLI arguments exit 2. A pass is evidence of those assertions, not an automatic judgment of an unstated natural-language requirement.

For goal execution, review the checker definition and pin its SHA-256 **before** giving a goal to the model:

```powershell
$sha = (Get-FileHash -Algorithm SHA256 docs/recipes/examples/verify-workflow.json).Hash
nexacoder run --goal --check "recipe docs/recipes/examples/verify-workflow.json sha256 $sha" "Generate the specified local draft; preserve UNKNOWN."
```

A changed recipe digest blocks the goal, including on resume. A missing or incorrect target artifact is a failed check. Other existing goal checks, judges, build and test tools, approvals and limits continue to apply. The CLI checker does not start a model or create a session. Ask/deny read policies fail closed in the standalone checker; goal checks use the session's ordinary permissions.

## Schema

The exact top-level fields are `version: 1` and `steps: [...] `. Each step has `id` (unique ASCII letters/digits/underscore/hyphen, 1–64), `kind`, optional `onFailure` (`stop` default, or `continue`), and for artifact checks optional `retry` (0–2, transient IO only). Continue collects later observations but does not make the failed step optional.

- `sha256`: relative workspace `path`, `expectedSha256` (64 hex). Checks exact bytes.
- `csv`: `path`, ordered unique `header` array, `rowCount` (data rows excluding header); optional `rows` array of `{"row":1,"values":["exact cell", "..."]}`, using 1-based data row numbers; optional `unknownCells` array with `row` and `column`, both 1-based. When supplied, UNKNOWN must occur at **exactly** those coordinates. CSV preserves empty cells, escaped quotes, commas, and newlines inside quoted fields. Header, width, order, cell strings, and UNKNOWN coordinates are checked literally. No direction is guessed.
- `json`: `path`, either `expected` for whole recursive equality, or `keys` (exact allowed root object keys) together with `values` (object mapping JSON pointers, e.g. `"/nested/a~1b"`, to expected values). Arrays are ordered, object key order is irrelevant, strings are exact, numbers use exact JSON representation, and duplicate properties are rejected.
- `build_receipt` and `test_receipt`: no path or retry; require an already-observed current, structured default-target native .NET check receipt in the same session. Test requires the full suite, nonzero cases, no skipped/failed cases and matching fingerprint. Custom commands, stale receipts or text saying "passed" are not receipts. These predicates cannot pass in a fresh standalone CLI, which intentionally never starts a build or test.

The result field `exactArtifact` is true only after a matching SHA, exact whole JSON, or every logical CSV data row and its header verified against explicit exact values. Partial JSON pointer and CSV-row checks are not whole-artifact evidence; neither is a build/test receipt. Every successful artifact observation is bound to the returned SHA-256 snapshot. This is not a claim that every aspect of the user's goal was specified by those predicates.

The entire schema is validated before any target file is read. Limits: 24 required steps, 64 KiB recipe, 2 MB per artifact (or lower configured file limit), 8 MB overall, 10,000 CSV data rows, 128 columns, 512 explicit rows, 1,024 UNKNOWN coordinates, 8,192 characters per cell, JSON depth 32. Text is strict UTF-8 (optional BOM) or BOM-tagged UTF-16, never a guessed ANSI encoding. Paths are literal and workspace-relative; traversal, root escapes, links/reparse points, alternate streams, Windows device names, network drives and internal Git/agent directories are blocked. On Windows the checker holds read-only handles with no write/delete share until the result is recorded. It does not assert that files remain unchanged after the result returns.
