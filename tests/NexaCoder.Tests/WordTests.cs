using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Tools;
using NexaCoder.Tools.Word;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>Word documents are read as text. Word opens them; what it gives and what is in a .docx file have the same form.</summary>
    public class WordTests
    {
        const string Main = "xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\" xmlns:w14=\"http://schemas.microsoft.com/office/word/2010/wordml\" " +
            "xmlns:w15=\"http://schemas.microsoft.com/office/word/2012/wordml\" xmlns:mc=\"http://schemas.openxmlformats.org/markup-compatibility/2006\" " +
            "xmlns:v=\"urn:schemas-microsoft-com:vml\" xmlns:wp=\"http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\"";

        const string Styles = "<w:styles " + Main + "><w:style w:type=\"paragraph\" w:styleId=\"1\"><w:name w:val=\"heading 1\"/></w:style>" +
            "<w:style w:type=\"paragraph\" w:styleId=\"My\"><w:name w:val=\"절 제목\"/><w:basedOn w:val=\"1\"/><w:pPr><w:outlineLvl w:val=\"1\"/></w:pPr></w:style>" +
            "<w:style w:type=\"paragraph\" w:styleId=\"Toc\"><w:name w:val=\"TOC Heading\"/><w:basedOn w:val=\"1\"/><w:pPr><w:outlineLvl w:val=\"9\"/></w:pPr></w:style></w:styles>";

        static string P(string text, string? style = null, string more = "") =>
            $"<w:p><w:pPr>{(style is null ? "" : $"<w:pStyle w:val=\"{style}\"/>")}{more}</w:pPr>{(text.StartsWith("<", StringComparison.Ordinal) ? text : R(text))}</w:p>";

        static string R(string text) => $"<w:r><w:t xml:space=\"preserve\">{text}</w:t></w:r>";

        static string Tc(string content, string properties = "") => $"<w:tc><w:tcPr>{properties}</w:tcPr>{content}</w:tc>";

        static string Create(TempRepo repo, string name, string body, params (string Part, string Xml)[] more)
        {
            var path = repo.Path_(name);
            using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
            void Part(string part, string xml)
            {
                using var writer = new StreamWriter(zip.CreateEntry(part).Open(), new UTF8Encoding(false));
                writer.Write("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n" + xml);
            }

            const string types = "application/vnd.openxmlformats-officedocument.wordprocessingml.";
            Part("[Content_Types].xml", "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
                $"<Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/word/document.xml\" ContentType=\"{types}document.main+xml\"/><Override PartName=\"/word/styles.xml\" ContentType=\"{types}styles+xml\"/></Types>");
            const string package = "xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"";
            const string office = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
            Part("_rels/.rels", $"<Relationships {package}><Relationship Id=\"rId1\" Type=\"{office}/officeDocument\" Target=\"word/document.xml\"/></Relationships>");
            Part("word/_rels/document.xml.rels", $"<Relationships {package}><Relationship Id=\"rId1\" Type=\"{office}/styles\" Target=\"styles.xml\"/></Relationships>");
            Part("word/document.xml", $"<w:document {Main}><w:body>{body}</w:body></w:document>");
            Part("word/styles.xml", Styles);
            foreach (var (part, xml) in more) Part("word/" + part, xml);
            return path;
        }

        static string[] Lines(TempRepo repo, string body, params (string Part, string Xml)[] more) => WordText.Direct(Create(repo, Guid.NewGuid().ToString("N") + ".docx", body, more)).Lines.ToArray();

        [Fact]
        public void Headings_lists_and_breaks_are_shown_as_text()
        {
            using var repo = new TempRepo();
            var lines = Lines(repo,
                P("점검 보고서", "1") + P("절차", "My") + P("목차", "Toc") + P("", null) + P("", null) +
                P("전원 끄기", null, "<w:numPr><w:ilvl w:val=\"0\"/><w:numId w:val=\"3\"/></w:numPr>") +
                P("<w:r><w:t>\uF0B7</w:t></w:r><w:r><w:tab/></w:r>" + R("장갑")) +
                P("<w:r><w:t>첫 줄</w:t><w:br/><w:t>둘째</w:t><w:noBreakHyphen/><w:t>줄</w:t><w:br w:type=\"page\"/></w:r><w:r><w:sym w:font=\"Wingdings\" w:char=\"F0FE\"/><w:instrText> PAGE </w:instrText></w:r>") +
                P("직접 정한 제목", null, "<w:outlineLvl w:val=\"2\"/>"));
            Assert.Equal(new[] { "# 점검 보고서", "## 절차", "목차", "", "- 전원 끄기", "- 장갑", "첫 줄", "둘째-줄☑", "### 직접 정한 제목" }, lines);
        }

        [Fact]
        public void A_table_has_a_line_for_each_row()
        {
            using var repo = new TempRepo();
            var document = WordText.Direct(Create(repo, "t.docx",
                P("앞") + "<w:tbl><w:tblPr/>" +
                "<w:tr>" + Tc(P("항목"), "<w:vMerge w:val=\"restart\"/>") + Tc(P("값") + P("단위"), "<w:gridSpan w:val=\"2\"/>") + "</w:tr>" +
                "<w:sdt><w:sdtContent><w:tr>" + Tc(P(""), "<w:vMerge/>") + Tc(P("a|b")) + Tc("<w:tbl><w:tr>" + Tc(P("x")) + Tc(P("y")) + "</w:tr></w:tbl>" + P("")) + "</w:tr></w:sdtContent></w:sdt></w:tbl>" + P("뒤")));
            Assert.Equal(new[] { "앞", "", "| 항목 | 값 / 단위 | < |", "| ^ | a\\|b | (x; y) |", "", "뒤" }, document.Lines);
            Assert.Equal(1, document.Tables);
            Assert.True(document.HasMergedCells);
        }

        [Fact]
        public void Comments_changes_notes_headers_and_text_boxes_are_shown()
        {
            using var repo = new TempRepo();
            const string box = "<w:txbxContent><w:p><w:r><w:t>상자 글</w:t></w:r></w:p></w:txbxContent>";
            var path = Create(repo, "c.docx",
                P("<w:commentRangeStart w:id=\"7\"/>" + R("압력은 ") + "<w:del w:id=\"1\" w:author=\"Lee\"><w:r><w:delText>5</w:delText></w:r></w:del><w:ins w:id=\"2\" w:author=\"Kim\">" + R("6") + "</w:ins>" + R(" bar") +
                  "<w:commentRangeEnd w:id=\"7\"/><w:r><w:commentReference w:id=\"7\"/></w:r><w:r><w:commentReference w:id=\"3\"/></w:r><w:r><w:footnoteReference w:id=\"1\"/></w:r>") +
                P("<w:r><mc:AlternateContent><mc:Choice Requires=\"wps\"><w:drawing>" + box + "</w:drawing></mc:Choice><mc:Fallback><w:pict>" + box + "</w:pict></mc:Fallback></mc:AlternateContent></w:r>" +
                  "<w:r><w:drawing><wp:docPr id=\"1\" name=\"그림 1\" descr=\"배관도\"/><a:blip/></w:drawing></w:r>"),
                ("comments.xml", $"<w:comments {Main}><w:comment w:id=\"3\" w:author=\"Lee\" w:date=\"2026-12-02T09:00:00Z\"><w:p w14:paraId=\"0B\">{R("확인함")}</w:p></w:comment>" +
                                 $"<w:comment w:id=\"7\" w:author=\"Kim\" w:date=\"2026-12-01T09:00:00Z\"><w:p w14:paraId=\"0A\">{R("맞나요?")}</w:p></w:comment></w:comments>"),
                ("commentsExtended.xml", $"<w15:commentsEx {Main}><w15:commentEx w15:paraId=\"0A\" w15:done=\"1\"/><w15:commentEx w15:paraId=\"0B\" w15:paraIdParent=\"0A\" w15:done=\"0\"/></w15:commentsEx>"),
                ("footnotes.xml", $"<w:footnotes {Main}><w:footnote w:type=\"separator\" w:id=\"-1\">{P("x")}</w:footnote><w:footnote w:id=\"1\">{P("규격서 3쪽")}</w:footnote></w:footnotes>"),
                ("header1.xml", $"<w:hdr {Main}>{P("문서 A-1")}</w:hdr>"), ("header2.xml", $"<w:hdr {Main}>{P("문서 A-1")}</w:hdr>"), ("footer1.xml", $"<w:ftr {Main}>{P("")}</w:ftr>"));

            var document = WordText.Direct(path);

            Assert.Equal(new[]
            {
                "[header] 문서 A-1", "",
                "압력은 [-5-][+6+] bar[comment 1][comment 2][^1]",
                "[picture: 배관도]",
                "[text box] 상자 글", "",
                "[^1] 규격서 3쪽", "",
                "[comment 1] Kim, 2026-12-01, on \"압력은 56 bar\", resolved: 맞나요?",
                "[comment 2] Lee, 2026-12-02, answer to comment 1: 확인함",
            }, document.Lines);
            var shown = WordText.Show(document, 3, null, "c.docx", null, null, new ToolLimits(), 12_000).Output;
            Assert.StartsWith("c.docx (lines 1-10 of 10) Word document: 3 pages, 1 picture, 2 comments, 2 tracked changes by Kim, Lee\nTracked changes: [+added+], [-removed-].\n    1| [header] 문서 A-1\n", shown);
            Assert.Equal("10 lines", Mentions.Describe(shown));
        }

        [Fact]
        public void A_long_document_is_shown_in_parts_with_its_headings_and_no_text_is_lost()
        {
            using var repo = new TempRepo();
            var sentence = string.Join(" ", Enumerable.Range(1, 300));
            var document = WordText.Direct(Create(repo, "l.docx", P("처음", "1") + P(sentence) + string.Concat(Enumerable.Range(1, 40).Select(i => P($"줄 {i}"))) + P("결론", "1") + P("끝")));
            Assert.All(document.Lines, l => Assert.True(l.Length <= 400));
            Assert.Equal(sentence, string.Join(" ", document.Lines.Skip(1).TakeWhile(l => !l.StartsWith("줄", StringComparison.Ordinal))));

            var limits = new ToolLimits { ReadMaxLines = 10 };
            var first = WordText.Show(document, 0, null, "l.docx", null, null, limits, 12_000).Output;
            int heading = document.Lines.IndexOf("# 결론") + 1;
            Assert.Contains($"Continue with offset=11.\nHeadings below: {heading} 결론", first);
            var last = WordText.Show(document, 0, null, "l.docx", heading, null, limits, 12_000).Output;
            Assert.EndsWith($"{heading,5}| # 결론\n{heading + 1,5}| 끝", last);
            Assert.True(WordText.Show(document, 0, null, "l.docx", 9999, null, limits, 12_000).IsError);
        }

        [Fact]
        public void Without_word_only_its_newer_format_can_be_read()
        {
            using var repo = new TempRepo();
            File.WriteAllBytes(repo.Path_("locked.docx"), new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }); // a document with a password
            Assert.Contains("password", Assert.Throws<InvalidDataException>(() => WordText.Direct(repo.Path_("locked.docx"))).Message);
            Assert.Contains("needs Word", Assert.Throws<InvalidDataException>(() => WordText.Direct(repo.Path_("old.doc"))).Message);
            Assert.Equal(new[] { "제목", "a | b |", "끝" }, WordDocument.FromText("제목\ra\r\ab\r\a\r끝\r").Lines.Select(l => l.Replace(" |  |", " |")));
        }

        [Fact]
        public async Task The_file_tools_do_not_write_text_into_a_document()
        {
            using var repo = new TempRepo();
            repo.Write("a.docx", "x");
            foreach (var result in new[]
            {
                await new WriteTool().Run(repo.Context(), new { path = "a.docx", content = "y" }),
                await new WriteTool().Run(repo.Context(), new { path = "new.doc", content = "y" }),
                await new EditTool().Run(repo.Context(), new { path = "a.docx", old_string = "x", new_string = "y" }),
            })
            {
                Assert.True(result.IsError);
                Assert.Contains("is a Word document, which the file tools cannot write", result.Output);
            }

            Assert.Equal("x", repo.Read("a.docx"));
        }

        /// <summary>Starts Word where it is installed, which takes some seconds; elsewhere the file is read without it.</summary>
        [Fact]
        public async Task The_read_tool_opens_a_document_and_keeps_it_for_the_next_page()
        {
            using var repo = new TempRepo();
            Create(repo, "보고서 1.docx", P("점검 보고서", "1") + P("첫 문단") + "<w:tbl><w:tblPr/><w:tblGrid><w:gridCol/><w:gridCol/></w:tblGrid><w:tr>" + Tc(P("항목")) + Tc(P("값")) + "</w:tr></w:tbl>" + P("끝"));
            var context = repo.Context();

            var all = await new ReadTool().Run(context, new { path = "보고서 1.docx" });

            Assert.False(all.IsError, all.Output);
            Assert.StartsWith("보고서 1.docx (lines 1-6 of 6) Word document: " + (WordAutomation.IsInstalled ? "1 page, 1 table\n" : "1 table\n"), all.Output);
            Assert.EndsWith("    1| # 점검 보고서\n    2| 첫 문단\n    3| \n    4| | 항목 | 값 |\n    5| \n    6| 끝", all.Output);

            var time = System.Diagnostics.Stopwatch.StartNew();
            var page = await new ReadTool().Run(context, new { path = "보고서 1.docx", offset = 6 });
            Assert.EndsWith("    6| 끝", page.Output);
            Assert.True(time.ElapsedMilliseconds < 1000, $"{time.ElapsedMilliseconds} ms");
            Assert.Empty(Directory.GetFiles(repo.Root, "~$*"));
        }
    }
}
