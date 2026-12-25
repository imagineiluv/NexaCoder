using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NexaCoder.Tools.CSharp
{
    /// <summary>
    /// What to write instead of something that only .NET Core and later have, in a project for the .NET Framework. Models have learned the new
    /// one: an 8B model wrote text.Split(',', StringSplitOptions.RemoveEmptyEntries), was told that an argument cannot be converted to char, and
    /// sent the same line until it was stopped.
    /// </summary>
    static class FrameworkGaps
    {
        const string Guard = "if (value is null) throw new ArgumentNullException(nameof(value));";

        // Members by the simple name of the type that lacks them.
        static readonly Dictionary<string, string> Members = new(StringComparer.Ordinal)
        {
            ["StringSplitOptions.TrimEntries"] = "RemoveEmptyEntries, and .Select(part => part.Trim())",
            ["Math.Clamp"] = "Math.Max(min, Math.Min(max, value))",
            ["Dictionary.GetValueOrDefault"] = "dictionary.TryGetValue(key, out var value) ? value : other",
            ["IDictionary.GetValueOrDefault"] = "dictionary.TryGetValue(key, out var value) ? value : other",
            ["IReadOnlyDictionary.GetValueOrDefault"] = "dictionary.TryGetValue(key, out var value) ? value : other",
            ["Dictionary.TryAdd"] = "if (!dictionary.ContainsKey(key)) dictionary.Add(key, value);",
            ["Queue.TryDequeue"] = "if (queue.Count > 0) { var item = queue.Dequeue(); ... }",
            ["Queue.TryPeek"] = "if (queue.Count > 0) { var item = queue.Peek(); ... }",
            ["Stack.TryPop"] = "if (stack.Count > 0) { var item = stack.Pop(); ... }",
            ["Stack.TryPeek"] = "if (stack.Count > 0) { var item = stack.Peek(); ... }",
            ["KeyValuePair.Create"] = "new KeyValuePair<TKey, TValue>(key, value)",
            ["KeyValuePair.Deconstruct"] = "foreach (var pair in ...) with pair.Key and pair.Value",
            ["File.ReadAllTextAsync"] = "using (var reader = new StreamReader(path)) text = await reader.ReadToEndAsync();",
            ["File.ReadAllLinesAsync"] = "a StreamReader and await reader.ReadLineAsync() until it gives null",
            ["File.ReadAllBytesAsync"] = "a FileStream and await stream.CopyToAsync(memory)",
            ["File.WriteAllTextAsync"] = "using (var writer = new StreamWriter(path)) await writer.WriteAsync(text);",
            ["File.WriteAllLinesAsync"] = "a StreamWriter and await writer.WriteLineAsync(line) for each line",
            ["File.WriteAllBytesAsync"] = "a FileStream and await stream.WriteAsync(bytes, 0, bytes.Length)",
            ["File.AppendAllTextAsync"] = "using (var writer = new StreamWriter(path, append: true)) await writer.WriteAsync(text);",
            ["Path.Join"] = "Path.Combine(...)",
            ["Path.GetRelativePath"] = "new Uri(folder).MakeRelativeUri(new Uri(path)), or Substring when the path begins with the folder",
            ["Random.Shared"] = "a static readonly Random field, with a lock around its use when several threads need it",
            ["Environment.ProcessId"] = "Process.GetCurrentProcess().Id",
            ["Environment.ProcessPath"] = "Process.GetCurrentProcess().MainModule.FileName",
            ["ArgumentNullException.ThrowIfNull"] = Guard,
            ["ArgumentException.ThrowIfNullOrEmpty"] = "if (string.IsNullOrEmpty(value)) throw new ArgumentException(\"...\", nameof(value));",
            ["ArgumentException.ThrowIfNullOrWhiteSpace"] = "if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException(\"...\", nameof(value));",
            ["ArgumentOutOfRangeException.*"] = "if (value < 0) throw new ArgumentOutOfRangeException(nameof(value));",
            ["ObjectDisposedException.ThrowIf"] = "if (_disposed) throw new ObjectDisposedException(GetType().Name);",
            ["StringBuilder.AppendJoin"] = "builder.Append(string.Join(separator, values))",
            ["Convert.ToHexString"] = "BitConverter.ToString(bytes).Replace(\"-\", \"\")",
            ["Convert.FromHexString"] = "a loop with Convert.ToByte(text.Substring(i, 2), 16)",
            ["SHA256.HashData"] = "using (var sha = SHA256.Create()) hash = sha.ComputeHash(bytes);",
            ["SHA512.HashData"] = "using (var sha = SHA512.Create()) hash = sha.ComputeHash(bytes);",
            ["SHA1.HashData"] = "using (var sha = SHA1.Create()) hash = sha.ComputeHash(bytes);",
            ["MD5.HashData"] = "using (var md5 = MD5.Create()) hash = md5.ComputeHash(bytes);",
            ["Task.WaitAsync"] = "if (await Task.WhenAny(task, Task.Delay(timeout)) != task) throw new TimeoutException();",
            ["Parallel.ForEachAsync"] = "Task.WhenAll over the items, with a SemaphoreSlim for how many at a time",
            ["Process.WaitForExitAsync"] = "await Task.Run(() => process.WaitForExit());",
            ["DateTime.UnixEpoch"] = "new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)",
            ["Double.IsFinite"] = "!double.IsNaN(value) && !double.IsInfinity(value)",
            ["Char.IsAsciiDigit"] = "c >= '0' && c <= '9'",
            ["Char.IsAsciiLetter"] = "(c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')",
            ["Char.IsAsciiLetterOrDigit"] = "comparisons such as (c >= 'a' && c <= 'z')",
            ["Regex.Count"] = "Regex.Matches(text, pattern).Count",
            ["Stopwatch.GetElapsedTime"] = "var watch = Stopwatch.StartNew(); and watch.Elapsed",
            ["CancellationTokenSource.CancelAsync"] = "source.Cancel()",
            ["Array.Fill"] = "a for loop, or Enumerable.Repeat(value, count).ToArray()",
        };

        // Extension methods of System.Linq.Enumerable that came later.
        static readonly Dictionary<string, string> Sequences = new(StringComparer.Ordinal)
        {
            ["MaxBy"] = "OrderByDescending(x => ...).First()",
            ["MinBy"] = "OrderBy(x => ...).First()",
            ["DistinctBy"] = "GroupBy(x => ...).Select(g => g.First())",
            ["Order"] = "OrderBy(x => x)",
            ["OrderDescending"] = "OrderByDescending(x => x)",
            ["Chunk"] = "Select((x, i) => new { x, i }).GroupBy(p => p.i / size, p => p.x)",
            ["TakeLast"] = "Skip(Math.Max(0, list.Count - n))",
            ["SkipLast"] = "Take(Math.Max(0, list.Count - n))",
            ["CountBy"] = "GroupBy(x => ...).Select(g => new { g.Key, Count = g.Count() })",
            ["ExceptBy"] = "Where(x => !keys.Contains(...)) with a HashSet of the keys",
            ["IntersectBy"] = "Where(x => keys.Contains(...)) with a HashSet of the keys",
        };

        static readonly Dictionary<string, string> Types = new(StringComparer.Ordinal)
        {
            ["DateOnly"] = "DateTime and its Date",
            ["TimeOnly"] = "TimeSpan",
            ["HashCode"] = "(A, B).GetHashCode(), a tuple of the values",
            ["MathF"] = "(float)Math....",
            ["PriorityQueue"] = "a SortedSet or a sorted List",
            ["PeriodicTimer"] = "a loop with await Task.Delay(interval, token)",
            ["GeneratedRegex"] = "static readonly Regex Name = new Regex(\"...\");",
        };

        public static string? Hint(SemanticModel model, Diagnostic error, SyntaxNode node, CancellationToken token)
        {
            if (error.Id is not ("CS1061" or "CS0117" or "CS0103" or "CS0246" or "CS1503" or "CS1501" or "CS1739" or "CS7036" or "CS0308" or "CS0305" or "CS8129" or "CS0518" or "CS1929") || !IsFramework(model.Compilation)) return null;
            if (error.Id == "CS0518") return Predefined(error);
            if (error.Id == "CS8129") return error.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("KeyValuePair") ? Say("Taking a KeyValuePair apart", Members["KeyValuePair.Deconstruct"]) : null;
            if (error.Id is "CS0103" or "CS0246" or "CS0305")
            {
                var name = node.DescendantNodesAndSelf().OfType<SimpleNameSyntax>().FirstOrDefault()?.Identifier.ValueText;
                if (error.Id == "CS0305") return name == "TaskCompletionSource" ? Say("TaskCompletionSource without a type", "TaskCompletionSource<bool> and SetResult(true)") : null;
                return name is not null && Types.TryGetValue(name, out var type) ? Say(name, type) : null;
            }

            var call = node.AncestorsAndSelf().OfType<InvocationExpressionSyntax>().FirstOrDefault(i => error.Id != "CS1503" || i.ArgumentList.Span.Contains(node.Span));
            var member = error.Id is "CS1061" or "CS0117" or "CS1929" or "CS0308" ? node.AncestorsAndSelf().OfType<MemberAccessExpressionSyntax>().FirstOrDefault(m => m.Name.Span.IntersectsWith(node.Span)) : null;
            member ??= call?.Expression as MemberAccessExpressionSyntax;
            if (member is null) return null;
            var called = member.Name.Identifier.ValueText;
            if (model.GetSymbolInfo(member.Expression, token).Symbol as INamedTypeSymbol is not { } receiver)
            {
                if (model.GetTypeInfo(member.Expression, token).Type is not { TypeKind: not TypeKind.Error } type) return null;
                if (type is IArrayTypeSymbol) return Sequences.TryGetValue(called, out var ofArray) ? Say(called, ofArray) : null;
                if (type is not INamedTypeSymbol named) return null;
                receiver = named;
            }

            // The option is one of a call that has to be written in another way as a whole.
            if (called == "TrimEntries" && call?.Expression is MemberAccessExpressionSyntax { Name: { Identifier: { ValueText: "Split" } } } split &&
                model.GetTypeInfo(split.Expression, token).Type is INamedTypeSymbol text && Overload(model, text, "Split", call, token) is { } whole) return whole;
            if (call?.Expression == member && Overload(model, receiver, called, call, token) is { } overload) return overload;
            if (error.Id is not ("CS1061" or "CS0117" or "CS1929")) return null;
            for (INamedTypeSymbol? at = receiver; at is not null; at = at.BaseType)
            {
                if (Members.TryGetValue(at.Name + "." + called, out var instead)) return Say(at.Name + "." + called, instead);
            }

            if (receiver.Name == "ArgumentOutOfRangeException" && called.StartsWith("ThrowIf", StringComparison.Ordinal)) return Say(receiver.Name + "." + called, Members["ArgumentOutOfRangeException.*"]);
            bool sequence = receiver.Name == "IEnumerable" || receiver.AllInterfaces.Any(i => i.Name == "IEnumerable" && i.IsGenericType);
            return sequence && Sequences.TryGetValue(called, out var query) ? Say(called, query) : null;
        }

        /// <summary>A method that is there, but not with these arguments.</summary>
        static string? Overload(SemanticModel model, INamedTypeSymbol receiver, string called, InvocationExpressionSyntax call, CancellationToken token)
        {
            var arguments = call.ArgumentList.Arguments;
            SpecialType Kind(int i) => i < arguments.Count ? model.GetTypeInfo(arguments[i].Expression, token).Type?.SpecialType ?? SpecialType.None : SpecialType.None;
            bool Is(int i, string type) => i < arguments.Count && model.GetTypeInfo(arguments[i].Expression, token).Type?.Name == type;
            string Text(int i) => arguments[i].Expression.ToString() is { Length: <= 60 } text && text.IndexOf('\n') < 0 ? text : "...";
            if (receiver.SpecialType == SpecialType.System_String)
            {
                bool one = Kind(0) is SpecialType.System_Char or SpecialType.System_String;
                switch (called)
                {
                    case "Split" when one && (arguments.Count > 1 || Kind(0) == SpecialType.System_String):
                        var options = arguments.Select(a => a.Expression.ToString()).FirstOrDefault(a => a.Contains("StringSplitOptions.")) ?? "StringSplitOptions.None";
                        bool trims = options.Contains("TrimEntries");
                        if (trims) options = options.Contains("RemoveEmptyEntries") ? "StringSplitOptions.RemoveEmptyEntries" : "StringSplitOptions.None";
                        var count = Kind(1) == SpecialType.System_Int32 ? Text(1) + ", " : "";
                        return Say($"Split({(Kind(0) == SpecialType.System_Char ? "char" : "string")}, ...)", $"Split(new[] {{ {Text(0)} }}, {count}{options})" + (trims ? ".Select(part => part.Trim())" : ""));
                    case "Contains" when one && Is(1, "StringComparison"):
                        return Say("Contains with a StringComparison", $"IndexOf({Text(0)}, {Text(1)}) >= 0");
                    case "Contains" when Kind(0) == SpecialType.System_Char:
                        return Say("Contains(char)", $"IndexOf({Text(0)}) >= 0");
                    case "Replace" when Is(2, "StringComparison"):
                        return Say("Replace with a StringComparison", $"Regex.Replace(text, Regex.Escape({Text(0)}), {Text(1)}, RegexOptions.IgnoreCase)");
                    case "StartsWith" or "EndsWith" when Kind(0) == SpecialType.System_Char:
                        return Say(called + "(char)", $"{called}(\"...\", StringComparison.Ordinal) with a string");
                    case "Join" when Kind(0) == SpecialType.System_Char:
                        return Say("string.Join with a char", "string.Join(\"" + (arguments[0].Expression is LiteralExpressionSyntax literal ? Inner(literal) : "...") + "\", ...) with a string");
                }
            }

            if (receiver.Name == "Enum" && call.Expression is MemberAccessExpressionSyntax { Name: GenericNameSyntax { TypeArgumentList: { Arguments: { Count: 1 } types } } })
            {
                var type = types[0].ToString();
                if (called is "GetValues" or "GetNames") return Say($"Enum.{called}<T>()", called == "GetValues" ? $"({type}[])Enum.GetValues(typeof({type}))" : $"Enum.GetNames(typeof({type}))");
                if (called is "Parse" && arguments.Count > 0) return Say("Enum.Parse<T>", $"({type})Enum.Parse(typeof({type}), {string.Join(", ", Enumerable.Range(0, arguments.Count).Select(Text))})");
                if (called is "IsDefined" or "GetName" && arguments.Count == 1) return Say($"Enum.{called}<T>", $"Enum.{called}(typeof({type}), {Text(0)})");
            }

            if (receiver.Name == "File" && called == "Move" && arguments.Count == 3) return Say("File.Move with overwrite", "if (File.Exists(target)) File.Delete(target); and then File.Move(source, target)");
            if (receiver.Name == "Process" && called == "Kill" && arguments.Count == 1) return Say("Kill(bool)", "Kill()");
            if (receiver.Name == "Dictionary" && called == "Remove" && arguments.Count == 2) return Say("Remove with an out value", "TryGetValue(key, out var value) and then Remove(key)");
            if (called is "ReadLineAsync" or "ReadToEndAsync" or "ReadAsStringAsync" or "ReadAsByteArrayAsync" or "ReadAsStreamAsync" && arguments.Count == 1 && Is(0, "CancellationToken")) return Say(called + " with a CancellationToken", $"{called}() without it");
            return null;
        }

        /// <summary>A part of the language that needs a type of the newer libraries.</summary>
        static string? Predefined(Diagnostic error)
        {
            var message = error.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
            if (message.Contains("System.Index")) return Say("x[^1]", "list[list.Count - 1], or text[text.Length - 1]");
            if (message.Contains("System.Range")) return Say("x[a..b]", "text.Substring(start, length), or list.Skip(start).Take(count)");
            if (message.Contains("IsExternalInit")) return Say("What init and the properties of a record need", "{ get; } and a constructor that sets it; or add the type once to the project: namespace System.Runtime.CompilerServices { internal static class IsExternalInit { } }");
            return null;
        }

        static string Say(string what, string instead) => $"{what} is not in the .NET Framework, only in .NET Core and later. Write: {instead}{(instead.EndsWith(";", StringComparison.Ordinal) || instead.EndsWith("}", StringComparison.Ordinal) ? "" : ".")}";

        static string Inner(LiteralExpressionSyntax literal) => literal.Token.Text.Length > 2 ? literal.Token.Text.Substring(1, literal.Token.Text.Length - 2).Replace("\"", "\\\"").Replace("\\'", "'") : "...";

        static bool IsFramework(Compilation compilation) => compilation.GetSpecialType(SpecialType.System_Object).ContainingAssembly?.Name == "mscorlib";
    }
}
