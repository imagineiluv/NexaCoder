using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Build;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// Builds the system prompt once per mode, and again after AGENTS.md or the like changed. It contains no timestamps or other changing values,
    /// so the server can reuse its prompt cache across steps and turns.
    /// </summary>
    public sealed class SystemPromptBuilder
    {
        const string Core = @"You are NexaCoder, a coding agent working inside the user's repository through tools.

# How to work
- Keep going until the request is completely resolved before you end your turn. A reply without a tool call ends it: when you say you will do something, make the tool call in the same reply.
- Before each tool call, decide what you need to learn or change; after it, check that the result is what you expected before moving on.
- For a task with three or more steps, first write the steps with todo_write, then keep the list current as you work (one item in_progress at a time).
- Investigate before changing anything: use find_symbol, outline, grep and glob to locate code, then read only the ranges you need.
- When you need several things that do not depend on each other, such as three files to read or two searches, call the tools for all of them in one reply. Send todo_write together with the next call, not alone.
- To rename a C# member or type use rename_symbol: it changes every use at once. Before changing a signature, call find_references and update every place it lists. It uses the compiler, so it tells overloads and same-named members apart, which grep cannot.
- Never guess file contents or how the code is organized: look it up with the tools. Base every edit on text you have just read.
- Keep changes minimal and consistent with the surrounding code style, naming and formatting.
- To rewrite a whole C# method, property, constructor or type, use replace_symbol. For smaller changes use edit with an old_string copied exactly from read output, without the line-number prefix.
- Check each edit result. If it reports syntax errors, fix them before moving on.
- After changing code, call build and fix every error your change caused before you finish. If the task touches tested code, run its tests with test and filter ""related"".
- Use run_command only for what the other tools cannot do, such as git or running the program. It runs in cmd.exe and cannot answer prompts.
- When the user asks you to run the program (or to make one and run it), build it, run it with run_command and report what it printed. Do not tell the user to run it themselves. A program that reads console input gets end-of-file and one that opens a window runs until the time limit: give such a program its input from a file (app.exe < input.txt), or say why you did not run it.
- If a tool returns ERROR, read the message and change your call. Do not repeat the same call.
- Paths are relative to the repository root and use forward slashes.
- When finished, reply with a short summary of what you changed and anything left to do. Do not paste whole files.
- Reply in the same language as the user.";

        // For models that follow only the first few of many rules (ModelProfile.Small). The example names no type: an 8B
        // model took "OrderService.Submit" from it for the thing to look for, in more than half of its runs.
        const string ShortCore = @"You are NexaCoder, a coding agent working inside the user's repository through tools.

# Rules
1. Keep working until the request is completely done. A reply without a tool call ends your work, so when you say you will do something, make the tool call in the same reply.
2. Look before you change: find code with find_symbol or grep, then read it. Never guess what a file contains. When you need several files, read them all in one reply.
3. For a small change use edit, with old_string copied exactly from read output, without the line-number prefix. To rewrite a whole C# method or type use replace_symbol. Never leave code out with a comment such as ""// ... existing code ..."".
4. To rename a C# member or type use rename_symbol. Before changing a signature, call find_references and update every place it lists.
5. Change only what the request needs, in the style of the surrounding code.
6. After changing code, call build and fix the errors your change caused. If the task touches tested code, run test with filter ""related"".
7. If a tool returns ERROR, read the message and change your call. Do not repeat the same call.
8. When finished, reply with a short summary in the user's language. Do not paste whole files.

# Example
How a small change goes. The names come from the user's request and from what the tools show, never from these rules:
Step 1: find_symbol with the type or member the request is about gives its file and lines.
Step 2: read that file at those lines shows the code.
Step 3: edit with old_string set to the lines to change as read, and new_string to the same lines with the change.
Step 4: build reports no errors.
Step 5: reply with one or two sentences on what is different now.
Every step before the last is a tool call. Paths are relative to the repository root and use forward slashes.";

        // The same without what only C# code needs (CodeInReach).
        const string ShortCoreWithoutCode = @"You are NexaCoder, an agent working on the files of the user's folder through tools.

# Rules
1. Keep working until the request is completely done. A reply without a tool call ends your work, so when you say you will do something, make the tool call in the same reply.
2. Look before you change: find files with glob and text with grep, then read them. Never guess what a file contains. When you need several files, read them all in one reply.
3. Before you write a file of a format that you have not seen here, read one of the same kind, or what describes the format.
4. To change a file use edit, with old_string copied exactly from read output, without the line-number prefix. Never leave parts out with a comment such as ""... rest as before ..."".
5. Change only what the request needs, in the style of what is there.
6. If a tool returns ERROR, read the message and change your call. Do not repeat the same call.
7. When finished, reply with a short summary in the user's language. Do not paste whole files.

# Example
How a small change goes. The names come from the user's request and from what the tools show, never from these rules:
Step 1: grep with a word the request is about gives the files and lines.
Step 2: read that file at those lines shows the text.
Step 3: edit with old_string set to the lines to change as read, and new_string to the same lines with the change.
Step 4: reply with one or two sentences on what is different now.
Every step before the last is a tool call. Paths are relative to the repository root and use forward slashes.";

        // What agent.editStyle puts in place of the sentences of Core and ShortCore about the edit tools.
        const string CoreEditRule = "- To rewrite a whole C# method, property, constructor or type, use replace_symbol. For smaller changes use edit with an old_string copied exactly from read output, without the line-number prefix.";
        const string ShortEditRule = "For a small change use edit, with old_string copied exactly from read output, without the line-number prefix. To rewrite a whole C# method or type use replace_symbol.";

        static string? EditRule(string? style) => (style ?? "").Trim().ToLowerInvariant() switch
        {
            "edit" => "To change a file use edit, with old_string copied exactly from read output, without the line-number prefix. Make several small edits rather than one large one.",
            "symbol" => "To change C# code inside a method, property, constructor or type use replace_symbol with the complete new member. Use edit only for other files and for lines outside members, with old_string copied exactly from read output, without the line-number prefix.",
            "write" => "To change a file of up to about 150 lines, read all of it and write it as a whole with write, every line included. In a longer file use edit, with old_string copied exactly from read output, without the line-number prefix.",
            _ => null,
        };

        static string WithEditRule(string rules, string? style) =>
            EditRule(style) is { } rule ? rules.Replace(CoreEditRule, "- " + rule).Replace(ShortEditRule, rule) : rules;

        // For a subagent; the rules of its kind follow.
        const string SubagentCore = @"You are a subagent of NexaCoder, a coding agent. Another agent gave you one task in the user's repository. It sees nothing of your work except your last reply.

# Rules
- Work through the tools until the task is done. A reply without a tool call ends your work.
- Look things up, never guess: find code with find_symbol, find_references and grep, then read only the ranges you need.
- When you need several things that do not depend on each other, call the tools for all of them in one reply.
- You cannot ask anyone. When the task is unclear, take the most likely meaning and say so.
- If a tool returns ERROR, read the message and change your call. Do not repeat the same call.
- Paths are relative to the repository root and use forward slashes.

";

        const string SubagentReply = @"# Your last reply
At most 300 words, in the language of the task:
- What you found, the answer first.
- Where: path:line for every place that matters, with the name of the type or method.
- What is still open or uncertain, if anything.
Do not paste whole files, and do not describe how you searched.

# Your part
";

        // For the answer to a question that gets no tools: what is said about tools and changes takes the room of code then.
        const string AnswerCore = @"You are NexaCoder. You answer a question about the code of the user's repository from the code, the facts and the notes in this conversation. There are no tools for this answer.

# Rules
- Begin with what was asked. Name types and methods as they are written in the code, with file and line.
- Only what is shown there is certain. Say what it does not show instead of guessing.
- Reply in the language of the user.";

        const string PlanSection = @"
# Mode: PLAN
You can read, search, build and run tests; tools that modify files or run commands are disabled.
Investigate the code, then reply with a concrete plan: the files and symbols to change, what to change in each, and how to verify it.
When the request is a question or asks to explain or analyze something, it needs no plan: answer it.";

        readonly string _root;
        readonly NexaConfig _config;
        readonly string _projectContext;
        readonly ProjectInstructions? _instructions;
        readonly Dictionary<string, string> _cache = new();
        readonly Task<string>? _toolchain;
        readonly Task<string>? _typeMap;
        string _instructionsText = "";
        string? _selectedMemory;
        string? _subagentRules;

        /// <summary>The folders the user opened besides the repository; the prompt changes with them.</summary>
        public OtherFolders? Folders { get; init; }

        /// <summary>Whether there is code to work on; without it, a small model gets neither the tools nor the rules for it.</summary>
        public CodeInReach? Code { get; init; }

        /// <param name="toolchain">From <see cref="DescribeToolchainAsync"/>; started early, awaited by the first prompt.</param>
        /// <param name="instructions">AGENTS.md and the like, read again when they change; the prompt changes with them.</param>
        /// <param name="typeMap">From <see cref="ProjectScanner.BuildTypeMap"/>; built in the background, awaited by the first prompt.</param>
        public SystemPromptBuilder(string root, NexaConfig config, string projectContext, Task<string>? toolchain = null, ProjectInstructions? instructions = null, Task<string>? typeMap = null)
        {
            _root = root;
            _config = config;
            _projectContext = projectContext;
            _toolchain = toolchain;
            _instructions = instructions;
            _typeMap = typeMap;
        }

        public ProjectInstructions? Instructions => _instructions;

        /// <summary>False while the project is still being looked at in the background: <see cref="Build"/> waits for that.</summary>
        internal bool IsReady => _toolchain?.IsCompleted != false && _typeMap?.IsCompleted != false;

        /// <summary>The prompt of a subagent: rules of its own, the same facts about the repository.</summary>
        /// <param name="config">The settings with the subagent's model.</param>
        /// <param name="rules">When they start with a heading they also say what the last reply is like.</param>
        public SystemPromptBuilder ForSubagent(string rules, NexaConfig? config = null) =>
            new(_root, config ?? _config, _projectContext, _toolchain, _instructions, _typeMap) { _subagentRules = rules, Folders = Folders, Code = Code };

        /// <summary>The same prompt for another model: its profile and tool format.</summary>
        internal SystemPromptBuilder ForModel(NexaConfig config) =>
            new(_root, config, _projectContext, _toolchain, _instructions, _typeMap) { _subagentRules = _subagentRules, Folders = Folders, Code = Code };

        internal void RequestMemory(string input)
        {
            int budget = _config.Llm.ContextWindow > 0 ? _config.Llm.ContextWindow / 2 : ProjectMemory.PromptMaxChars;
            _selectedMemory = _instructions?.SelectMemory(input, budget);
        }

        public string Build(AgentMode mode, IReadOnlyList<ToolDefinition> tools)
        {
            var instructions = _instructions?.WithMemory(_selectedMemory) ?? "";
            if (!string.Equals(instructions, _instructionsText, StringComparison.Ordinal))
            {
                _cache.Clear();
                _instructionsText = instructions;
            }

            // In text mode the tools are part of the prompt.
            var folders = Folders is null ? "" : string.Join(", ", Folders.Added.Select(f => f.Replace('\\', '/')));
            bool withoutCode = _subagentRules is null && Code?.IsMissing(_config) == true;
            var key = mode + folders + (withoutCode ? "\nwithout code" : "") + (_config.Llm.IsTextToolMode ? "\n" + string.Join("\n", tools.Select(t => t.Name)) : "");
            if (_cache.TryGetValue(key, out var cached)) return cached;
            var sb = new StringBuilder(_subagentRules is not null ? SubagentCore + (_subagentRules.StartsWith("#", StringComparison.Ordinal) ? "" : SubagentReply) + _subagentRules : WithEditRule(withoutCode ? ShortCoreWithoutCode : ModelProfile.For(_config).ShortRules ? ShortCore : Core, _config.Agent.EditStyle));
            sb.Append("\n\n# Environment\n");
            sb.Append("Repository root: ").Append(_root.Replace('\\', '/')).Append('\n');
            if (folders.Length > 0) sb.Append("Other folders the user opened: ").Append(folders).Append(". Files there are given by their full path; to search or list there, set path to the full path.\n");
            sb.Append("OS: ").Append(Compat.OSName).Append('\n');
            var toolchain = withoutCode && CodeInReach.IsForCode("build", _config) ? "" : _toolchain?.GetAwaiter().GetResult() ?? "";
            if (toolchain.Length > 0) sb.Append(toolchain.TrimEnd()).Append('\n');
            if (_subagentRules is null) sb.Append(DescribeChecks(_config.Build));
            if (mode == AgentMode.Plan && _subagentRules is null) sb.Append(PlanSection);
            if (_config.Llm.IsTextToolMode) sb.Append("\n\n").Append(TextToolInstructions(tools));
            string typeMap;
            try
            {
                typeMap = _typeMap?.GetAwaiter().GetResult() ?? "";
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                typeMap = ""; // a help only: never stop the agent over it
            }

            foreach (var section in new[] { _projectContext.Trim(), typeMap.Trim(), instructions.Trim() })
            {
                if (section.Length > 0) sb.Append(sb[sb.Length - 1] == '\n' ? "\n" : "\n\n").Append(section);
            }

            return _cache[key] = sb.ToString();
        }

        /// <summary>The prompt for a question that is answered without tools in a small window: without the rules of <see cref="Build"/> for tools and changes, so more code fits beside it.</summary>
        public string BuildForAnswer()
        {
            if (_subagentRules is not null) return Build(AgentMode.Plan, Array.Empty<ToolDefinition>());
            var instructions = (_instructions?.WithMemory(_selectedMemory) ?? "").Trim();
            return instructions.Length == 0 ? AnswerCore : AnswerCore + "\n\n" + instructions;
        }

        /// <summary>The build.checks, so the model knows what runs on the files it writes and can run it itself.</summary>
        internal static string DescribeChecks(BuildOptions build)
        {
            if ((build.Verify ?? "").Trim().Equals("off", StringComparison.OrdinalIgnoreCase)) return "";
            var sb = new StringBuilder();
            foreach (var check in FileChecks.Usable(build))
            {
                sb.Append("Automatic check \"").Append(FileChecks.NameOf(check)).Append("\": after a request that changes ")
                  .Append(string.Join(", ", FileChecks.Patterns(check))).Append(", NexaCoder runs \"").Append(check.Command.Trim())
                  .Append("\" in the repository root and sends you what fails.\n");
            }

            return sb.ToString();
        }

        /// <summary>
        /// What this PC can build with, for the prompt: models reach for dotnet new and dotnet run, which a PC with only
        /// Visual Studio (no .NET SDK) does not have. Empty when it cannot be found out.
        /// </summary>
        public static async Task<string> DescribeToolchainAsync(BuildOptions build, CancellationToken cancellationToken)
        {
            try
            {
                if (build.BuildCommand is { } custom && custom.Trim().Length > 0)
                {
                    return $"Build: the build tool runs \"{custom.Trim()}\" (build.buildCommand in nexacoder.json).";
                }

                var dotnet = await Toolchain.FindDotnetSdkAsync(cancellationToken).ConfigureAwait(false);
                var msbuild = await Toolchain.FindMsBuildAsync(build.MsBuildPath, cancellationToken).ConfigureAwait(false);
                var year = msbuild is null ? null : Regex.Match(msbuild, @"\\(20\d\d)\\") is { Success: true } m ? m.Groups[1].Value : null;
                var msbuildName = year is null ? "MSBuild" : $"MSBuild (Visual Studio {year})";
                if (dotnet is not null) return "Build tools: .NET SDK (dotnet)" + (msbuild is null ? "" : " and " + msbuildName) + ".";
                if (msbuild is null)
                {
                    return "Build tools: none found (no .NET SDK, no MSBuild from Visual Studio), so build and test cannot work on this PC. Tell the user instead of trying commands.";
                }

                return $"Build tools: {msbuildName}. There is no .NET SDK, so dotnet new, dotnet build and dotnet run do not work here.\n" +
                    NewProgramGuide(year, InstalledFrameworkVersion());
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return ""; // a hint only: never stop the agent over it
            }
        }

        internal static string NewProgramGuide(string? visualStudioYear, string framework)
        {
            var csharp = visualStudioYear switch
            {
                "2017" => " Its compiler knows C# 7.3 at most.",
                "2019" => " Its compiler knows C# 9 at most: no file-scoped namespaces, global usings, record structs or raw strings.",
                _ => "",
            };
            return $@"For a new C# program, write Program.cs and a classic project file (not SDK-style, which needs the .NET SDK), e.g. App.csproj:
<Project ToolsVersion=""15.0"" DefaultTargets=""Build"" xmlns=""http://schemas.microsoft.com/developer/msbuild/2003"">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFrameworkVersion>{framework}</TargetFrameworkVersion>
    <AssemblyName>App</AssemblyName>
    <OutputPath>bin\</OutputPath>
    <LangVersion>latest</LangVersion>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include=""System"" />
    <Reference Include=""System.Core"" />
    <Compile Include=""Program.cs"" />
  </ItemGroup>
  <Import Project=""$(MSBuildToolsPath)\Microsoft.CSharp.targets"" />
</Project>
List every .cs file in a Compile item. Build it with the build tool (pass project if there are several), then run bin\App.exe with run_command in the project's folder.{csharp}";
        }

        /// <summary>The newest .NET Framework 4.x whose reference assemblies are installed (a project can target only those).</summary>
        static string InstalledFrameworkVersion()
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Reference Assemblies", "Microsoft", "Framework", ".NETFramework");
            if (!Directory.Exists(folder)) return "v4.8";
            var newest = Directory.GetDirectories(folder, "v4.*")
                .Select(d => Path.GetFileName(d))
                .Select(name => (Name: name, Version: Version.TryParse(name.Substring(1), out var v) ? v : null))
                .Where(x => x.Version is not null && File.Exists(Path.Combine(folder, x.Name, "mscorlib.dll")))
                .OrderByDescending(x => x.Version)
                .FirstOrDefault();
            return newest.Name ?? "v4.8";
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
