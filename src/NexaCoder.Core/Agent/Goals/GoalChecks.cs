using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Build;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Files;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Agent.Goals
{
    /// <summary>What a check found. <see cref="CannotRun"/>: more work by the model will not change it (refused, no project).</summary>
    public sealed record GoalCheckResult(bool Passed, string Report, bool CannotRun = false);

    /// <summary>One condition of a goal, checked by NexaCoder itself after every round.</summary>
    public interface IGoalCheck
    {
        /// <summary>The check as the user writes it, which <see cref="GoalChecks.Parse"/> reads again.</summary>
        string Text { get; }

        Task<GoalCheckResult> RunAsync(ToolContext context, ToolRegistry tools, IAgentObserver observer, CancellationToken cancellationToken);
    }

    public static class GoalChecks
    {
        public const string Help =
            "Checks: build; test; test <filter> (\"related\": of the changed code); run <command> (exit code 0); file <path>; file <path> has <regex>; file <path> lacks <regex>; recipe <path> sha256 <digest> (typed read-only assertions); judge (ask the model whether a part is missing).";

        static readonly Regex FileForm = new(@"^(?<path>.+?)(?:\s+(?<verb>has|lacks)\s+(?<regex>.+))?$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        public static IGoalCheck Parse(string text)
        {
            text = text.Trim();
            int space = text.IndexOf(' ');
            var kind = (space < 0 ? text : text.Substring(0, space)).ToLowerInvariant();
            var rest = space < 0 ? "" : text.Substring(space + 1).Trim();
            switch (kind)
            {
                case JudgeCheck.Name when rest.Length == 0:
                    return new JudgeCheck();
                case "build" when rest.Length == 0:
                    return new ToolCheck("build", "build", new JsonObject());
                case "test":
                    return new ToolCheck(rest.Length == 0 ? "test" : "test " + rest, "test", rest.Length == 0 ? new JsonObject() : new JsonObject { ["filter"] = rest });
                case "run" when rest.Length > 0:
                    return new ToolCheck("run " + rest, "run_command", new JsonObject { ["command"] = rest });
                case "recipe":
                    if (rest.Length > 320) throw new ArgumentException("Recipe goal check exceeds its path/digest limit.");
                    var pinned = Regex.Match(rest, @"^(?<path>.+?)\s+sha256\s+(?<sha>[A-Fa-f0-9]{64})$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
                    if (!pinned.Success) throw new ArgumentException("A recipe goal check needs an explicit pinned digest: recipe <relative path> sha256 <64 hex>");
                    return new RecipeCheck(pinned.Groups["path"].Value, pinned.Groups["sha"].Value.ToUpperInvariant());
                case "file" when rest.Length > 0:
                    var match = FileForm.Match(rest);
                    Regex? regex = null;
                    if (match.Groups["regex"].Success)
                    {
                        try
                        {
                            regex = new Regex(match.Groups["regex"].Value, RegexOptions.CultureInvariant | RegexOptions.Multiline, TimeSpan.FromSeconds(2));
                        }
                        catch (ArgumentException ex)
                        {
                            throw new ArgumentException($"The check \"{text}\" has a bad regular expression: {ex.Message}");
                        }
                    }

                    return new FileCheck(match.Groups["path"].Value, regex, match.Groups["verb"].Value.Equals("lacks", StringComparison.OrdinalIgnoreCase));
                default:
                    throw new ArgumentException($"\"{text}\" is not a check. " + Help);
            }
        }
    }

    /// <summary>An explicitly selected, immutable-definition recipe. No model or mutation is invoked by this goal check.</summary>
    sealed class RecipeCheck : IGoalCheck
    {
        readonly string _path, _digest;
        public RecipeCheck(string path, string digest) => (_path, _digest) = (path, digest);
        public string Text => "recipe " + _path + " sha256 " + _digest;
        public async Task<GoalCheckResult> RunAsync(ToolContext context, ToolRegistry tools, IAgentObserver observer, CancellationToken cancellationToken)
        {
            var result = await ExecutableRecipe.RunAsync(_path, context, cancellationToken, _digest).ConfigureAwait(false);
            return new GoalCheckResult(result.Passed, result.ToJson(), result.CannotRun);
        }
    }

    /// <summary>
    /// The model says whether a part of the goal is missing. It needs the goal and the changes, so GoalRunner asks (see GoalJudge),
    /// after every other check passed.
    /// </summary>
    sealed class JudgeCheck : IGoalCheck
    {
        public const string Name = "judge";

        public string Text => Name;

        public Task<GoalCheckResult> RunAsync(ToolContext context, ToolRegistry tools, IAgentObserver observer, CancellationToken cancellationToken) =>
            Task.FromResult(new GoalCheckResult(true, ""));
    }

    /// <summary>build, test and run: the agent's own tools, so with the same settings, permissions and reports.</summary>
    sealed class ToolCheck : IGoalCheck
    {
        readonly string _tool;
        readonly JsonObject _arguments;

        public ToolCheck(string text, string tool, JsonObject arguments)
        {
            Text = text;
            _tool = tool;
            _arguments = arguments;
        }

        public string Text { get; }

        public async Task<GoalCheckResult> RunAsync(ToolContext context, ToolRegistry tools, IAgentObserver observer, CancellationToken cancellationToken)
        {
            if (tools.Find(_tool) is not { } tool) return new GoalCheckResult(false, $"There is no {_tool} tool.", CannotRun: true);
            var call = new ToolCall("goal-check-" + ToolCallIds.New(), tool.Name, _arguments.ToJsonString());
            observer.OnToolCall(call, Text + " (goal check)");
            var before = context.Verification.LastReport;
            ToolResult result;
            try
            {
                result = await tool.ExecuteAsync(new ToolArgs((JsonObject)JsonNode.Parse(call.Arguments)!), context, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result = ToolResult.Error($"{tool.Name} failed: {ex.Message}");
            }

            observer.OnToolResult(call, result);
            // "Nothing to test" is no error for the model, but it does not show that the goal is reached.
            if (!result.IsError) return new GoalCheckResult(_tool != "test" || !result.Output.StartsWith("No test", StringComparison.Ordinal), result.Output);
            if (_tool == "run_command")
            {
                // Without an exit code the command never ran: refused, or there is nobody to ask.
                bool ran = result.Output.StartsWith("Exit code", StringComparison.Ordinal) || result.Output.StartsWith("Timed out", StringComparison.Ordinal);
                return new GoalCheckResult(false, result.Output, !ran);
            }

            var report = context.Verification.LastReport;
            bool reported = report is not null && !ReferenceEquals(report, before);
            return new GoalCheckResult(false, result.Output, !reported || report!.ProblemIsPermanent);
        }
    }

    /// <summary>A file is there, and a pattern is (or is not) in it.</summary>
    sealed class FileCheck : IGoalCheck
    {
        readonly string _path;
        readonly Regex? _regex;
        readonly bool _lacks;

        public FileCheck(string path, Regex? regex, bool lacks)
        {
            _path = path;
            _regex = regex;
            _lacks = lacks;
        }

        public string Text => "file " + _path + (_regex is null ? "" : (_lacks ? " lacks " : " has ") + _regex);

        public Task<GoalCheckResult> RunAsync(ToolContext context, ToolRegistry tools, IAgentObserver observer, CancellationToken cancellationToken) => Task.FromResult(Run(context));

        GoalCheckResult Run(ToolContext context)
        {
            try
            {
                var full = context.ResolvePath(_path);
                if (!context.IsInsideRoot(full)) return new GoalCheckResult(false, $"{_path} is outside the repository.", CannotRun: true);
                if (!File.Exists(full)) return new GoalCheckResult(_lacks, $"{_path} does not exist.");
                if (_regex is null) return new GoalCheckResult(true, $"{_path} exists.");
                var match = _regex.Match(TextFile.Read(full).Text);
                if (match.Success != _lacks) return new GoalCheckResult(true, "");
                return new GoalCheckResult(false, _lacks ? $"{_path} still has a match for {_regex}: {match.Value.Split('\n')[0].Trim()}" : $"{_path} has no match for {_regex}.");
            }
            catch (RegexMatchTimeoutException)
            {
                return new GoalCheckResult(false, $"The pattern {_regex} takes too long on {_path}.", CannotRun: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return new GoalCheckResult(false, $"{_path}: {ex.Message}", CannotRun: ex is not IOException);
            }
        }
    }
}
