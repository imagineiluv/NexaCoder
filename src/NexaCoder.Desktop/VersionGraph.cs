using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace NexaCoder.Desktop
{
    internal sealed class VersionGraph : ScrollViewer
    {
        sealed record Node(string Id,string Title,string Body,string Path,string Json);
        sealed record Wire(string Id,string From,string To,string Label,string Path,string Json);
        sealed class Map
        {
            public readonly Dictionary<string,Node> Nodes=new();
            public readonly Dictionary<string,Wire> Edges=new();
            static string Key(string s)=>s.Replace("~","~0").Replace("/","~1");
            public Map(string text,HashSet<string> groups)
            {
                var root=JsonNode.Parse(text)!;
                if ((string?)root["schema"]=="nexa-scenario/0.1")
                {
                    foreach (var scenario in root["scenarios"]!.AsArray())
                    {
                        string id=(string)scenario!["id"]!;
                        string prefix="/scenarios/@"+Key(id);
                        var steps=scenario["steps"]!.AsArray();
                        for (int i=0;i<steps.Count;i++)
                        {
                            var step=steps[i]!;
                            string key=prefix+"/"+i;
                            string title=$"{id}  •  #{i+1}";
                            string body=(step["label"]??step["msg"]??step["text"]??step["sig"])?.ToString()??"";
                            string stepPath=prefix+"/steps";
                            if (!groups.Contains(stepPath)) stepPath+="/"+i;
                            Nodes.Add(key,new(key,title,body,stepPath,step.ToJsonString()));
                            if (i>0) Edges.Add(key,new(key,prefix+"/"+(i-1),key,"",stepPath,""));
                        }
                    }
                    foreach (var item in root["links"]?.AsArray()??new JsonArray())
                    {
                        string id=(string)item!["id"]!;
                        string key="/links/@"+Key(id);
                        Nodes.Add(key,new(key,id+" • "+item["kind"],$"{item["client"]} → {item["server"]}  {item["address"]}",key,item.ToJsonString()));
                    }
                    return;
                }
                var graph=root["graph"]??root;
                var path=root["graph"]==null?"":"/graph";
                foreach (var n in graph["nodes"]!.AsArray())
                {
                    string id=(string)n!["id"]!;
                    Nodes.Add(id,new(id,id,(string?)n["typeId"]??"",path+"/nodes/@"+Key(id),n.ToJsonString()));
                }
                int iEdge=0;
                foreach (var e in graph["edges"]!.AsArray())
                {
                    string? id=(string?)e!["id"];
                    string key=id==null?"index:"+iEdge:"id:"+id;
                    string label=$"#{++iEdge}  {e["from"]!["portId"]} → {e["to"]!["portId"]}";
                    Edges.Add(key,new(key,(string)e["from"]!["nodeId"]!,(string)e["to"]!["nodeId"]!,label,
                        path+"/edges"+(id==null?"":"/@"+Key(id)),e.ToJsonString()));
                }
            }
        }

        static string Difference(string a,string b,int view)
        {
            var old=JsonNode.Parse(a)!.AsObject();
            var now=JsonNode.Parse(b)!.AsObject();
            string Short(JsonNode? item)=>item==null?"∅":item.ToString().Replace("\r"," ").Replace("\n"," ");
            foreach (var key in old.Select(p=>p.Key).Union(now.Select(p=>p.Key)))
            {
                if (JsonNode.DeepEquals(old[key],now[key]) && old.ContainsKey(key)==now.ContainsKey(key)) continue;
                if (old[key] is JsonObject l && now[key] is JsonObject r)
                    return Difference(l.ToJsonString(),r.ToJsonString(),view);
                string left=Short(old[key]),right=Short(now[key]);
                return key+"  "+(view==0?left:view==1?right:left+" → "+right);
            }
            return "";
        }

        readonly Dictionary<string,FrameworkElement> targets=new();
        readonly Canvas surface=new() { Background=Brushes.WhiteSmoke };
        public void FocusChange(string path)
        {
            var target=targets.Where(t=>path==t.Key || path.StartsWith(t.Key+"/",StringComparison.Ordinal) ||
                t.Key.StartsWith(path+"/",StringComparison.Ordinal)).OrderByDescending(t=>t.Key.Length).FirstOrDefault().Value;
            if (target==null) return;
            ScrollToVerticalOffset(Math.Max(0,Canvas.GetTop(target)-30));
            target.BringIntoView();
        }

        public VersionGraph(string baseline,string current,int view,bool hideLayout,JsonArray changes,Action<string> select,bool restore=false)
        {
            HorizontalScrollBarVisibility=VerticalScrollBarVisibility=ScrollBarVisibility.Auto;
            Content=surface;
            var groups=new HashSet<string>(changes.Where(c=>(string?)c!["category"]=="ordered-array")
                .Select(c=>(string)c!["path"]!),StringComparer.Ordinal);
            var old=new Map(baseline,groups);
            var now=new Map(current,groups);
            var ids=old.Nodes.Keys.Union(now.Nodes.Keys).ToArray();
            if (ids.Length>1024 || old.Edges.Count+now.Edges.Count>2048)
                throw new InvalidOperationException("Graph view supports up to 1024 nodes. Use JSON for larger files.");
            var rows=ids.Select((id,i)=>(id,i)).ToDictionary(p=>p.id,p=>p.i);
            surface.Height=64+ids.Length*88;surface.Width=420;
            void Place(FrameworkElement item,double x,double y)
            {
                Canvas.SetLeft(item,x);Canvas.SetTop(item,y);surface.Children.Add(item);
            }
            void Bind(FrameworkElement item,string path)
            {
                if (!targets.ContainsKey(path)) targets.Add(path,item);
                item.MouseLeftButtonDown+=(_,e)=>{select(path);e.Handled=true;};
            }
            TextBlock Label(string text,Brush color)=>new() { Text=text,Foreground=color,FontWeight=FontWeights.SemiBold,
                TextTrimming=TextTrimming.CharacterEllipsis,MaxWidth=244 };
            var heading=restore ? (view==0?"편집본":view==1?"복원 후보":"복원 비교") :
                (view==0?"기준":view==1?"비교 대상":"겹쳐 보기");
            Place(Label(heading,Brushes.Black),14,10);
            Place(Label("+ 추가  − 삭제  Δ 변경  ↕ 순서  ◇ 좌표",Brushes.DarkSlateGray),100,10);

            var lanes=new List<int>();
            void Draw(Wire edge,Brush ink,bool dashed,string mark)
            {
                if (!rows.TryGetValue(edge.From,out int from) || !rows.TryGetValue(edge.To,out int to)) return;
                int low=Math.Min(from,to),high=Math.Max(from,to);
                int lane=lanes.FindIndex(end=>end<low);
                if (lane<0) {lane=lanes.Count;lanes.Add(high);} else lanes[lane]=high;
                double x=292+lane*(edge.Json==""?25:112),y=59+88*from,endY=85+88*to;
                surface.Width=Math.Max(surface.Width,x+(edge.Json==""?24:118));
                var line=new Polyline {Stroke=ink,StrokeThickness=2,ToolTip=edge.Json,
                    Points=new PointCollection {new(260,y),new(x,y),new(x,endY),new(260,endY),new(267,endY-4),new(260,endY),new(267,endY+4)}};
                if (dashed) line.StrokeDashArray=new DoubleCollection {4,2};
                Place(line,0,0);
                if (edge.Json=="") return;
                string detail="";
                if (mark=="Δ" && old.Edges.TryGetValue(edge.Id,out var previous) && now.Edges.TryGetValue(edge.Id,out var next))
                    detail=Difference(previous.Json,next.Json,view);
                var label=Label(mark+" "+edge.Label,ink);
                if (detail!="")
                {
                    var note=Label(detail,ink);
                    note.Width=108;note.ToolTip=detail;note.Background=Brushes.WhiteSmoke;
                    Place(note,x+3,y+10);
                    Bind(note,edge.Path);
                }
                label.Background=Brushes.WhiteSmoke;label.Width=102;label.ToolTip=edge.Json;
                Place(label,x+3,y-8);
                Bind(label,edge.Path);Bind(line,edge.Path);
            }
            var wires=new List<(Wire edge,Brush color,bool dashed,string mark)>();
            foreach (var id in old.Edges.Keys.Union(now.Edges.Keys))
            {
                old.Edges.TryGetValue(id,out var a);now.Edges.TryGetValue(id,out var b);
                bool different=a!=null && b!=null && a.Json!="" && !JsonNode.DeepEquals(JsonNode.Parse(a.Json),JsonNode.Parse(b.Json));
                if (a!=null && view!=1 && (b==null || (different && (view==0 || a.From!=b.From || a.To!=b.To))))
                    wires.Add((a,Brushes.Firebrick,true,b==null?"−":"Δ"));
                if (b!=null && (view!=0 || (a!=null && !different)))
                {
                    bool moved=a!=null && !different && a.Label!=b.Label;
                    wires.Add((view==0?a!:b,a==null?Brushes.SeaGreen:different||moved?Brushes.DarkGoldenrod:Brushes.SlateGray,
                        false,a==null?"+":different?"Δ":moved?"↕":""));
                }
            }
            foreach (var w in wires.OrderBy(w=>Math.Min(rows.TryGetValue(w.edge.From,out int f)?f:0,rows.TryGetValue(w.edge.To,out int t)?t:0)))
                Draw(w.edge,w.color,w.dashed,w.mark);
            var changedSteps=new HashSet<string>();
            foreach (var id in ids)
            {
                old.Nodes.TryGetValue(id,out var a);now.Nodes.TryGetValue(id,out var b);
                var n=view==0?a:view==1?b:b??a;
                if (n==null) continue;
                string editorPath="/editor/nodes/"+id.Replace("~","~0").Replace("/","~1");
                bool layout=!hideLayout && changes.Any(c=>(string?)c!["category"]=="layout" &&
                    ((string)c["path"]!).StartsWith(editorPath+"/",StringComparison.Ordinal));
                bool changed=a!=null && b!=null && !JsonNode.DeepEquals(JsonNode.Parse(a.Json),JsonNode.Parse(b.Json));
                string detail=changed?Difference(a!.Json,b!.Json,view):"";
                string mark=a==null?"+":b==null?"−":changed?"Δ":layout?"◇":"";
                var ink=a==null?Brushes.SeaGreen:b==null?Brushes.Firebrick:changed?Brushes.DarkGoldenrod:layout?Brushes.SteelBlue:Brushes.SlateGray;
                var stack=new StackPanel();
                stack.Children.Add(Label(mark+"  "+n.Title,ink));
                stack.Children.Add(Label(n.Body,Brushes.Black));
                if (changed) stack.Children.Add(Label(detail,Brushes.SaddleBrown));
                var tile=new Border {Background=Brushes.White,BorderThickness=new Thickness(3,1,1,1),BorderBrush=ink,
                    Width=246,Height=70,CornerRadius=new CornerRadius(5),Padding=new Thickness(7,3,7,3),Child=stack,ToolTip=changed?detail+"\n"+n.Json:n.Json};
                Place(tile,14,42+88*rows[id]);
                Bind(tile,layout && !changed?editorPath:n.Path);
                if (n.Path.Contains("/steps/")) targets[n.Path]=tile;
                if (layout || changes.Any(c=>(string?)c!["category"]=="editor" && ((string)c["path"]!).StartsWith(editorPath+"/",StringComparison.Ordinal))) targets[editorPath]=tile;
                if (changed && n.Path.EndsWith("/steps",StringComparison.Ordinal) && !changedSteps.Contains(n.Path)) { targets[n.Path]=tile; changedSteps.Add(n.Path); }
            }
        }
    }
}
