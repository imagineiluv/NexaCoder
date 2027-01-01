using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;

namespace NexaCoder.Desktop
{
    internal sealed class LabelLineCanvas : StackPanel
    {
        const int W=184,H=84;
        readonly Canvas surface=new() { Width=820,Height=234,Background=Brushes.WhiteSmoke };
        readonly string[] names={"plc-mock","printer","reader"};
        readonly string[] outputs={"Product ID","Printed label","Read result"};
        readonly string[] inputs={"Read result","Product ID","Printed label"};
        readonly Dictionary<string,Canvas> cards=new();
        readonly List<Polyline> lines=new();
        readonly TextBlock message=new() { Margin=new Thickness(6),VerticalAlignment=VerticalAlignment.Center };
        readonly List<Control> controls=new();
        readonly string file;
        int source=-1;
        bool[] linked={true,true,true};
        public readonly Dictionary<string,Button> Devices=new();
        public bool Ready => linked.All(x=>x) && source<0;
        public bool Editing { set { foreach (var c in controls) c.IsEnabled=value; } }

        public LabelLineCanvas(string path,Action<string> filter,Action back)
        {
            using var sha=System.Security.Cryptography.SHA256.Create();
            string key=BitConverter.ToString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(
                System.IO.Path.GetFullPath(path).ToUpperInvariant()))).Replace("-","");
            file=System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "NexaCoder","LineLayouts",key+".json");
            var toolbar=new WrapPanel();
            Children.Add(toolbar);
            Children.Add(new ScrollViewer { Content=surface,Height=254,HorizontalScrollBarVisibility=ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility=ScrollBarVisibility.Auto });
            Button Command(Panel parent,string text,Action action)
            {
                var button=new Button {Content=text,Margin=new Thickness(2),Padding=new Thickness(5,2,5,2)};
                button.Click+=(_,__)=>{try { action(); } catch(Exception ex) { message.Text=ex.Message; }};
                parent.Children.Add(button);
                controls.Add(button);
                return button;
            }
            Command(toolbar,"Coverage",back);
            Command(toolbar,"Save layout",Save);
            Command(toolbar,"Reset",Reset);
            toolbar.Children.Add(message);
            for (int i=0;i<3;i++)
            {
                int index=i;
                string name=names[i];
                var wire=new Polyline { Stroke=Brushes.SteelBlue, StrokeThickness=2,ToolTip=outputs[i]+" • right-click to disconnect" };
                wire.MouseRightButtonDown+=(_,e)=>{
                    if (!toolbar.Children[0].IsEnabled) return;
                    linked[index]=false; source=-1; Draw();
                    message.Text="Disconnected "+outputs[index]+". Choose OUT then IN.";
                    e.Handled=true;
                };
                lines.Add(wire);
                surface.Children.Add(wire);
                var card=new Canvas {Width=W,Height=H,Background=Brushes.LightSlateGray};
                cards.Add(name,card);
                Panel.SetZIndex(card,1);
                surface.Children.Add(card);
                var handle=new Thumb {Width=W,Height=14,Cursor=System.Windows.Input.Cursors.SizeAll,ToolTip="Drag to reposition"};
                controls.Add(handle);
                handle.DragDelta+=(_,e)=>{Place(card,Canvas.GetLeft(card)+e.HorizontalChange,Canvas.GetTop(card)+e.VerticalChange);Draw();};
                card.Children.Add(handle);
                var tile=new Button {Width=W,Height=44,Content=new[]{"PLC • mock","Printer • ZPL/TCP","Reader • DMCC/TCP"}[i],
                    ToolTip="Filter events for this device"};
                Devices.Add(name,tile);
                tile.Click+=(_,__)=>filter(name);
                Canvas.SetTop(tile,14);
                card.Children.Add(tile);
                var input=Command(card,"IN",()=>{
                    if (source<0 || (source+1)%3!=index) {message.Text="Expected "+inputs[index]+" at "+name+". Select matching OUT.";return;}
                    linked[source]=true;source=-1;Draw();message.Text="Connected "+inputs[index];
                });
                input.ToolTip=inputs[i];
                Canvas.SetTop(input,58);
                var output=Command(card,"OUT",()=>{source=index;message.Text=outputs[index]+" → choose IN or click Reset.";});
                output.ToolTip=outputs[i];
                Canvas.SetTop(output,58);Canvas.SetRight(output,0);
            }
            Reset();
            if (!File.Exists(file)) return;
            try
            {
                var values=JsonSerializer.Deserialize<double[]>(File.ReadAllText(file));
                if (values==null || values.Length!=6 || values.Any(v=>double.IsInfinity(v)||double.IsNaN(v)))
                    throw new InvalidDataException("Invalid layout.");
                for (int i=0;i<3;i++) Place(cards[names[i]],values[i*2],values[i*2+1]);
                Draw();
            }
            catch(Exception ex) {message.Text="Layout not loaded • "+ex.Message;}
        }

        void Place(Canvas card,double x,double y)
        {
            Canvas.SetLeft(card,Math.Max(12,Math.Min(surface.Width-W-12,x)));
            Canvas.SetTop(card,Math.Max(0,Math.Min(surface.Height-H,y)));
        }

        void Reset()
        {
            source=-1;
            for (int i=0;i<3;i++)
            {
                linked[i]=true;
                Place(cards[names[i]],20+295*i,i==1?12:124);
            }
            Draw();
            message.Text="Drag top handles • Right-click a wire to disconnect";
        }

        void Draw()
        {
            for (int i=0;i<3;i++)
            {
                var a=cards[names[i]];
                var b=cards[names[(i+1)%3]];
                double x=Canvas.GetLeft(a)+W,y=Canvas.GetTop(a)+71;
                double end=Canvas.GetLeft(b),bottom=Canvas.GetTop(b)+71;
                double via=Math.Min(surface.Height-4,Math.Max(y,bottom)+28);
                lines[i].Visibility=linked[i]?Visibility.Visible:Visibility.Hidden;
                var points=new PointCollection { new(x,y),new(x+10,y) };
                if (x>=end-20) {points.Add(new(x+10,via));points.Add(new(end-10,via));}
                points.Add(new(end-10,bottom));points.Add(new(end,bottom));
                points.Add(new(end-6,bottom-4));points.Add(new(end,bottom));points.Add(new(end-6,bottom+4));
                lines[i].Points=points;
            }
        }

        void Save()
        {
            if (!Ready) throw new InvalidOperationException("Connect all ports before saving.");
            var values=names.SelectMany(n=>new[]{Canvas.GetLeft(cards[n]),Canvas.GetTop(cards[n])}).ToArray();
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
            string temp=file+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                File.WriteAllText(temp,JsonSerializer.Serialize(values));
                if (File.Exists(file)) File.Replace(temp,file,null); else File.Move(temp,file);
                message.Text="Layout saved on this computer.";
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }
}
