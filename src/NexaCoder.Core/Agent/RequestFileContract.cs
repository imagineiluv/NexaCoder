using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NexaCoder.Core.Config;
using NexaCoder.Core.Files;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Tools;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Agent.Subagents;

namespace NexaCoder.Core.Agent
{
    /// <summary>
    /// Bounded, explicit file roles from the current user request, independent of any model plan or summary.
    /// Only recognizable named file operations are enforced. A recorded read or byte change is evidence of
    /// execution, not proof that the content meets a semantic requirement.
    /// </summary>
    internal sealed class RequestFileContract
    {
        const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        const string Ext = @"(?:txt|md|csv|tsv|json|xml|yaml|yml|ini|config|log|cs|csproj|sln|xaml|resx|props|targets|sql|html|css|js|ts|java|py|ps1|docx|xlsx|xlsm|pdf)";
        const string Name = @"[\p{L}\p{N}_./\\-]+\." + Ext;
        static readonly Regex PathToken = new(@"(?<![\p{L}\p{N}_./\\-])@?(?:\x60(?<path>[^`\r\n]{1,160}\." + Ext + @")\x60|""(?<path>[^""\r\n]{1,160}\." + Ext + @")""|(?<path>" + Name + @"))(?![A-Za-z0-9_-]|\.[A-Za-z0-9_])", Options, TimeSpan.FromMilliseconds(100));
        static readonly Regex ReadBefore = new(@"\b(?:read|open|inspect|refer\s+to|reference|use|review)\s+(?:the\s+)?(?:file\s+)?$", Options);
        static readonly Regex WriteBefore = new(@"\b(?:create|write|edit|modify|update|change|save|rewrite)\s+(?:the\s+)?(?:file\s+)?$", Options);
        static readonly Regex CreateBefore = new(@"\bcreate\s+(?:the\s+)?(?:file\s+)?$", Options);
        static readonly Regex ModifyBefore = new(@"\b(?:edit|modify|update|change|rewrite)\s+(?:the\s+)?(?:file\s+)?$", Options);
        static readonly Regex NoBefore = new(@"\b(?:do\s+not|don't|never|without|not\s+to|how\s+to)\b", Options);
        const string Particle = @"^\s*(?:(?:을|를|은|는|에|의|도)\s*)?(?:파일\s*(?:을|를|은|는|에|도)?\s*)?";
        static readonly Regex ReadAfter = new(Particle + @"(?:참고(?:해서|하여|하고|해|하)|읽(?:어|고|은|으|기)|열어|확인(?:해|하고|해서))", Options);
        static readonly Regex WriteAfter = new(Particle + @"(?:새(?:로)?\s*)?(?:만들(?:어|고|어줘|어주)|생성(?:해|하고|하(?:세요|도록))|작성(?:해|하고|하(?:세요|도록))|수정(?:해|하고|하(?:세요|도록))|변경(?:해|하고|하(?:세요|도록))|편집(?:해|하고|하(?:세요|도록))|저장(?:해|하고|하(?:세요|도록))|바꿔)", Options);
        static readonly Regex CreateAfter = new(Particle + @"(?:새(?:로)?\s*)?(?:만들(?:어|고)|생성(?:해|하고|하(?:세요|도록)))", Options);
        static readonly Regex ModifyAfter = new(Particle + @"(?:수정|변경|편집|바꿔)", Options);
        static readonly Regex NegativeAfter = new(@"(?:하지\s*마|하지\s*않|지\s*마|지\s*않|없이|안\s*해)", Options);
        static readonly Regex Join = new(@"^\s*(?:,?\s*(?:and|&)|,|와|과|하고|이랑|및)\s*$", Options);
        static readonly Regex Advice = new(@"^\s*(?:how|what|why|where|which|explain|describe)\b|(?:어떻게|방법).{0,35}(?:알려|설명)", Options);
        // A conditional change is not an unconditional obligation to mutate bytes.
        static readonly Regex Conditional = new(@"\b(?:if\s+(?:needed|necessary|already)|only\s+if|unless|already\s+correct)\b|필요(?:한\s*경우|하면|할\s*때)|이미.{0,40}(?:변경하지|수정하지|그대로)", Options);
        const int MaxFiles = 8;

        sealed class Entry
        {
            public Entry(string name, string? path, bool read, bool write, bool create, bool modify)
            {
                (Name, Path, Read, Write, Create, Modify) = (name, path, read, write, create, modify);
                InitiallyExists = path != null && File.Exists(path);
            }
            public string Name { get; }
            public string? Path { get; }
            public bool Read { get; set; }
            public bool Write { get; set; }
            public bool Create { get; set; }
            public bool Modify { get; set; }
            public bool InitiallyExists { get; }
            public string? Conflict => Create && InitiallyExists ? "requested new file already exists; explicit overwrite required" :
                Modify && !InitiallyExists && !Create ? "requested existing file is missing; clarify before creating" : null;
            public bool Seen { get; set; }
            public string? ReadHash { get; set; }
        }
        // Deliberately require a direct, terminal request for the whole suite. Do not
        // infer that a request for a specific filter or an explanation needs every test.
        static readonly Regex FullSuite = new(
            @"(?:^|[.!?;\n]|\b(?:and|then)\s+)(?:\s*(?:then\s+)?(?:run|execute)\s+(?:the\s+)?all\s+(?:the\s+)?(?:unit\s+)?tests?\b)(?=\s*(?:[.!;,]|$))|(?:전체\s*(?:회귀\s*)?테스트|테스트\s*모두)(?:를|도)?\s*(?:실행|진행|돌려)(?:해\s*(?:줘|주세요)?|해요|주세요|줘|하기)?(?=\s*(?:[.!;,]|$))",
            Options, TimeSpan.FromMilliseconds(100));

        static readonly Regex Abbreviation = new(
            @"(?:\b(?:[a-z]\.){1,4}|\b(?:mr|mrs|ms|dr|prof|sr|jr|vs|etc|no|fig|ref|rev|approx|dept|incl|ex)\.)$",
            Options, TimeSpan.FromMilliseconds(100));

        // Only sentence punctuation, not the dot inside a filename, a version or an
        // abbreviation, can end the scope of a previous negation.
        static bool SuiteClauseBoundary(string text, int index)
        {
            char c = text[index];
            if (c is ';' or '\r' or '\n') return true;
            if (c is not ('.' or '!' or '?') || index + 1 < text.Length && !char.IsWhiteSpace(text[index + 1])) return false;
            if (c != '.') return true;
            int start = Math.Max(0, index - 32);
            return !Abbreviation.IsMatch(text.Substring(start, index + 1 - start));
        }

        readonly List<Entry> _files;
        readonly bool _requiresFullSuite;
        readonly long _suiteStart;
        RequestFileContract(List<Entry> files, bool requiresFullSuite, long suiteStart) =>
            (_files, _requiresFullSuite, _suiteStart) = (files, requiresFullSuite, suiteStart);

        internal static bool IsOn(NexaConfig config) => (config.Agent.FileTaskContract ?? "").Trim().ToLowerInvariant() switch
        {
            "on" => true, "off" => false, _ => ModelProfile.NamedFileEvidence(config)
        };

        public static RequestFileContract? From(string input, ToolContext context)
        {
            if (!IsOn(context.Config) || input.Length > 12000 || Advice.IsMatch(input)) return null;
            try
            {
                // Fenced snippets are data, not file-operation instructions.
                var prose = Regex.Replace(input, @"\x60{3}[\s\S]*?(?:\x60{3}|$)", " ", Options, TimeSpan.FromMilliseconds(100));
                var matches = PathToken.Matches(prose).Cast<Match>().Take(MaxFiles + 1).ToList();
                if (matches.Count == 0 || matches.Count > MaxFiles) return null;
                var entries = new List<Entry>();
                bool conditional = Conditional.IsMatch(prose);
                var roles = new (bool Read, bool Write, bool Create, bool Modify)[matches.Count];
                for (int i = 0; i < matches.Count; i++)
                {
                    var m = matches[i];
                    int start = i == 0 ? 0 : matches[i - 1].Index + matches[i - 1].Length;
                    int end = i + 1 == matches.Count ? prose.Length : matches[i + 1].Index;
                    var left = prose.Substring(start, m.Index - start);
                    var right = prose.Substring(m.Index + m.Length, end - m.Index - m.Length);
                    // A negation earlier in a different sentence does not negate this operation.
                    var clause = left.Substring(Math.Max(left.LastIndexOf('.'), Math.Max(left.LastIndexOf(';'), left.LastIndexOf('\n'))) + 1);
                    bool read = !NoBefore.IsMatch(clause) && ReadBefore.IsMatch(left) || ReadAfter.IsMatch(right) && !NegativeAfter.IsMatch(right);
                    bool write = !conditional && ((!NoBefore.IsMatch(clause) && WriteBefore.IsMatch(left)) || WriteAfter.IsMatch(right) && !NegativeAfter.IsMatch(right));
                    roles[i] = (read, write, write && (CreateBefore.IsMatch(left) || CreateAfter.IsMatch(right)),
                        write && (ModifyBefore.IsMatch(left) || ModifyAfter.IsMatch(right)));
                }
                // Explicit lists: "edit A.txt and B.txt", "A.txt와 B.txt 수정해줘".
                for (int i = 1; i < matches.Count; i++)
                {
                    var previous = matches[i - 1];
                    var gap = prose.Substring(previous.Index + previous.Length, matches[i].Index - previous.Index - previous.Length);
                    if (!Join.IsMatch(gap)) continue;
                    if (!roles[i].Read && !roles[i].Write) roles[i] = roles[i - 1];
                }
                for (int i = matches.Count - 1; i >= 1; i--)
                {
                    var previous = matches[i - 1];
                    var gap = prose.Substring(previous.Index + previous.Length, matches[i].Index - previous.Index - previous.Length);
                    if (Join.IsMatch(gap) && !roles[i - 1].Read && !roles[i - 1].Write) roles[i - 1] = roles[i];
                }

                for (int i = 0; i < matches.Count; i++)
                {
                    var (read, write, create, modify) = roles[i];
                    if (!read && !write) continue;
                    var name = matches[i].Groups["path"].Value;
                    var full = Resolve(name, context, create);
                    var same = entries.FirstOrDefault(e => full != null && e.Path != null ? PathUtil.Comparer.Equals(e.Path, full) : e.Name == name);
                    if (same != null) { same.Read |= read; same.Write |= write; same.Create |= create; same.Modify |= modify; }
                    else entries.Add(new Entry(full == null ? name : context.Display(full), full, read, write, create, modify));
                }
                // Quoted examples and inline code can be the desired file contents, not instructions to execute.
                // Apostrophes inside words (e.g. don't) are not the start of quoted text.
                var testProse = Regex.Replace(prose,
                    @"(?:""[^""\r\n]*""|\x60[^\x60\r\n]*\x60|(?<![\p{L}\p{N}])'(?:[^'\r\n]|(?<=\p{L})'(?=\p{L}))*'(?![\p{L}\p{N}]))",
                    " ", Options, TimeSpan.FromMilliseconds(100));
                bool requiresFullSuite = !conditional && entries.Any(e => e.Write) && FullSuite.Matches(testProse).Cast<Match>().Any(m =>
                {
                    // The regex can match a period before "run all tests"; reject it if that
                    // is the period in e.g. instead of a new imperative sentence.
                    if (testProse[m.Index] is '.' or '!' or '?' && !SuiteClauseBoundary(testProse, m.Index)) return false;
                    int start = m.Index;
                    while (start >= 0 && !SuiteClauseBoundary(testProse, start)) start--;
                    start++;
                    var clause = testProse.Substring(start, m.Index + m.Length - start);
                    return !NoBefore.IsMatch(clause) && !NegativeAfter.IsMatch(clause);
                });
                return entries.Count == 0 ? null : new RequestFileContract(entries, requiresFullSuite, context.Verification.FullSuiteReceiptCount);
            }
            catch (RegexMatchTimeoutException) { return null; }
        }

        static bool CanInspect(ToolContext context, string full)
        {
            if (!PathUtil.IsUnder(context.Root, full)) return false;
            var display = context.Display(full);
            if (PathUtil.ToSlash(display).Split('/').Any(p => p.Equals(".git", StringComparison.OrdinalIgnoreCase) || p.Equals(".nexacoder", StringComparison.OrdinalIgnoreCase))) return false;
            return context.Permissions.Evaluate("read", display) == PermissionEffect.Allow &&
                !context.Permissions.RequiresExplicitApproval("read", display) &&
                PathUtil.IsSafePath(full);
        }

        static string? Resolve(string name, ToolContext context, bool create)
        {
            try
            {
                string full = context.ResolvePath(name);
                if (!CanInspect(context, full)) return null;
                if (create || File.Exists(full) || name.IndexOf('/') >= 0 || name.IndexOf('\\') >= 0) return full;
                // Only a unique existing basename is inferred. Two possible files need a choice.
                if (context.Permissions.Evaluate("read", ".") != NexaCoder.Core.Permissions.PermissionEffect.Allow) return full;
                var bounded = context.Walker.EnumerateFiles(context.Root).Take(10001).ToList();
                if (bounded.Count > 10000) return null;
                var similar = bounded
                    .Where(f => PathUtil.Comparer.Equals(Path.GetFileName(f), name)).Take(2).ToList();
                if (similar.Any(f => !CanInspect(context, f))) return null;
                if (similar.Count == 1) return similar[0];
                return similar.Count == 0 ? full : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
        }

        Entry? Find(string? path, ToolContext context)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            try
            {
                var full = context.ResolvePath(path);
                return _files.FirstOrDefault(e => e.Path != null && PathUtil.Comparer.Equals(e.Path, full));
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException) { return null; }
        }

        public void ReadPresented(string? path, ToolContext context)
        {
            if (Find(path, context) is not { Read: true, Path: { } full } entry || !CanInspect(context, full) || !File.Exists(full)) return;
            entry.Seen = true;
            entry.ReadHash = context.Tracker.RecordedHash(full);
        }

        static bool SourceRead(Entry e, ToolContext context)
        {
            if (!e.Read || !e.Seen || e.Path == null || !CanInspect(context, e.Path)) return false;
            // The target may legitimately have changed after being read. Other sources must still match
            // their last authorized text read, when the format has a tracked hash.
            return File.Exists(e.Path) && (e.Write || e.ReadHash == null || BackupStore.Hash(e.Path) == e.ReadHash);
        }

        public string? Refusal(ToolContext context, ITool tool, ToolArgs args)
        {
            if (tool.Name == "subagent" && (tool is not SubagentTool known || known.CanChangeFiles(args)))
                return "File requirement: use the native file tools in this request rather than handing edits to a subagent, so the file evidence and reference-only restrictions stay with the edits.";
            if (tool.Name is "rename_symbol" or "move_symbol" && _files.Any(e => e.Path == null || e.Read && (!e.Write || !SourceRead(e, context))))
                return "File requirement: a multi-file symbol operation has an unknown touched-file set. Use an explicit native file edit without changing the reference.";
            if (tool.IsReadOnly || tool.Name is "build" or "test") return null;
            if (tool.Name is not ("write" or "edit" or "replace_symbol" or "copy_file")) return null;
            if (_files.Any(e => e.Path == null)) return "File requirement: resolve ambiguous or unsafe paths before writing files.";
            var target = Find(args.GetString("path"), context);
            if (target?.Conflict is { } conflict) return $"File requirement: {target.Name}: {conflict}.";
            if (target is { Create: true, Path: { } created } && File.Exists(created) &&
                !context.Backups.Changes.Any(c => c.Turn == context.Backups.CurrentTurn && PathUtil.Comparer.Equals(c.Target, created)))
                return $"File requirement: {target.Name} appeared after this request began; do not overwrite it.";
            if (target is { Read: true, Write: false } source)
                return $"File requirement: {source.Name} is a read-only reference, not the requested write target.";
            if (_files.Any(e => e.Write) && _files.Where(e => e.Read).FirstOrDefault(e => !SourceRead(e, context)) is { } missing)
                return $"File requirement: read {missing.Name} and inspect the returned source before modifying the requested target.";
            return null;
        }

        static bool VerifiedWrite(Entry entry, ToolContext context)
        {
            if (entry.Path == null || entry.Conflict != null || !CanInspect(context, entry.Path)) return false;
            var changes = context.Backups.Changes.Where(c => c.Turn == context.Backups.CurrentTurn && PathUtil.Comparer.Equals(c.Target, entry.Path)).ToList();
            if (changes.Count == 0) return false;
            var current = BackupStore.Hash(entry.Path);
            if (current == null || current == BackupStore.Unreadable || current != changes.Last().AfterHash) return false;
            var original = changes[0].Backup is { } backup ? BackupStore.Hash(backup) : null;
            return original != BackupStore.Unreadable && original != current;
        }

        bool FullSuiteVerified(ToolContext context) =>
            context.Verification.FullSuiteVerifiedAfter(_suiteStart, context.Backups, _files.Where(e => e.Write && e.Path != null).Select(e => e.Path!));

        public string Describe(ToolContext context) => "[file requirements, from explicit user wording; content correctness still needs verification] " +
            string.Join("; ", _files.Select(e => e.Name + ": " + (e.Path == null ? "unresolved or not permitted; clarify" :
                (e.Read ? (e.Seen ? "read observed" : "read pending") : "") +
                (e.Read && e.Write ? ", " : "") +
                (e.Write ? (context.Backups.Changes.Any(c => c.Turn == context.Backups.CurrentTurn && PathUtil.Comparer.Equals(c.Target, e.Path)) ? "recorded write; verify at finish" : "write pending") : " (reference only)")))) +
            ". Read references first. Create new files with write; prefer edit for existing files." +
            (_requiresFullSuite ? (FullSuiteVerified(context) ? " All tests: fresh full-suite pass observed." :
                " All tests: pending. After editing, call test for the default target without a filter; do not claim success for skipped or unavailable tests.") : "") +
            " Do not report missing work as complete.";

        public string? Missing(ToolContext context)
        {
            var pending = _files.SelectMany(e => e.Path == null ? new[] { e.Name + ": path unresolved or not permitted; clarify" } :
                (e.Read && !SourceRead(e, context) ? new[] { e.Name + ": no verified reference read" } : Array.Empty<string>())
                .Concat(e.Write && !VerifiedWrite(e, context) ? new[] { e.Name + ": " + (e.Conflict ?? "no verified net file change") } : Array.Empty<string>())).ToList();
            if (_requiresFullSuite && !FullSuiteVerified(context))
                pending.Add("all tests: no fresh, current, unfiltered default-target pass with nonzero tests and no failed or skipped cases");
            return pending.Count == 0 ? null : "File work is not verified: " + string.Join("; ", pending) + ".";
        }
    }
}
