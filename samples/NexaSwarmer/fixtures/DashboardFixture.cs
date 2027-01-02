using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NexaSwarmer.Core;
using NexaSwarmer.Desktop;
class Fixture
{
    static BindingFlags Flags=BindingFlags.Instance|BindingFlags.NonPublic;
    static void Assert(bool value,string label) { if (!value) throw new Exception(label); Console.WriteLine("PASS " + label); }
    static T Find<T>(MainWindow w, string name) where T:class { return (T)w.FindName(name); }
    static object Invoke(MainWindow w,string name,params object[] args)=>w.GetType().GetMethod(name,Flags).Invoke(w,args);
    static void Await(Task task)
    {
        var deadline=DateTime.UtcNow.AddSeconds(10);
        while(!task.IsCompleted)
        {
            if(DateTime.UtcNow>deadline)throw new TimeoutException("Fixture dispatcher timed out.");
            var frame=new DispatcherFrame();var timer=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(15)};
            timer.Tick+=(s,e)=>{timer.Stop();frame.Continue=false;};timer.Start();Dispatcher.PushFrame(frame);
        }
        task.GetAwaiter().GetResult();
    }
    static string Row(string id,string goal,string stage)=>"{\"id\":\""+id+"\",\"projectId\":\"plant\",\"goal\":\""+goal+"\",\"stage\":\""+stage+"\",\"updatedUtc\":\"2027-01-02T10:00:00Z\",\"history\":[]}";
    static string Page(string rows,int total,int offset)=>"{\"compact\":true,\"offset\":"+offset+",\"limit\":50,\"total\":"+total+",\"allTotal\":120,\"counts\":{\"queued\":118,\"approval\":2},\"jobs\":["+rows+"]}";
    [STAThread] static void Main()
    {
        var app=new App();app.InitializeComponent();SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var requests=new List<string>();bool failDetail=false;TaskCompletionSource<string> heldPage=null;
        var a=Row("a","alarm","plan");var b=Row("b","other","plan");var c=Row("c","approve","awaitingApproval").Replace("\"history\":[]","\"candidateSha\":\""+new string('a',40)+"\",\"verifiedSha\":\""+new string('a',40)+"\",\"history\":[]");
        Func<string,HttpMethod,object,Task<string>> transport=(route,method,body)=>{
            requests.Add(method.Method+" "+route);
            if(route=="projects")return Task.FromResult("[\"plant\"]");
            if(route.StartsWith("jobs/page?"))
            {
                if(heldPage!=null)return heldPage.Task;
                if(route.Contains("offset=50"))return Task.FromResult(Page(c,120,50));
                if(route.Contains("boardSearch=no%20match"))return Task.FromResult(Page("",0,0));
                if(route.Contains("boardSearch=other"))return Task.FromResult(Page(b,1,0));
                if(route.Contains("status=queued"))return Task.FromResult(Page(a+","+b,118,0));
                return Task.FromResult(Page(a+","+b,120,0));
            }
            if(route=="jobs/a")return Task.FromResult(a.Replace("\"history\":[]","\"history\":[{\"stage\":\"plan\",\"result\":{\"success\":true,\"promptTokens\":10,\"completionTokens\":5,\"elapsedMilliseconds\":1250}}]"));
            if(route=="jobs/b")return Task.FromResult(b);
            if(route=="jobs/c")return failDetail?Task.FromException<string>(new Exception("fixture detail unavailable")):Task.FromResult(c);
            throw new Exception("Unexpected route "+route);
        };
        var w=new MainWindow(transport);
        w.Width=1050;w.Height=670;w.Measure(new Size(1050,670));w.Arrange(new Rect(0,0,1050,670));w.UpdateLayout();
        Assert(w.FindName("NextActionText")!=null && w.FindName("SummaryScroll")!=null,"Minimum size gate and scroll present");
        w.Width=1420;w.Height=850;w.Measure(new Size(1420,850));w.Arrange(new Rect(0,0,1420,850));w.UpdateLayout();
        Await((Task)Invoke(w,"Reload"));
        var jobs=Find<ListBox>(w,"Jobs");Assert(jobs.Items.Count==2,"Compact page displays two jobs");
        Assert(Find<TextBlock>(w,"TotalCount").Text=="120","Global counts independent of page");
        Assert(Find<TextBlock>(w,"JobTokens").Text=="15","Selected full detail metrics only");
        Assert(!requests.Contains("GET jobs") && requests.Count(x=>x=="GET jobs/a")==1 && ((Job)jobs.SelectedItem).History.Count==0,"No full list or history-derived row badges");
        var search=Find<TextBox>(w,"SearchJobs");heldPage=new TaskCompletionSource<string>();var old=(Task)Invoke(w,"Reload");search.Text="other";heldPage.SetResult(Page(c,120,0));heldPage=null;Await(old);Assert(jobs.Items.Count==2 && !Find<Button>(w,"ApproveButton").IsEnabled,"Older page response cannot replace newer filter selection");Assert(!Find<Button>(w,"ApproveButton").IsEnabled,"Filter invalidation disables approval");
        Await((Task)Invoke(w,"Reload"));Assert(jobs.Items.Count==1 && ((Job)jobs.SelectedItem).Id=="b","Server-side search matches job");
        search.Text="no match";Await((Task)Invoke(w,"Reload"));Assert(jobs.Items.Count==0 && Find<TextBlock>(w,"JobTokens").Text=="Not reported","Empty page clears details");
        search.Text="";Await((Task)Invoke(w,"Reload"));Assert(((Job)jobs.SelectedItem).Id=="a","Original selection restored");
        Find<ComboBox>(w,"StatusFilter").SelectedIndex=2;Await((Task)Invoke(w,"Reload"));Assert(jobs.Items.Count==2 && requests.Last(x=>x.Contains("jobs/page")).Contains("status=queued"),"Server-side queue status");
        Find<ComboBox>(w,"StatusFilter").SelectedIndex=0;Await((Task)Invoke(w,"Reload"));
        failDetail=true;Invoke(w,"NextPage",null,new RoutedEventArgs());Await((Task)Invoke(w,"Reload"));
        Assert(!Find<Button>(w,"ApproveButton").IsEnabled && Find<TextBlock>(w,"NextActionText").Text.Contains("stale"),"Unavailable detail blocks approval");
        failDetail=false;Await((Task)Invoke(w,"Reload"));
        Assert(Find<Button>(w,"ApproveButton").IsEnabled && Find<TextBlock>(w,"NextActionText").Text.Contains("Review evidence"),"Current detail enables exact approval workflow");
        Assert(requests.Any(x=>x.Contains("offset=50"))&&!requests.Any(x=>x.StartsWith("POST")),"Bounded pagination; no mutation");
        w.Close();app.Shutdown();
    }
}