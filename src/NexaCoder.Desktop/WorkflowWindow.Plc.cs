using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using NexaCoder.Core.Mcp;
using NexaCoder.Core.Llm;

namespace NexaCoder.Desktop
{
    internal sealed partial class WorkflowWindow
    {
        public Func<McpServerConnection?>? PlcServer { get; set; }

        void DebugPlc()
        {
            if (editor.Text!=initial || graph.Text!=saved) throw new InvalidOperationException("Apply edits and save before debugging.");
            var server=PlcServer?.Invoke() ?? throw new InvalidOperationException("Connect one permitted local NexaEmulator.Console MCP server.");
            var debug=new PlcDebugger(server,path,saved,tracker.RecordedHash(path));
            var panel=new DockPanel { Margin=new Thickness(12) };
            var dialog=new Window { Owner=this,Title="Isolated PLC debugger",Width=Math.Min(1280,SystemParameters.WorkArea.Width),Height=Math.Min(880,SystemParameters.WorkArea.Height),Content=panel,
                WindowStartupLocation=WindowStartupLocation.CenterOwner };
            var heading=new TextBlock { Text="Manual run • no listeners or automatic triggers • 5 minute limit\n"+
                server.Name+" • "+server.Options.Command+" • "+string.Join(" ",server.Options.Args),TextWrapping=TextWrapping.Wrap };
            var device=new TextBox { ToolTip="Device name. Leave empty for a single device.",Margin=new Thickness(4) };
            var bar=new WrapPanel();
            var frames=new WrapPanel();
            var points=new TextBox { AcceptsReturn=true,Height=76,VerticalScrollBarVisibility=ScrollBarVisibility.Auto };
            var watches=new TextBox {Margin=new Thickness(4),ToolTip="Set before starting. Comma-separated Block.Item names."};
            var output=new TextBox { IsReadOnly=true,TextWrapping=TextWrapping.Wrap,VerticalScrollBarVisibility=ScrollBarVisibility.Auto };
            var watchRow=new DockPanel();
            var known=new ComboBox {Width=250,Margin=new Thickness(3),ItemsSource=PlcDebugger.WatchChoices(graph.Nodes.Select(n=>n.Json)),
                ToolTip="워크플로우에 직접 지정된 블록과 항목",IsTextSearchEnabled=true};
            var addWatch=new Button {Content="감시 추가",Padding=new Thickness(8,3,8,3),IsEnabled=false};
            string[] WatchList()=>watches.Text.Split(new[]{',','\r','\n'},StringSplitOptions.RemoveEmptyEntries)
                .Select(x=>x.Trim()).Where(x=>x.Length>0).ToArray();
            void RefreshWatch()=>addWatch.IsEnabled=known.SelectedItem is string key && WatchList().Length<16 &&
                !WatchList().Contains(key,StringComparer.OrdinalIgnoreCase);
            known.SelectionChanged+=(_,__)=>RefreshWatch();
            watches.TextChanged+=(_,__)=>RefreshWatch();
            addWatch.Click+=(_,__)=>watches.Text=string.Join(", ",WatchList().Concat(new[]{(string)known.SelectedItem}));
            watchRow.Children.Add(known);
            watchRow.Children.Add(addWatch);
            watchRow.Children.Add(watches);
            foreach (var element in new FrameworkElement[]{heading,new TextBlock{Text="Device"},device,bar,
                new TextBlock{Text="Breakpoints • workflowId/nodeId  or  workflowId/nodeId if $name == value  or  workflowId/nodeId if Block.Item != value"},points,frames,new TextBlock{Text="일시정지 시 감시할 PLC 태그  ·  최대 16개  ·  추가 항목은 Block.Item 형식으로 입력"},watchRow})
            {
                DockPanel.SetDock(element,Dock.Top);
                panel.Children.Add(element);
            }
            var trail = new StackPanel { Orientation=Orientation.Horizontal };
            var history = new ScrollViewer { Content=trail, HorizontalScrollBarVisibility=ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility=ScrollBarVisibility.Disabled, ToolTip="Node entry order • last 64 visits" };
            DockPanel.SetDock(history,Dock.Top);
            panel.Children.Add(history);
            var map = new Canvas { Width=228+12*graph.Edges.Count, Height=72*graph.Nodes.Count+20 };
            var viewport = new ScrollViewer { Content=map, HorizontalScrollBarVisibility=ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility=ScrollBarVisibility.Auto, Width=430 };
            panel.SizeChanged+=(_,__)=>viewport.Width=Math.Max(160,Math.Min(430,panel.ActualWidth-650));
            DockPanel.SetDock(viewport,Dock.Left);
            panel.Children.Add(viewport);
            var details=new Grid();
            details.RowDefinitions.Add(new RowDefinition {Height=new GridLength(3,GridUnitType.Star)});
            details.RowDefinitions.Add(new RowDefinition {Height=new GridLength(2,GridUnitType.Star)});
            var watchesPanel=new DockPanel();
            var filters=new DockPanel();
            var search=new TextBox {Margin=new Thickness(4),ToolTip="변수명, 태그명 또는 범위 검색"};
            var changed=new CheckBox {Foreground=dialog.Foreground,Content="변경만",VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(4)};
            filters.Children.Add(new TextBlock {Text="감시 검색",VerticalAlignment=VerticalAlignment.Center});
            filters.Children.Add(changed);
            filters.Children.Add(search);
            DockPanel.SetDock(filters,Dock.Top);
            watchesPanel.Children.Add(filters);
            var values=new DataGrid {IsReadOnly=true,AutoGenerateColumns=false,CanUserAddRows=false,SelectionMode=DataGridSelectionMode.Single,
                ToolTip="일시정지 응답 기준 · 행을 두 번 클릭하면 모의 값 변경 대상으로 선택합니다."};
            foreach (var field in new[]{("상태","Marker"),("변수 / 태그","Key"),("현재값","Value"),("이전값","Previous"),("범위","Scope"),("수신 시각","Time")})
                values.Columns.Add(new DataGridTextColumn {Header=field.Item1,Binding=new System.Windows.Data.Binding(field.Item2),MaxWidth=240});
            var emphasis=new DataTrigger {Binding=new System.Windows.Data.Binding("Changed"),Value=true};
            emphasis.Setters.Add(new Setter(Control.FontWeightProperty,FontWeights.Bold));
            emphasis.Setters.Add(new Setter(Control.BorderBrushProperty,Brushes.DarkOrange));
            emphasis.Setters.Add(new Setter(Control.BorderThicknessProperty,new Thickness(4,0,0,0)));
            values.RowStyle=new Style(typeof(DataGridRow),values.TryFindResource(typeof(DataGridRow)) as Style);
            values.RowStyle.Triggers.Add(emphasis);
            void RefreshValues()
            {
                string q=search.Text.Trim();
                values.ItemsSource=debug.Observations.Where(v=>(changed.IsChecked!=true || v.Changed) &&
                    (v.Key.IndexOf(q,StringComparison.OrdinalIgnoreCase)>=0 || v.Scope.IndexOf(q,StringComparison.OrdinalIgnoreCase)>=0))
                    .OrderByDescending(v=>v.Changed).ToArray();
            }
            search.TextChanged+=(_,__)=>RefreshValues();
            changed.Click+=(_,__)=>RefreshValues();
            watchesPanel.Children.Add(values);
            details.Children.Add(watchesPanel);
            Grid.SetRow(output,1);
            details.Children.Add(output);
            panel.Children.Add(details);
            int rendered = -1;
            string lastState = "";
            var timer=new DispatcherTimer {Interval=TimeSpan.FromMilliseconds(180)};
            bool busy=false,closing=false,stopPending=false;
            var keys=new Dictionary<(Key,ModifierKeys),Action>();
            void Bind(string label,Key key,ModifierKeys modifier,Action action)
            {
                Add(bar,label,action);
                keys.Add((key,modifier),action);
            }
            var destination=new ComboBox {IsEditable=true,IsTextSearchEnabled=false,Width=175,Margin=new Thickness(3),ToolTip="Select destination or right-click a graph node"};
            bool restarting=false;
            var nodes = new Dictionary<string,Button>();
            var wires = new List<(string From,string Port,System.Windows.Shapes.Polyline Line)>();
            var rootNodes=graph.Nodes.Select(n=>(n.Id,n.Caption)).ToArray();
            var rootEdges=graph.Edges.Select(e=>(e.From,e.To,Port:(string?)System.Text.Json.Nodes.JsonNode.Parse(e.Json)?["from"]?["portId"] ?? "out",e.Caption)).ToArray();
            var visibleNodes=rootNodes;
            string visibleWorkflow=debug.Root;
            int? displayedRun=null;
            void BuildMap()
            {
                displayedRun=debug.ChildRun;
                visibleWorkflow=displayedRun.HasValue ? debug.DisplayWorkflow : debug.Root;
                visibleNodes=displayedRun.HasValue ? debug.ChildNodes : rootNodes;
                var visibleEdges=displayedRun.HasValue ? debug.ChildEdges : rootEdges;
                map.Children.Clear();
                nodes.Clear();
                destination.ItemsSource=visibleNodes.Select(n=>visibleWorkflow+"/"+n.Id).ToArray();
                wires.Clear();
                map.Width=228+12*visibleEdges.Length;
                map.Height=72*visibleNodes.Length+20;
                viewport.ScrollToHome();
                int row=0;
                foreach (var node in visibleNodes)
                {
                    string id=visibleWorkflow+"/"+node.Id;
                    var tile=new Button {Width=194,Height=54,Foreground=Brushes.Black,ToolTip=id+" • Toggle breakpoint"};
                    tile.Click+=(_,__)=>Toggle(id);
                    tile.ToolTip=id+" • Click to toggle breakpoint • Right-click to select destination";
                    tile.PreviewMouseRightButtonDown+=(_,e)=>{destination.Text=id; e.Handled=true;};
                    Canvas.SetLeft(tile,5);
                    Canvas.SetTop(tile,10+72*row++);
                    map.Children.Add(tile);
                    nodes.Add(node.Id,tile);
                }
                foreach (var edge in visibleEdges)
                {
                    if (!nodes.TryGetValue(edge.From,out var from) || !nodes.TryGetValue(edge.To,out var to)) continue;
                    string port=edge.Port;
                    double x=216+12*wires.Count, a=Canvas.GetTop(from)+16, b=Canvas.GetTop(to)+38;
                    var line=new System.Windows.Shapes.Polyline { ToolTip=edge.Caption,
                        Points=new PointCollection {new(199,a),new(x,a),new(x,b),new(199,b),new(206,b-5),new(199,b),new(206,b+5)} };
                    wires.Add((edge.From,port,line));
                    map.Children.Add(line);
                }
            }

            var edit=new WrapPanel {IsEnabled=false};
            var target=new ComboBox {Width=240,Margin=new Thickness(3),IsTextSearchEnabled=true,
                ToolTip="일시정지 시 확인된 변수 또는 감시 태그와 현재 값"};
            values.MouseDoubleClick+=(_,e)=>{
                if (!busy && debug.State=="paused" && values.SelectedItem is PlcDebugger.Observation row &&
                    ItemsControl.ContainerFromElement(values,e.OriginalSource as DependencyObject) is DataGridRow)
                    target.SelectedItem=debug.Signals.FirstOrDefault(s=>s.Key==row.Key);
            };
            var replacement=new TextBox {Width=100,MaxLength=256,Margin=new Thickness(3)};
            string PointId(string line)=>line.Split(new[]{" if "},2,StringSplitOptions.None)[0].Trim();
            void PaintMap()
            {
                if (displayedRun!=debug.ChildRun) BuildMap();
                var marked=new HashSet<string>(points.Text.Split(new[]{(char)10,(char)13},StringSplitOptions.RemoveEmptyEntries).Select(PointId));
                foreach (var node in visibleNodes)
                {
                    var tile=nodes[node.Id];
                    string id=visibleWorkflow+"/"+node.Id;
                    int visit=debug.Visit(node.Id);
                    bool current=(debug.CurrentDepth==0 || displayedRun.HasValue) && debug.Current==id;
                    tile.Content=(marked.Contains(id)?"● ":"")+(visit>0?$"#{visit} ":"")+node.Id+"\n"+node.Caption;
                    tile.Background=current ? (debug.Active ? Brushes.Khaki : debug.State=="Succeeded" ? Brushes.PaleGreen : Brushes.LightSalmon)
                        : visit>0 ? Brushes.LightSteelBlue : Brushes.WhiteSmoke;
                    tile.BorderBrush=marked.Contains(id)?Brushes.Firebrick:Brushes.SlateGray;
                    tile.BorderThickness=new Thickness(marked.Contains(id)?3:1);
                    if (current && rendered!=debug.Visits) tile.BringIntoView();
                }
                foreach (var wire in wires)
                {
                    bool used=debug.Returned(wire.From,wire.Port);
                    wire.Line.Stroke=used?Brushes.SeaGreen:Brushes.SlateGray;
                    wire.Line.StrokeThickness=used?3:1;
                    Panel.SetZIndex(wire.Line,used?1:0);
                }
            }


            string? diagnosis=null; int? traceStart=null;
            int failedNode=-1;
            var samples=new List<string>();
            var traceTimer=new DispatcherTimer {Interval=TimeSpan.FromMilliseconds(250)};
            BuildMap(); PaintMap(); points.TextChanged+=(_,__)=>PaintMap();
            async void Send(string command)
            {
                if (busy) { if (command=="stop") stopPending=true; return; }
                if (command=="status" && !debug.Active) return;
                if (traceStart!=null && command is not ("start" or "into" or "status" or "stop")) return;
                traceTimer.Stop();
                if (command=="stop") traceStart=null;
                if (!debug.Active && traceStart==null && command is "start" or "into" or "over" or "runTo" or "noDebug") samples.Clear();
                bool failed=false;
                busy=true; edit.IsEnabled=false;
                timer.Stop();
                try
                {
                    if (server!=PlcServer?.Invoke()) throw new InvalidOperationException("MCP connection or permission changed.");
                    await debug.SendAsync(command,device.Text,traceStart==null ? points.Text : "",CancellationToken.None,watches.Text,(target.SelectedItem as PlcDebugger.Signal)?.Key??"",replacement.Text,destination.Text.Trim(),command=="start" ? traceStart : null);
                    output.Text=debug.Detail; PaintMap();
                    if (traceStart!=null)
                    {
                        if (debug.State=="paused")
                        {
                            samples.Add(debug.Detail.Substring(0,Math.Min(1200,debug.Detail.Length)));
                            if (samples.Count<ScenarioTrace.Limit) traceTimer.Start();
                            else { traceStart=null; output.AppendText("\nTrace limit reached. Resume manually."); }
                        }
                        if (!debug.Active) traceStart=null;
                        output.AppendText("\nAI trace • "+samples.Count+" observations");
                    }
                    if (!debug.Active && !debug.TraceMatched)
                    {
                        samples.Clear();
                        output.AppendText("\nTrace mismatch. Reproduce the original failure before diagnosis.");
                    }
                    if (!debug.Active && debug.Failure.Length>0) output.AppendText("\nFirst node error\n"+debug.Failure);
                    if (rendered!=debug.Visits || lastState!=debug.State || command=="start")
                    {
                        rendered=debug.Visits;
                        lastState=debug.State;
                        trail.Children.Clear();
                        int index=debug.Visits-debug.Recent.Length;
                        foreach (var id in debug.Recent)
                        {
                            bool current=++index==debug.Visits;
                            var fill=!current ? Brushes.LightSteelBlue :
                                debug.State=="Succeeded" ? Brushes.PaleGreen :
                                debug.Active ? Brushes.Khaki : Brushes.LightSalmon;
                            var tile=new Button { Content=$"{index}  {id}", Background=fill, Foreground=Brushes.Black,
                                Margin=new Thickness(3), Padding=new Thickness(6), ToolTip="Toggle breakpoint for this node" };
                            tile.Click+=(_,__)=>Toggle(id);
                            tile.ToolTip=id+" • Click to toggle breakpoint • Right-click to select destination";
                            tile.PreviewMouseRightButtonDown+=(_,e)=>{destination.Text=id; e.Handled=true;};
                            trail.Children.Add(tile);
                            if (!current) trail.Children.Add(new TextBlock {Text="→",VerticalAlignment=VerticalAlignment.Center});
                        }
                        history.ScrollToRightEnd();
                    }
                    device.IsEnabled=watchRow.IsEnabled=!debug.Active;
                    target.SelectedIndex=-1;
                    target.ItemsSource=debug.Signals;
                    RefreshValues();
                    replacement.Clear();
                    frames.Children.Clear();
                    foreach (var frame in debug.Stack)
                        frames.Children.Add(new Border { Margin=new Thickness(3),Padding=new Thickness(6),Background=Brushes.LightSteelBlue,
                            Child=new TextBlock {Text=frame+"  →",Foreground=Brushes.Black} });
                    if (debug.Current.Length!=0) frames.Children.Add(new TextBlock {Text=debug.Current,Foreground=Brushes.Black,Background=Brushes.Khaki,Margin=new Thickness(4)});
                }
                catch (Exception e) { traceStart=null; failed=true; output.Text=e.Message+"\n"+debug.Detail; }
                finally
                {
                    busy=false; edit.IsEnabled=debug.State=="paused" && debug.TraceMatched;
                    if (closing)
                    {
                        if (debug.Active && command!="stop") Send("stop");
                        else { closing=false; dialog.Hide(); }
                    }
                    else if (stopPending) { stopPending=false; if (debug.Active) Send("stop"); }
                    else if (restarting && !failed && !debug.Active)
                    {
                        restarting=false;
                        Send("start");
                    }
                    else if (failed)
                    {
                        restarting=false;
                        if (command!="status" && debug.State is "running" or "stopping") timer.Start();
                    }
                    else if (debug.State is "running" or "stopping") timer.Start();
                }
            }
            void Toggle(string id)
            {
                if (busy || traceStart!=null || id.Length==0) return;
                var lines=points.Text.Split(new[]{'\n','\r'},StringSplitOptions.RemoveEmptyEntries).ToList();
                if (lines.RemoveAll(line=>PointId(line)==id)==0) lines.Add(id);
                points.Text=string.Join("\r\n",lines);
                if (debug.Active) Send("breakpoints");
            }
            Bind("Start / continue F5",Key.F5,ModifierKeys.None,()=>Send(debug.Active?"continue":"start"));
            Bind("Over F10",Key.F10,ModifierKeys.None,()=>Send("over"));
            Bind("Into F11",Key.F11,ModifierKeys.None,()=>Send("into"));
            Bind("Out Shift+F11",Key.F11,ModifierKeys.Shift,()=>Send("out"));
            Bind("Stop Shift+F5",Key.F5,ModifierKeys.Shift,()=>{restarting=false; Send("stop");});
            Bind("Toggle F9",Key.F9,ModifierKeys.None,()=>Toggle(debug.Current));
            Bind("Pause",Key.Pause,ModifierKeys.Control|ModifierKeys.Alt,()=>Send("pause"));
            Add(bar,"Refresh",()=>Send("status"));
            Add(bar,"Apply breakpoints",()=>Send("breakpoints"));

            bar.Children.Add(destination);
            Bind("Run to Ctrl+F10",Key.F10,ModifierKeys.Control,()=>Send("runTo"));
            Bind("Clear Ctrl+Shift+F9",Key.F9,ModifierKeys.Control|ModifierKeys.Shift,()=>{
                if (busy) return;
                points.Clear();
                if (debug.Active) Send("breakpoints");
            });
            Bind("Run Ctrl+F5",Key.F5,ModifierKeys.Control,()=>Send("noDebug"));
            Bind("Restart Ctrl+Shift+F5",Key.F5,ModifierKeys.Control|ModifierKeys.Shift,()=>{
                if (busy) return;
                restarting=debug.Active;
                Send(restarting?"stop":"start");
            });
            edit.Children.Add(new TextBlock {Text="$variable / Block.Item",VerticalAlignment=VerticalAlignment.Center});
            edit.Children.Add(target);
            edit.Children.Add(new TextBlock {Text="=",VerticalAlignment=VerticalAlignment.Center});
            edit.Children.Add(replacement);
            var setValue=Add(edit,"모의 값 변경",()=>Send("set"));
            setValue.IsEnabled=false;
            target.SelectionChanged+=(_,__)=>{
                replacement.Clear();
                setValue.IsEnabled=replacement.IsEnabled=target.SelectedItem is PlcDebugger.Signal;
            };
            replacement.IsEnabled=false;
            var confirmMove=new CheckBox {Foreground=dialog.Foreground,Content="현재 값 유지 (실행 위치만 변경)",Margin=new Thickness(5),
                ToolTip="Moving may skip or repeat writes. Confirm each move in the current paused workflow."};
            bar.Children.Add(confirmMove);
            Bind("Move Ctrl+Shift+F10",Key.F10,ModifierKeys.Control|ModifierKeys.Shift,()=>{
                if (busy) return;
                if (debug.State!="paused" || confirmMove.IsChecked!=true)
                {
                    output.Text="Pause, select a node and check Keep current values. Moving can skip or repeat writes.\n"+debug.Detail;
                    return;
                }
                confirmMove.IsChecked=false;
                Send("move");
            });
            traceTimer.Tick+=(_,__)=>{traceTimer.Stop(); if (traceStart!=null && !busy && !closing) Send("into");};
            Add(bar,"AI diagnosis",()=>{
                if (busy || debug.Active || !debug.TraceMatched || debug.Failure.Length==0)
                    throw new InvalidOperationException("Finish a run with a node error first.");
                failedNode=Array.FindIndex(rootNodes,n=>debug.ErrorPath.Reverse().FirstOrDefault(id=>id.StartsWith(debug.Root+"/",StringComparison.Ordinal))==debug.Root+"/"+n.Id);
                if (failedNode<0) throw new InvalidOperationException("Select the failing workflow in its own editor.");
                diagnosis=debug.Failure+"\n"+string.Join("\n",samples);
                dialog.Close();
            });
            var auto=Add(bar,"AI trace",()=>{});
            auto.Click+=async (_,__)=>{
                if (busy || debug.Active || !debug.TraceMatched || debug.ErrorPath.Length==0) { output.Text="Finish a run with a node error first."; return; }
                using var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(60));
                try
                {
                    var options=Model?.Invoke() ?? throw new InvalidOperationException("Configure a model first.");
                    var pathItems=debug.ErrorPath;
                    var preview=string.Join("\n",pathItems.Select((id,i)=>"Item "+(i+1)+" "+id));
                    if (MessageBox.Show(dialog,"Send this failure and node list to "+options.BaseUrl+" for trace planning?\n"+debug.Failure+"\n"+preview,
                        "Review PLC data",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes) return;
                    busy=true;
                    using var client=new OpenAiChatClient(options,null,true);
                    var plan=await ScenarioTrace.PlanAsync(client,pathItems.Length-1,debug.Failure,preview,cancel.Token);
                    if (closing || !dialog.IsVisible) return;
                    var start=pathItems[plan.Start];
                    if (MessageBox.Show(dialog,plan.Reason+"\nStart at item "+(plan.Start+1)+" ("+start+") and step into up to 32 nodes? Replays prior simulated edits and random seed. User breakpoints are suspended.",
                        "Review trace",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes) return;
                    samples.Clear();
                    traceStart=plan.Start;
                }
                catch (Exception ex) { output.Text=ex.Message; }
                finally { busy=false; if (closing) dialog.Hide(); }
                if (traceStart!=null && !closing) Send("start");
            };
            bar.Children.Add(edit);
            dialog.PreviewKeyDown+=(_,e)=>
            {
                if (keys.TryGetValue((e.Key==Key.System?e.SystemKey:e.Key,Keyboard.Modifiers),out var run)) { e.Handled=true; if (!e.IsRepeat) run(); }
            };
            timer.Tick+=(_,__)=>Send("status");
            dialog.Closing+=(_,e)=>
            {
                if (!busy && !debug.Active) return;
                e.Cancel=true;
                closing=true;
                if (!busy) dialog.Dispatcher.BeginInvoke(new Action(()=>Send("stop")));
            };
            try { dialog.ShowDialog(); }
            finally { timer.Stop(); traceTimer.Stop(); }
            if (diagnosis!=null) AskAI(diagnosis,failedNode,plcRetest:(draft,stopped,progress,token)=>
                debug.RetestAsync(draft,()=>!stopped() && server==PlcServer?.Invoke(),progress,token));
        }
    }
}
