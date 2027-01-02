using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using NexaCoder.Core.Agent;
using NexaCoder.Core.Config;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Permissions;
using NexaCoder.Core.Tools;
using NexaCoder.Tools;
using Xunit;

namespace NexaCoder.Tests
{
    // The loopback redirect test uses a real socket with a bounded read deadline.
    [Collection("Protocol timing isolation")]
    public class WorkbookDrawingTests
    {
        const string Office = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        const string Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        const string Xdr = "http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing";
        const string A = "http://schemas.openxmlformats.org/drawingml/2006/main";
        static string Rel(string body) => "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" + body + "</Relationships>";
        static string R(string id, string type, string target, string mode = "") =>
            $"<Relationship Id=\"{id}\" Type=\"{Office}/{type}\" Target=\"{target}\"{mode}/>";
        static string Mark(string name, int col, int row) => $"<xdr:{name}><xdr:col>{col}</xdr:col><xdr:colOff>0</xdr:colOff><xdr:row>{row}</xdr:row><xdr:rowOff>0</xdr:rowOff></xdr:{name}>";
        static string Anchor(int col, int row, int ec, int er, string body) => $"<xdr:twoCellAnchor>{Mark("from",col,row)}{Mark("to",ec,er)}{body}<xdr:clientData/></xdr:twoCellAnchor>";
        static string Shape(int id, string label, int column) => Anchor(column,0,column+2,2,
            $"<xdr:sp><xdr:nvSpPr><xdr:cNvPr id=\"{id}\" name=\"Shape {id}\"/><xdr:cNvSpPr/></xdr:nvSpPr><xdr:spPr><a:prstGeom prst=\"rect\"/></xdr:spPr><xdr:txBody><a:p><a:r><a:t>{label}</a:t></a:r></a:p></xdr:txBody></xdr:sp>");
        static string Link(int id, string start, string end, string head, string tail) => Anchor(2,1,4,1,
            $"<xdr:cxnSp><xdr:nvCxnSpPr><xdr:cNvPr id=\"{id}\" name=\"Connector {id}\"/><xdr:cNvCxnSpPr>{start}{end}</xdr:cNvCxnSpPr></xdr:nvCxnSpPr><xdr:spPr><a:prstGeom prst=\"line\"/><a:ln>{head}{tail}</a:ln></xdr:spPr></xdr:cxnSp>");
        const string From = "<a:stCxn id=\"1\" idx=\"0\"/>";
        const string To = "<a:endCxn id=\"2\" idx=\"0\"/>";
        const string Head = "<a:headEnd type=\"triangle\"/>";
        const string Tail = "<a:tailEnd type=\"triangle\"/>";
        static void WriteBook(TempRepo repo, string drawings, string? drawingRelation = null, string extra = "", bool cells = false, bool image = false)
        {
            using var zip = ZipFile.Open(repo.Path_("map.xlsx"), ZipArchiveMode.Create);
            void P(string name, string xml) { using var w = new StreamWriter(zip.CreateEntry(name).Open()); w.Write(xml); }
            P("_rels/.rels",Rel(R("book","officeDocument","xl/workbook.xml")));
            P("xl/workbook.xml",$"<workbook xmlns=\"{Main}\" xmlns:r=\"{Office}\"><sheets><sheet name=\"Flow\" sheetId=\"1\" r:id=\"s1\"/><sheet name=\"Other\" sheetId=\"2\" r:id=\"s2\"/></sheets></workbook>");
            P("xl/_rels/workbook.xml.rels",Rel(R("s1","worksheet","worksheets/sheet1.xml")+R("s2","worksheet","worksheets/sheet2.xml")));
            P("xl/worksheets/sheet1.xml",$"<worksheet xmlns=\"{Main}\" xmlns:r=\"{Office}\"><sheetData>{(cells ? "<row r=\"1\"><c r=\"A1\" t=\"inlineStr\"><is><t>Table</t></is></c></row>" : "")}</sheetData><drawing r:id=\"d1\"/></worksheet>");
            P("xl/worksheets/sheet2.xml",$"<worksheet xmlns=\"{Main}\"><sheetData/></worksheet>");
            P("xl/worksheets/_rels/sheet1.xml.rels",Rel(drawingRelation??R("d1","drawing","../drawings/drawing1.xml")));
            P("xl/drawings/drawing1.xml",$"<xdr:wsDr xmlns:xdr=\"{Xdr}\" xmlns:a=\"{A}\" xmlns:r=\"{Office}\">{drawings}</xdr:wsDr>");
            if(image)
            {
                using var media=zip.CreateEntry("xl/media/pixel.png").Open();
                var bytes=Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aK58AAAAASUVORK5CYII=");
                media.Write(bytes,0,bytes.Length);
            }
            if(extra.Length>0) P("xl/drawings/_rels/drawing1.xml.rels",Rel(extra));
        }
        [Fact]
        public async Task Diagram_only_sheet_reports_verified_direction_and_labels()
        {
            using var repo = new TempRepo();
            WriteBook(repo,Shape(1,"PLC",0)+Shape(2,"검사기",4)+Link(3,From,To,"",Tail));
            var result = await new ReadTool().Run(repo.Context(),new {path="map.xlsx"});
            Assert.False(result.IsError,result.Output);
            Assert.Contains("PLC",result.Output);
            Assert.Contains("검사기",result.Output);
            Assert.Contains("A1:C3",result.Output);
            Assert.Contains("verified: 1 -> 2",result.Output);
            Assert.DoesNotContain("map.xlsx is empty",result.Output);
        }
        [Theory]
        [InlineData(Head,"","verified: 2 -> 1")]
        [InlineData(Head,Tail,"verified: 1 <-> 2")]
        [InlineData("","","verified: 1 -- 2")]
        public async Task Arrow_markers_control_direction(string head,string tail,string expected)
        {
            using var repo = new TempRepo();
            WriteBook(repo,Shape(1,"PLC",0)+Shape(2,"INSPECT",4)+Link(3,From,To,head,tail));
            var result=await new ReadTool().Run(repo.Context(),new {path="map.xlsx",view="diagram"});
            Assert.Contains(expected,result.Output);
        }
        [Fact]
        public async Task Detached_and_duplicate_ids_never_become_verified_links()
        {
            using var repo = new TempRepo();
            WriteBook(repo,Shape(1,"A",0)+Shape(1,"B",4)+Link(3,From,To,"",Tail));
            var result=await new ReadTool().Run(repo.Context(),new {path="map.xlsx",view="diagram"});
            Assert.Contains("unresolved",result.Output);
            Assert.DoesNotContain("verified: 1 -> 2",result.Output);
        }
        [Fact]
        public async Task Explicitly_selected_sheet_does_not_leak_other_drawings()
        {
            using var repo = new TempRepo();
            WriteBook(repo,Shape(1,"PLC SECRET",0));
            var result=await new ReadTool().Run(repo.Context(),new {path="map.xlsx",sheet="Other",view="diagram"});
            Assert.DoesNotContain("PLC SECRET",result.Output);
        }
        [Fact]
        public async Task Mixed_table_keeps_both_evidence_and_table()
        {
            using var repo = new TempRepo();
            WriteBook(repo,Shape(1,"PLC",0),cells:true);
            var result=await new ReadTool().Run(repo.Context(),new {path="map.xlsx"});
            Assert.Contains("Table",result.Output);
            Assert.Contains("PLC",result.Output);
        }
        [Fact]
        public async Task External_drawing_is_reported_without_following_it()
        {
            using var repo = new TempRepo();
            WriteBook(repo,Shape(1,"PLC SECRET",0),R("d1","drawing","https://example.invalid/a"," TargetMode=\"External\""));
            var result=await new ReadTool().Run(repo.Context(),new {path="map.xlsx"});
            Assert.Contains("unavailable",result.Output);
            Assert.DoesNotContain("PLC SECRET",result.Output);
        }

        static string Picture => Anchor(0,4,5,9,"<xdr:pic><xdr:nvPicPr><xdr:cNvPr id=\"7\" name=\"Inspection screenshot\"/></xdr:nvPicPr><xdr:blipFill><a:blip r:embed=\"image1\"/></xdr:blipFill><xdr:spPr/></xdr:pic>");

        [Fact]
        public async Task Embedded_picture_is_inventory_and_bounded_data_only_when_requested()
        {
            using var repo = new TempRepo();
            WriteBook(repo,Picture,extra:R("image1","image","../media/pixel.png"),image:true);
            var read=new ReadTool();
            var basic=await read.Run(repo.Context(),new {path="map.xlsx"});
            Assert.Contains("Inspection screenshot",basic.Output);
            Assert.Contains("embedded image",basic.Output);
            Assert.Null(typeof(ToolResult).GetProperty("WorkbookPictures")?.GetValue(basic));
            var requested=await read.Run(repo.Context(),new {path="map.xlsx",view="diagram",include_images=true});
            var property=typeof(ToolResult).GetProperty("WorkbookPictures");
            Assert.NotNull(property);
            Assert.NotNull(property!.GetValue(requested));
            Assert.Contains("awaiting vision",requested.Output);
        }

        [Fact]
        public async Task Linked_external_image_is_never_read_or_sent()
        {
            using var repo = new TempRepo();
            WriteBook(repo,Picture,extra:R("image1","image","https://invalid.example/file.png"," TargetMode=\"External\""),image:true);
            var result=await new ReadTool().Run(repo.Context(),new {path="map.xlsx",view="diagram",include_images=true});
            Assert.Contains("image unavailable",result.Output);
            Assert.DoesNotContain("awaiting vision",result.Output);
        }

        [Fact]
        public async Task Detached_straight_line_with_unique_boundary_is_only_a_candidate()
        {
            using var repo = new TempRepo();
            WriteBook(repo,Shape(1,"PLC",0)+Shape(2,"INSPECT",4)+Link(3,"","","",Tail));
            var result=await new ReadTool().Run(repo.Context(),new {path="map.xlsx",view="diagram"});
            Assert.Contains("candidate (position only): 1 -> 2",result.Output);
            Assert.DoesNotContain("verified:",result.Output);
        }

        [Fact]
        public async Task Grouped_shapes_keep_explicit_connections_but_not_guessed_geometry()
        {
            using var repo = new TempRepo();
            string member = $"<xdr:sp><xdr:nvSpPr><xdr:cNvPr id=\"1\" name=\"Inside\"/></xdr:nvSpPr><xdr:spPr/><xdr:txBody><a:p><a:r><a:t>PLC INSIDE</a:t></a:r></a:p></xdr:txBody></xdr:sp>";
            var group=Anchor(0,0,2,2,"<xdr:grpSp><xdr:nvGrpSpPr><xdr:cNvPr id=\"9\" name=\"Group\"/></xdr:nvGrpSpPr><xdr:grpSpPr/>"+member+"</xdr:grpSp>");
            WriteBook(repo,group+Shape(2,"INSPECT",4)+Link(3,From,To,"",Tail));
            var result=await new ReadTool().Run(repo.Context(),new {path="map.xlsx",view="diagram"});
            Assert.Contains("PLC INSIDE",result.Output);
            Assert.Contains("verified: 1 -> 2",result.Output);
        }

        [Fact]
        public async Task Range_does_not_silently_expand_into_sheet_images()
        {
            using var repo = new TempRepo();
            WriteBook(repo,Picture,extra:R("image1","image","../media/pixel.png"),cells:true,image:true);
            var result=await new ReadTool().Run(repo.Context(),new {path="map.xlsx",sheet="Flow!A1:A2",view="diagram",include_images=true});
            Assert.Contains("select the whole sheet",result.Output);
            Assert.Null(typeof(ToolResult).GetProperty("WorkbookPictures")?.GetValue(result));
        }

        [Fact]
        public async Task Approved_workbook_vision_does_not_persist_the_image_and_preserves_uncertainty()
        {
            // The actual GDI+ decoder is Windows-specific; portable harness does
            // not claim this test or actual model vision acceptance.
            if (!System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows)) return;
            using var repo = new TempRepo();
            WriteBook(repo,Picture,extra:R("image1","image","../media/pixel.png"),image:true);
            var config=new NexaConfig();config.Llm.Vision=true;
            var approval=new FixedApproval(ApprovalAnswer.No); // not asked: the user attached the workbook
            var llm=new ScriptedLlm().ThenAnswer("{\"nodes\":[],\"edges\":[],\"visibleText\":[],\"uncertain\":[\"unreadable arrow\"]}").ThenAnswer("done");
            var context=repo.Context(config:config,prompt:approval);
            var agent=new CodingAgent(llm,StandardTools.Create(),context,new SystemPromptBuilder(repo.Root,config,ProjectScanner.BuildContext(repo.Root,context.Walker)));
            await agent.RunAsync("Describe @map.xlsx",new NullAgentObserver(),CancellationToken.None);
            Assert.Equal(2,llm.Requests.Count);
            Assert.Empty(approval.Requests);
            Assert.Single(llm.Requests[0].Messages.Last().Images!);
            Assert.Contains(agent.Session.History,m=>m.Content?.Contains("Visual observation (unverified") == true);
            Assert.DoesNotContain(agent.Session.History,m=>m.Images?.Count>0);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Workbook_image_bytes_decode_png_and_jpeg_without_a_temp_file(bool png)
        {
            using var bitmap = new System.Drawing.Bitmap(96, 72);
            using (var paint = System.Drawing.Graphics.FromImage(bitmap)) paint.Clear(System.Drawing.Color.White);
            using var bytes = new MemoryStream();
            bitmap.Save(bytes, png ? System.Drawing.Imaging.ImageFormat.Png : System.Drawing.Imaging.ImageFormat.Jpeg);
            var picture = NexaCoder.Core.Files.ImageFile.Read(bytes.ToArray(), "synthetic workbook picture", 96, out var size);
            Assert.Equal(96, picture.Width);
            Assert.Equal(72, picture.Height);
            Assert.Equal("96x72", size);
        }

        [Fact]
        public async Task Workbook_image_request_does_not_follow_a_redirect_to_another_endpoint()
        {
            var first = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            var second = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            first.Start(); second.Start();
            try
            {
                int port = ((System.Net.IPEndPoint)first.LocalEndpoint).Port;
                int targetPort = ((System.Net.IPEndPoint)second.LocalEndpoint).Port;
                var server = Task.Run(async () =>
                {
                    using var socket = await first.AcceptTcpClientAsync();
                    using var net = socket.GetStream();
                    net.ReadTimeout = (int)Patience.Long.TotalMilliseconds;
                    var head = new System.Text.StringBuilder();
                    while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                    {
                        int ch = net.ReadByte();
                        if (ch < 0 || head.Length > 32768) throw new InvalidDataException("Invalid synthetic request header.");
                        head.Append((char)ch);
                    }
                    var length = head.ToString().Split(new[] { "\r\n" }, StringSplitOptions.None)
                        .Single(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
                    int bytes = int.Parse(length.Substring(length.IndexOf(':') + 1).Trim(), System.Globalization.CultureInfo.InvariantCulture);
                    if (bytes < 1 || bytes > 200000) throw new InvalidDataException("Invalid synthetic body length.");
                    var payload = new byte[bytes];
                    for (int offset = 0; offset < bytes;)
                    {
                        int got = net.Read(payload, offset, bytes - offset);
                        if (got == 0) throw new EndOfStreamException();
                        offset += got;
                    }
                    Assert.Contains("data:image/png;base64,", System.Text.Encoding.UTF8.GetString(payload));
                    var response = System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 307 Temporary Redirect\r\nLocation: http://127.0.0.1:{targetPort}/target\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    await net.WriteAsync(response, 0, response.Length);
                    await net.FlushAsync();
                });
                using var client = new OpenAiChatClient(new LlmOptions { BaseUrl = $"http://127.0.0.1:{port}/v1", Model = "synthetic-vision", IdleTimeoutSeconds = (int)Patience.Long.TotalSeconds });
                var reader = new PictureReader(client, "synthetic-vision");
                var image = new ChatImage("synthetic", "image/png", 64, 64,
                    Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aK58AAAAASUVORK5CYII="));
                using var cancel = new CancellationTokenSource(Patience.Long);
                var error = await Assert.ThrowsAsync<LlmException>(() => reader.DescribeWorkbookAsync(image, "diagram", new AgentSession(), cancel.Token));
                await server;
                Assert.Equal(307, error.StatusCode);
                Assert.False(second.Pending());
            }
            finally { first.Stop(); second.Stop(); }
        }

        [Fact]
        public async Task Vision_json_disallows_edges_to_unknown_nodes()
        {
            var llm=new ScriptedLlm().ThenAnswer("{\"nodes\":[{\"id\":\"n1\",\"label\":\"PLC\"}],\"edges\":[{\"from\":\"n1\",\"to\":\"n9\",\"direction\":\"forward\"}],\"visibleText\":[],\"uncertain\":[]}");
            var reader = new PictureReader(llm,"vision");
            var image = new ChatImage("synthetic","image/png",64,64,new byte[]{1});
            await Assert.ThrowsAsync<LlmException>(()=>reader.DescribeWorkbookAsync(image,"read",new AgentSession(),CancellationToken.None));
        }

        [Fact]
        public async Task Vision_json_keeps_labels_direction_and_abstentions()
        {
            var json="{\"nodes\":[{\"id\":\"n1\",\"label\":\"PLC\"},{\"id\":\"n2\",\"label\":\"검사\"}],\"edges\":[{\"from\":\"n1\",\"to\":\"n2\",\"direction\":\"forward\"}],\"visibleText\":[],\"uncertain\":[\"NG label unclear\"]}";
            var llm=new ScriptedLlm().ThenAnswer(new string((char)96,3)+"json\n"+json+"\n"+new string((char)96,3));
            var reader=new PictureReader(llm,"vision");
            var result=await reader.DescribeWorkbookAsync(new ChatImage("synthetic","image/png",64,64,new byte[]{1}),"read",new AgentSession(),CancellationToken.None);
            Assert.StartsWith("{",result);
            Assert.Contains("NG label unclear",result);
            Assert.Contains("forward",result);
        }

        [Fact]
        public async Task Diagram_with_duplicate_external_relationship_does_not_choose_the_internal_one()
        {
            using var repo = new TempRepo();
            WriteBook(repo,Shape(1,"PLC SECRET",0),R("d1","drawing","../drawings/drawing1.xml")+R("d1","drawing","https://invalid.example/drawing.xml"," TargetMode=\"External\""));
            var result=await new ReadTool().Run(repo.Context(),new {path="map.xlsx"});
            Assert.Contains("unavailable",result.Output);
            Assert.DoesNotContain("PLC SECRET",result.Output);
        }

        [Fact]
        public async Task A_model_without_vision_gets_native_graph_but_no_embedded_image_bytes()
        {
            using var repo = new TempRepo();
            WriteBook(repo,Shape(1,"PLC",0)+Picture,extra:R("image1","image","../media/pixel.png"),image:true);
            var config=new NexaConfig();config.Llm.Vision=false;
            var llm=new ScriptedLlm().ThenAnswer("done");
            var context=repo.Context(config:config);
            var agent=new CodingAgent(llm,StandardTools.Create(),context,new SystemPromptBuilder(repo.Root,config,ProjectScanner.BuildContext(repo.Root,context.Walker)));
            var before=File.ReadAllBytes(repo.Path_("map.xlsx"));
            await agent.RunAsync("Describe @map.xlsx",new NullAgentObserver(),CancellationToken.None);
            Assert.Single(llm.Requests);
            Assert.Contains(agent.Session.History,m=>m.Content?.Contains("PLC") == true);
            Assert.Contains(agent.Session.History,m=>m.Content?.Contains("no usable configured vision endpoint") == true);
            Assert.DoesNotContain(llm.Requests.SelectMany(r=>r.Messages),m=>m.Images?.Count>0);
            Assert.Equal(before,File.ReadAllBytes(repo.Path_("map.xlsx")));
        }

        [Theory]
        [InlineData("http://other:9000/v1", true)]
        [InlineData(null, false)] // on the server that has the conversation
        public async Task Pictures_that_the_model_picks_go_to_another_server_only_after_a_yes(string? server, bool asks)
        {
            using var repo = new TempRepo();
            WriteBook(repo,Picture,extra:R("image1","image","../media/pixel.png"),image:true);
            var config=new NexaConfig { AutoApprove=true };
            config.Llm.Vision=false;
            config.Llm.VisionModel=new System.Text.Json.Nodes.JsonObject { ["model"]="eyes" };
            if (server is not null) config.Llm.VisionModel["baseUrl"]=server;
            var approval=new FixedApproval(ApprovalAnswer.No);
            var llm=new ScriptedLlm().ThenCall("read",new {path="map.xlsx",view="diagram",include_images=true}).ThenAnswer("done");
            var eyes=new ScriptedLlm().ThenAnswer("{\"nodes\":[],\"edges\":[],\"visibleText\":[\"PUMP 3\"],\"uncertain\":[]}");
            var context=repo.Context(config:config,prompt:approval);
            var agent=new CodingAgent(llm,StandardTools.Create(),context,new SystemPromptBuilder(repo.Root,config,ProjectScanner.BuildContext(repo.Root,context.Walker)))
            {
                Pictures=new PictureReader(eyes,"eyes"),
            };
            await agent.RunAsync("Read and explain the workbook.",new NullAgentObserver(),CancellationToken.None);
            Assert.Equal(asks,approval.Requests.Any(r=>r.Action=="workbook_vision" && r.Scope==server));
            Assert.Equal(asks ? 0 : 1,eyes.Requests.Count);
            Assert.Contains(agent.Session.History,m=>m.Content?.Contains(asks ? "vision permission denied" : "PUMP 3") == true);
            Assert.DoesNotContain(llm.Requests.SelectMany(r=>r.Messages),m=>m.Images?.Count>0);
        }

        [Fact]
        public async Task Drawings_leave_room_for_the_table_when_the_context_is_small()
        {
            using var repo = new TempRepo();
            WriteBook(repo,string.Concat(Enumerable.Range(1,80).Select(i=>Shape(i,"STATION NUMBER "+i,i*3))),cells:true);
            var config=new NexaConfig { Llm=new LlmOptions { ContextWindow=8192 } };
            var both=(await new ReadTool().Run(repo.Context(config:config),new {path="map.xlsx"})).Output;
            Assert.Contains("Drawing evidence limited",both);
            Assert.Contains("Cell data:",both);
            Assert.InRange(both.IndexOf("Cell data:",System.StringComparison.Ordinal),500,3500);
            var alone=(await new ReadTool().Run(repo.Context(config:config),new {path="map.xlsx",view="diagram"})).Output;
            Assert.InRange(alone.Length,both.Length*3/2,9000);
        }
    }
}
