using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NexaSwarmer.Desktop;

class OperationsFixture
{
    static readonly BindingFlags Private = BindingFlags.Instance|BindingFlags.NonPublic;
    static T Find<T>(OperationsWindow w,string name) where T:class => (T)w.FindName(name);
    static void Assert(bool ok,string label) {if(!ok) throw new Exception(label); Console.WriteLine("PASS "+label);}
    static object Invoke(OperationsWindow w,string name,params object[] args) => w.GetType().GetMethod(name,Private).Invoke(w,args);
    static void Pump(Func<bool> done)
    {
        var deadline=DateTime.UtcNow.AddSeconds(10);
        while(!done())
        {
            if(DateTime.UtcNow>deadline)throw new TimeoutException("Fixture dispatcher timed out.");
            var frame=new DispatcherFrame();
            var timer=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(15)};
            timer.Tick+=(s,e)=>{timer.Stop();frame.Continue=false;};timer.Start();Dispatcher.PushFrame(frame);
        }
    }
    static void Await(Task task) {Pump(()=>task.IsCompleted);task.GetAwaiter().GetResult();}
    const string tid="11111111111111111111111111111111", jid="22222222222222222222222222222222", sid="33333333333333333333333333333333";
    const string template="{\"id\":\""+tid+"\",\"revision\":1,\"name\":\"fixture\",\"provenance\":\"synthetic\",\"nodes\":[{\"id\":\"node-1\",\"projectId\":\"p\",\"goal\":\"goal\",\"dependencies\":[]}]}";
    const string schedule="{\"id\":\""+sid+"\",\"version\":1,\"templateId\":\""+tid+"\",\"templateRevision\":1,\"startUtc\":\"2027-01-02T10:00:00Z\",\"maxOccurrences\":2,\"intervalMinutes\":30,\"graceMinutes\":5,\"nextSequence\":0,\"enabled\":false}";
    [STAThread] static void Main()
    {
        var app=new App();app.InitializeComponent(); System.Threading.SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var calls=new List<string>();string savedBody=null,scheduleBody=null;
        bool saved=false,scheduled=false;
        Func<string,HttpMethod,object,Task<string>> transport=(route,method,body)=>{
            calls.Add(method.Method+" "+route);
            if(route=="config")return Task.FromResult("{\"revision\":\"abc\",\"config\":{\"projects\":[{\"id\":\"p\",\"allowTrustedExecution\":true}]}}");
            if(route=="templates"&&method==HttpMethod.Get)return Task.FromResult(saved?"["+template+"]":"[]");
            if(route=="templates"&&method==HttpMethod.Post){saved=true;savedBody=body.ToString();return Task.FromResult(template);}
            if(route=="schedules"&&method==HttpMethod.Get)return Task.FromResult(scheduled?"["+schedule+"]":"[]");
            if(route=="schedules"&&method==HttpMethod.Post){scheduled=true;scheduleBody=body.ToString();return Task.FromResult(schedule);}
            if(route=="occurrences")return Task.FromResult("[{\"id\":\"m"+tid+"\",\"state\":\"running\",\"nodeJobs\":{\"node-1\":\""+jid+"\"},\"nodeStatuses\":{\"node-1\":\"waitingApproval\"}}]");
            if(route.StartsWith("performance/summary?"))return Task.FromResult("{\"sampleCount\":1,\"matchedCount\":2,\"truncated\":true,\"total\":1,\"offset\":0,\"groups\":[{\"role\":\"develop\",\"configuredModel\":\"Muse\",\"provenance\":\"operationalDeclared\",\"passed\":0,\"failed\":0,\"interrupted\":1}]}");
            if(route.StartsWith("performance/runs?"))return Task.FromResult("{\"sampleCount\":1,\"matchedCount\":2,\"total\":1,\"offset\":0,\"rows\":[{\"jobId\":\""+jid+"\",\"role\":\"develop\",\"outcome\":\"interrupted\"}]}");
            throw new Exception("Unexpected route: "+route);
        };
        var w=new OperationsWindow(transport,id=>{});
        w.Measure(new Size(1260,850));w.Arrange(new Rect(0,0,1260,850));w.UpdateLayout();
        Assert(calls.Count==0,"Hidden window construction issues no API request");
        Assert(Find<TabControl>(w,"Tabs").Items.Count==4,"Four operation views");
        Await((Task)Invoke(w,"LoadTemplates",new object[]{null}));
        Find<TextBox>(w,"TemplateName").Text="fixture";Find<ComboBox>(w,"TemplateProvenance").SelectedIndex=2;
        Invoke(w,"AddNode",null,new RoutedEventArgs());Find<TextBox>(w,"NodeGoal").Text="goal";
        Assert(!Find<Button>(w,"RunButton").IsEnabled,"Unsaved template cannot run");
        Invoke(w,"ValidateTemplate",null,new RoutedEventArgs());
        Assert(Find<TextBlock>(w,"ValidationText").Text.StartsWith("Structure valid"),"Valid DAG reflected");
        Invoke(w,"SaveTemplate",null,new RoutedEventArgs());
        Pump(()=>!(bool)w.GetType().GetField("busy",Private).GetValue(w));
        Assert(saved && savedBody.Contains("fixture") && Find<Button>(w,"RunButton").IsEnabled,"Save typed revision and enable run");
        Assert(savedBody.Contains("provenance = synthetic") && ((ComboBoxItem)Find<ComboBox>(w,"TemplateProvenance").SelectedItem).Tag.ToString()=="synthetic","Provenance persisted and restored");
        Find<TextBox>(w,"ScheduleStart").Text="2027-01-02 19:00 +09:00";Find<TextBox>(w,"ScheduleInterval").Text="30";Find<TextBox>(w,"ScheduleCount").Text="2";
        Assert(Find<TextBlock>(w,"SchedulePreview").Text.Contains("2027-01-02 10:00 UTC") && Find<TextBlock>(w,"SchedulePreview").Text.Contains("10:30 UTC"),"Schedule UTC finite preview");
        Invoke(w,"CreateSchedule",null,new RoutedEventArgs());
        Pump(()=>!(bool)w.GetType().GetField("busy",Private).GetValue(w));
        Assert(scheduled && scheduleBody.ToLowerInvariant().Contains("confirmed = false"),"Schedule draft request explicitly disabled");
        Assert(Find<Button>(w,"EnableScheduleButton").IsEnabled && !Find<Button>(w,"DisableScheduleButton").IsEnabled,"Draft schedule enable only");
        Await((Task)Invoke(w,"LoadOccurrences"));
        Assert(Find<DataGrid>(w,"OccurrenceNodes").Items.Count==1,"Occurrence status projection");
        Await((Task)Invoke(w,"ApplyPerformanceAsync"));
        Assert(calls.Any(x=>x.Contains("provenance=operationalDeclared")),"Performance initially excludes synthetic/unclassified");
        Assert(Find<TextBlock>(w,"PerfSummary").Text.Contains("BOUNDED SAMPLE"),"Truncated performance clearly disclosed");
        var group=(PerformanceGroupDto)Find<DataGrid>(w,"PerformanceGroups").Items[0];
        Assert(group.Outcome=="Not measured" && group.Duration=="Not measured","Missing outcome and duration not fabricated");
        var planner=new PlannerWindow(transport,"abc",new[]{"p"});
        planner.Width=780;planner.Height=600;planner.Measure(new Size(780,600));planner.Arrange(new Rect(0,0,780,600));planner.UpdateLayout();
        Assert(!((Button)planner.FindName("ImportButton")).IsEnabled,"Planner cannot import before validated receipt");
        var goalBox=(TextBox)planner.FindName("DraftGoal");
        Assert(goalBox.MaxLength==8000,"Planner goal editor matches API bound");
        var nameBox=(TextBox)planner.FindName("DraftName");
        var generate=planner.GetType().GetMethod("Generate",Private);
        int preInvalid=calls.Count;
        nameBox.Text="fixture";goalBox.Text=new string('x',8001);
        generate.Invoke(planner,new object[]{null,new RoutedEventArgs()});
        Assert(calls.Count==preInvalid&&((TextBlock)planner.FindName("ProposalStatus")).Text.Contains("8,000"),"Oversize inserted goal rejected before confirmation or API");
        nameBox.Text="invalid\tname";goalBox.Text="goal";
        generate.Invoke(planner,new object[]{null,new RoutedEventArgs()});
        Assert(calls.Count==preInvalid&&((TextBlock)planner.FindName("ProposalStatus")).Text.Contains("control"),"Invalid name rejected before request");
        nameBox.Text="fixture";goalBox.Text="bad"+(char)1+"goal";
        generate.Invoke(planner,new object[]{null,new RoutedEventArgs()});
        Assert(calls.Count==preInvalid&&((TextBlock)planner.FindName("ProposalStatus")).Text.Contains("control"),"Forbidden goal control rejected before request");
        nameBox.Text="fixture";goalBox.Text="goal";
        generate.Invoke(planner,new object[]{null,new RoutedEventArgs()});
        Assert(calls.Count==preInvalid&&((TextBlock)planner.FindName("ProposalStatus")).Text.Contains("1-32"),"Explicit nonempty allowlist required");
        planner.GetType().GetField("allowed",Private).SetValue(planner,new[]{"p"});
        var draft=new ProposalDraftDto{Name="draft",ExpectedConfigRevision="abc",Nodes=new[]{new WorkflowNodeDraft{Id="draft-1",ProjectId="p",Goal="planned goal"}}};
        var proposal=new WorkflowProposalDto{Id="44444444444444444444444444444444",State="ready",ExpectedConfigRevision="abc",Draft=draft};
        planner.GetType().GetMethod("Apply",Private).Invoke(planner,new object[]{proposal});
        Assert(((Button)planner.FindName("ImportButton")).IsEnabled,"Validated draft available for review");
        draft.Nodes[0].ProjectId="outside";
        planner.GetType().GetMethod("Apply",Private).Invoke(planner,new object[]{proposal});
        Assert(!((Button)planner.FindName("ImportButton")).IsEnabled,"Unallowed project blocks import");
        draft.Nodes[0].ProjectId="p";
        planner.Close();
        int preImport=calls.Count;
        Invoke(w,"LoadPlannerDraft",draft,new[]{"p"});
        Assert(calls.Count==preImport && !Find<Button>(w,"RunButton").IsEnabled,"Import does not save or run");
        Assert(Find<TextBlock>(w,"DagPreview").Text.Contains("draft-1"),"Lightweight DAG preview");
        Invoke(w,"SaveTemplate",null,new RoutedEventArgs());
        Pump(()=>!(bool)w.GetType().GetField("busy",Private).GetValue(w));
        Assert(savedBody.Contains("expectedConfigRevision = abc"),"Reviewed draft save pins expected configuration revision");
        Assert(!calls.Any(x=>x.StartsWith("POST templates/run"))&&!calls.Any(x=>x.Contains("/enabled")),"Fixture performed no run or activate request");
        w.Close();app.Shutdown();
    }
}