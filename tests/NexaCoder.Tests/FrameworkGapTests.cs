using System;
using System.Threading.Tasks;
using NexaCoder.Tools;
using NexaCoder.Tools.CSharp;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>What only .NET Core has comes with what to write in a project for the .NET Framework.</summary>
    public class FrameworkGapTests
    {
        static readonly SemanticEditCheck Check = new(new SemanticWorkspace()); // one for all: reading the assemblies takes most of the time

        static async Task<string> Errors(string statements, string members = "")
        {
            using var repo = new TempRepo();
            repo.Write("Shop/Shop.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework><LangVersion>9.0</LangVersion></PropertyGroup></Project>");
            var code = "using System;\nusing System.Collections.Generic;\nusing System.Diagnostics;\nusing System.IO;\nusing System.Linq;\nusing System.Security.Cryptography;\nusing System.Text;\nusing System.Threading;\nusing System.Threading.Tasks;\n\n" +
                       "namespace Shop\n{\n    enum Kind { A, B }\n\n    class C\n    {\n        " + members + "\n        async Task Run(string text, List<string> list, Dictionary<string, int> map, CancellationToken token)\n        {\n            await Task.Yield();\n            " +
                       statements + "\n        }\n    }\n}\n";
            return (await new WriteTool(Check).Run(repo.Context(), new { path = "Shop/C.cs", content = code })).Output;
        }

        [Theory]
        [InlineData("var p = text.Split(',', StringSplitOptions.RemoveEmptyEntries);", "Split(char, ...)", "Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).")]
        [InlineData("var p = text.Split(',', 2);", "Split(char, ...)", "Split(new[] { ',' }, 2, StringSplitOptions.None).")]
        [InlineData("var p = text.Split(\", \");", "Split(string, ...)", "Split(new[] { \", \" }, StringSplitOptions.None).")]
        [InlineData("var p = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);", "Split(char, ...)", "Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(part => part.Trim()).")]
        [InlineData("var b = text.Contains(\"a\", StringComparison.OrdinalIgnoreCase);", "Contains with a StringComparison", "IndexOf(\"a\", StringComparison.OrdinalIgnoreCase) >= 0.")]
        [InlineData("var s = text.Replace(\"a\", \"b\", StringComparison.OrdinalIgnoreCase);", "Replace with a StringComparison", "Regex.Replace(text, Regex.Escape(\"a\"), \"b\", RegexOptions.IgnoreCase).")]
        [InlineData("var b = text.StartsWith('#');", "StartsWith(char)", "StartsWith(\"...\", StringComparison.Ordinal) with a string.")]
        [InlineData("var s = string.Join(',', list);", "string.Join with a char", "string.Join(\",\", ...) with a string.")]
        [InlineData("var n = Math.Clamp(5, 1, 3);", "Math.Clamp", "Math.Max(min, Math.Min(max, value)).")]
        [InlineData("var n = map.GetValueOrDefault(\"a\");", "Dictionary.GetValueOrDefault", "dictionary.TryGetValue(key, out var value) ? value : other.")]
        [InlineData("map.TryAdd(\"a\", 1);", "Dictionary.TryAdd", "if (!dictionary.ContainsKey(key)) dictionary.Add(key, value);")]
        [InlineData("map.Remove(\"a\", out var old);", "Remove with an out value", "TryGetValue(key, out var value) and then Remove(key).")]
        [InlineData("foreach (var (key, value) in map) { }", "Taking a KeyValuePair apart", "foreach (var pair in ...) with pair.Key and pair.Value.")]
        [InlineData("var m = list.MaxBy(x => x.Length);", "MaxBy", "OrderByDescending(x => ...).First().")]
        [InlineData("var d = list.ToArray().DistinctBy(x => x.Length);", "DistinctBy", "GroupBy(x => ...).Select(g => g.First()).")]
        [InlineData("var t = await File.ReadAllTextAsync(text);", "File.ReadAllTextAsync", "using (var reader = new StreamReader(path)) text = await reader.ReadToEndAsync();")]
        [InlineData("File.Move(text, text, true);", "File.Move with overwrite", "if (File.Exists(target)) File.Delete(target); and then File.Move(source, target).")]
        [InlineData("var n = Random.Shared.Next();", "Random.Shared", "a static readonly Random field, with a lock around its use when several threads need it.")]
        [InlineData("ArgumentNullException.ThrowIfNull(text);", "ArgumentNullException.ThrowIfNull", "if (value is null) throw new ArgumentNullException(nameof(value));")]
        [InlineData("ArgumentOutOfRangeException.ThrowIfNegative(1);", "ArgumentOutOfRangeException.ThrowIfNegative", "if (value < 0) throw new ArgumentOutOfRangeException(nameof(value));")]
        [InlineData("var k = Enum.Parse<Kind>(text);", "Enum.Parse<T>", "(Kind)Enum.Parse(typeof(Kind), text).")]
        [InlineData("foreach (var k in Enum.GetValues<Kind>()) { }", "Enum.GetValues<T>()", "(Kind[])Enum.GetValues(typeof(Kind)).")]
        [InlineData("var h = SHA256.HashData(new byte[1]);", "SHA256.HashData", "using (var sha = SHA256.Create()) hash = sha.ComputeHash(bytes);")]
        [InlineData("var h = HashCode.Combine(1, 2);", "HashCode", "(A, B).GetHashCode(), a tuple of the values.")]
        [InlineData("DateOnly day = default;", "DateOnly", "DateTime and its Date.")]
        [InlineData("var s = new TaskCompletionSource();", "TaskCompletionSource without a type", "TaskCompletionSource<bool> and SetResult(true).")]
        [InlineData("using var r = new StreamReader(text); var l = await r.ReadLineAsync(token);", "ReadLineAsync with a CancellationToken", "ReadLineAsync() without it.")]
        [InlineData("var x = list[^1];", "x[^1]", "list[list.Count - 1], or text[text.Length - 1].")]
        [InlineData("var x = text[1..3];", "x[a..b]", "text.Substring(start, length), or list.Skip(start).Take(count).")]
        public async Task The_error_says_what_to_write(string statement, string what, string instead) =>
            Assert.Contains($"\n    {what} is not in the .NET Framework, only in .NET Core and later. Write: {instead}", await Errors(statement));

        [Fact]
        public async Task Init_needs_a_type_that_the_framework_does_not_have() =>
            Assert.Contains("{ get; } and a constructor that sets it; or add the type once to the project", await Errors("", "public string Name { get; init; }"));

        [Theory]
        [InlineData("var p = text.Split(1);")]
        [InlineData("var n = Math.Clmp(1);")]
        [InlineData("list.Fo();")]
        [InlineData("map.Add(1, 1);")]
        [InlineData("var b = text.Contains(5);")]
        [InlineData("Nothing x;")]
        public async Task Other_errors_say_nothing_of_it(string statement)
        {
            var output = await Errors(statement);
            Assert.Contains("adds compile errors", output);
            Assert.DoesNotContain(".NET Framework", output);
        }

        /// <summary>The advice has to compile where the first try did not.</summary>
        [Fact]
        public async Task What_is_said_compiles() =>
            Assert.DoesNotContain("adds compile errors", await Errors(string.Join("\n            ", new[]
            {
                "var a = text.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(part => part.Trim());",
                "var b = text.Split(new[] { ',' }, 2, StringSplitOptions.None);",
                "var c = text.Split(new[] { \", \" }, StringSplitOptions.None);",
                "var d = text.IndexOf(\"a\", StringComparison.OrdinalIgnoreCase) >= 0;",
                "var e = System.Text.RegularExpressions.Regex.Replace(text, System.Text.RegularExpressions.Regex.Escape(\"a\"), \"b\", System.Text.RegularExpressions.RegexOptions.IgnoreCase);",
                "var f = Math.Max(1, Math.Min(3, 5));",
                "var g = map.TryGetValue(\"a\", out var value) ? value : 0;",
                "var h = (Kind)Enum.Parse(typeof(Kind), text);",
                "foreach (var kind in (Kind[])Enum.GetValues(typeof(Kind))) { }",
                "var i = list.Select((x, n) => new { x, n }).GroupBy(p => p.n / 2, p => p.x);",
                "using (var sha = SHA256.Create()) { var hash = sha.ComputeHash(new byte[1]); }",
                "var j = (1, \"a\").GetHashCode();",
                "var k = new TaskCompletionSource<bool>(); k.SetResult(true);",
                "using (var writer = new StreamWriter(text, append: true)) await writer.WriteAsync(text);",
                "var l = BitConverter.ToString(new byte[1]).Replace(\"-\", \"\");",
                "var m = Process.GetCurrentProcess().MainModule.FileName;",
            })));
    }
}
