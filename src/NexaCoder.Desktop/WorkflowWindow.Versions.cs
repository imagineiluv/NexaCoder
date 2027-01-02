using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NexaCoder.Core.Files;
using NexaCoder.Core.Llm;
using NexaCoder.Core.Mcp;
using NexaCoder.Desktop.Services;

namespace NexaCoder.Desktop
{
    internal sealed partial class WorkflowWindow
    {
        public Func<McpServerConnection?>? CompareServer { get; set; }

        async Task<string> GitVersion(string args)
        {
            var dir=Path.GetDirectoryName(Path.GetFullPath(path))!;
            var git=(Environment.GetEnvironmentVariable("PATH")??"").Split(';')
                .Where(p=>p.Length>=3 && p[1]==':' && p[2]=='\\').Select(p=>Path.Combine(p,"git.exe")).FirstOrDefault(File.Exists)
                ?? throw new IOException("Install Git for Windows.");
            var start=new ProcessStartInfo(git,"--no-pager --literal-pathspecs "+args)
            {
                UseShellExecute=false, CreateNoWindow=true, WorkingDirectory=dir,
                RedirectStandardOutput=true, RedirectStandardError=true,
                StandardOutputEncoding=new UTF8Encoding(false,true)
            };
            start.EnvironmentVariables["GIT_TERMINAL_PROMPT"]="0";
            start.EnvironmentVariables["GIT_NO_LAZY_FETCH"]="1";
            using var proc=Process.Start(start) ?? throw new IOException("Cannot start Git.");
            var read=proc.StandardOutput.ReadToEndAsync();
            var error=proc.StandardError.ReadToEndAsync();
            if (!await Task.Run(()=>proc.WaitForExit(8000)))
            {
                proc.Kill();
                throw new IOException("Git timed out.");
            }
            if (proc.ExitCode!=0) throw new IOException((await error).Trim());
            return await read;
        }

        async Task<string> ReadBlob(string sha)
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(sha,@"\A[0-9a-f]{40}([0-9a-f]{24})?\z"))
                throw new InvalidDataException("Select a Git revision.");
            string name="\""+sha+":./"+Path.GetFileName(path)+"\"";
            if (!long.TryParse(await GitVersion("cat-file -s "+name),out var length) || length>524288)
                throw new InvalidDataException("Select a Git blob up to 512 KiB.");
            return (await GitVersion("cat-file blob "+name)).TrimStart('\uFEFF');
        }

        void CompareVersions()
        {
            if (running || editor.Text!=initial) throw new InvalidOperationException("Apply node edits before comparing.");
            var server=CompareServer?.Invoke() ?? throw new InvalidOperationException("Enable tb_workflow_compare on local TestBench.");
            var source=graph;
            var panel=new DockPanel {Margin=new Thickness(12)};
            var dialog=new Window {Owner=this,Title="Versions • "+Path.GetFileName(path),Content=panel,
                Width=1080,Height=700,WindowStartupLocation=WindowStartupLocation.CenterOwner};
            var tools=new WrapPanel();
            var info=new TextBox {IsReadOnly=true,TextWrapping=TextWrapping.Wrap,Height=88,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
            var changes=new ListBox {Height=170,SelectionMode=SelectionMode.Multiple};
            var panes=new System.Windows.Controls.Primitives.UniformGrid {Columns=2};
            TextBox Pane()
            {
                var pane=new TextBox {IsReadOnly=true,FontFamily=new FontFamily("Consolas"),Margin=new Thickness(3),
                    HorizontalScrollBarVisibility=ScrollBarVisibility.Auto,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
                panes.Children.Add(pane);
                return pane;
            }
            var left=Pane();var right=Pane();
            foreach (var el in new FrameworkElement[]{tools,info,changes}) { DockPanel.SetDock(el,Dock.Top); panel.Children.Add(el); }
            var host=new Grid();
            host.Children.Add(panes);
            panel.Children.Add(host);
            var choices=new List<Func<Task<string>>> {()=>Task.FromResult(saved),()=>Task.FromResult(source.Text)};
            var a=new ComboBox {Width=180}; var b=new ComboBox {Width=180};
            void Choice(string title,Func<Task<string>> get)
            {
                choices.Add(get); a.Items.Add(title); b.Items.Add(title);
            }
            foreach (var box in new[]{a,b}) { box.Items.Add("저장본"); box.Items.Add("현재 편집본"); tools.Children.Add(box); }
            a.SelectedIndex=0;b.SelectedIndex=1;
            var hide=new CheckBox {Content="좌표 숨기기",Foreground=Brushes.SteelBlue,VerticalAlignment=VerticalAlignment.Center};
            tools.Children.Add(hide);
            string baseline="",current="";
            JsonArray? delta=null;
            bool compatible=false;
            WorkflowGraph? reviewed=null;
            using var cancel=new CancellationTokenSource();
            dialog.Closed+=(_,__)=>cancel.Cancel();
            bool Active()=>dialog.IsVisible && source==graph && !running && CompareServer?.Invoke()==server;
            static string Pretty(string json)=>JsonNode.Parse(json)!.ToJsonString(new JsonSerializerOptions {
                WriteIndented=true,Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            async Task<JsonObject> Call(JsonArray? selected,string? candidateText=null)
            {
                if (!Active()) throw new InvalidOperationException("Reconnect and compare again.");
                var args=new JsonObject {["baseline"]=candidateText==null?baseline:current,["current"]=candidateText??current};
                if (selected!=null) args["restore"]=selected;
                var response=await server.CallAsync("tb_workflow_compare",args,cancel.Token);
                if (response.IsError) throw new IOException(response.Text);
                var data=JsonNode.Parse(response.Text)!.AsObject();
                if (!Active() || (bool?)data["saved"]!=false || (bool?)data["executed"]!=false)
                    throw new InvalidDataException("Invalid comparison response.");
                return data;
            }
            Button ActionButton(string caption,Func<Task> action)
            {
                var button=new Button {Content=caption,Margin=new Thickness(3),Padding=new Thickness(7,4,7,4)};
                tools.Children.Add(button);
                button.Click+=async (_,__)=>
                {
                    host.IsEnabled=tools.IsEnabled=changes.IsEnabled=false;
                    try { await action(); }
                    catch(Exception ex) { info.Text=ex.Message; }
                    finally { host.IsEnabled=tools.IsEnabled=changes.IsEnabled=true; }
                };
                return button;
            }
            ActionButton("파일 열기",()=>{
                var file=new Microsoft.Win32.OpenFileDialog {Filter="JSON|*.json|All|*.*"};
                if (file.ShowDialog(dialog)==true)
                {
                    if (new FileInfo(file.FileName).Length>524288) throw new IOException("Select a file up to 512 KiB.");
                    string json=TextFile.Decode(File.ReadAllBytes(file.FileName)).Text;
                    Choice(Path.GetFileName(file.FileName),()=>Task.FromResult(json)); a.SelectedIndex=a.Items.Count-1;
                }
                return Task.CompletedTask;
            });
            ActionButton("Git 이력",async ()=>{
                string log=await GitVersion("log -50 --no-show-signature --format=%H%x09%cs%x09%s -- \""+Path.GetFileName(path)+"\"");
                foreach (var row in log.Split(new[]{'\r','\n'},StringSplitOptions.RemoveEmptyEntries))
                {
                    var parts=row.Split('\t');
                    var sha=parts[0];
                    Choice(sha.Substring(0,8)+" "+string.Join(" ",parts.Skip(1)),()=>ReadBlob(sha));
                }
                info.Text="Git • "+(GitInfo.Branch(Path.GetDirectoryName(path)!)??"")+" • "+(choices.Count-2)+" versions";
            });
            var view=new ComboBox {ItemsSource=new[]{"JSON","그래프 좌우 비교","그래프 겹쳐 보기"},SelectedIndex=1,Width=195};
            var graphs=new List<VersionGraph>();
            void RenderGraphs()
            {
                graphs.Clear();
                host.Children.Clear();
                if (view.SelectedIndex==0 || delta==null) { host.Children.Add(panes);return; }
                try
                {
                    void SelectPath(string prefix)
                    {
                        var matches=changes.Items.Cast<ListBoxItem>().Where(row=>{
                            var path=(string)delta[(int)row.Tag]!["path"]!;
                            return path==prefix || path.StartsWith(prefix+"/",StringComparison.Ordinal) ||
                                prefix.StartsWith(path+"/",StringComparison.Ordinal);
                        }).ToList();
                        if (matches.Count==0) return;
                        changes.UnselectAll();
                        foreach (var item in matches) item.IsSelected=true;
                        changes.ScrollIntoView(matches[0]);
                    }
                    var grid=new System.Windows.Controls.Primitives.UniformGrid {Columns=view.SelectedIndex==1?2:1};
                    foreach (var side in view.SelectedIndex==1?new[]{0,1}:new[]{2})
                    {
                        var diagram=new VersionGraph(reviewed==null?baseline:current,reviewed?.Text??current,
                            side,hide.IsChecked==true,delta,SelectPath,reviewed!=null);
                        graphs.Add(diagram);grid.Children.Add(diagram);
                    }
                    host.Children.Add(grid);
                }
                catch(Exception ex) { info.Text=ex.Message;host.Children.Add(panes); }
            }
            var summaries=new ComboBox { Width=340,Visibility=Visibility.Collapsed,ToolTip="AI 요약을 선택하면 근거 위치로 이동합니다." };
            tools.Children.Add(summaries);
            void ClearSummary()
            {
                summaries.Items.Clear();
                summaries.Visibility=Visibility.Collapsed;
            }
            summaries.SelectionChanged+=(_,__)=>{
                if (summaries.SelectedItem is not ComboBoxItem choice || choice.Tag is not ListBoxItem row) return;
                changes.ScrollIntoView(row);
                row.Focus();
                if (view.SelectedIndex==0) view.SelectedIndex=1;
                foreach (var diagram in graphs) diagram.FocusChange((string)row.ToolTip);
                info.Text=choice.Content+"\n근거  ·  "+row.Content+"\n"+row.ToolTip;
            };
            void ListChanges()
            {
                ClearSummary();
                changes.Items.Clear();
                if (delta==null) return;
                foreach (var entry in delta)
                {
                    if (hide.IsChecked==true && (string?)entry!["category"]=="layout") continue;
                    string pointer=(string)entry!["path"]!;
                    string caption=$"{entry["kind"]}   •   {entry["category"]}   {pointer}";
                    if ((string?)entry["category"]=="step" && int.TryParse(pointer.Split('/').Last(),out int index))
                        caption=$"Δ  {entry["element"]}   •   #{index+1} 단계 변경";
                    else if ((string?)entry["category"]=="ordered-array" && pointer.EndsWith("/steps",StringComparison.Ordinal))
                        caption=$"↕  {entry["element"]}   •   단계 묶음 복원 (순서 또는 식별 정보 확인 필요)";
                    changes.Items.Add(new ListBoxItem {Tag=(int)entry["index"]!,Content=caption,ToolTip=pointer});
                }
            }
            ActionButton("비교",async ()=>{
                delta=null; reviewed=null; ClearSummary();changes.Items.Clear(); RenderGraphs();
                baseline=await choices[a.SelectedIndex]();
                current=await choices[b.SelectedIndex]();
                left.Text=Pretty(baseline);right.Text=Pretty(current);
                var data=await Call(null);
                delta=data["changes"]!.AsArray();
                compatible=(bool)data["compatible"]!;
                ListChanges(); RenderGraphs();
                info.Text=$"{delta.Count} changes • "+(compatible?"":"Schema mismatch • restore blocked\n")+
                    ((bool)data["all"]!?"전체 관련 시험 확인":data["affected"]!.ToJsonString())+"\n"+(string?)data["limits"];
            });
            JsonArray? originalChanges=null;
            int[] previousSelection=Array.Empty<int>();
            string previousInfo="";
            var normalTools=tools.Children.Cast<UIElement>().Where(control=>control!=hide && control!=summaries).ToList();
            var reviewTools=new List<UIElement>();
            async Task Preview(bool full)
            {
                if (delta==null || !compatible || b.SelectedIndex!=1) throw new InvalidOperationException("Compare against the current draft on the right first.");
                var indices=full?Enumerable.Range(0,delta.Count):changes.SelectedItems.Cast<ListBoxItem>().Select(row=>(int)row.Tag);
                var selection=new JsonArray();
                foreach (int i in indices) selection.Add(i);
                if (selection.Count==0) throw new InvalidOperationException("Select changes to restore.");
                var result=await Call(selection);
                if (!JsonNode.DeepEquals(delta,result["changes"])) throw new InvalidDataException("Comparison changed. Retry.");
                var candidate=new WorkflowGraph((string)result["candidate"]!,source.Scenario);
                if (candidate.Errors.Count!=0 || candidate.Sequence!=source.Sequence ||
                    !candidate.Scenarios.SequenceEqual(source.Scenarios) || !candidate.Modes.SequenceEqual(source.Modes))
                    throw new InvalidOperationException("Check structure, scenario list and modes before applying.");
                var actual=await Call(null,candidate.Text);
                if ((bool?)actual["compatible"]!=true || actual["changes"] is not JsonArray restored || restored.Count==0)
                    throw new InvalidDataException("복원 후보의 변경 내용을 확인할 수 없습니다.");
                if (source.Text!=current) throw new InvalidOperationException("편집본이 변경되었습니다. 다시 비교하세요.");
                previousSelection=changes.SelectedItems.Cast<ListBoxItem>().Select(row=>(int)row.Tag).ToArray();
                previousInfo=info.Text;
                originalChanges=delta;
                left.Text=Pretty(current);right.Text=Pretty(candidate.Text);
                info.Text=$"{(full?"전체":"선택")} 복원 미리보기 • {selection.Count} / {delta.Count} • 현재 편집본 → 복원 후보\n적용 시 선택한 변경이 교체됩니다. 파일 저장과 Git 변경은 수행하지 않습니다.";
                reviewed=candidate;
                delta=restored;
                SetReviewMode(true);
                ListChanges(); RenderGraphs();
            }
            normalTools.Add(ActionButton("선택 복원 미리보기",()=>Preview(false)));
            normalTools.Add(ActionButton("전체 복원 미리보기",()=>Preview(true)));
            var apply=ActionButton("초안에 적용",()=>{
                if (!Active() || reviewed==null || source.Text!=current || editor.Text!=initial) throw new InvalidOperationException("Review a restore candidate first.");
                undo.Push(source.Text);redo.Clear();
                graph=reviewed;
                breakpoints.Clear();conditions.Clear();dataPoints.Clear();
                dialog.Close();Draw();
                return Task.CompletedTask;
            });
            var back=ActionButton("비교로 돌아가기",()=>{
                reviewed=null;
                delta=originalChanges;
                originalChanges=null;
                left.Text=Pretty(baseline);right.Text=Pretty(current);
                info.Text=previousInfo;
                SetReviewMode(false);
                ListChanges();RenderGraphs();
                foreach (var row in changes.Items.Cast<ListBoxItem>())
                    row.IsSelected=previousSelection.Contains((int)row.Tag);
                return Task.CompletedTask;
            });
            reviewTools.Add(apply);
            reviewTools.Add(back);
            void SetReviewMode(bool active)
            {
                foreach (var control in normalTools) control.Visibility=active?Visibility.Collapsed:Visibility.Visible;
                foreach (var control in reviewTools) control.Visibility=active?Visibility.Visible:Visibility.Collapsed;
            }
            SetReviewMode(false);
            ActionButton("AI 변경 요약",async ()=>{
                if (delta==null || changes.Items.Count==0) throw new InvalidOperationException("먼저 버전을 비교하세요.");
                var options=Model?.Invoke()??throw new InvalidOperationException("먼저 AI 모델을 설정하세요.");
                var rows=changes.Items.Cast<ListBoxItem>().ToDictionary(r=>(int)r.Tag);
                var request=new VersionSummary(reviewed==null?baseline:current,reviewed?.Text??current,delta,rows.Keys);
                var body=new DockPanel {Margin=new Thickness(12)};
                var consent=new Window {Owner=dialog,Content=body,Title="AI 변경 요약 전송 확인",Width=680,Height=510,
                    WindowStartupLocation=WindowStartupLocation.CenterOwner};
                var send=new Button {Content="표시된 변경 정보 전송",Padding=new Thickness(10,6,10,6)};
                send.Click+=(_,__)=>consent.DialogResult=true;
                var notice=new TextBlock {Text=$"{options.Model}  ·  {options.BaseUrl}\n경로에 포함된 장비명과 식별자를 확인하세요. AI 제안은 검증 결과가 아닙니다.",
                    Margin=new Thickness(5),TextWrapping=TextWrapping.Wrap};
                DockPanel.SetDock(send,Dock.Bottom);body.Children.Add(send);
                DockPanel.SetDock(notice,Dock.Top);body.Children.Add(notice);
                body.Children.Add(new TextBox {Text=request.Preview,IsReadOnly=true,TextWrapping=TextWrapping.Wrap,
                    VerticalScrollBarVisibility=ScrollBarVisibility.Auto});
                if (consent.ShowDialog()!=true || !Active()) return;
                ClearSummary();
                info.Text="AI 변경 요약 중…";
                using var client=new OpenAiChatClient(options,null,true);
                var results=await request.ReviewAsync(client,cancel.Token);
                if (!Active()) return;
                foreach(var item in results)
                {
                    var row=rows[item.Index];
                    summaries.Items.Add(new ComboBoxItem { Content=item.Summary,Tag=row,ToolTip=row.Content });
                }
                summaries.Visibility=Visibility.Visible;
                summaries.SelectedIndex=0;
            });
            tools.Children.Add(view);
            view.SelectionChanged+=(_,__)=>RenderGraphs();
            changes.SelectionChanged+=(_,e)=>{
                if (e.AddedItems.Count==0 || delta==null) return;
                var path=(string)delta[(int)((ListBoxItem)e.AddedItems[0]).Tag]!["path"]!;
                foreach (var diagram in graphs) diagram.FocusChange(path);
            };
            hide.Click+=(_,__)=>{ ListChanges();RenderGraphs(); };
            foreach (var box in new[]{a,b}) box.SelectionChanged+=(_,__)=>{
                reviewed=null;delta=null;ClearSummary();changes.Items.Clear();left.Clear();right.Clear();info.Clear();RenderGraphs();
            };
            info.Text="좌우 버전을 선택하고 비교하세요. 비교할 문서는 로컬 TestBench MCP에 전송됩니다.";
            dialog.ShowDialog();
        }
    }
}
