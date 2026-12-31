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
        OrdinaryRunBudget? _ordinaryRun;

        public ConsoleUi(bool showReasoning) => _showReasoning = showReasoning;

        public bool Quiet { get; set; }

        /// <summary>Progress goes to stderr, leaving stdout and interactive prompts alone.</summary>
        public IDisposable BeginOrdinaryProgress(OrdinaryRunBudget run, int intervalSeconds)
        {
            lock (_gate) _ordinaryRun = run;
            var interval = TimeSpan.FromSeconds(Math.Max(1, Math.Min(300, intervalSeconds)));
            Timer? timer = intervalSeconds > 0
                ? new Timer(_ => ReportOrdinaryProgress(run, interval), null, interval, interval) : null;
            return new ProgressLease(() =>
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_ordinaryRun, run)) _ordinaryRun = null;
                }
                timer?.Dispose();
            });
        }

        void ReportOrdinaryProgress(OrdinaryRunBudget run, TimeSpan interval)
        {
            if (!Monitor.TryEnter(_gate)) return; // never queue behind a human answering
            try
            {
                if (!ReferenceEquals(_ordinaryRun, run) || Quiet || run.Phase == OrdinaryRunPhase.Approval || !run.QuietFor(interval)) return;
                Console.Error.WriteLine("[progress] " + run.ProgressText);
                run.MarkVisible();
            }
            catch (System.IO.IOException) { }
            finally { Monitor.Exit(_gate); }
        }

        sealed class ProgressLease : IDisposable
        {
            Action? _release;
            public ProgressLease(Action release) => _release = release;
            public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
        }

        void Phase(OrdinaryRunPhase phase, bool visible = false)
        {
            var run = Volatile.Read(ref _ordinaryRun);
            if (run is null) return;
            run.Phase = phase;
            if (visible) run.MarkVisible();
        }

        string? ReadApprovalLine(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _ordinaryRun)?.Enabled != true)
            {
                var answer = ReadLine();
                cancellationToken.ThrowIfCancellationRequested();
                return answer;
            }

            // A pending background Console.ReadLine could consume a later command after the deadline.
            // Timed requests poll interactive short answers; redirected input cannot approve them.
            if (Console.IsInputRedirected)
            {
                EnsureNewLine();
                WriteLine("! Timed requests cannot approve permissions from redirected input.", ConsoleColor.Yellow);
                return null;
            }
            try
            {
                return ReadTimedApprovalLine(false, cancellationToken, () => Console.KeyAvailable,
                    () => Console.ReadKey(intercept: true), text => Console.Write(text));
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.IO.IOException)
            {
                return null;
            }
        }

        internal static string? ReadTimedApprovalLine(bool redirected, CancellationToken cancellationToken,
            Func<bool> available, Func<ConsoleKeyInfo> readKey, Action<string> echo)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (redirected) return null;
            var answer = new System.Text.StringBuilder();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!available())
                {
                    cancellationToken.WaitHandle.WaitOne(50);
                    continue;
                }
                cancellationToken.ThrowIfCancellationRequested();
                var key = readKey();
                cancellationToken.ThrowIfCancellationRequested();
                if (key.Key == ConsoleKey.Enter)
                {
                    echo(Environment.NewLine);
                    cancellationToken.ThrowIfCancellationRequested();
                    return answer.ToString();
                }
                if (key.Key == ConsoleKey.Escape) return null;
                if (key.Key == ConsoleKey.Backspace)
                {
                    if (answer.Length > 0) { answer.Length--; echo("\b \b"); }
                }
                else if (!char.IsControl(key.KeyChar))
                {
                    answer.Append(key.KeyChar);
                    echo(key.KeyChar.ToString());
                }
            }
        }

        public void OnStepStart(int step)
        {
            Phase(OrdinaryRunPhase.WaitingForModel);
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

            Phase(OrdinaryRunPhase.Answering, visible: true);
            Write(text, null);
        }

        public void OnReasoningDelta(string text)
        {
            if (Quiet) return;
            Phase(OrdinaryRunPhase.Reasoning, visible: _showReasoning || !_thinkingShown);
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
            Phase(OrdinaryRunPhase.Tool, visible: true);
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
            Phase(OrdinaryRunPhase.WaitingForModel, visible: true);
            WriteLine("  " + first + more, result.IsError ? ConsoleColor.Red : ConsoleColor.DarkGray);
        }

        public void OnNotice(string message)
        {
            EnsureNewLine();
            Volatile.Read(ref _ordinaryRun)?.MarkVisible();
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
                Phase(OrdinaryRunPhase.Approval, visible: true);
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
                    Phase(OrdinaryRunPhase.Approval);
                    Write($"  Allow? [y]es{always} / [n]o: ", ConsoleColor.Yellow);
                    var answer = ReadApprovalLine(cancellationToken);
                    Phase(OrdinaryRunPhase.Tool, visible: true);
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
                            Phase(OrdinaryRunPhase.Approval);
                            var why = ReadApprovalLine(cancellationToken);
                            Phase(OrdinaryRunPhase.Tool, visible: true);
                            _atLineStart = true;
                            return Task.FromResult(new ApprovalDecision(ApprovalAnswer.No, why));
                    }
                }
            }
        }

        /// <summary>Asks where a piece of work is to be done. Requests that come from a pipe are not asked about: the next line is the next request.</summary>
        public Task<SubagentChoice> ChooseAsync(SubagentOffer offer, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Console.IsInputRedirected) return Task.FromResult(new SubagentChoice(offer.ByModel));
            lock (_gate)
            {
                EnsureNewLine();
                Phase(OrdinaryRunPhase.Approval, visible: true);
                WriteLine("? " + offer.Reason, ConsoleColor.Yellow);
                if (offer.ByModel) WriteLine($"  {offer.Kind.Name}: {offer.Task}", ConsoleColor.Gray);
                while (true)
                {
                    Phase(OrdinaryRunPhase.Approval);
                    Write("  Where? [s]ubagent / [h]ere / always: [as] subagent, [ah] here: ", ConsoleColor.Yellow);
                    var answer = ReadApprovalLine(cancellationToken);
                    Phase(OrdinaryRunPhase.Tool, visible: true);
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
