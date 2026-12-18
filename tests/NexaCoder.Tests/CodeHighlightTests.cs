using System.Collections.Generic;
using System.Linq;
using NexaCoder.Desktop.Text;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>Colors of code blocks in answers: what each language's tokens become, and that no text is ever lost.</summary>
    public class CodeHighlightTests
    {
        static IReadOnlyList<CodeToken> Colors(string language, string code)
        {
            var tokens = CodeHighlighter.Highlight(language, code);
            Assert.Equal(code, string.Concat(tokens.Select(t => t.Text)));
            return tokens;
        }

        /// <summary>The texts of the tokens of one kind, trimmed, in order.</summary>
        static List<string> Of(IReadOnlyList<CodeToken> tokens, CodeTokenKind kind) =>
            tokens.Where(t => t.Kind == kind).Select(t => t.Text.Trim()).ToList();

        [Fact]
        public void CSharp_keywords_types_methods_literals_and_comments()
        {
            var tokens = Colors("csharp", @"#region Orders
/// <summary>Cancels.</summary>
public sealed class OrderService : IOrderService
{
    readonly List<Order> _orders = new List<Order>();

    public async Task<bool> CancelAsync(Order order, int count = 3)
    {
        var name = $""order {order.Id}"";   // a comment
        if (order is null) return false;
        _inventory.Restock(order.Sku, 2.5m);
        Console.WriteLine(@""C:\path"");
        await Task.Delay(10);
        return nameof(order).Length > 0;
    }
}
#endregion");

            var keywords = Of(tokens, CodeTokenKind.Keyword);
            Assert.Contains("public", keywords);
            Assert.Contains("sealed", keywords);
            Assert.Contains("class", keywords);
            Assert.Contains("readonly", keywords);
            Assert.Contains("async", keywords);
            Assert.Contains("await", keywords);
            Assert.Contains("bool", keywords);
            Assert.Contains("int", keywords);
            Assert.Contains("var", keywords);
            Assert.Contains("is", keywords);
            Assert.Contains("null", keywords);
            Assert.Contains("nameof", keywords);

            var types = Of(tokens, CodeTokenKind.Type);
            Assert.Contains("OrderService", types);
            Assert.Contains("IOrderService", types);
            Assert.Contains("List", types);
            Assert.Contains("Order", types);
            Assert.Contains("Task", types);
            Assert.DoesNotContain("order", types);
            Assert.DoesNotContain("Console", types);

            var methods = Of(tokens, CodeTokenKind.Method);
            Assert.Contains("CancelAsync", methods);
            Assert.Contains("Restock", methods);
            Assert.Contains("WriteLine", methods);
            Assert.Contains("Delay", methods);
            Assert.DoesNotContain("Length", methods);

            var strings = Of(tokens, CodeTokenKind.String);
            Assert.Contains("$\"", strings);
            Assert.Contains("order", strings);
            Assert.Contains("@\"C:\\path\"", strings);

            Assert.Equal(new[] { "3", "2.5m", "10", "0" }, Of(tokens, CodeTokenKind.Number));
            Assert.Contains("// a comment", Of(tokens, CodeTokenKind.Comment));
            Assert.Contains(Of(tokens, CodeTokenKind.Comment), c => c.StartsWith("/// <summary>"));
            Assert.Equal(new[] { "#region Orders", "#endregion" }, Of(tokens, CodeTokenKind.Preprocessor));
        }

        [Fact]
        public void CSharp_snippets_of_statements_or_members_and_unfinished_code_still_color()
        {
            // Statements without a method around them, as models often show them.
            var tokens = Colors("cs", "foreach (var line in order.Lines)\n    _inventory.Restock(line.Sku, line.Quantity);");
            Assert.Equal(new[] { "foreach", "var", "in" }, Of(tokens, CodeTokenKind.Keyword));
            Assert.Equal(new[] { "Restock" }, Of(tokens, CodeTokenKind.Method));

            // A block still streaming in: an open string and comment.
            tokens = Colors("C#", "/* not closed\nstring s = \"open");
            Assert.Equal(CodeTokenKind.Comment, tokens[0].Kind);

            tokens = Colors("csharp", "string s = \"open");
            Assert.Contains("\"open", Of(tokens, CodeTokenKind.String));
        }

        [Theory]
        [InlineData("csharp", "csharp")]
        [InlineData("csharp title=\"Order.cs\"", "csharp")]
        [InlineData("  C#  ", "C#")]
        [InlineData(".cs", "cs")]
        [InlineData("", "")]
        [InlineData(null, "")]
        public void The_language_is_the_first_word_after_the_fence(string? info, string label)
        {
            Assert.Equal(label, CodeHighlighter.Label(info));
        }

        [Theory]
        [InlineData("csharp", true)]
        [InlineData("xaml", true)]
        [InlineData("csproj", true)]
        [InlineData("PowerShell", true)]
        [InlineData("ts", true)]
        [InlineData("text", false)]
        [InlineData("", false)]
        public void Known_languages(string info, bool known)
        {
            Assert.Equal(known, CodeHighlighter.Knows(info));
        }

        [Fact]
        public void Blocks_without_a_known_language_stay_plain()
        {
            foreach (var language in new[] { "", "text", "output", "made-up" })
            {
                var tokens = Colors(language, "if (x) { return \"y\"; } // z");
                Assert.All(tokens, t => Assert.Equal(CodeTokenKind.Plain, t.Kind));
            }

            Assert.Empty(CodeHighlighter.Highlight("csharp", ""));
        }

        [Fact]
        public void Xml_project_files()
        {
            var tokens = Colors("xml", @"<?xml version=""1.0""?>
<!-- the app -->
<Project Sdk=""Microsoft.NET.Sdk"">
  <PropertyGroup Condition="" '$(Configuration)' == 'Debug' "">
    <LangVersion>9.0</LangVersion>
  </PropertyGroup>
  <Compile Include='A.cs' />
</Project>");
            Assert.Equal(new[] { "Project", "PropertyGroup", "LangVersion", "LangVersion", "PropertyGroup", "Compile", "Project" }, Of(tokens, CodeTokenKind.Keyword));
            Assert.Equal(new[] { "Sdk", "Condition", "Include" }, Of(tokens, CodeTokenKind.Property));
            Assert.Equal(new[] { "\"Microsoft.NET.Sdk\"", "\" '$(Configuration)' == 'Debug' \"", "'A.cs'" }, Of(tokens, CodeTokenKind.String));
            Assert.Equal(new[] { "<!-- the app -->" }, Of(tokens, CodeTokenKind.Comment));
            Assert.Equal(new[] { "<?xml version=\"1.0\"?>" }, Of(tokens, CodeTokenKind.Preprocessor));
            Assert.Contains(tokens, t => t.Kind == CodeTokenKind.Plain && t.Text.Contains("9.0"));
        }

        [Fact]
        public void Json_keys_values_and_literals()
        {
            var tokens = Colors("jsonc", "{\n  // server\n  \"llm\": { \"baseUrl\": \"http://gpu01:8000/v1\", \"contextWindow\": 32768, \"proxy\": null },\n  \"autoApprove\": true\n}");
            Assert.Equal(new[] { "\"llm\"", "\"baseUrl\"", "\"contextWindow\"", "\"proxy\"", "\"autoApprove\"" }, Of(tokens, CodeTokenKind.Property));
            Assert.Equal(new[] { "\"http://gpu01:8000/v1\"" }, Of(tokens, CodeTokenKind.String));
            Assert.Equal(new[] { "32768" }, Of(tokens, CodeTokenKind.Number));
            Assert.Equal(new[] { "null", "true" }, Of(tokens, CodeTokenKind.Keyword));
            Assert.Equal(new[] { "// server" }, Of(tokens, CodeTokenKind.Comment));
        }

        [Fact]
        public void PowerShell_commands_parameters_variables_and_operators()
        {
            var tokens = Colors("powershell", "# build\n$files = Get-ChildItem -Path $env:TEMP -Filter '*.cs'\nif ($files.Count -gt 0) { Write-Host \"found `\"$($files.Count)`\"\" }");
            Assert.Equal(new[] { "Get-ChildItem", "Write-Host" }, Of(tokens, CodeTokenKind.Method));
            Assert.Equal(new[] { "-Path", "-Filter" }, Of(tokens, CodeTokenKind.Property));
            Assert.Equal(new[] { "if", "-gt" }, Of(tokens, CodeTokenKind.Keyword));
            Assert.Equal(new[] { "$files", "$env:TEMP", "$files" }, Of(tokens, CodeTokenKind.Variable));
            Assert.Equal(new[] { "'*.cs'", "\"found `\"$($files.Count)`\"\"" }, Of(tokens, CodeTokenKind.String));
            Assert.Equal(new[] { "# build" }, Of(tokens, CodeTokenKind.Comment));
        }

        [Fact]
        public void Shell_batch_and_sql()
        {
            var shell = Colors("bash", "# setup\nexport PATH=\"$HOME/bin:$PATH\"\nif [ -f \"$1\" ]; then echo ${NAME}; fi # done");
            Assert.Equal(new[] { "# setup", "# done" }, Of(shell, CodeTokenKind.Comment));
            Assert.Equal(new[] { "export", "if", "then", "fi" }, Of(shell, CodeTokenKind.Keyword));
            Assert.Contains("${NAME}", Of(shell, CodeTokenKind.Variable));

            var batch = Colors("bat", "@echo off\nREM build it\nset OUT=%~dp0bin\nif exist \"%OUT%\" call build.cmd %1");
            Assert.Equal(new[] { "REM build it" }, Of(batch, CodeTokenKind.Comment));
            Assert.Equal(new[] { "%~dp0", "%1" }, Of(batch, CodeTokenKind.Variable));
            Assert.Contains("\"%OUT%\"", Of(batch, CodeTokenKind.String));
            Assert.Contains("exist", Of(batch, CodeTokenKind.Keyword));

            var sql = Colors("sql", "-- orders\nSELECT o.Id, COUNT(*) FROM Orders o WHERE o.Name = 'O''Brien' GROUP BY o.Id;");
            Assert.Equal(new[] { "-- orders" }, Of(sql, CodeTokenKind.Comment));
            Assert.Equal(new[] { "'O''Brien'" }, Of(sql, CodeTokenKind.String));
            Assert.Contains("SELECT", Of(sql, CodeTokenKind.Keyword));
            Assert.Contains("GROUP", Of(sql, CodeTokenKind.Keyword));
            Assert.Contains("COUNT", Of(sql, CodeTokenKind.Method));
        }

        [Fact]
        public void Python_yaml_and_the_c_family()
        {
            var python = Colors("py", "def total(items):\n    \"\"\"Sum.\"\"\"\n    return f'{items}' if len(items) else None  # done");
            Assert.Equal(new[] { "def", "return", "if", "else", "None" }, Of(python, CodeTokenKind.Keyword));
            Assert.Equal(new[] { "total", "len" }, Of(python, CodeTokenKind.Method));
            Assert.Equal(new[] { "\"\"\"Sum.\"\"\"", "'{items}'" }, Of(python, CodeTokenKind.String));
            Assert.Equal(new[] { "# done" }, Of(python, CodeTokenKind.Comment));

            var yaml = Colors("yaml", "# CI\non:\n  push:\n    branches: [main]\nsteps:\n  - name: \"Build it\"\n    run: dotnet build # it's fine\n    if: true");
            Assert.Equal(new[] { "on", "push", "branches", "steps", "name", "run", "if" }, Of(yaml, CodeTokenKind.Property));
            Assert.Equal(new[] { "# CI", "# it's fine" }, Of(yaml, CodeTokenKind.Comment));
            Assert.Equal(new[] { "\"Build it\"" }, Of(yaml, CodeTokenKind.String));
            Assert.Equal(new[] { "true" }, Of(yaml, CodeTokenKind.Keyword));

            var ts = Colors("ts", "export async function load(id: number): Promise<string> {\n  const url = `/api/${id}`; // fetch\n  return await fetch(url).then(r => r.text());\n}");
            Assert.Equal(new[] { "export", "async", "function", "string", "const", "return", "await" }, Of(ts, CodeTokenKind.Keyword));
            Assert.Equal(new[] { "load", "fetch", "then", "text" }, Of(ts, CodeTokenKind.Method));
            Assert.Equal(new[] { "`/api/${id}`" }, Of(ts, CodeTokenKind.String));
            Assert.Equal(new[] { "// fetch" }, Of(ts, CodeTokenKind.Comment));
        }

        [Fact]
        public void Diff_lines()
        {
            var tokens = Colors("diff", "--- a/A.cs\n+++ b/A.cs\n@@ -1,2 +1,2 @@\n context\n-old\n+new");
            Assert.Equal(new[] { "--- a/A.cs", "+++ b/A.cs" }, Of(tokens, CodeTokenKind.Comment));
            Assert.Equal(new[] { "@@ -1,2 +1,2 @@" }, Of(tokens, CodeTokenKind.Hunk));
            Assert.Equal(new[] { "-old" }, Of(tokens, CodeTokenKind.Removed));
            Assert.Equal(new[] { "+new" }, Of(tokens, CodeTokenKind.Added));
        }

        [Fact]
        public void Text_cut_off_anywhere_is_kept_whole()
        {
            var samples = new Dictionary<string, string>
            {
                ["csharp"] = "/// <summary>x</summary>\nvar s = $\"a {b} c\"; // d\n#if DEBUG\nint x = 0x1F;\n#endif\nvar r = \"\"\"\n  raw\n  \"\"\";",
                ["xml"] = "<a b=\"c\"><!-- d --><![CDATA[e]]></a>",
                ["json"] = "{\"a\": [1, 2.5, \"b\\\"c\", true]}",
                ["powershell"] = "<# block #>\n$x = @\"\nhere\n\"@\nGet-Item -Path 'a''b'",
                ["bash"] = "echo \"$x\" 'y' # z",
                ["bat"] = "set A=%B% & echo \"c\" :: d",
                ["sql"] = "/* a */ SELECT 'b' -- c",
                ["python"] = "s = '''x\ny''' # z",
                ["yaml"] = "a: 'b'\n- c: \"d\" # e",
                ["js"] = "const a = `b ${c}`; /* d */",
                ["diff"] = "+a\n-b\n@@ c",
            };

            foreach (var sample in samples)
            {
                for (int length = 0; length <= sample.Value.Length; length++)
                {
                    // Colors asserts that the tokens put together are the text.
                    Colors(sample.Key, sample.Value.Substring(0, length));
                }
            }
        }
    }
}
