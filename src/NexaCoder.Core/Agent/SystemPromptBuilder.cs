using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// Builds the system prompt once per mode. It contains no timestamps or other changing values,
    /// so the server can reuse its prompt cache across steps and turns.
    /// </summary>
    public sealed class SystemPromptBuilder
    {
        const string Core = @"You are NexaCoder, a coding agent working inside the user's repository through tools.

# How to work
- Investigate before changing anything: use find_symbol, outline, grep and glob to locate code, then read only the ranges you need.
- Before renaming a C# member or type or changing its signature, call find_references and update every place it lists. It uses the compiler, so it tells overloads and same-named members apart, which grep cannot.
- Never guess file contents. Base every edit on text you have just read.
- Keep changes minimal and consistent with the surrounding code style, naming and formatting.
- To rewrite a whole C# method, property, constructor or type, use replace_symbol. For smaller changes use edit with an old_string copied exactly from read output, without the line-number prefix.
- Check each edit result. If it reports syntax errors, fix them before moving on.
- After changing code, call build and fix every error your change caused before you finish. If the task touches tested code, run the related tests with test, using filter to run only those.
- Use run_command only for what the other tools cannot do, such as git or running the program. It runs in cmd.exe and cannot answer prompts.
- If a tool returns ERROR, read the message and change your call. Do not repeat the same call.
- Paths are relative to the repository root and use forward slashes.
- When finished, reply with a short summary of what you changed and anything left to do. Do not paste whole files.
- Reply in the same language as the user.";

        const string PlanSection = @"
# Mode: PLAN
You can read, search, build and run tests; tools that modify files or run commands are disabled.
Investigate the code, then reply with a concrete plan: the files and symbols to change, what to change in each, and how to verify it.";

        readonly string _root;
        readonly NexaConfig _config;
        readonly string _projectContext;
        readonly Dictionary<AgentMode, string> _cache = new();

        public SystemPromptBuilder(string root, NexaConfig config, string projectContext)
        {
            _root = root;
            _config = config;
            _projectContext = projectContext;
        }

        public string Build(AgentMode mode, IReadOnlyList<ToolDefinition> tools)
        {
            if (_cache.TryGetValue(mode, out var cached)) return cached;
            var sb = new StringBuilder(Core);
            sb.Append("\n\n# Environment\n");
            sb.Append("Repository root: ").Append(_root.Replace('\\', '/')).Append('\n');
            sb.Append("OS: ").Append(Compat.OSName).Append('\n');
            if (mode == AgentMode.Plan) sb.Append(PlanSection);
            if (_config.Llm.IsTextToolMode) sb.Append("\n\n").Append(TextToolInstructions(tools));
            var project = _projectContext.Trim();
            if (project.Length > 0) sb.Append(sb[sb.Length - 1] == '\n' ? "\n" : "\n\n").Append(project);
            return _cache[mode] = sb.ToString();
        }

        /// <summary>Tool instructions for servers or models without native tool calling.</summary>
        public static string TextToolInstructions(IReadOnlyList<ToolDefinition> tools)
        {
            var sb = new StringBuilder();
            sb.Append(@"# Tools
Call a tool by writing a block in exactly this format (one block per call; several blocks are allowed):
<tool_call>
{""name"": ""TOOL_NAME"", ""arguments"": {""param"": ""value""}}
</tool_call>
After writing tool calls, stop. The results arrive in the next message inside <tool_response> blocks.

Available tools:");
            foreach (var t in tools)
            {
                sb.Append("\n\n## ").Append(t.Name).Append('\n').Append(t.Description).Append('\n')
                  .Append("parameters: ").Append(t.Parameters.ToJsonString());
            }

            return sb.ToString();
        }
    }
}
