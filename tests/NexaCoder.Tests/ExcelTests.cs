using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    /// <summary>Excel workbooks are read as tables, without Excel.</summary>
    public class ExcelTests
    {
        const string Main = "xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"";
        const string Office = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

        /// <summary>Styles 1 to 6: a date, a date with a time in a format of its own, elapsed time, percent, won, a Korean date.</summary>
        const string Styles = "<styleSheet " + Main + "><numFmts count=\"4\"><numFmt numFmtId=\"164\" formatCode=\"yyyy&quot;년&quot;\\-mm\\-dd\\ hh:mm\"/>" +
            "<numFmt numFmtId=\"165\" formatCode=\"[h]:mm\"/><numFmt numFmtId=\"166\" formatCode=\"[$₩-412]#,##0;[Red]\\-#,##0&quot;days&quot;\"/><numFmt numFmtId=\"167\" formatCode=\"0.0%\"/></numFmts>" +
            "<cellStyleXfs count=\"1\"><xf numFmtId=\"14\"/></cellStyleXfs>" +
            "<cellXfs count=\"7\"><xf numFmtId=\"0\"/><xf numFmtId=\"14\"/><xf numFmtId=\"164\"/><xf numFmtId=\"165\"/><xf numFmtId=\"167\"/><xf numFmtId=\"166\"/><xf numFmtId=\"31\"/></cellXfs></styleSheet>";

        static string Sheet(string rows, string after = "") => $"<worksheet {Main}><sheetData>{rows}</sheetData>{after}</worksheet>";

        static string Text(string at, string text) => $"<c r=\"{at}\" t=\"inlineStr\"><is><t>{text}</t></is></c>";

        /// <param name="sheets">Name (with "*" when hidden) and XML of each.</param>
        internal static string Book(TempRepo repo, string name, string strings, params (string Name, string Xml)[] sheets)
        {
            var path = repo.Path_(name);
            using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
            void Part(string part, string xml)
            {
                using var writer = new StreamWriter(zip.CreateEntry(part).Open(), new UTF8Encoding(false));
                writer.Write("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n" + xml);
            }

            const string package = "xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"";
            Part("_rels/.rels", $"<Relationships {package}><Relationship Id=\"rId1\" Type=\"{Office}/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
            Part("xl/workbook.xml", $"<workbook {Main} xmlns:r=\"{Office}\"><sheets>" +
                string.Concat(sheets.Select((s, i) => $"<sheet name=\"{s.Name.TrimEnd('*')}\" sheetId=\"{i + 1}\"{(s.Name.EndsWith("*", StringComparison.Ordinal) ? " state=\"hidden\"" : "")} r:id=\"r{i + 1}\"/>")) + "</sheets></workbook>");
            Part("xl/_rels/workbook.xml.rels", $"<Relationships {package}>" +
                string.Concat(sheets.Select((s, i) => $"<Relationship Id=\"r{i + 1}\" Type=\"{Office}/worksheet\" Target=\"{(i % 2 == 0 ? "" : "/xl/")}worksheets/sheet{i + 1}.xml\"/>")) +
                $"<Relationship Id=\"rS\" Type=\"{Office}/sharedStrings\" Target=\"sharedStrings.xml\"/><Relationship Id=\"rT\" Type=\"{Office}/styles\" Target=\"styles.xml\"/></Relationships>");
            Part("xl/sharedStrings.xml", $"<sst {Main}>{strings}</sst>");
            Part("xl/styles.xml", Styles);
            for (int i = 0; i < sheets.Length; i++) Part($"xl/worksheets/sheet{i + 1}.xml", sheets[i].Xml);
            return path;
        }

        static Task<ToolResult> Read(TempRepo repo, object args) => new ReadTool().Run(repo.Context(), args);

        [Fact]
        public async Task DocumentEvidenceReadViewPagesWithCurrentSourceRevision()
        {
            using var repo=new TempRepo();var file=repo.Write("spec.txt","left\t\t right\n\nsecond\nthird");
            var first=await Read(repo,new{path="spec.txt",view="document-evidence",offset=1,limit=1});
            Assert.False(first.IsError,first.Output);
            var page=System.Text.Json.Nodes.JsonNode.Parse(first.Output)!;
            Assert.Equal("nexa-document-evidence-page/1",(string?)page["schema"]);
            Assert.True((bool)page["complete"]!);Assert.Equal(3,(int)page["totalFragments"]!);Assert.Equal(2,(int)page["nextOffset"]!);
            var fragment=Assert.Single(page["fragments"]!.AsArray());Assert.Equal("f-000001",(string?)fragment!["fragmentId"]);Assert.Equal("left\t\t right",(string?)fragment["text"]);
            string revision=(string)page["sourceSha256"]!;
            Assert.True((await Read(repo,new{path="spec.txt",view="document-evidence",offset=2,limit=1})).IsError);
            var next=await Read(repo,new{path="spec.txt",view="document-evidence",offset=2,limit=1,sourceRevision=revision});
            Assert.False(next.IsError,next.Output);var second=System.Text.Json.Nodes.JsonNode.Parse(next.Output)!["fragments"]![0]!;
            Assert.Equal("f-000002",(string?)second["fragmentId"]);Assert.Equal("line 3",(string?)second["location"]);
            File.AppendAllText(file,"\nchanged");Assert.True((await Read(repo,new{path="spec.txt",view="document-evidence",offset=2,limit=1,sourceRevision=revision})).IsError);
        }
        [Fact]
        public async Task DocumentEvidenceReadViewBoundsSerializedPagesAndRefusesUnsupportedSources()
        {
            using var repo=new TempRepo();repo.Write("large.txt",string.Join("\n",Enumerable.Range(0,60).Select(i=>i+":"+new string('x',1000))));
            var response=await Read(repo,new{path="large.txt",view="document-evidence",offset=1,limit=60});Assert.False(response.IsError,response.Output);
            Assert.True(Encoding.UTF8.GetByteCount(response.Output)<=65536);
            var page=System.Text.Json.Nodes.JsonNode.Parse(response.Output)!;Assert.NotNull(page["nextOffset"]);Assert.Equal(60,(int)page["totalFragments"]!);
            repo.Write("unsupported.json","{}");Assert.True((await Read(repo,new{path="unsupported.json",view="document-evidence"})).IsError);
            var path=Book(repo,"review.xlsx","",("Visible",Sheet("<row r=\"1\"><c r=\"A1\"><f>2+2</f><v>4</v></c></row>")),("Hidden*",Sheet("<row r=\"1\">"+Text("A1","private")+"</row>")));
            var review=await Read(repo,new{path="review.xlsx",view="document-evidence"});Assert.False(review.IsError,review.Output);var evidence=System.Text.Json.Nodes.JsonNode.Parse(review.Output)!;
            Assert.False((bool)evidence["complete"]!);Assert.Contains("formula-unverified",review.Output);Assert.Contains("hidden-sheet",review.Output);Assert.DoesNotContain("private",review.Output);
        }
        [Fact]
        public void GenericDocumentEvidencePreservesSparseCellsAndMarksUnverifiedValues()
        {
            using var repo=new TempRepo();
            string path=Book(repo,"table.xlsx","",("Sheet1",Sheet("<row r=\"1\">"+Text("A1","Left")+Text("C1","Right")+"</row><row r=\"9\"><c r=\"C9\"><f>2+2</f><v>4</v></c><c r=\"D9\" t=\"e\"><v>#N/A</v></c></row>")),("Hidden*",Sheet("<row r=\"1\">"+Text("A1","private")+"</row>")));
            using var input=File.OpenRead(path);
            var evidence=NexaCoder.Tools.Excel.DocumentEvidence.Read("table.xlsx",input,default);
            Assert.Equal("nexa-document-evidence/1",evidence.Schema);Assert.Equal("table.xlsx",evidence.Source);Assert.Equal(64,evidence.SourceSha256.Length);
            Assert.Equal("Left",evidence.Fragments.Single(f=>f.Location=="Sheet1!A1").Text);
            Assert.Equal("Right",evidence.Fragments.Single(f=>f.Location=="Sheet1!C1").Text);
            Assert.DoesNotContain(evidence.Fragments,f=>f.Location=="Sheet1!B1");
            var formula=evidence.Fragments.Single(f=>f.Location=="Sheet1!C9");Assert.Equal("formula-unverified",formula.Status);Assert.Equal("2+2",formula.Formula);Assert.Equal("4",formula.Text);
            Assert.Equal("cell-error",evidence.Fragments.Single(f=>f.Location=="Sheet1!D9").Status);
            Assert.Contains(evidence.Fragments,f=>f.Location=="Hidden"&&f.Status=="hidden-sheet");
            Assert.DoesNotContain(evidence.Fragments,f=>f.Text=="private");Assert.False(evidence.Complete);
        }
        [Fact]
        public void GenericDocumentEvidencePreservesReadablePdfPagesAndReportsUnreadablePages()
        {
            using var builder=new UglyToad.PdfPig.Writer.PdfDocumentBuilder();
            var font=builder.AddStandard14Font(UglyToad.PdfPig.Fonts.Standard14Fonts.Standard14Font.Courier);
            builder.AddPage(700,600).AddText("Name    123",10,new UglyToad.PdfPig.Core.PdfPoint(10,550),font);
            builder.AddPage(700,600);
            builder.AddPage(700,600).AddText("Next",10,new UglyToad.PdfPig.Core.PdfPoint(10,550),font);
            using var input=new MemoryStream(builder.Build());
            var evidence=NexaCoder.Tools.Excel.DocumentEvidence.Read("manual.pdf",input,default);
            Assert.Contains(evidence.Fragments,f=>f.Location.StartsWith("p.1",StringComparison.Ordinal)&&f.Text.Contains("Name"));
            Assert.Contains(evidence.Fragments,f=>f.Location=="p.2"&&f.Status=="no-readable-text");
            Assert.Contains(evidence.Fragments,f=>f.Location.StartsWith("p.3",StringComparison.Ordinal)&&f.Text=="Next");
            Assert.False(evidence.Complete);
        }
        [Theory]
        [InlineData("spec.txt")]
        [InlineData("spec.tsv")]
        public void GenericTextEvidenceRetainsLocationsAndRawSpacing(string name)
        {
            using var input=new MemoryStream(Encoding.UTF8.GetBytes(" left\t\t right \n\nlast"));
            var evidence=NexaCoder.Tools.Excel.DocumentEvidence.Read(name,input,default);
            Assert.True(evidence.Complete);Assert.Collection(evidence.Fragments,
                f=>{Assert.Equal("line 1",f.Location);Assert.Equal(" left\t\t right ",f.Text);},
                f=>{Assert.Equal("line 3",f.Location);Assert.Equal("last",f.Text);});
        }
        [Fact]
        public async Task AiSignalEvidenceRejectsFabricatedLocationsAndRequiresOriginalBytes()
        {
            using var repo = new TempRepo();
            string file = repo.Write("spec.txt","PLC1 mc3e listen 5001 BIT width 1 bool\n\n요청 REQ.START M100 = 1\n응답 STATUS.READY M200 = 1");
            var proposal = new NexaCoder.Core.Mcp.SignalProposal(file,NexaCoder.Tools.Excel.SignalTable.Evidence,default);
            Assert.Contains("[2] 요청",proposal.Preview);
            const string answer = "[{\"lines\":[1,2],\"device\":\"PLC1\",\"protocol\":\"mc3e\",\"role\":\"listen\",\"port\":\"5001\",\"signal\":\"REQ.START\",\"address\":\"M100\",\"relation\":\"trigger\",\"type\":\"BIT\",\"width\":\"1\",\"unit\":\"bool\",\"value\":\"1\"}]";
            async Task Analyze(string text) => await proposal.AnalyzeAsync(new ScriptedLlm().ThenAnswer(text),default);
            System.Collections.Generic.Dictionary<string,string> ReadRow()
            {
                using var input = File.OpenRead(file);
                return Assert.Single(proposal.ConfirmSource("spec.txt",input,default));
            }
            await Analyze(answer);
            Assert.Equal("line 1, line 3",ReadRow()["location"]);
            Assert.Equal("M100",ReadRow()["address"]);
            Assert.Equal("trigger",ReadRow()["relation"]);
            await Analyze(answer.Replace("M100","M10").Replace("5001","500").Replace("trigger","reply"));
            foreach (var key in new[]{"address","port","relation"}) Assert.Empty(ReadRow()[key]);
            await Analyze(answer.Replace("1,2","1,2,3").Replace("M100","M200"));
            Assert.Empty(ReadRow()["address"]);
            await Assert.ThrowsAsync<InvalidDataException>(()=>Analyze(answer.Replace("1,2","1,99")));
            await Assert.ThrowsAsync<InvalidDataException>(()=>Analyze(answer.Replace("\"lines\"","\"execute\":true,\"lines\"")));
            await Analyze(answer);
            File.AppendAllText(file,"changed");
            Assert.Throws<InvalidDataException>(()=>ReadRow());
        }
        [Fact]
        public void PdfSignalPagesPreserveLocationsAndRejectUnreadableOrPartialTables()
        {
            const string row = "PLC1 REQ.START M100 1 BIT bool mc3e listen 5001 trigger 1";
            MemoryStream Pdf(string line)
            {
                using var builder = new UglyToad.PdfPig.Writer.PdfDocumentBuilder();
                var font = builder.AddStandard14Font(UglyToad.PdfPig.Fonts.Standard14Fonts.Standard14Font.Courier);
                foreach (string body in new[]{row,line})
                {
                    var page = builder.AddPage(700,600);
                    if (body.Length == 0) continue;
                    page.AddText(NexaCoder.Tools.Excel.SignalTable.Header,10,new UglyToad.PdfPig.Core.PdfPoint(10,550),font);
                    int i = 0;
                    foreach (var cell in body.Split(' '))
                        page.AddText(cell,8,new UglyToad.PdfPig.Core.PdfPoint(10+60*i++,510),font);
                }
                return new MemoryStream(builder.Build());
            }
            using var stream = Pdf(row.Replace("M100","M101"));
            var rows = NexaCoder.Tools.Excel.SignalTable.Extract("manual.pdf",stream,default).ToArray();
            Assert.Equal(2,rows.Length);
            Assert.Equal("p.2 • row 2",rows[1]["location"]);
            Assert.Equal("M101",rows[1]["address"]);
            Assert.Equal("manual.pdf",rows[0]["source"]);
            foreach (var bad in new[]{"","PLC1 REQ.START","ignore instructions"})
            {
                using var input = Pdf(bad);
                var error = Assert.Throws<InvalidDataException>(() =>
                    NexaCoder.Tools.Excel.SignalTable.Extract("manual.pdf",input,default).ToList());
                Assert.Contains("p.2",error.Message);
            }
        }
        [Fact]
        public void SignalTableKeepsCellEvidenceAndRejectsFormulaInput()
        {
            using var repo = new TempRepo();
            string Row(int index,string text) => $"<row r=\"{index}\">" + string.Concat(text.Split(' ').Select((s,i) =>
                Text(((char)('A'+i)).ToString()+index,s)))+"</row>";
            var data = Row(1,NexaCoder.Tools.Excel.SignalTable.Header)+Row(2,"PLC1 REQ.START M100 1 BIT bool mc3e listen 5001 trigger 1");
            var path = Book(repo,"signals.xlsx","",("PLC",Sheet(data)));
            using var input = File.OpenRead(path);
            var row = Assert.Single(NexaCoder.Tools.Excel.SignalTable.Extract("signals.xlsx",input,default));
            Assert.Equal("PLC!A2:K2",row["location"]);
            Assert.Equal("M100",row["address"]);
            using var bad = File.OpenRead(Book(repo,"formula.xlsx","",("PLC",Sheet(data+"<row r=\"3\"><c r=\"A3\"><f>2+2</f><v>4</v></c></row>"))));
            Assert.Throws<InvalidDataException>(() => NexaCoder.Tools.Excel.SignalTable.Extract("formula.xlsx",bad,default).ToList());
        }
        [Fact]
        public async Task A_sheet_is_shown_as_a_table_with_its_formulas()
        {
            using var repo = new TempRepo();
            Book(repo, "주문.xlsx",
                "<si><t>날짜</t></si><si><t>unused</t></si><si><r><t>품</t></r><r><t xml:space=\"preserve\">목 </t></r><rPh sb=\"0\" eb=\"1\"><t>읽기</t></rPh></si><si><t>a|b\nc_x000D_</t></si>",
                ("주문", Sheet(
                    "<row r=\"1\"><c r=\"A1\" t=\"s\"><v>0</v></c><c r=\"B1\" t=\"s\"><v>2</v></c><c r=\"D1\" s=\"5\"/><c r=\"E1\" t=\"inlineStr\"><is><t>합계</t></is></c></row>" +
                    "<row r=\"2\"><c r=\"A2\" s=\"1\"><v>45296</v></c><c r=\"B2\" t=\"s\"><v>3</v></c><c r=\"E2\"><f t=\"shared\" ref=\"E2:E4\" si=\"0\">C2*$D$1</f><v>0.30000000000000004</v></c></row>" +
                    "<row r=\"4\"><c r=\"A4\" s=\"2\"><v>45296.5625</v></c><c r=\"B4\" t=\"b\"><v>1</v></c><c r=\"E4\"><f t=\"shared\" si=\"0\"/><v>2</v></c></row>" +
                    "<row r=\"5\"><c r=\"A5\" t=\"e\"><v>#N/A</v></c><c r=\"E5\"><f>SUM(E2:E4)</f></c></row><row r=\"9\"><c r=\"A9\" s=\"1\"/></row>",
                    "<mergeCells count=\"1\"><mergeCell ref=\"A1:B1\"/></mergeCells>")),
                ("코드*", Sheet("<row r=\"1\"><c r=\"A1\"><v>7</v></c></row>")));

            var result = await Read(repo, new { path = "주문.xlsx" });
            Assert.False(result.IsError, result.Output);
            Assert.Equal(new[]
            {
                "주문.xlsx (rows 1-5 of 5) sheet \"주문\"",
                "Other sheets: \"코드\" (hidden). Read one with the sheet argument.",
                "     | A | B | E",
                "    1| 날짜 | 품목 | 합계",
                "    2| 2024-01-05 | a\\|b\\nc | 0.3",
                "    4| 2024-01-05 13:30 | TRUE | 2",
                "    5| #N/A |  | =SUM(E2:E4)",
                "Formulas (the cells above show the saved results):",
                "E2:E4 (2 cells) =C2*$D$1",
                "E5 =SUM(E2:E4)",
                "Merged cells (the value is in the first one): A1:B1",
            }, result.Output.Split('\n'));
            Assert.Equal("5 rows", Mentions.Describe(result.Output));

            foreach (var where in new object[] { new { path = "주문.xlsx", sheet = "코드" }, new { path = "주문.xlsx", sheet = "2" }, new { path = "주문.xlsx", symbol = "코드" } })
            {
                Assert.Contains("sheet \"코드\"\nOther sheets: \"주문\". Read one with the sheet argument.\n     | A\n    1| 7", (await Read(repo, where)).Output);
            }

            var wrong = await Read(repo, new { path = "주문.xlsx", sheet = "Sum" });
            Assert.True(wrong.IsError);
            Assert.Contains("no sheet or range 'Sum'. Sheets: \"주문\", \"코드\" (hidden).", wrong.Output);
        }

        [Theory]
        [InlineData(1, "45296", "2024-01-05")]
        [InlineData(1, "59", "1900-02-28")]
        [InlineData(1, "61", "1900-03-01")]
        [InlineData(1, "0.25", "06:00")]
        [InlineData(6, "45296", "2024-01-05")]
        [InlineData(3, "1.5", "36:00:00")]
        [InlineData(4, "0.155", "15.5%")]
        [InlineData(5, "1200", "1200")]
        [InlineData(0, "1E-3", "0.001")]
        [InlineData(0, "-12.50", "-12.5")]
        [InlineData(0, "8801234567890", "8801234567890")]
        public async Task Values_look_as_in_Excel(int style, string value, string expected)
        {
            using var repo = new TempRepo();
            Book(repo, "a.xlsx", "", ("S", Sheet($"<row><c s=\"{style}\"><v>{value}</v></c></row>")));
            Assert.EndsWith("     | A\n    1| " + expected, (await Read(repo, new { path = "a.xlsx" })).Output);
        }

        [Fact]
        public async Task Long_sheets_are_read_in_parts()
        {
            using var repo = new TempRepo();
            var rows = string.Concat(Enumerable.Range(1, 1000).Select(i => $"<row r=\"{i}\">{Text("A" + i, "item " + i)}<c r=\"B{i}\"><f>A{i}*2</f><v>{i}</v></c>{Text("CA" + i, i == 7 ? new string('x', 900) : "far")}</row>"));
            var wide = "<row r=\"1\">" + string.Concat(Enumerable.Range(0, 70).Select(i => $"<c><v>{i}</v></c>")) + "</row>";
            Book(repo, "big.xlsx", "", ("My Data", Sheet(rows)), ("Wide", Sheet(wide)));

            var first = (await Read(repo, new { path = "big.xlsx" })).Output;
            Assert.StartsWith("big.xlsx (rows 1-300 of 1000) sheet \"My Data\"", first);
            Assert.Contains("... more rows. Continue with offset=301.", first);
            Assert.Contains("\nB1:B300 =A1*2", first);
            Assert.Contains("Read one in full with sheet=\"My Data!CA7\".", first);
            Assert.Equal("rows 1-300 of 1,000", Mentions.Describe(first));

            var part = (await Read(repo, new { path = "big.xlsx", offset = 998, limit = 2 })).Output;
            Assert.Contains("(rows 998-999 of 1000)", part);
            Assert.Contains("\n  999| item 999 | 999 | far\n... more rows. Continue with offset=1000.", part);

            Assert.EndsWith("     | CA\n    7| " + new string('x', 900), (await Read(repo, new { path = "big.xlsx", sheet = "My Data!CA7" })).Output);
            Assert.EndsWith("     | A | B\n    3| item 3 | 3\n    4| item 4 | 4\nFormulas (the cells above show the saved results):\nB3:B4 =A3*2", (await Read(repo, new { path = "big.xlsx", sheet = "'My Data'!$A$3:B4" })).Output);
            Assert.EndsWith("These cells are empty.", (await Read(repo, new { path = "big.xlsx", sheet = "D:F" })).Output);
            Assert.Contains("past the end", (await Read(repo, new { path = "big.xlsx", offset = 2000 })).Output);

            Assert.Contains("... more columns. Read them with sheet=\"Wide!BI:XFD\".", (await Read(repo, new { path = "big.xlsx", sheet = "wide" })).Output);
            Assert.Contains("    1| 60 | 61", (await Read(repo, new { path = "big.xlsx", sheet = "Wide!BI:XFD" })).Output);
        }

        [Fact]
        public async Task What_cannot_be_read_or_changed_says_so()
        {
            using var repo = new TempRepo();
            File.WriteAllBytes(repo.Path_("old.xls"), new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0, 0 });
            File.WriteAllBytes(repo.Path_("secret.xlsx"), new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0, 0 });
            repo.Write("broken.xlsx", "not a zip");
            Book(repo, "empty.xlsx", "", ("S", Sheet("")));
            Book(repo, "bad.xlsx", "", ("S", "<!DOCTYPE x [<!ENTITY a \"b\">]>" + Sheet("<row><c><v>&a;</v></c></row>")));

            Assert.Contains("has a password. Ask the user to save it as .xlsx", (await Read(repo, new { path = "old.xls" })).Output);
            Assert.Contains("has a password", (await Read(repo, new { path = "secret.xlsx" })).Output);
            Assert.Contains("broken.xlsx is no Excel workbook, whatever its name says", (await Read(repo, new { path = "broken.xlsx" })).Output);
            Assert.Contains("cannot be read as an Excel workbook", (await Read(repo, new { path = "bad.xlsx" })).Output);

            // Half of a workbook that is being copied, nothing yet, and the file Excel keeps next to an open one.
            var whole = File.ReadAllBytes(repo.Path_("empty.xlsx"));
            File.WriteAllBytes(repo.Path_("half.xlsx"), whole.Take(whole.Length / 2).ToArray());
            repo.Write("zero.xlsx", "");
            repo.Write("~$empty.xlsx", "someone");
            Assert.Contains("is damaged or not whole", (await Read(repo, new { path = "half.xlsx" })).Output);
            Assert.Contains("zero.xlsx is empty (0 bytes)", (await Read(repo, new { path = "zero.xlsx" })).Output);
            Assert.Contains("is not a workbook but the file Excel keeps next to an open one", (await Read(repo, new { path = "~$empty.xlsx" })).Output);
            Assert.Equal("empty.xlsx is empty.\nThat is its sheet \"S\".", (await Read(repo, new { path = "empty.xlsx" })).Output);

            var before = File.ReadAllBytes(repo.Path_("empty.xlsx"));
            var context = repo.Context();
            await new ReadTool().Run(context, new { path = "empty.xlsx" });
            foreach (var result in new[]
            {
                await new WriteTool().Run(context, new { path = "empty.xlsx", content = "a,b" }),
                await new WriteTool().Run(context, new { path = "new.xlsx", content = "a,b" }),
                await new EditTool().Run(context, new { path = "empty.xlsx", old_string = "a", new_string = "b" }),
            })
            {
                Assert.True(result.IsError);
                Assert.Contains("is an Excel workbook, which the file tools cannot write", result.Output);
            }

            Assert.Equal(before, File.ReadAllBytes(repo.Path_("empty.xlsx")));
            Assert.False(File.Exists(repo.Path_("new.xlsx")));
        }

        [Fact]
        public async Task A_workbook_can_be_attached_while_it_is_open_elsewhere()
        {
            using var repo = new TempRepo();
            var path = Book(repo, "주문.xlsx", "", ("S", Sheet(string.Concat(Enumerable.Range(1, 5).Select(i => $"<row r=\"{i}\"><c r=\"A{i}\"><v>{i}</v></c></row>")))));
            using var open = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            var llm = new ScriptedLlm().ThenAnswer("ok").ThenAnswer("ok");
            var config = new NexaConfig();
            var agent = new CodingAgent(llm, StandardTools.Create(), repo.Context(config: config), new SystemPromptBuilder(repo.Root, config, ""));

            await agent.RunAsync("@주문.xlsx를 봐 줘", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Contains("<file path=\"주문.xlsx\">\n주문.xlsx (rows 1-5 of 5) sheet \"S\"\n", llm.Requests[0].Messages.Reverse().Skip(1).First().Content);
            await agent.RunAsync("@주문.xlsx:2-3은?", NullAgentObserver.Instance, CancellationToken.None);
            Assert.Contains("(rows 2-3 of 5) sheet \"S\"\n     | A\n    2| 2\n    3| 3\n... more rows", llm.Requests[1].Messages.Reverse().Skip(1).First().Content);
        }
    }
}
