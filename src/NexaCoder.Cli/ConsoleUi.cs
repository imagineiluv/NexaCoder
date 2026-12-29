using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Agent.Subagents;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;

namespace NexaCoder.Cli
{
    /// <summary>Streams model output to the console, shows tool activity and asks for approvals.</summary>
    internal sealed class ConsoleUi : IAgentObserver, IApprovalPrompt, ISubagentChooser
    {
        readonly bool _showReasoning;
        readonly bool _color = !Console.IsOutputRedirected;
        readonly object _gate = new();
        bool _atLineStart = true;
        bool _thinkingShown;
        bool _reasoningOpen;

        public ConsoleUi(bool showReasoning) => _showReasoning = showReasoning;

        public bool Quiet { get; set; }

        public void OnStepStart(int step)
        {
            _thinkingShown = false;
            _reasoningOpen = false;
        }

        public void OnTextDelta(string text)
        {
            if (Quiet) return;
            if (_reasoningOpen)
            {
                _reasoningOpen = false;
                EnsureNewLine();
            }

            Write(text, null);
        }

        public void OnReasoningDelta(string text)
        {
            if (Quiet) return;
            if (_showReasoning)
            {
                _reasoningOpen = true;
                Write(text, ConsoleColor.DarkGray);
            }
            else if (!_thinkingShown)
            {
                _thinkingShown = true;
                EnsureNewLine();
                WriteLine("(thinking...)", ConsoleColor.DarkGray);
            }
        }

        public void OnToolCall(ToolCall call, string summary)
        {
            if (Quiet) return;
            EnsureNewLine();
            WriteLine("> " + summary, ConsoleColor.Cyan);
        }

        public void OnToolResult(ToolCall call, ToolResult result)
        {
            if (Quiet) return;
            var lines = result.Output.Split('\n');
            var first = lines[0].TrimEnd();
            if (first.Length > 160) first = first.Substring(0, 160) + "...";
            var more = lines.Length > 1 ? $" (+{lines.Length - 1} lines)" : "";
            EnsureNewLine();
            WriteLine("  " + first + more, result.IsError ? ConsoleColor.Red : ConsoleColor.DarkGray);
        }

        public void OnNotice(string message)
        {
            EnsureNewLine();
            WriteLine("! " + message, ConsoleColor.Yellow);
        }

        public void OnUsage(TokenUsage usage)
        {
        }

        public void OnAttachments(IReadOnlyList<AttachedFile> files)
        {
            if (Quiet) return;
            EnsureNewLine();
            foreach (var file in files)
            {
                if (file.Error is null) WriteLine($"@ {file.Path} ({file.Summary})", ConsoleColor.DarkGray);
                else WriteLine($"@ {file.Path}: {file.Error}", ConsoleColor.Yellow);
            }
        }

        public Task<ApprovalDecision> AskAsync(PermissionRequest request, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                EnsureNewLine();
                WriteLine("? " + request.Title, ConsoleColor.Yellow);
                if (request.Preview is not null) PrintDiff(request.Preview);
                var always = request.Action == PermissionEngine.McpStartAction ? " / [a]lways (remember for this repository)" : request.Remember switch
                {
                    RememberApproval.Project => $" / [a]lways {Approval.Subject(request)} (saved for this project)",
                    RememberApproval.Session => $" / [a]lways {Approval.Subject(request)} (this session)",
                    _ => "",
                };
                while (true)
                {
                    Write($"  Allow? [y]es{always} / [n]o: ", ConsoleColor.Yellow);
                    var answer = ReadLine();
                    _atLineStart = true;
                    if (answer is null) return Task.FromResult(new ApprovalDecision(ApprovalAnswer.No));
                    switch (answer.Trim().ToLowerInvariant())
                    {
                        case "y" or "yes":
                            return Task.FromResult(new ApprovalDecision(ApprovalAnswer.Yes));
                        case "a" or "always" when always.Length > 0:
                            return Task.FromResult(new ApprovalDecision(ApprovalAnswer.Always));
                        case "n" or "no" when request.Action == PermissionEngine.McpStartAction:
                            return Task.FromResult(new ApprovalDecision(ApprovalAnswer.No));
                        case "n" or "no":
                            Write("  Tell the agent why (optional): ", ConsoleColor.Yellow);
                            var why = ReadLine();
                            _atLineStart = true;
                            return Task.FromResult(new ApprovalDecision(ApprovalAnswer.No, why));
                    }
                }
            }
        }

        /// <summary>Asks where a piece of work is to be done. Requests that come from a pipe are not asked about: the next line is the next request.</summary>
        public Task<SubagentChoice> ChooseAsync(SubagentOffer offer, CancellationToken cancellationToken)
        {
            if (Console.IsInputRedirected) return Task.FromResult(new SubagentChoice(offer.ByModel));
            lock (_gate)
            {
                EnsureNewLine();
                WriteLine("? " + offer.Reason, ConsoleColor.Yellow);
                if (offer.ByModel) WriteLine($"  {offer.Kind.Name}: {offer.Task}", ConsoleColor.Gray);
                while (true)
                {
                    Write("  Where? [s]ubagent / [h]ere / always: [as] subagent, [ah] here: ", ConsoleColor.Yellow);
                    var answer = ReadLine();
                    _atLineStart = true;
                    if (answer is null) return Task.FromResult(new SubagentChoice(false));
                    if (ReadChoice(answer) is { } choice) return Task.FromResult(choice);
                }
            }
        }

        /// <summary>Null for an answer that is none of them.</summary>
        internal static SubagentChoice? ReadChoice(string answer) => answer.Trim().ToLowerInvariant() switch
        {
            "s" or "subagent" => new SubagentChoice(true),
            "h" or "here" => new SubagentChoice(false),
            "as" or "always subagent" => new SubagentChoice(true, true),
            "ah" or "always here" => new SubagentChoice(false, true),
            _ => null,
        };

        /// <summary>
        /// Console.ReadLine without a byte order mark: piped input can start with one (PowerShell writes it on a UTF-8
        /// console), and once the input encoding has no preamble (StdioTransport.AvoidStdinPreamble) nothing strips it.
        /// </summary>
        public static string? ReadLine()
        {
            var line = Console.ReadLine();
            return line is not null && line.Length > 0 && line[0] == '\uFEFF' ? line.Substring(1) : line;
        }

        /// <summary>Asks a yes/no question; anything but y or yes (or no input at all) is no.</summary>
        public bool Confirm(string question)
        {
            lock (_gate)
            {
                EnsureNewLine();
                Write(question + " [y/N]: ", ConsoleColor.Yellow);
                var answer = ReadLine();
                _atLineStart = true;
                return answer is not null && answer.Trim().ToLowerInvariant() is "y" or "yes";
            }
        }

        public void PrintDiff(string diff)
        {
            foreach (var line in diff.TrimEnd('\n').Split('\n'))
            {
                ConsoleColor color = line switch
                {
                    _ when line.StartsWith("+++", StringComparison.Ordinal) || line.StartsWith("---", StringComparison.Ordinal) => ConsoleColor.White,
                    _ when line.StartsWith("@@", StringComparison.Ordinal) => ConsoleColor.Cyan,
                    _ when line.StartsWith('+') => ConsoleColor.Green,
                    _ when line.StartsWith('-') => ConsoleColor.Red,
                    _ => ConsoleColor.Gray,
                };
                WriteLine("  " + line, color);
            }
        }

        public void EnsureNewLine()
        {
            if (!_atLineStart) WriteLine("", null);
        }

        public void WriteLine(string text, ConsoleColor? color) => Write(text + Environment.NewLine, color);

        public void Write(string text, ConsoleColor? color)
        {
            if (text.Length == 0) return;
            lock (_gate)
            {
                if (color is { } c && _color)
                {
                    var previous = Console.ForegroundColor;
                    Console.ForegroundColor = c;
                    Console.Write(text);
                    Console.ForegroundColor = previous;
                }
                else
                {
                    Console.Write(text);
                }

                _atLineStart = text.EndsWith('\n');
            }
        }
    }
}
