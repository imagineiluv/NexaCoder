# Owned process lifetime containment (Windows)
 
The coordinator launches a stage Worker and the Worker launches owner-approved
commands using Windows process creation with the job-list startup attribute.
The job has KILL_ON_JOB_CLOSE, no breakaway flags, and is assigned atomically
before the suspended initial thread is resumed. Unsupported Windows versions
or incompatible outer jobs fail closed; no unrestricted Process.Start fallback.
For redirected output, only the explicit stdin/stdout/stderr handles are inherited.
The Worker receives only the selected credential plus a curated runtime
environment. Normal command children receive only the curated environment,
not arbitrary inherited variables. Credentials named like runtime variables
(e.g. PATH) are rejected. Build tooling that needs additional custom environment
variables may require a separately reviewed configuration extension.
 
The stage hard deadline or command deadline/cancellation terminates the owned
job and checks the active-process count; a clean root exit also checks/stops
remaining descendants before consuming artifacts. Abrupt owner exit closes the
non-inherited job handle and terminates descendants. The existing durable lease
still parks interrupted work for operator inspection; no automatic replay or
rollback is implied. The UI cancel keeps its previous semantics (no subsequent
stages; current stage finishes within its deadline); graceful controller
shutdown still waits for its active stage.
 
A job object is process-lifetime containment, **not an OS security sandbox**.
Worker/build code remains at the current Windows account's permissions and can
access files, credentials stored by that account, networks, or external services.
Only trusted repositories and test commands are allowed; production multi-user
isolation requires separate restricted identities/sandboxing and access policies.
 
Native tests exercise output capture, independent process preservation, job close
after root exit, pre-resume failure, fast exit status and credential allowlisting.
