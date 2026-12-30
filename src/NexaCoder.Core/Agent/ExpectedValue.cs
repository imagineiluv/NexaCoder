using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Build;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Agent
{
    /// <summary>A test with <see cref="ExpectedValue.Hole"/> in the place of a value it expects, without its comments, its name and its other assertions.</summary>
    /// <param name="Helpers">The other members of the test class that it may use.</param>
    /// <param name="Code">The code it calls, as it was before the request.</param>
    /// <param name="Assertion">The assertion as it is in the file.</param>
    /// <param name="Expected">The value in it; empty for Assert.True and Assert.False.</param>
    /// <param name="Opposite">For those two, the same assertion with the other one.</param>
    public sealed record HiddenValue(string Test, string Helpers, string Code, string Assertion, string Expected, string Opposite)
    {
        /// <summary>The assertion with another value, written as the one in the file was: 90000 for 80000m is 90000m, Paid for OrderStatus.Open is OrderStatus.Paid.</summary>
        public string With(string value)
        {
            if (Expected.Length == 0) return Opposite;
            value = ExpectedValue.Trimmed(value);
            var type = Expected.Substring(0, Expected.LastIndexOf('.') + 1);
            if (type.Length > 0 && !char.IsDigit(Expected[0]) && Expected[0] is not ('-' or '"') && Regex.IsMatch(value, @"^[A-Za-z_]\w*$")) value = type + value;
            char last = Expected[Expected.Length - 1];
            if (char.IsDigit(value.Length > 0 ? value[value.Length - 1] : ' ') && char.IsDigit(Expected.TrimStart('-', '+')[0]) && last is 'm' or 'M' or 'd' or 'D' or 'f' or 'F' or 'L') value += last;
            int at = Assertion.IndexOf(Expected, Assertion.IndexOf('(') + 1, StringComparison.Ordinal);
            return Assertion.Substring(0, at) + value + Assertion.Substring(at + Expected.Length);
        }
    }

    /// <summary>A test of this request that failed in one of its own assertions.</summary>
    /// <param name="Display">The path as the model knows it.</param>
    public sealed record NewTestFailure(string Test, string Path, string Display, int Line, string Message);

    /// <summary>
    /// A test the model wrote for this request fails: is the test wrong, or the code? Small models put a number into the test that they
    /// never worked out (stock 10, one sold, order cancelled: "1", then "1000"), and then look for the mistake in code that is right. So the
    /// model is asked what belongs there without seeing what the test expected or what the code gives, a few times. When most answers are
    /// what the code gives, the test is wrong. That they are what the test expects says little: the same mistake is easily made twice.
    /// </summary>
    public sealed class ExpectedValue
    {
        public const string Hole = "???";

        const int Most = 9;
        const int MaxRequestChars = 3000;

        const string Rules =
            "You work out the value that a test has to expect. You get a request for a change of a C# code base, the code before that change, and a test for the code after it. " +
            "In one assertion of the test stands ??? for the expected value.\n" +
            "Go through the test line by line with its values, and write down in \"steps\", in at most eight short lines, what each line changes: first the state that is set up, then every call. " +
            "Where the request asks for something else than the code did before, the request counts. Then give in \"value\" only the value that belongs at ???, as a C# literal.";

        static readonly JsonObject Schema = new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject { ["steps"] = new JsonObject { ["type"] = "string" }, ["value"] = new JsonObject { ["type"] = "string" } },
            ["required"] = new JsonArray("steps", "value"),
            ["additionalProperties"] = false,
        };

        // xunit; NUnit says "But was:"; MSTest puts the values into <>.
        static readonly Regex Values = new(@"Expected:\s*(?:<(?<expected>[^>\n]*)>|(?<expected>[^\n]*?))\s*\.?\s*(?:Actual|But was):\s*(?:<(?<actual>[^>\n]*)>|(?<actual>[^\n]*))", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        static readonly Regex Number = new(@"^[-+]?\d[\d_]*(?:\.\d+)?(?=[mdfl]?$)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        static readonly Regex Before = new(@"^.*[:=]\s+(?=\S+$)", RegexOptions.CultureInvariant | RegexOptions.Singleline);
        static readonly Regex Qualified = new(@"^(?:\w+\.)+(?=\p{L}\w*$)", RegexOptions.CultureInvariant);

        readonly ILlmClient _llm;
        readonly AgentSession _session;
        readonly ToolContext _context;
        readonly Func<string, int, IReadOnlyList<string>, HiddenValue?> _read;
        readonly Dictionary<string, TestVerdict?> _said = new(StringComparer.Ordinal);

        /// <param name="read">The assertion on this line of a test file, given the texts of the code from before the request; null when it expects no single value.</param>
        public ExpectedValue(ILlmClient llm, AgentSession session, ToolContext context, Func<string, int, IReadOnlyList<string>, HiddenValue?> read)
        {
            _llm = llm;
            _session = session;
            _context = context;
            _read = read;
        }

        /// <summary>How often the model is asked; 0: never.</summary>
        public static int Votes(NexaConfig config) => Compat.Clamp(config.Agent.TestVotes, 0, Most);

        /// <summary>Not for a bug: what the code did before is what the question shows, and that is the mistake then. An 8B model worked out the old, wrong value from it.</summary>
        public static bool Fits(string request, NexaConfig config) => Votes(config) > 0 && Recipes.KindOf(request) != Recipes.Bug;

        /// <summary>Finds out whether the test is wrong and keeps it with the last test run, for every hint about that failure. False when it did not become clear.</summary>
        public async Task<bool> JudgeAsync(string request, NewTestFailure failure, CancellationToken cancellationToken) =>
            (_context.Verification.Verdict = await FindAsync(request, failure, cancellationToken)) is not null;

        async Task<TestVerdict?> FindAsync(string request, NewTestFailure failure, CancellationToken cancellationToken)
        {
            int votes = Votes(_context.Config);
            if (votes == 0 || Parts(failure.Message) is not { } values) return null;
            var (expected, actual) = (Normal(values.Expected), Normal(values.Actual));
            if (expected == actual || expected.Length == 0 || actual.Length == 0) return null;
            var key = $"{failure.Test}\n{failure.Line}\n{expected}\n{actual}";
            if (_said.TryGetValue(key, out var before)) return before;

            HiddenValue? hidden;
            try
            {
                hidden = _read(failure.Path, failure.Line, CodeBefore());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }

            if (hidden is null) return null;
            var question = Question(request, hidden);
            var answer = await InternalQuery.AskMajorityAsync(_llm, _session, _context.Config.Llm, votes, Rules, question, Schema, a => Normal(a["value"]?.ToString() ?? "") is { Length: > 0 } v ? v : null, cancellationToken, needMajority: true);
            var said = answer is null ? null : Verdict(failure, hidden, answer["value"]?.ToString() ?? "", expected, actual);
            _said[key] = said;
            return said;
        }

        TestVerdict? Verdict(NewTestFailure failure, HiddenValue hidden, string value, string expected, string actual)
        {
            if (Normal(value) == actual)
            {
                _context.Stats.Count(AgentStats.TestValueWrong);
                return new TestVerdict(failure.Path, failure.Line, $"The test {failure.Test} is wrong, not the code: worked out again from the request, step by step, what belongs in line {failure.Line} of {failure.Display} is {actual}, and that is what the code gives. " +
                       $"The {expected} there was a mistake. Leave the code as it is, and change only this in the test: `{hidden.Assertion}` becomes `{hidden.With(value)}`, and a comment that says otherwise goes.");
            }

            _context.Stats.Count(Normal(value) == expected ? AgentStats.TestValueKept : AgentStats.TestValueOther);
            return null;
        }

        static string Question(string request, HiddenValue hidden)
        {
            var sb = new StringBuilder("The request:\n");
            request = request.Trim();
            sb.Append(request.Length > MaxRequestChars ? request.Substring(0, MaxRequestChars) + "\n..." : request);
            if (hidden.Code.Length > 0) sb.Append("\n\nThe code before the change:\n```csharp\n").Append(hidden.Code.Trim('\n')).Append("\n```");
            sb.Append("\n\nThe test:\n```csharp\n");
            if (hidden.Helpers.Length > 0) sb.Append(hidden.Helpers.Trim('\n')).Append("\n\n");
            return sb.Append(hidden.Test.Trim('\n')).Append("\n```\n\nWhat value belongs at ???").ToString();
        }

        /// <summary>The texts of the C# files the request changed, as they were before it; not of tests, and not of new files.</summary>
        IReadOnlyList<string> CodeBefore()
        {
            var texts = new List<string>();
            foreach (var change in _context.Backups.Changes.Where(c => c.Turn == _context.Backups.CurrentTurn).GroupBy(c => c.Target, PathUtil.Comparer).Select(g => g.First()))
            {
                if (change.Backup is null || !change.Target.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || Goals.BugReproduction.IsTestFile(_context.Display(change.Target)) || !File.Exists(change.Backup)) continue;
                texts.Add(TextFile.Read(change.Backup).Text);
            }

            return texts;
        }

        /// <summary>A value without what a model puts around it, also in front: "stock: 10", "10 - 3 = 7".</summary>
        internal static string Trimmed(string value)
        {
            value = value.Trim(' ', '\t', '\r', '\n', ';', '`');
            return value.StartsWith("\"", StringComparison.Ordinal) ? value : Before.Replace(value, "").Trim('`');
        }

        /// <summary>What the message of a failed assertion says was expected and what came out.</summary>
        internal static (string Expected, string Actual)? Parts(string? message)
        {
            var m = Values.Match((message ?? "").Replace("\r", ""));
            return m.Success ? (m.Groups["expected"].Value.Trim(), m.Groups["actual"].Value.Trim()) : null;
        }

        /// <summary>A value as it can be compared: 100_000m, 100000 and 100000.0 are the same, as are OrderStatus.Paid and Paid.</summary>
        internal static string Normal(string value)
        {
            value = Trimmed(value);
            if (value.Length > 1 && value[0] == '"' && value[value.Length - 1] == '"') return value;
            if (Number.Match(value) is { Success: true } n && decimal.TryParse(n.Value.Replace("_", ""), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var number))
                return (number / 1.0000000000000000000000000000m).ToString(System.Globalization.CultureInfo.InvariantCulture);
            value = value == "(null)" ? "null" : Qualified.Replace(value, "");
            return value is "True" or "False" ? value.ToLowerInvariant() : value;
        }
    }
}
