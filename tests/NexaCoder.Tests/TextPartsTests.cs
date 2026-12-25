using System.Linq;
using NexaCoder.Core.Agent;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>Mistakes of code that reads lines and takes them apart.</summary>
    public class TextPartsTests
    {
        const string Ignored = "한 줄은 '상품;수량'입니다. 앞뒤 공백은 무시하고, 빈 줄과 #으로 시작하는 줄은 건너뜁니다.";
        const string Plain = "한 줄은 '상품;수량'입니다.";

        static string[] Wrong(string request, string body, string? before = null)
        {
            using var repo = new TempRepo();
            var context = repo.Context();
            repo.Write("src/Import.cs", "class Import\n{\n    public void Read(string line)\n    {\n" + body + "\n    }\n\n    public void Other(string line) { line = line.Trim(); }\n}\n");
            if (before is not null) repo.Write("before.cs", before);
            var file = new ChangedFile(System.IO.Path.Combine(repo.Root, "src", "Import.cs"), before is null ? null : System.IO.Path.Combine(repo.Root, "before.cs"), new[] { 1 });
            return TextParts.Wrong(request, new[] { file }, context.Display).ToArray();
        }

        [Fact]
        public void As_the_model_wrote_it()
        {
            var found = Wrong(Ignored,
                "// Skip /* empty */ lines\nif (string.IsNullOrWhiteSpace(line) || line.StartsWith(\"#\", StringComparison.Ordinal)) return;\nline = line.Trim();\n" +
                "string[] parts = line.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);\nif (parts.Length != 2) return;\n" +
                "string productName = parts[0];\nif (!int.TryParse(parts[1], out int quantity)) return;\ninventory.Add(productName, quantity);");
            Assert.Equal(new[]
            {
                "src/Import.cs: RemoveEmptyEntries in line 8 drops empty parts before line 9 counts them: \"a;;b\" has 2 parts then, and \";b\" only 1. Split without RemoveEmptyEntries, so that an empty part is seen.",
                "src/Import.cs: the request says that spaces around a value do not count, and line 10 takes parts[0] with its spaces: \"a ; b\" gives \"a \". Write parts[0].Trim().",
                "src/Import.cs: line 6 checks line.StartsWith(\"#\") before line 7 takes the spaces off: \"  #\" does not start with \"#\". Trim first, then check.",
            }, found);
        }

        [Theory]
        [InlineData(Ignored, "line = line.Trim();\nif (line.Length == 0 || line.StartsWith(\"#\")) return;\nvar parts = line.Split(';');\nif (parts.Length != 2) return;\nAdd(parts[0].Trim(), int.Parse(parts[1]));")]
        [InlineData(Ignored, "var parts = line.Split(';').Select(p => p.Trim()).ToArray();\nAdd(parts[0], parts[1]);")]
        [InlineData(Ignored, "var parts = line.Split(';');\nvar name = parts[0];\nname = name.Trim();\nvar count = parts[1];\nAdd(name, int.Parse(count));")]
        [InlineData(Ignored, "if (line.StartsWith(\"#\")) return;\nvar parts = line.Split(';');\nAdd(parts[0].Trim());")] // no line that trims: another method does
        [InlineData(Plain, "var parts = line.Split(';');\nAdd(parts[0]);")] // the request says nothing about spaces
        [InlineData(Plain, "var words = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);\nif (words.Length != 2) return;")]
        [InlineData(Plain, "var parts = line.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);\nif (parts.Length == 0) return;")]
        [InlineData(Plain, "if (line.StartsWith(\" \")) return;\nline = line.Trim();")] // means the spaces
        [InlineData(Plain, "if (string.IsNullOrEmpty(line)) return;\nline = line.Trim();")] // a guard
        [InlineData(Ignored, "var parts = line.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);\nif (parts.Length == 3) Add(parts[0]);")] // a path
        [InlineData(Plain, "// if (line.StartsWith(\"#\")) return;\nline = line.Trim();")]
        public void Nothing_wrong(string request, string body) => Assert.Empty(Wrong(request, body));

        [Theory]
        [InlineData("Read the file. Spaces around the values are ignored.", "var p = line.Split(',');\nAdd(p[0], int.Parse(p[1]));", "line 6 takes p[0] with its spaces: \"a , b\" gives \"a \".")]
        [InlineData(Plain, "if (line.StartsWith(\"#\")) return;\nline = line.Trim();", "line 5 checks line.StartsWith(\"#\") before line 6")]
        [InlineData(Ignored, "if (line == \"\") return;\nvar text = line.Trim();", "line 5 checks line for an empty text before line 6 takes the spaces off: a text of spaces is not empty yet.")]
        [InlineData(Ignored, "if (string.IsNullOrEmpty(line)) return;\nline = line.Trim();", "line 5 checks line for an empty text before line 6")]
        public void One_thing_wrong(string request, string body, string expected) => Assert.Contains(expected, Assert.Single(Wrong(request, body)));

        [Fact]
        public void Code_that_was_there_before_is_left_alone() =>
            Assert.Empty(Wrong(Plain, "if (line.StartsWith(\"#\")) return;\nline = line.Trim();", "class Import { void Read(string line)\n{\n   if (line.StartsWith(\"#\")) return;\n} }"));
    }
}
