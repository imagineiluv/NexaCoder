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
            var dialog=new Window { Owner=this,Title="Isolated PLC debugger",Width=1050,Height=760,Content=panel,
                WindowStartupLocation=WindowStartupLocation.CenterOwner };
            var heading=new TextBlock { Text="Manual run • no listeners or automatic triggers • 5 minute limit\n"+
                server.Name+" • "+server.Options.Command+" • "+string.Join(" ",server.Options.Args),TextWrapping=TextWrapping.Wrap };
            var device=new TextBox { ToolTip="Device name. Leave empty for a single device.",Margin=new Thickness(4) };
            var bar=new WrapPanel();
            var frames=new WrapPanel();
            var points=new TextBox { AcceptsReturn=true,Height=76,VerticalScrollBarVisibility=ScrollBarVisibility.Auto };
            var watches=new TextBox {Margin=new Thickness(4),ToolTip="Set before starting. Comma-separated Block.Item names."};
            var output=new TextBox { IsReadOnly=true,TextWrapping=TextWrapping.Wrap,VerticalScrollBarVisibility=ScrollBarVisibility.Auto };
            foreach (var element in new FrameworkElement[]{heading,new TextBlock{Text="Device"},device,bar,
                new TextBlock{Text="Breakpoints • workflowId/nodeId  or  workflowId/nodeId if $name == value  or  workflowId/nodeId if Block.Item != value"},points,frames,new TextBlock{Text="PLC watches at pause • Block.Item, Block.Item"},watches})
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
            DockPanel.SetDock(viewport,Dock.Left);
            panel.Children.Add(viewport);
            panel.Children.Add(output);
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
            var target=new TextBox {Width=165,Margin=new Thickness(3),ToolTip="Displayed $variable or watched Block.Item"};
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
            BuildMap(); PaintMap();
            points.TextChanged+=(_,__)=>PaintMap();
            async void Send(string command)
            {
                if (busy) { if (command=="stop") stopPending=true; return; }
                if (command=="status" && !debug.Active) return;
                bool failed=false;
                busy=true; edit.IsEnabled=false;
                timer.Stop();
                try
                {
                    if (server!=PlcServer?.Invoke()) throw new InvalidOperationException("MCP connection or permission changed.");
                    await debug.SendAsync(command,device.Text,points.Text,CancellationToken.None,watches.Text,target.Text,replacement.Text,destination.Text.Trim());
                    output.Text=debug.Detail; PaintMap();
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
                    device.IsEnabled=watches.IsEnabled=!debug.Active;
                    frames.Children.Clear();
                    foreach (var frame in debug.Stack)
                        frames.Children.Add(new Border { Margin=new Thickness(3),Padding=new Thickness(6),Background=Brushes.LightSteelBlue,
                            Child=new TextBlock {Text=frame+"  →",Foreground=Brushes.Black} });
                    if (debug.Current.Length!=0) frames.Children.Add(new TextBlock {Text=debug.Current,Foreground=Brushes.Black,Background=Brushes.Khaki,Margin=new Thickness(4)});
                }
                catch (Exception e) { failed=true; output.Text=e.Message+"\n"+debug.Detail; }
                finally
                {
                    busy=false; edit.IsEnabled=debug.State=="paused";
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
                if (busy || id.Length==0) return;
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
            Add(edit,"Set simulated value",()=>Send("set"));
            var confirmMove=new CheckBox {Content="Keep current values (no rollback)",Margin=new Thickness(5),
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
            finally { timer.Stop(); }
        }
    }
}
