# Verification evidence hardening

**Goal:** Keep tool exit, observed test-case evidence, scope, and current inputs distinct. A scoped pass is never a full-suite verdict.

## Implementation
- [x] Retain passed/skipped/failed TRX rows and look up test definitions by run-local IDs. Correlate cross-run case identity by source (including output framework path), full method name, display name, and observed row identity; ambiguity or missing source cannot prove the reproducer green.
- [x] Require the same exact reproduction filter before and after the fix; remember the failing row and original reproducer file hash. Related checks are supplementary.
- [x] Reject zero-test/no-TRX, all skipped, partially skipped, failing exit/result, and missing assemblies as completed verification. Custom commands are only scoped because their unfiltered invocation is not necessarily a suite.
- [x] Record full test evidence separately from scoped attempts; invalidate observed evidence when current input content differs, including JSON/YAML/configuration changes by external editors.
- [x] Mark input evidence unavailable on observed changes during execution or inaccessible/reparse build inputs. Verify again at report recording. CLI and WPF both receive the effective Core/tool outcome.
- [x] Add xUnit regression cases and portable actual-source checks.
- [ ] Run complete native Windows/.NET Framework 4.8 build/test and CLI/WPF acceptance.

## Limits / release gate
This is *working-tree observation*, not an immutable build snapshot, a proof of all transitive external dependencies, or a sandbox. The SHA-256 manifest covers known repository source/project/config/resource extensions, excludes generated state/output/package directories, and uses file-system notifications to detect transient edits when observed; notifications are not a guaranteed transactional journal. Build toolchain, environment, external references, custom inputs and generated outputs can vary. A release-strength check still needs a pinned dependency/toolchain manifest and an actual isolated immutable input snapshot with test artifacts. Expected test assembly/TFM sources discovered from project files must all provide case evidence for a full default-target check; unusual MSBuild output layouts and project discovery still need native integration validation. No secret contents are printed or stored in verification logs.

## Acceptance
- unfiltered nonempty success: evidence may be current;
- filtered success: no full-suite stamp; full verification still due;
- zero result / missing TRX / skipped cases / nonzero process: no proof of full pass;
- before-test exact red, after-test exact green: case proof only;
- sibling project/class name, different TFM/parameter, skipped/missing/still-red expected case: no reproduction proof;
- edit outside the agent journal or changed configuration: prior verdict invalid;
- observed transient A→B→A input mutation: invalidate run.
