using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using NexaSwarmer.Core;

namespace NexaSwarmer.Desktop
{
    public partial class PlannerWindow : Window
    {
        readonly Func<string,HttpMethod,object?,Task<string>> request;
        readonly string configRevision;
        readonly DispatcherTimer poll=new DispatcherTimer{Interval=TimeSpan.FromSeconds(2)};
        readonly string[] projects; readonly IReadOnlyDictionary<string,int>? projectTimeouts;
        WorkflowProposalDto? current;
        string[] allowed=Array.Empty<string>();
        bool busy, closed, imported, uncertainSubmission;
        public ProposalDraftDto? SelectedDraft {get;private set;}
        public string[] AllowedProjects => allowed.ToArray();
        public sealed class ProjectChoice
        {
            public string Id {get;set;}="";
            public bool Allowed {get;set;}
        }
        public PlannerWindow(Func<string,HttpMethod,object?,Task<string>> request,string expectedConfigRevision,string[] enabledProjects,IReadOnlyDictionary<string,int>? projectTimeouts=null)
        {
            this.request=request;configRevision=expectedConfigRevision;this.projectTimeouts=projectTimeouts;
            projects=enabledProjects.Distinct(StringComparer.Ordinal).OrderBy(x=>x,StringComparer.Ordinal).ToArray();
            InitializeComponent();
            PlannerProject.ItemsSource=projects;PlannerProject.SelectedIndex=projects.Length>0?0:-1;
            AllowedList.ItemsSource=projects.Select(x=>new ProjectChoice{Id=x}).ToArray();
            poll.Tick+=async (_,__)=>await Poll();
            Closing+=OnClosing;Closed+=(_,__)=>{closed=true;poll.Stop();};
            UpdateButtons();
        }
        int MaxTimeout(string project)=>projectTimeouts!=null && projectTimeouts.TryGetValue(project,out int limit)?Math.Min(120,limit):120;
        void PlannerProjectChanged(object sender,System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if(TimeoutLabel==null || TimeoutSeconds==null || PlannerProject.SelectedItem is not string project)return;
            int max=MaxTimeout(project);TimeoutLabel.Text="Timeout seconds (5-"+max+")";
            if(int.TryParse(TimeoutSeconds.Text,out int t) && t>max && max>=5)TimeoutSeconds.Text=max.ToString(CultureInfo.InvariantCulture);
        }
        static bool Active(WorkflowProposalDto? p)=>p?.State=="queued" || p?.State=="running";
        void UpdateButtons()
        {
            Inputs.IsEnabled=!busy && !Active(current) && !uncertainSubmission;
            GenerateButton.IsEnabled=Inputs.IsEnabled && projects.Length>0 && !string.IsNullOrWhiteSpace(configRevision);
            CancelProposalButton.IsEnabled=!busy && Active(current);
            ImportButton.IsEnabled=!busy && current?.State=="ready" && current.Draft!=null &&
                OperationsProjection.ValidateProposal(current.Draft,configRevision,allowed)==null;
        }
        async Task<T> Call<T>(string route,HttpMethod method,object? data=null)
        {
            string json=await request(route,method,data);
            return await Task.Run(()=>JsonSerializer.Deserialize<T>(json,JobStore.Json)??throw new InvalidOperationException("Invalid API response."));
        }
        void Apply(WorkflowProposalDto value)
        {
            if(!Guid.TryParseExact(value.Id,"N",out _) || value.ExpectedConfigRevision!=configRevision ||
                (current!=null && value.Id!=current.Id) || (value.State!="queued"&&value.State!="running"&&value.State!="ready"&&value.State!="failed"&&value.State!="cancelled"))
                throw new InvalidOperationException("Invalid or stale proposal receipt.");
            current=value;ProposalModel.Text=string.IsNullOrWhiteSpace(value.ConfiguredModel)?"Configured model not reported":"Configured model: "+value.ConfiguredModel;
            ProposalStatus.Text=value.State switch {
                "queued"=>"Queued for planner worker.",
                "running"=>"Planner request running. No workflow has been saved.",
                "ready"=>"Proposal ready; validate and import for review.",
                "cancelled"=>"Proposal cancelled.",
                _=>"Proposal failed: "+(value.ErrorCode??"unreported")};
            if(value.State=="ready")
            {
                var error=OperationsProjection.ValidateProposal(value.Draft,configRevision,allowed);
                if(error!=null){ProposalStatus.Text=error;DraftNodes.ItemsSource=null;TopologyText.Text="Invalid draft; import blocked.";}
                else
                {
                    DraftNodes.ItemsSource=value.Draft!.Nodes;
                    TopologyText.Text="Potential readiness levels: "+string.Join("  →  ",OperationsProjection.Topology(value.Draft.Nodes).Select((l,i)=>"L"+(i+1)+" ["+string.Join(", ",l)+"]"));
                }
            }
            else {DraftNodes.ItemsSource=null;TopologyText.Text="No validated DAG.";}
            if(Active(current))poll.Start();else poll.Stop();UpdateButtons();
        }
        async void Generate(object sender,RoutedEventArgs e)
        {
            if(busy || Active(current) || uncertainSubmission)return;
            string name=DraftName.Text.Trim(),goal=DraftGoal.Text.Trim();
            if(string.IsNullOrWhiteSpace(name)||name.Length>128||DraftName.Text.Any(char.IsControl))
            {ProposalStatus.Text="Enter a name of 1-128 characters without control characters.";DraftName.Focus();return;}
            if(string.IsNullOrWhiteSpace(goal)||DraftGoal.Text.Length>8000||DraftGoal.Text.Any(c=>char.IsControl(c)&&c!='\r'&&c!='\n'&&c!='\t'))
            {ProposalStatus.Text="Enter a goal of 1-8,000 characters without forbidden control characters.";DraftGoal.Focus();return;}
            if(PlannerProject.SelectedItem is not string planner ||
                !int.TryParse(TimeoutSeconds.Text,NumberStyles.None,CultureInfo.InvariantCulture,out int timeout) || timeout<5 || timeout>MaxTimeout(planner))
            {ProposalStatus.Text="Select a planner project and a timeout within the selected project limit.";TimeoutSeconds.Focus();return;}
            var allow=(AllowedList.ItemsSource as ProjectChoice[]??Array.Empty<ProjectChoice>()).Where(x=>x.Allowed).Select(x=>x.Id).ToArray();
            if(allow.Length<1||allow.Length>32){ProposalStatus.Text="Explicitly check 1-32 allowed projects.";AllowedList.Focus();return;}
            var submission=new WorkflowProposalRequest{Name=name,Goal=goal,PlannerProjectId=planner,AllowedProjectIds=allow.ToList(),ExpectedConfigRevision=configRevision,TimeoutSeconds=timeout};
            try{submission.Validate();}
            catch(ArgumentException){ProposalStatus.Text="Project IDs or configuration revision are invalid. Reopen Operations and refresh settings before requesting a draft.";return;}
            if(MessageBox.Show(this,"Request a review-only AI proposal with the selected project's configured model? Only the goal and bounded allowed project selection will be submitted (no workflow execution).",
                "Generate AI draft",MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)return;
            allowed=allow;current=null;busy=true;uncertainSubmission=false;DraftNodes.ItemsSource=null;TopologyText.Text="No validated DAG.";
            ProposalStatus.Text="Submitting planner request...";UpdateButtons();
            try
            {
                var value=await Call<WorkflowProposalDto>("workflows/proposals",HttpMethod.Post,submission);
                if(!closed)Apply(value);
            }
            catch(Exception)
            {
                // Without a returned ID the operator cannot prove whether a generation was accepted.
                uncertainSubmission=true;ProposalStatus.Text="Submission not confirmed. No draft imported. Do not retry blindly; close after checking server status.";
            }
            finally {busy=false;if(!closed)UpdateButtons();}
        }
        async Task Poll()
        {
            if(closed || busy || !Active(current))return;
            busy=true;UpdateButtons();
            try{var value=await Call<WorkflowProposalDto>("workflows/proposals/"+Uri.EscapeDataString(current!.Id),HttpMethod.Get);if(!closed)Apply(value);}
            catch(Exception){ProposalStatus.Text="Proposal status unavailable; last state is stale. Waiting for a confirmed result.";}
            finally{busy=false;if(!closed)UpdateButtons();}
        }
        async void CancelProposal(object sender,RoutedEventArgs e)
        {
            if(busy||!Active(current))return;
            busy=true;UpdateButtons();
            try{var value=await Call<WorkflowProposalDto>("workflows/proposals/"+Uri.EscapeDataString(current!.Id)+"/cancel",HttpMethod.Post);if(!closed)Apply(value);}
            catch(Exception){ProposalStatus.Text="Cancel not confirmed; waiting for server state.";}
            finally{busy=false;if(!closed)UpdateButtons();}
        }
        void Import(object sender,RoutedEventArgs e)
        {
            if(busy || current?.State!="ready" || OperationsProjection.ValidateProposal(current.Draft,configRevision,allowed)!=null)return;
            SelectedDraft=current.Draft;imported=true;DialogResult=true;
        }
        void ClosePanel(object sender,RoutedEventArgs e)=>Close();
        void OnClosing(object? sender,CancelEventArgs e)
        {
            if(imported)return;
            if(busy){e.Cancel=true;return;}
            if((Active(current)||uncertainSubmission) && MessageBox.Show(this,"Closing does not cancel an outstanding AI proposal. No workflow will be saved or queued. Close anyway?",
                "Close planner",MessageBoxButton.YesNo,MessageBoxImage.Warning)!=MessageBoxResult.Yes)e.Cancel=true;
        }
    }
}