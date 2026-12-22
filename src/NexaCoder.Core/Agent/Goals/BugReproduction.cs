using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NexaCoder.Core.Build;
using NexaCoder.Core.Files;
using NexaCoder.Core.Tools;

namespace NexaCoder.Core.Agent.Goals
{
    /// <summary>
    /// Watches the test runs of a goal that fixes a bug: a test the model wrote that fails before anything but tests was changed
    /// shows the bug, so it becomes a check of the goal (agent.goal.reproduceFirst).
    /// </summary>
    sealed class BugReproduction : IDisposable
    {
        public const string Hint =
            "This is a bug. Before you change the code, write a test that fails because of it (if the repository has a test project and no test fails because of it already), " +
            "and run it with test and its name as filter. NexaCoder then checks that test too.";

        const int MaxTests = 5;

        // "tests/Helper.cs", "Shop.Tests/A.cs", "OrderTests.cs", "UnitTest1.cs"; not "Latest.cs".
        static readonly Regex TestPath = new(@"(?:Tests?|Specs?|(?<![A-Za-z])(?:tests?|specs?))\d*(?=[/.]|$)", RegexOptions.CultureInvariant);

        readonly ToolContext _context;
        readonly int _startTurn;

        public BugReproduction(ToolContext context, int startTurn)
        {
            _context = context;
            _startTurn = startTurn;
            context.Verification.Recorded += OnRecorded;
        }

        /// <summary>The check for the tests that showed the bug; null while there are none.</summary>
        public string? Check { get; private set; }

        public void Dispose() => _context.Verification.Recorded -= OnRecorded;

        internal static bool IsTestFile(string path) => TestPath.IsMatch(PathUtil.ToSlash(path));

        void OnRecorded(CheckJob job, CheckReport report)
        {
            if (Check is not null || !job.IsTest || report.Tests is not { Failed: > 0 } tests) return;
            var changed = _context.Backups.Changes.Where(c => c.Turn >= _startTurn).Select(c => c.Target).Distinct(PathUtil.Comparer).Where(VerificationState.IsBuildInput).ToList();
            if (changed.Count == 0 || changed.Any(f => !IsTestFile(_context.Display(f)))) return;

            var written = string.Join("\n", changed.Where(File.Exists).Select(f => TextFile.Read(f).Text));
            var names = tests.Failures.Select(f => f.Name.Split('(')[0].Trim()).Where(n => n.Length > 0).Distinct()
                .Where(n => Regex.IsMatch(written, @"\b" + Regex.Escape(n.Substring(n.LastIndexOf('.') + 1)) + @"\b")).Take(MaxTests).ToList();
            if (names.Count > 0) Check = "test " + string.Join("|", names.Select(n => "FullyQualifiedName~" + n));
        }
    }
}
