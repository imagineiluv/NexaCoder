using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Files;
using NexaCoder.Core.Tools;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// "OrderService.Total 메서드를 없애고 Order의 속성으로 옮겨 주세요": an 8B model added the property, left the method and its callers as they were, and
    /// answered that the method is removed. Everything compiles and the tests pass. This looks whether what had to go is gone.
    /// </summary>
    static class AskedRemoval
    {
        const RegexOptions Options = RegexOptions.CultureInvariant;
        const string Name = @"(?<![A-Za-z0-9_.])(?:(?<type>[A-Z][A-Za-z0-9_]*)\s?(?:클래스|인터페이스|구조체)?의\s+)?`?(?<name>[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*)(?:\([^()\n]*\))?`?";
        const string KoreanNoun = @"(?:\s?(?:메서드|메소드|함수|속성|프로퍼티|필드|이벤트|생성자|클래스|인터페이스|구조체|열거형))?";
        const string From = @"(?:`?[A-Z][A-Za-z0-9_.]*`?\s?(?:클래스|인터페이스|파일)?에서\s+)?(?:(?:완전히|모두|전부|아예|이제|그냥|다)\s+)?";

        // Only what tells to do it: "삭제하는 메서드", "제거하면" and "지우지 마세요" speak of something else.
        const string Told = @"(?:\s*(?:주세요|주십시오|줘|주고|주시고|버리고|버려)|서\b)";
        static readonly Regex KoreanRemove = new(
            Name + KoreanNoun + @"\s?(?:을|를|은|는|도)\s+" + From + @"(?:(?:없애|지우|빼)(?:고|세요|십시오)|(?:없애|지워|빼)" + Told + @"|(?:제거|삭제)(?:하고|하세요|하십시오|한\s(?:뒤|다음|후)|\s?해" + Told + @"|(?=\s*(?:[.,;)\n]|및\s|$))))", Options);
        static readonly Regex KoreanMove = new(
            Name + KoreanNoun + @"\s?(?:을|를|은|는|도)\s+[^.,;\n]{1,60}?(?:으로|로|에)\s+(?:옮기(?:고|세요|십시오)|옮겨" + Told + @"|이동(?:하고|하세요|하십시오|\s?해" + Told + @"))", Options);

        const string EnglishNoun = @"(?:method|function|property|field|event|constructor|class|interface|struct|enum|type)";
        const string English = @"(?:^|[.;,:]\s+|\b(?:and|then|please|also)\s+)";
        const string Object = @"\s+(?:the\s+)?(?:(?:unused|old|obsolete|public|dead|duplicate)\s+)*(?:" + EnglishNoun + @"\s+)?" + Name + @"(?=\s*(?:$|[.,;:)]|" + EnglishNoun + @"\b|(?:from|in|and|to|into|out|entirely|completely|altogether|then)\b))";
        static readonly Regex EnglishRemove = new(English + @"(?:remove|delete|drop|get rid of)" + Object, Options | RegexOptions.IgnoreCase | RegexOptions.Multiline);
        static readonly Regex EnglishMove = new(English + "move" + Object, Options | RegexOptions.IgnoreCase | RegexOptions.Multiline);

        /// <summary>The members and types a request tells to remove or to move, "Type.Member" when it says the type.</summary>
        internal static IReadOnlyList<(string Name, bool Moved)> Names(string request)
        {
            var found = new List<(string, bool)>();
            foreach (var (pattern, moved) in new[] { (KoreanRemove, false), (EnglishRemove, false), (KoreanMove, true), (EnglishMove, true) })
            {
                foreach (Match m in pattern.Matches(request))
                {
                    var name = m.Groups["name"].Value;
                    if (m.Groups["type"].Success && name.IndexOf('.') < 0) name = m.Groups["type"].Value + "." + name;
                    if (!found.Any(f => f.Item1 == name)) found.Add((name, moved));
                }
            }

            return found;
        }

        /// <summary>What to tell the model about a declaration that had to go and is still where it was, or null.</summary>
        public static Task<string?> FindAsync(ToolContext context, string request, IReadOnlyList<ChangedFile> files, CancellationToken cancellationToken)
        {
            var names = Names(request);
            return names.Count == 0 ? Task.FromResult<string?>(null) : Task.Run(() => Find(context, names, files, cancellationToken), cancellationToken);
        }

        static string? Find(ToolContext context, IReadOnlyList<(string Name, bool Moved)> names, IReadOnlyList<ChangedFile> files, CancellationToken cancellationToken)
        {
            var now = names.ToDictionary(n => n.Name, _ => new List<(string Path, CodeSymbol Symbol)>());
            var before = names.ToDictionary(n => n.Name, _ => new List<(string Path, CodeSymbol Symbol)>());
            var changed = files.ToDictionary(f => f.Target, f => f, PathUtil.Comparer);
            foreach (var path in context.Walker.EnumerateFiles(context.Root).Where(SyntaxChecker.IsCSharp).Concat(files.Where(f => !f.Exists).Select(f => f.Target)).Take(20_000))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    bool isChanged = changed.TryGetValue(path, out var file);
                    if (!isChanged || file!.Exists) Collect(path, path, now);
                    if (!isChanged) Collect(path, path, before);
                    else if (file!.Original is { } original && File.Exists(original)) Collect(original, path, before);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Only a hint.
                }
            }

            foreach (var (name, moved) in names)
            {
                // With two of the name it is not known which one is meant.
                if (before[name].Count != 1) continue;
                var (path, old) = before[name][0];
                if (!now[name].Any(n => PathUtil.Comparer.Equals(n.Path, path) && Same(n.Symbol, old))) continue;
                var line = now[name].First(n => PathUtil.Comparer.Equals(n.Path, path) && Same(n.Symbol, old)).Symbol.StartLine;
                var display = context.Display(path);
                var called = old.IsType ? old.Name : LastPart(old.Container) + "." + old.Name;
                return $"The request says to {(moved ? "move" : "remove")} {called}, and {display} still has it, line {line}. First change everything that uses it (find_references with name \"{called}\" shows it, tests too), " +
                       $"then {MovedTypes.HowToDelete(called, display)}.";
            }

            return null;

            void Collect(string file, string path, Dictionary<string, List<(string, CodeSymbol)>> into)
            {
                var text = TextFile.Read(file).Text;
                var here = names.Where(n => text.IndexOf(LastPart(n.Name), StringComparison.Ordinal) >= 0).ToList();
                if (here.Count == 0) return;
                foreach (var symbol in CSharpStructure.Collect(CSharpStructure.Parse(text)).Where(s => s.Kind != "namespace"))
                {
                    foreach (var (name, _) in here)
                        if (symbol.Name == LastPart(name) && (symbol.QualifiedName == name || symbol.QualifiedName.EndsWith("." + name, StringComparison.Ordinal))) into[name].Add((path, symbol));
                }
            }
        }

        static bool Same(CodeSymbol a, CodeSymbol b) => a.Kind == b.Kind && a.QualifiedName == b.QualifiedName && a.Signature == b.Signature;

        static string LastPart(string name) => name.Substring(name.LastIndexOf('.') + 1);
    }
}
