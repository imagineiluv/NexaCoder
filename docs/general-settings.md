# NexaCoder desktop settings

Open **Settings** at the bottom of the WPF sidebar, or enter `/settings`.
The seven tabs are Models, Model roles, Agent & reasoning, Build & limits,
MCP & integrations, Permissions & network, and UI & files.

## Local model presets

1. Add a preset and specify its display name, exact model ID, OpenAI-compatible
   endpoint, context/output sizes, model client profile and optional sampling,
   vision and tool settings.
2. Save the preset locally. This does not contact the server or change the
   running session. Duplicate or remove presets without affecting server models.
3. Choose Use saved model as default. This explicitly writes the personal
   `llm` settings, sets `agent.profile` to automatic and adds an exact
   `agent.modelProfiles` rule. Empty sampling fields intentionally omit the
   corresponding request parameters, not inherit a different model's values.
4. Reload the project when ready. The normal server model picker still makes
   temporary session selections; presets are persistent personal defaults.

The registry is `models.json` in the user settings folder (normally
`~/.nexacoder`). It accepts an authentication environment-variable reference
such as `${LOCAL_MODEL_KEY}`, or blank for no key. Literal token entry is not
supported. Existing key values remain hidden. Endpoint changes require explicit
authentication rebinding; environment overrides or opaque advanced request
bodies may require reviewing the original owner file before changing servers.
No server configuration or models are created, downloaded or removed.

### Multi-model examples

- [nexacoder.multi-model.example.yaml](../nexacoder.multi-model.example.yaml): owner-only YAML with primary, escalation, vision and subagent LLM roles. All endpoints, exact IDs and budgets are illustrative. Replace them with permitted servers that actually serve those models; remove unused roles. This is not a server registry, and it does not enable permissions or install models. A repository-level configuration cannot set the other model roles. JSON wins over YAML at the same configuration layer.
- [models.example.json](../models.example.json): five selectable local model presets. To use a new empty registry, copy it as `models.json` into the personal settings folder; merge the entries rather than overwriting an existing registry. The registry is JSON, separate from the YAML role configuration. Replace placeholder URLs and model IDs, leave keys blank or use per-endpoint environment-variable references. Use Settings > Models > Use saved model as default, then Reload. These examples are included in the build output under their example filenames; no active user configuration is overwritten.


## Structured changes and sources

Each field shows personal and effective values and its source. Select only the
fields to change. Save writes the personal configuration (existing JSON, YAML,
or YML) instead of flattening application, personal, repository and environment
settings. Unknown fields survive structured edits; formatting and comments can
be normalized. The exact original is backed up in `general-settings-backups`.
The model registry has separate `model-presets-backups`. Both transactions
check local file versions and alternate extensions before replacement and reject
unsafe path links. Reopen the window after an external edit.

Company restrictions always apply, and repository deny rules cannot be removed
from this screen. Model and general configuration changes do not reload the
current project automatically. Explicit Reload can reopen configured MCP
servers. For individual PLC, SECS, SVN, TestBench and configured generic MCP
servers use their existing editor from the integrations tab. Unconfigured MCP
definitions, arbitrary extra request bodies, and advanced unknown configuration
remain in the raw file editor. Command/permission-rule bodies are hidden unless
the owner deliberately replaces them or opens the raw file.

The UI & files tab provides existing desktop zoom/sidebar/editor preferences
and raw-file actions. `/settings raw` opens application configuration,
`/settings raw personal` opens personal configuration, and
`/settings raw models` opens the local registry for recovery. File editing
does not execute commands or start a live model or equipment connection.
