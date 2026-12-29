# Explicit file-only mutation authority

A real repair modified a sibling test despite the user requiring a single production file. This is an authorization failure independently of the numerical result.

Normal build turns recognize narrowly phrased Korean and English explicit single-file mutation constraints, including quoted repository-relative paths. Ambiguous basenames and unsafe or unavailable paths fail closed. Ordinary multi-file and read-only requests remain unchanged.

The file boundary applies to actual tool arguments and actual file-write approval, with normal permission checks unchanged. Arbitrary commands, move/rename, integrations, and multi-file dispatch cannot broaden authority. Normal read/build/test are allowed. Custom command checks are omitted under the narrower boundary. Goal reproduction and copy/apply are not scope-aware, so an explicit single-file goal is directed to a Normal build turn.

A bounded visible-readable-file hash audit detects observed outside-file side effects after checks and at turn completion. Recorded outside-file changes block completion. An observed violation is sticky, and refusal without authorized edit cannot count as success. No rollback of outside-file changes is performed. This is not a hostile-process filesystem sandbox: ignored/generated paths, unreadable files, and transient effects within a trusted build/test process are not exhaustively observed. An incomplete bounded audit is disclosed.

The unchanged base reproduced unauthorized sibling modification and ambiguous basename selection. Synthetic controls verify refusal, exact paths, ordinary/read-only/multi-file requests, goal-copy restriction, refusal-only completion, and observed outside-file side effects. Numerical correctness still requires an independent behavioral test.
