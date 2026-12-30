# SVN MCP (C# / Windows / offline)
NexaCoder's existing CLI can also run a local, read-only MCP server. No Node.js, npm, npm package, MCP SDK, additional service or listening port is needed. The existing .NET Framework 4.8 runtime and an operator-approved Subversion command line client (svn.exe) are required. Do not install an SVN server; use the existing company server and working copy.

## Default connection

Open the root of an SVN working copy (with local .svn/wc.db). The bundled NexaCoder CLI is the local MCP host and the built-in registry automatically looks for a known local SVN installation (TortoiseSVN, VisualSVN Server, SlikSVN or Subversion under Program Files). No JSON/YAML MCP entry is necessary. The same registry runs in the CLI and desktop. On an SVN-related request it starts the server and offers the four offline tools (status, info, diff and BASE cat); /mcp shows status, path, version and controls. No remote history is enabled. A nested opened folder is not silently expanded to the working-copy root. For a nonstandard approved svn.exe, set only "svn": { "executable": "C:/Tools/Subversion/bin/svn.exe" } in the personal or application configuration, not the repository config. Reload the project. Set "svn": { "enabled": false } to disable automatic registration.

## Manual connect / remote history opt-in
Add this server to your trusted NexaCoder configuration (merge into the existing mcpServers object, not replace other settings). Replace the paths with real absolute paths.

```json
{
  "mcpServers": {
    "svn": {
      "command": "C:/Tools/NexaCoder/nexacoder.exe",
      "args": ["svn-mcp", "--root", "C:/Work/Project", "--svn-exe", "C:/Tools/Subversion/bin/svn.exe"],
      "timeoutSeconds": 40
    }
  }
}
```

For a YAML configuration (`nexacoder.yaml`), use:

```yaml
mcpServers:
  svn:
    command: C:/Tools/NexaCoder/nexacoder.exe
    args:
      - svn-mcp
      - --root
      - C:/Work/Project
      - --svn-exe
      - C:/Tools/Subversion/bin/svn.exe
    timeoutSeconds: 40
```

The root must be the root of an existing working copy containing .svn. Select a trusted svn.exe outside that copy; it is never searched inside the project. Configure trusted certificates and credentials using your company's approved SVN client; passwords are not parameters. If you need repository history and are on an authorized network, explicitly add "--allow-remote" to args; otherwise only offline operations are allowed. Optional "--config-dir" accepts an existing absolute directory for SVN configuration. Use a trusted non-repository configuration directory. All calls use --non-interactive and --no-auth-cache.

Start NexaCoder and use /mcp or "nexacoder mcp". To reload changes, restart the session or use /mcp restart svn (configuration changes require restarting the session).
Tools: svn_status (working copy status), svn_info (local revision), svn_diff (single existing file only), svn_cat (BASE; optionally revision/HEAD with opt-in), svn_log / svn_blame (opt-in history). Model-visible tool names are prefixed by server name, e.g. svn_svn_status. Examples: "Check SVN status and explain the changed files", "Review the local changes to src/Order.cs".

## Safety and limits
No update, checkout, commit, revert, delete, shell or repository changes. SCM read-only is not an OS sandbox or proof that arbitrary text is free of secrets. Known sensitive path names and filesystem links/junctions, nested working copies and path traversal are refused. Paths containing @ are refused in this first version to avoid ambiguous peg-revision parsing. Aggregate status omits such paths; directory-wide diff is deliberately refused because it can reveal tracked secret file contents. Use status then request one file at a time. Credentials in ordinary files or historical commit messages are not guaranteed to be redacted. Never point it at an untrusted working copy or use an externally hosted model for confidential source. SVN 1.15 Pristines On Demand working copies are refused for local diff and BASE cat, since those operations can unexpectedly fetch repository content. Maximum subprocess time 15 seconds (content operations add a separate local info preflight), stdout/stderr 4 MiB each, displayed text 24,000 characters. Large outputs fail or show truncation rather than silently reporting no changes. This first version does not support SVN write operations or multi-working-copy registration within one server; configure separate names for multiple roots.

## Test
After building CLI, run in PowerShell:
```powershell
.\tests\svn-mcp-smoke.ps1 -CoderExe C:\Tools\NexaCoder\nexacoder.exe -SvnExe C:\Tools\Subversion\bin\svn.exe -SvnAdminExe C:\Tools\Subversion\bin\svnadmin.exe
```
This test creates an isolated temporary file:// SVN repository and working copy. It does not contact your company's SVN server.
