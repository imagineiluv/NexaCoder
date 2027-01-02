# NexaSwarmer V4 review-only AI workflow decomposition

Approved scope: explicit local operator requests one draft from a configured Plan role. The operator chooses an enabled planner project, an exact config revision, name, goal and explicit project allowlist; optionally timeout 5–120 seconds (default 60). No project content, repository paths, tools, execution, external approvals or model service changes are part of this feature.

## Architecture
Use the existing OpenAiChatClient directly, not CodingAgent: zero tools/commands and only a local structured user request with project IDs and same-repository relations. Native JSON schema is requested; independent strict JsonDocument parsing validates exact fields and duplicate keys even on servers that ignore structured output. A bounded raw HTTP response wrapper limits both stream and nonstream bytes, and caller cancellation/hard deadline bounds delivery. Do not report provider optional-field fallback as exactly one HTTP send; no new automatic retry or repair loop. Planner uses role tuning (ContextWindow, MaxOutputTokens, ReasoningEffort). Do not load project instructions, config files, code or credentials into the generated prompt.
 
A single active in-memory proposal registry retains at most 16 terminal/current records with 15 minute retention. Start returns immediately, status is polled and operator can cancel. Timeout/cancel seals visible state and never publishes late output; the active slot stays occupied until underlying call exits. Controller validates the response and rechecks exact config/profile pins and same verified standalone repo for integrated dependency. No draft can mutate JobStore. Output is graph-only, 1–32 nodes and <=128 edges. Draft must be reviewed, then explicitly submitted via existing save endpoint with expectedConfigRevision checked under configuration lock, preserving immutable template revisions and existing run confirmation.

## Alternatives
- Existing CodingAgent plan role with no tools: might still load context or attempt autonomous logic, not required.
- Synchronous API call: would block existing serial request processing for UI status and cancellation.
- Direct existing client with asynchronous bounded registry and strict parser: selected for separation, safe response handling and compatibility.

## Explicit limits
Proposal data is local ephemeral state; restart discards it. The configured model ID is not actual identity assurance. No automatic decomposition performance claims, real model calls in qualification, multi-user web features, or persistent AI team orchestration. Natural-language node goals remain untrusted until owner review; graph structure cannot contain path/credential/profile overrides.
