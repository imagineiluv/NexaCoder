using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Build;
using NexaCoder.Core.Files;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Agent
{
    /// <summary>A class with tests; <paramref name="Name"/> with its namespace.</summary>
    public sealed record TestClass(string Path, string Name, IReadOnlyList<string> Tests);

    /// <summary>A test made ready to go into a class: <paramref name="Old"/> is what stands before its place, <paramref name="New"/> that with the test.</summary>
    /// <param name="Name">With namespace and class.</param>
    /// <param name="Line">The first line of the test it follows.</param>
    public sealed record NewTest(string Name, string Code, string Old, string New, int Line, int EndLine);

    // A change that builds and breaks no test may still be the wrong one: the tests passed with the bug too. So a test that fails
    // because of the bug comes first, and only a change that makes it pass counts.
    public sealed partial class FixPipeline
    {
        const int MaxTests = 2;

        static readonly Regex NoNewTests = new(@"테스트[^.\n]{0,12}(?:없이|빼고|(?:추가|작성|수정|건드리|고치|만들|쓰)\S*\s*(?:말|마|않))|\b(?:no|without|don't|do not)\b[^.\n]{0,25}\btests?\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        static readonly Regex AboutErrors = new(@"예외|오류|에러|죽|멈|크래시|exception|\berrors?\b|crash|\bthrow", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        static readonly Regex Asserted = new(@"Assert|expected|should|but was", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        static readonly Regex Nothing = new(@"^\W*NONE\b", RegexOptions.CultureInvariant);

        internal sealed partial class Run
        {
            const string TestRules =
                "You write one test that shows a bug in a C# code base, before the bug is fixed. You get the request, the code it is about, and a test class. " +
                "The test does what the request describes, step by step, and asserts what should come out according to the request. It must fail now because of the bug, " +
                "and pass once the bug is fixed, wherever the cause turns out to be: assert what the user of the code sees, not how it works inside. " +
                "Use the helpers, the test framework and the style of the class, and only members that are shown. " +
                "For a stateful bug, perform every operation in the request in order through the real production entry points (including the event or callback that changes state). " +
                "Do not assign the stale state directly to imitate the bug, mock the behavior under test, or assert an unrelated precondition. " +
                "Choose a final assertion that distinguishes the reported bad outcome from the stated correct outcome. Arrange data so the symptom is actually reached.\n\n" +
                "Answer only with the new test method, with its attribute, in a ```csharp block. When the request does not say enough to tell what is right, answer only NONE.";

            /// <summary>The test that fails because of the bug; null while there is none.</summary>
            NewTest? _test;
            TestCaseResult? _reproducerCase;
            string? _reproducerFileHash;
            bool _reproducerPassed;
            string _testPath = "";
            string _reproductionFeedback = "";

            async Task ReproduceAsync(CancellationToken cancellationToken)
            {
                // Tests that fail already show it as well.
                if (!Checks || _evidence.Length > 0 || NoNewTests.IsMatch(_request)) return;
                var classes = await Task.Run(() => _p._map.TestClasses(_files), cancellationToken);
                if (_causalWriters.Count > 0)
                {
                    var terms = _causalWriters.SelectMany(w => w.Member.Name.Split('.')).Where(n => n.Length >= 3).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    classes = classes.OrderByDescending(c => terms.Count(n => c.Name.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        c.Tests.Any(t => t.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0))).ToList();
                }
                if (classes.Count == 0) return;
                var target = await ChooseTestClassAsync(classes, cancellationToken);
                _observer.OnNotice($"Writing a test that fails because of the bug, in {target.Path}.");
                string tried = "", problem = "";
                bool unanswered = false;
                var attemptedBodies = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < MaxTests; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Steps++;
                    var text = await InternalQuery.AskTextAsync(_llm, _session, TestRules, TestQuestion(target, tried, problem), cancellationToken, thinkLess: unanswered);
                    unanswered = text is null;
                    if (text is null) continue;
                    if (Nothing.IsMatch(text)) break;
                    var (test, wrong) = _p._map.ReadTest(target, text);
                    if (test is null)
                    {
                        (tried, problem) = (Clip(text, 1500), wrong);
                        continue;
                    }

                    // A renamed or re-indented identical rejected method is not a different reproducer.
                    var body = Regex.Replace(test.Code, @"\b" + Regex.Escape(ShortName(test.Name)) + @"(?=\s*\()", "<test>");
                    if (!attemptedBodies.Add(Trimmed(body.Split('\n'))))
                    {
                        _reproductionFeedback = "No valid reproducer: the model repeated a previously rejected test body. Do not treat that test as evidence. Trace the requested behavior instead.";
                        break;
                    }

                    int start = Context.Backups.Count, messages = _messages.Count;
                    if (!await AddAsync(target, test)) break;
                    var (doubt, report) = await DoubtAsync(target, test);
                    if (doubt is null)
                    {
                        (_test, _testPath) = (test, target.Path);
                        _reproductionFeedback = "";
                        _typesInErrors.Clear();
                        _evidence = $"This test shows the bug. It was added to {target.Path} and fails; it has to pass with the change, and is not part of it:\n```csharp\n{test.Code}\n```\nHow it fails:\n{Clip(report!.Text, 1500)}";
                        Context.Stats.Count(AgentStats.PipelineReproduced);
                        _observer.OnNotice($"{test.Name} fails because of the bug.");
                        return;
                    }

                    // When someone else changed the file meanwhile it stays, and the conversation shows it.
                    if (WorseEdits.TakeBack(Context, start) is null) break;
                    _messages.RemoveRange(messages, _messages.Count - messages);
                    if (doubt.Length == 0) break;
                    (tried, problem) = (test.Code, doubt);
                    _reproductionFeedback = "The previous reproducer did not demonstrate the reported bug. Do not use it as evidence or change product code merely to satisfy it. Failure: " + Clip(doubt, 1000);
                }

                _typesInErrors.Clear();
                _observer.OnNotice("There is no test that shows the bug; going on without one.");
            }

            async Task<TestClass> ChooseTestClassAsync(IReadOnlyList<TestClass> classes, CancellationToken cancellationToken)
            {
                if (classes.Count == 1) return classes[0];
                var list = string.Concat(classes.Take(MaxListed).Select(c => $"- {ShortName(c.Name)} ({c.Path}): {string.Join(", ", c.Tests.Take(12))}\n"));
                var answer = await AskAsync("You find the test class that a new test for a bug belongs in. You see the classes with the names of their tests.",
                    About() + (CausalHint.Length > 0 ? "\n\n" + CausalHint : "") + $"\n\nTest classes:\n{list}\nWhich one exercises the whole scenario through production entry points, including the operation that changes state rather than only the code observing it? One class name.", "classes", cancellationToken);
                return classes.FirstOrDefault(c => answer.Any(a => string.Equals(ShortName(a.Trim(' ', '`', '"')), ShortName(c.Name), StringComparison.OrdinalIgnoreCase))) ?? classes[0];
            }

            /// <summary>Puts the test into its class; false when that is not allowed.</summary>
            async Task<bool> AddAsync(TestClass target, NewTest test)
            {
                int messages = _messages.Count;
                Context.Tracker.Record(Context.ResolvePath(target.Path));
                Context.Tracker.Shown(Context.ResolvePath(target.Path));
                var read = await CallAsync("read", new JsonObject { ["path"] = target.Path, ["offset"] = test.Line, ["limit"] = test.EndLine - test.Line + 1 });
                if (!read.IsError && !(await CallAsync("edit", new JsonObject { ["path"] = target.Path, ["old_string"] = test.Old, ["new_string"] = test.New })).IsError) return true;
                Context.Tracker.Forget(Context.ResolvePath(target.Path));
                _messages.RemoveRange(messages, _messages.Count - messages);
                return false;
            }

            /// <summary>Runs the new test. Null when it fails as it should, or else why it does not show the bug; empty when it cannot run here.</summary>
            async Task<(string? Doubt, CheckReport? Report)> DoubtAsync(TestClass target, NewTest test)
            {
                _reproducerCase = null;
                var path = Context.ResolvePath(target.Path);
                var before = BackupStore.Hash(path);
                var report = await CheckAsync("test", "FullyQualifiedName=" + test.Name);
                if (before is null || before == BackupStore.Unreadable || before != BackupStore.Hash(path)) return ("", report);
                if (report is null || report.Outcome == CheckOutcome.Unavailable || report.OnlySetupErrors) return ("", report);
                if (report.Outcome == CheckOutcome.Passed)
                    return (report.Tests?.Cases.Any(c => Is(test, c.MethodName) && c.IsPassed) == true
                        ? "It passes although the bug is there, so it does not show it." : "", report);
                if (report.Tests is not { Failures: { Count: > 0 } failures })
                {
                    NoteTypes(report);
                    return ("It does not build:\n" + Clip(report.Text, MaxEvidenceChars), report);
                }

                var exact = failures.Where(f => Is(test, f.MethodName)).ToList();
                if (exact.Count != 1 || string.IsNullOrWhiteSpace(exact[0].Source)) return ("", report);
                if (failures.Count != 1) return ("The selected test run also failed unrelated tests, so its failure is not isolated evidence of the reported bug.\n" + Clip(report.Text, MaxEvidenceChars), report);
                var failure = exact[0];
                if (report.Tests.Cases.Count(c => c.SameCase(failure)) != 1) return ("", report);
                bool asserted = Asserted.IsMatch(failure.Message ?? "");
                if (asserted && NotReached(target, test, failure) is { } early)
                {
                    return ($"It fails at {early.Failed} and never gets to {early.Next}, so what it sets up is not what it takes for granted; that is not the bug. " +
                            "Set it up so that this assertion holds, with other values where it needs them. Do not shorten the scenario to a setup failure; reach the reported symptom.\n" + Clip(report.Text, MaxEvidenceChars), report);
                }

                if (!asserted && !AboutErrors.IsMatch(_request)) return ("It stops with an error before it gets to what the request is about:\n" + Clip(report.Text, MaxEvidenceChars), report);
                _reproducerCase = failure;
                _reproducerFileHash = before;
                return (null, report);
            }

            (string Failed, string Next)? NotReached(TestClass target, NewTest test, TestCaseResult failure)
            {
                var file = Context.ResolvePath(target.Path);
                return BuildRunner.Frames(failure.StackTrace, Context.Root).Where(f => string.Equals(f.Path, file, StringComparison.OrdinalIgnoreCase))
                    .Select(f => _p._map.NotReached(target, test, f.Line)).FirstOrDefault(n => n is not null);
            }

            string TestQuestion(TestClass target, string tried, string problem)
            {
                var tests = _p._map.Excerpt(target, _codeTokens / 2);
                var sb = new StringBuilder();
                WriteCode(sb, tests, target.Path);
                sb.Append("\nThe test class, ").Append(target.Path).Append(":\n```csharp\n").Append(tests).Append("```\n\n").Append(About());
                if (CausalHint.Length > 0) sb.Append("\n\n").Append(CausalHint);
                if (problem.Length > 0) sb.Append("\n\nThis was your answer before:\n").Append(tried).Append("\nWhat is wrong with it:\n").Append(problem).Append("\n\nWrite the whole test again, corrected.");
                return sb.ToString();
            }

            bool ShowsBug(string failed) => _test is not null && (_reproducerCase?.Name == failed || Is(_test, failed));

            /// <summary>Short names are ambiguous across classes and projects; use the full method name.</summary>
            static bool Is(NewTest test, string name) => string.Equals(name.Split('(')[0].Trim(), test.Name, StringComparison.Ordinal);

            static string ShortName(string name) => name.Substring(name.LastIndexOf('.') + 1);
        }
    }
}
