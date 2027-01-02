using System;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using NexaSwarmer.Core;
using NexaSwarmer.Desktop;
class Fixture
{
    static void Assert(bool value,string label) { if (!value) throw new Exception(label); Console.WriteLine("PASS " + label); }
    static T Find<T>(MainWindow w, string name) where T:class { return (T)w.FindName(name); }
    [STAThread] static void Main()
    {
        var app=new App(); app.InitializeComponent();
        var w=new MainWindow();
        w.Measure(new Size(1420,850)); w.Arrange(new Rect(0,0,1420,850)); w.UpdateLayout();
        var flags=BindingFlags.NonPublic|BindingFlags.Instance;
        var a=new Job {Id="a",ProjectId="plant",Goal="alarm",Stage=Stage.Develop,Lease="lease"};
        var b=new Job {Id="b",ProjectId="plant",Goal="other",Stage=Stage.Plan};
        a.History.Add(new StageEvent { Stage=Stage.Plan, Result=new StageResult { Success=true,PromptTokens=10,CompletionTokens=5,ElapsedMilliseconds=1250 }});
        w.GetType().GetField("snapshot",flags).SetValue(w,new [] {a,b});
        w.GetType().GetMethod("ApplyFilter",flags).Invoke(w,null);
        var jobs=Find<ListBox>(w,"Jobs"); Assert(jobs.Items.Count==2,"2 jobs displayed");
        Assert(Find<TextBlock>(w,"JobTokens").Text=="15","Tokens projection");
        var search=Find<TextBox>(w,"SearchJobs"); search.Text="other"; Assert(jobs.Items.Count==1 && ((Job)jobs.SelectedItem).Id=="b","Search selects matching job");
        search.Text="no match"; Assert(jobs.Items.Count==0 && Find<TextBlock>(w,"JobTokens").Text=="Not reported","No matches clears detail");
        search.Text=""; Assert(((Job)jobs.SelectedItem).Id=="a","Original selection restored");
        Find<ComboBox>(w,"StatusFilter").SelectedIndex=2; Assert(jobs.Items.Count==1 && ((Job)jobs.SelectedItem).Id=="b","Queue filter responsive");
        Assert(!Find<Button>(w,"ApproveButton").IsEnabled,"Disconnected approval disabled");
        Assert(Find<TextBlock>(w,"LiveProgress")!=null,"Progress view available");
        w.Close();app.Shutdown();
    }
}