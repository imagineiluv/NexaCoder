using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using NexaSwarmer.Core;

namespace NexaSwarmer.Desktop
{
    public partial class OperationsWindow : Window
    {
        readonly Func<string,HttpMethod,object?,Task<string>> request;
        readonly Action<string> openJob;
        readonly ObservableCollection<WorkflowNodeDraft> nodes = new ObservableCollection<WorkflowNodeDraft>();
        readonly Dictionary<string,string> pendingManualRuns = new Dictionary<string,string>(StringComparer.Ordinal);
        readonly Dictionary<string,int> plannerTimeouts=new Dictionary<string,int>(StringComparer.Ordinal);
        readonly Dictionary<string,string> profileRevisions = new Dictionary<string,string>(StringComparer.Ordinal);
        WorkflowTemplateDto[] templates = Array.Empty<WorkflowTemplateDto>();
        WorkflowTemplateDto? editing; private string? configRevision, proposalConfigRevision; private string[]? proposalAllowedProjects;
        WorkflowNodeDraft? editingNode;
        bool busy, syncing, dirty, closed;
        string performanceQuery = "";
        int groupOffset, runOffset, groupTotal, runTotal;
        const int PageSize = 50;

        public OperationsWindow(Func<string,HttpMethod,object?,Task<string>> request, Action<string> openJob, bool performance = false)
        {
            this.request = request; this.openJob = openJob;
            InitializeComponent();
            NodeGrid.ItemsSource = nodes;
            ScheduleStart.Text = DateTimeOffset.Now.AddMinutes(15).ToString("yyyy-MM-dd HH:mm zzz",CultureInfo.InvariantCulture);
            Tabs.SelectedIndex = performance ? 3 : 0;
            ResetTemplate(null);
            Loaded += async (_, __) => await RefreshCurrent();
            Closing += ClosingWindow; Closed += (_, __) => closed = true;
        }

        async Task<T> Call<T>(string path, HttpMethod method, object? payload = null)
        {
            var raw = await request(path,method,payload);
            return await Task.Run(()=>JsonSerializer.Deserialize<T>(raw,JobStore.Json) ?? throw new InvalidOperationException("Empty API response."));
        }
        async Task Execute(Func<Task> action)
        {
            if(busy)return;
            busy=true; Tabs.IsEnabled=false; Status.Text="Working...";
            try { await action(); }
            catch(Exception ex) { Status.Text="Operation not confirmed. Any visible data may be stale; refresh to reconcile before retrying. " + Limit(ex.Message,280); }
            finally { busy=false;Tabs.IsEnabled=true;UpdateControls(); }
        }
        static string Limit(string? value,int max)=>value==null?"":value.Substring(0,Math.Min(value.Length,max));
        void UpdateControls()
        {
            if(RunButton==null || ScheduleGrid==null || EnableScheduleButton==null || DisableScheduleButton==null || OccurrenceNodes==null || OccurrenceJobButton==null || PerformanceRuns==null || PerfJobButton==null)return;
            if(PlannerButton!=null)PlannerButton.IsEnabled=!busy && !string.IsNullOrWhiteSpace(configRevision) && profileRevisions.Count>0;
            RunButton.IsEnabled = !busy && editing!=null && !dirty && NodeFieldsMatch();
            EnableScheduleButton.IsEnabled = !busy && ScheduleGrid.SelectedItem is ScheduleDto a && !a.Enabled;
            DisableScheduleButton.IsEnabled = !busy && ScheduleGrid.SelectedItem is ScheduleDto b && b.Enabled;
            OccurrenceJobButton.IsEnabled = !busy && OccurrenceNodes.SelectedItem is NodeState row && !string.IsNullOrEmpty(row.JobId);
            PerfJobButton.IsEnabled = !busy && PerformanceRuns.SelectedItem is PerformanceRunDto run && !string.IsNullOrEmpty(run.JobId);
        }
        bool ConfirmDiscard()
        {
            if (!dirty && NodeFieldsMatch()) return true;
            return MessageBox.Show(this,"Discard unsaved template edits?","NexaSwarmer",MessageBoxButton.YesNo,MessageBoxImage.Warning)==MessageBoxResult.Yes;
        }
        void ClosingWindow(object? sender,CancelEventArgs e)
        {
            if (busy || !ConfirmDiscard()) e.Cancel=true;
        }
        void ClosePanel(object sender,RoutedEventArgs e) => Close();
        async void Shortcut(object sender,KeyEventArgs e)
        {
            if(e.Key==Key.F5){e.Handled=true;await RefreshCurrent();}
        }
        async void Refresh(object sender,RoutedEventArgs e)=> await RefreshCurrent();
        async void TabChanged(object sender, SelectionChangedEventArgs e)
        {
            if(!ReferenceEquals(e.OriginalSource,Tabs) || !IsLoaded || busy || Tabs.SelectedIndex==0)return;
            await RefreshCurrent();
        }
        async Task RefreshCurrent()
        {
            if(Tabs.SelectedIndex==0)
            {
                if(!ConfirmDiscard())return;
                await Execute(async()=>{await LoadTemplates(editing?.Id);Status.Text="Templates refreshed. Each revision pins project configuration.";});
            }
            else if(Tabs.SelectedIndex==1) await Execute(LoadOccurrences);
            else if(Tabs.SelectedIndex==2) await Execute(async()=>{await LoadTemplateChoices();await LoadSchedules();});
            else await ApplyPerformanceAsync();
        }
        async Task LoadTemplateChoices()
        {
            var chosen=(ScheduleTemplate.SelectedItem as WorkflowTemplateDto)?.Id;
            templates=await Call<WorkflowTemplateDto[]>("templates",HttpMethod.Get);
            ScheduleTemplate.ItemsSource=templates;
            ScheduleTemplate.SelectedItem=templates.FirstOrDefault(t=>t.Id==chosen)??templates.FirstOrDefault();
        }
        async Task LoadTemplates(string? chosen)
        {
            var config=await Call<ConfigSnapshot>("config",HttpMethod.Get);
            configRevision=config.Revision; profileRevisions.Clear(); plannerTimeouts.Clear();
            foreach(var p in config.Config.Projects.Where(x=>x.AllowTrustedExecution)){profileRevisions[p.Id]=p.Revision();plannerTimeouts[p.Id]=p.StageTimeoutSeconds;}
            ProjectPicker.ItemsSource=profileRevisions.Keys.OrderBy(x=>x,StringComparer.Ordinal).ToArray();
            await LoadTemplateChoices();
            syncing=true;
            try { TemplateList.ItemsSource=templates;TemplateList.SelectedItem=templates.FirstOrDefault(t=>t.Id==chosen); }
            finally {syncing=false;}
            ResetTemplate(TemplateList.SelectedItem as WorkflowTemplateDto);
        }
        void ResetTemplate(WorkflowTemplateDto? value)
        {
            syncing=true;
            try
            {
                editing=value;editingNode=null;proposalConfigRevision=null;proposalAllowedProjects=null;TemplateName.Text=value?.Name??"";
                string provenance=value?.Provenance??"unclassified";
                TemplateProvenance.SelectedItem=TemplateProvenance.Items.OfType<ComboBoxItem>().FirstOrDefault(x=>string.Equals(x.Tag?.ToString(),provenance,StringComparison.OrdinalIgnoreCase));
                nodes.Clear();
                if(value!=null)
                    foreach(var n in value.Nodes)
                        nodes.Add(new WorkflowNodeDraft{Id=n.Id,ProjectId=n.ProjectId,Goal=n.Goal,ProfileRevision=n.ProfileRevision,
                            Dependencies=n.Dependencies.Select(x=>new WorkflowDependencyDraft{NodeId=x.NodeId,Kind=x.Kind}).ToList()});
                NodeGrid.SelectedItem=nodes.FirstOrDefault();
                DisplayNode(NodeGrid.SelectedItem as WorkflowNodeDraft);
                RevisionText.Text=value==null?"New draft":"Saved revision "+value.Revision+" / "+value.Id;
                dirty=false;ValidationText.Text="";UpdateDagPreview();
            }
            finally{syncing=false;}
            UpdateControls();
        }
        void SelectTemplate(object sender,SelectionChangedEventArgs e)
        {
            if(syncing)return;
            if(!ConfirmDiscard())
            {
                syncing=true;TemplateList.SelectedItem=editing;syncing=false;return;
            }
            ResetTemplate(TemplateList.SelectedItem as WorkflowTemplateDto);
        }
        void NewTemplate(object sender,RoutedEventArgs e)
        {
            if(!ConfirmDiscard())return;
            syncing=true;TemplateList.SelectedItem=null;syncing=false;
            ResetTemplate(null);
            TemplateName.Focus();
        }
        void NodeFieldsChanged(object sender,RoutedEventArgs e)
        {
            if(syncing || editingNode==null || NodeId==null || ProjectPicker==null || NodeGoal==null)return;
            UpdateControls();
        }
        void ProvenanceChanged(object sender,SelectionChangedEventArgs e)
        {
            if(syncing || NodeGrid==null)return;dirty=true;UpdateControls();
        }
        void NameChanged(object sender,TextChangedEventArgs e)
        {
            if(syncing || NodeGrid==null)return;dirty=true;UpdateControls();
        }
        bool NodeFieldsMatch()
        {
            return editingNode==null || (NodeId.Text.Trim()==editingNode.Id && (ProjectPicker.SelectedItem as string??"")==editingNode.ProjectId && NodeGoal.Text==editingNode.Goal);
        }
        void MarkDirty()
        {
            dirty=true;ValidationText.Text="Unsaved edits";UpdateDagPreview();UpdateControls();
        }
        void UpdateDagPreview()
        {
            if(DagPreview==null)return;
            var levels=OperationsProjection.Topology(nodes);
            DagPreview.Text=levels.Length==0?"Dependency levels: invalid or empty; validate draft":"Potential readiness levels (not execution order): "+string.Join("  →  ",levels.Select((l,i)=>"L"+(i+1)+" ["+string.Join(", ",l)+"]"));
        }
        void OpenPlanner(object sender,RoutedEventArgs e)
        {
            if(!HasPlannerConfig())return;
            var review=new PlannerWindow(request, configRevision!, profileRevisions.Keys.OrderBy(x=>x,StringComparer.Ordinal).ToArray(),plannerTimeouts){Owner=this};
            if(review.ShowDialog()!=true || review.SelectedDraft==null)return;
            if(!ConfirmDiscard())return;
            LoadPlannerDraft(review.SelectedDraft,review.AllowedProjects);
        }
        void LoadPlannerDraft(ProposalDraftDto draft,string[] allowed)
        {
            var error=OperationsProjection.ValidateProposal(draft,configRevision!,allowed);
            if(error!=null){Status.Text=error;return;}
            syncing=true;TemplateList.SelectedItem=null;syncing=false;
            ResetTemplate(null);
            syncing=true;
            try
            {
                TemplateName.Text=draft.Name;
                foreach(var n in draft.Nodes)nodes.Add(new WorkflowNodeDraft{Id=n.Id,Goal=n.Goal,ProjectId=n.ProjectId,ProfileRevision=n.ProfileRevision,
                    Dependencies=n.Dependencies.Select(x=>new WorkflowDependencyDraft{NodeId=x.NodeId,Kind=x.Kind}).ToList()});
                proposalConfigRevision=draft.ExpectedConfigRevision;proposalAllowedProjects=allowed.ToArray();
                RevisionText.Text="Planner draft — review, edit, validate and save explicitly";
            }
            finally{syncing=false;}
            MarkDirty();Reselect(nodes.FirstOrDefault());
            Status.Text="Draft imported for human review only. No workflow saved or queued.";
        }
        bool HasPlannerConfig()=>!busy && !string.IsNullOrWhiteSpace(configRevision) && profileRevisions.Count>0;
        void CommitNode()
        {
            if(editingNode==null || NodeFieldsMatch())return;
            var old=editingNode.Id;
            editingNode.Id=NodeId.Text.Trim();
            editingNode.ProjectId=ProjectPicker.SelectedItem as string??"";
            editingNode.Goal=NodeGoal.Text;
            editingNode.ProfileRevision=profileRevisions.TryGetValue(editingNode.ProjectId,out var rev)?rev:null;
            if(old!=editingNode.Id)
                foreach(var dep in nodes.SelectMany(n=>n.Dependencies).Where(x=>x.NodeId==old))
                    dep.NodeId=editingNode.Id;
            MarkDirty();
        }
        void DisplayNode(WorkflowNodeDraft? node)
        {
            editingNode=node;
            NodeForm.IsEnabled=node!=null;
            NodeId.Text=node?.Id??"";
            NodeGoal.Text=node?.Goal??"";
            ProjectPicker.ItemsSource=profileRevisions.Keys.Concat(node!=null && !string.IsNullOrEmpty(node.ProjectId) && !profileRevisions.ContainsKey(node.ProjectId)?new[]{node.ProjectId}:Array.Empty<string>()).OrderBy(x=>x,StringComparer.Ordinal).ToArray();
            ProjectPicker.SelectedItem=node?.ProjectId;
            DependencyGrid.ItemsSource=node?.Dependencies;
            DependencyPicker.ItemsSource=nodes.Where(n=>!ReferenceEquals(n,node)).Select(n=>n.Id).ToArray();
            DependencyPicker.SelectedIndex=-1;
        }
        void Reselect(WorkflowNodeDraft? node)
        {
            syncing=true;
            try{NodeGrid.Items.Refresh();NodeGrid.SelectedItem=node;DisplayNode(node);}
            finally{syncing=false;}
            UpdateControls();
        }
        void SelectNode(object sender,SelectionChangedEventArgs e)
        {
            if(syncing)return;
            var selected=NodeGrid.SelectedItem as WorkflowNodeDraft;
            CommitNode();Reselect(selected);
        }
        void AddNode(object sender,RoutedEventArgs e)
        {
            CommitNode();if(nodes.Count>=32){ValidationText.Text="Node limit 32.";return;}
            int n=1;while(nodes.Any(x=>x.Id=="node-"+n))n++;
            string project=profileRevisions.Keys.OrderBy(x=>x,StringComparer.Ordinal).FirstOrDefault()??"";
            var row=new WorkflowNodeDraft{Id="node-"+n,ProjectId=project};
            syncing=true;nodes.Add(row);syncing=false;MarkDirty();Reselect(row);NodeGoal.Focus();
        }
        void RemoveNode(object sender,RoutedEventArgs e)
        {
            CommitNode();if(editingNode==null)return;
            var row=editingNode;
            if(nodes.Any(n=>n.Dependencies.Any(d=>d.NodeId==row.Id)) &&
                MessageBox.Show(this,"Remove this node and all references to it?","Workflow editor",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;
            syncing=true;editingNode=null;nodes.Remove(row);
            foreach(var n in nodes)n.Dependencies.RemoveAll(d=>d.NodeId==row.Id);
            syncing=false;MarkDirty();Reselect(nodes.FirstOrDefault());
        }
        void ApplyNode(object sender,RoutedEventArgs e){CommitNode();Reselect(editingNode);}
        void AddDependency(object sender,RoutedEventArgs e)
        {
            CommitNode();
            if(editingNode==null || DependencyPicker.SelectedItem is not string source || DependencyKind.SelectedItem is not ComboBoxItem item)return;
            if(source==editingNode.Id || !nodes.Any(n=>n.Id==source) || editingNode.Dependencies.Any(d=>d.NodeId==source)) {ValidationText.Text="Invalid or duplicate dependency.";return;}
            if(nodes.Sum(n=>n.Dependencies.Count)>=128){ValidationText.Text="Dependency limit 128.";return;}
            editingNode.Dependencies.Add(new WorkflowDependencyDraft{NodeId=source,Kind=item.Tag?.ToString()??"orderOnly"});
            MarkDirty();Reselect(editingNode);
        }
        void RemoveDependency(object sender,RoutedEventArgs e)
        {
            CommitNode();if(editingNode==null || DependencyGrid.SelectedItem is not WorkflowDependencyDraft dep)return;
            editingNode.Dependencies.Remove(dep);MarkDirty();Reselect(editingNode);
        }
        string? ValidateDraft()
        {
            CommitNode();Reselect(editingNode);
            if(string.IsNullOrWhiteSpace(TemplateName.Text) || TemplateName.Text.Trim().Length>128) return "Template name is required.";
            if(TemplateProvenance.SelectedItem is not ComboBoxItem) return "Select a supported owner-declared provenance.";
            if(proposalConfigRevision!=null && (proposalConfigRevision!=configRevision || proposalAllowedProjects==null || nodes.Any(n=>!proposalAllowedProjects.Contains(n.ProjectId,StringComparer.Ordinal))))return "Planner draft configuration or project allowlist changed. Regenerate before saving.";
            var error=OperationsProjection.Validate(nodes);
            if(error!=null)return error;
            if(nodes.Any(n=>!profileRevisions.ContainsKey(n.ProjectId)))return "Every node must use an enabled project.";
            return null;
        }
        void ValidateTemplate(object sender,RoutedEventArgs e)
        {
            ValidationText.Text=ValidateDraft()??"Structure valid locally. Server validates profile revision and policy.";
        }
        async void SaveTemplate(object sender,RoutedEventArgs e)
        {
            var error=ValidateDraft();if(error!=null){ValidationText.Text=error;return;}
            await Execute(async()=>
            {
                var payload=new {templateId=editing?.Id,expectedRevision=editing?.Revision,name=TemplateName.Text.Trim(),provenance=SelectedTag(TemplateProvenance), expectedConfigRevision=proposalConfigRevision,
                    nodes=nodes.Select(n=>new {n.Id,n.ProjectId,n.Goal,profileRevision=profileRevisions[n.ProjectId],dependencies=n.Dependencies}).ToArray()};
                if(System.Text.Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(payload,JobStore.Json))>64000)
                    throw new InvalidOperationException("Template payload too large; reduce node goals.");
                var saved=await Call<WorkflowTemplateDto>("templates",HttpMethod.Post,payload);
                ResetTemplate(saved);await LoadTemplates(saved.Id);Status.Text="Saved immutable revision "+saved.Revision+".";
            });
        }
        async void RunTemplate(object sender,RoutedEventArgs e)
        {
            if(editing==null || dirty || !NodeFieldsMatch()){ValidationText.Text="Save the edited revision before running.";return;}
            var current=editing;
            if(MessageBox.Show(this,"Queue all nodes in saved revision "+current.Revision+"? Each node still requires independent QA and human approval.","Run workflow",MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)return;
            string key=current.Id+":"+current.Revision;
            if(!pendingManualRuns.TryGetValue(key,out var id))pendingManualRuns[key]=id=Guid.NewGuid().ToString("N");
            await Execute(async()=>
            {
                var result=await Call<OccurrenceDto>("templates/run",HttpMethod.Post,new {templateId=current.Id,revision=current.Revision,requestId=id,confirmed=true});
                pendingManualRuns.Remove(key);
                Tabs.SelectedIndex=1;await LoadOccurrences();OccurrenceGrid.SelectedItem=(OccurrenceGrid.ItemsSource as OccurrenceDto[])?.FirstOrDefault(x=>x.Id==result.Id);
                Status.Text="Run accepted: "+result.Id+" / "+result.State;
            });
        }
        public sealed class NodeState
        {
            public string NodeId {get;set;}="";
            public string State {get;set;}="";
            public string? JobId {get;set;}
            public string Meaning => State switch {
                "waitingIntegration"=>"Requires verified integrated candidate; approval alone is insufficient.",
                "waitingDependency"=>"Waiting for predecessor readiness.",
                "blockedFailedDependency"=>"Blocked by a failed predecessor.",
                "waitingApproval"=>"Candidate awaits human approval.",
                "active"=>"Node job active; inspect job for stage detail.",
                "queued"=>"Queued, not yet executing.",
                _=>State };
        }
        async Task LoadOccurrences()
        {
            string? id=(OccurrenceGrid.SelectedItem as OccurrenceDto)?.Id;
            var rows=await Call<OccurrenceDto[]>("occurrences",HttpMethod.Get);
            OccurrenceGrid.ItemsSource=rows;
            OccurrenceGrid.SelectedItem=rows.FirstOrDefault(r=>r.Id==id)??rows.FirstOrDefault();
            Status.Text="Loaded "+rows.Length+" recent occurrences.";
        }
        void DisplayOccurrence(OccurrenceDto? row)
        {
            if(row==null){OccurrenceNodes.ItemsSource=null;return;}
            OccurrenceNodes.ItemsSource=row.NodeStatuses.Keys.Concat(row.NodeJobs.Keys).Distinct(StringComparer.Ordinal).OrderBy(x=>x,StringComparer.Ordinal)
                .Select(id=>new NodeState{NodeId=id,State=row.NodeStatuses.TryGetValue(id,out var state)?state:"Unreported",JobId=row.NodeJobs.TryGetValue(id,out var job)?job:null}).ToArray();
        }
        void SelectOccurrence(object sender,SelectionChangedEventArgs e)=>DisplayOccurrence(OccurrenceGrid.SelectedItem as OccurrenceDto);
        void SelectOccurrenceNode(object sender,SelectionChangedEventArgs e)=>UpdateControls();
        async void RefreshOccurrence(object sender,RoutedEventArgs e)
        {
            if(OccurrenceGrid.SelectedItem is not OccurrenceDto row)return;
            await Execute(async()=>
            {
                var value=await Call<OccurrenceDto>("occurrences/"+Uri.EscapeDataString(row.Id),HttpMethod.Get);
                DisplayOccurrence(value);Status.Text="Refreshed "+value.Id+" / "+value.State+(string.IsNullOrEmpty(value.Reason)?"":" / "+value.Reason);
            });
        }
        void OpenOccurrenceJob(object sender,RoutedEventArgs e)
        {
            if(OccurrenceNodes.SelectedItem is NodeState row && !string.IsNullOrEmpty(row.JobId))GoToJob(row.JobId!);
        }
        void GoToJob(string id)
        {
            if(!ConfirmDiscard())return;
            dirty=false;editingNode=null;Close();if(closed)openJob(id);
        }
        bool ReadSchedule(out DateTimeOffset start,out int interval,out int count,out int grace)
        {
            start=default;interval=count=grace=0;
            return DateTimeOffset.TryParseExact(ScheduleStart.Text,"yyyy-MM-dd HH:mm zzz",CultureInfo.InvariantCulture,DateTimeStyles.None,out start)
                && int.TryParse(ScheduleInterval.Text,NumberStyles.None,CultureInfo.InvariantCulture,out interval) && interval>=5 && interval<=43200
                && int.TryParse(ScheduleCount.Text,NumberStyles.None,CultureInfo.InvariantCulture,out count) && count>=1 && count<=100
                && int.TryParse(ScheduleGrace.Text,NumberStyles.None,CultureInfo.InvariantCulture,out grace) && grace>=0 && grace<=60 && grace<=interval;
        }
        void ScheduleFieldsChanged(object sender,TextChangedEventArgs e)
        {
            if(SchedulePreview==null || ScheduleStart==null || ScheduleInterval==null || ScheduleCount==null || ScheduleGrace==null)return;
            try
            {
                SchedulePreview.Text=ReadSchedule(out var start,out int interval,out int count,out _)
                    ? string.Join("   |   ",OperationsProjection.Preview(start,interval,count).Select(x=>x.ToString("yyyy-MM-dd HH:mm 'UTC'",CultureInfo.InvariantCulture)))
                    : "Enter yyyy-MM-dd HH:mm +/-offset; interval 5-43200, count 1-100, grace 0-60 and <= interval.";
            }
            catch(ArgumentOutOfRangeException){SchedulePreview.Text="Schedule is outside supported date range.";}
        }
        async Task LoadSchedules()
        {
            var id=(ScheduleGrid.SelectedItem as ScheduleDto)?.Id;
            var rows=await Call<ScheduleDto[]>("schedules",HttpMethod.Get);
            ScheduleGrid.ItemsSource=rows;ScheduleGrid.SelectedItem=rows.FirstOrDefault(x=>x.Id==id)??rows.FirstOrDefault();
            Status.Text="Loaded "+rows.Length+" schedules.";
        }
        void SelectSchedule(object sender,SelectionChangedEventArgs e)=>UpdateControls();
        async void CreateSchedule(object sender,RoutedEventArgs e)
        {
            if(ScheduleTemplate.SelectedItem is not WorkflowTemplateDto t || !ReadSchedule(out var start,out int interval,out int count,out int grace)){
                Status.Text="Select template and enter valid schedule fields.";return;}
            await Execute(async()=>
            {
                var value=await Call<ScheduleDto>("schedules",HttpMethod.Post,new {templateId=t.Id,revision=t.Revision,startUtc=start.ToUniversalTime(),intervalMinutes=interval,maxOccurrences=count,graceMinutes=grace,confirmed=false});
                await LoadSchedules();Status.Text="Saved disabled draft: "+value.Id;
            });
        }
        async void EnableSchedule(object sender,RoutedEventArgs e)=>await SetSchedule(true);
        async void DisableSchedule(object sender,RoutedEventArgs e)=>await SetSchedule(false);
        async Task SetSchedule(bool enabled)
        {
            if(ScheduleGrid.SelectedItem is not ScheduleDto row || row.Enabled==enabled)return;
            if(MessageBox.Show(this,enabled?"Enable this schedule? Due occurrences may be queued within the configured grace. Human approval is never automatic.":"Pause future occurrences? Existing jobs are not stopped.",
                "Schedule control",MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)return;
            await Execute(async()=>
            {
                var value=await Call<ScheduleDto>("schedules/"+Uri.EscapeDataString(row.Id)+"/enabled",HttpMethod.Post,new {expectedVersion=row.Version,enabled,confirmed=true});
                await LoadSchedules();Status.Text="Schedule "+value.Id+" / "+value.Mode;
            });
        }
        static string SelectedTag(ComboBox box)=>(box.SelectedItem as ComboBoxItem)?.Tag?.ToString()??"";
        static string QueryArg(string name,string? value)=>string.IsNullOrWhiteSpace(value)?"":"&"+name+"="+Uri.EscapeDataString(value!);
        async void ApplyPerformance(object sender,RoutedEventArgs e)=>await ApplyPerformanceAsync();
        async Task ApplyPerformanceAsync()
        { if(busy)return;
            var end=DateTimeOffset.UtcNow;
            int days=int.TryParse(SelectedTag(PerfRange),out var n)?n:30;
            performanceQuery="fromUtc="+Uri.EscapeDataString(end.AddDays(-days).ToString("o",CultureInfo.InvariantCulture))+"&toUtc="+Uri.EscapeDataString(end.ToString("o",CultureInfo.InvariantCulture))+
                QueryArg("provenance",SelectedTag(PerfProvenance))+QueryArg("role",SelectedTag(PerfRole))+QueryArg("projectId",PerfProject.Text.Trim())+QueryArg("model",PerfModel.Text.Trim());
            groupOffset=runOffset=0;groupTotal=runTotal=0;
            PerformanceGroups.ItemsSource=null;PerformanceRuns.ItemsSource=null;PerfSummary.Text="Loading...";PerfRunsLabel.Text="Loading observations...";
            await Execute(async()=>{await LoadGroups();await LoadRuns();Status.Text="Observed history loaded. No model configuration changed.";});
        }
        async Task LoadGroups()
        {
            var page=await Call<PerformancePageDto>("performance/summary?"+performanceQuery+"&offset="+groupOffset+"&limit="+PageSize,HttpMethod.Get);
            var selected=PerformanceGroups.SelectedItem as PerformanceGroupDto;PerformanceGroups.ItemsSource=page.Groups;groupTotal=page.Total;
            PerformanceGroups.SelectedItem=page.Groups.FirstOrDefault(g=>selected!=null && g.Role==selected.Role && g.ConfiguredModel==selected.ConfiguredModel && g.ProfileRevision==selected.ProfileRevision && g.Provenance==selected.Provenance)??page.Groups.FirstOrDefault();
            PerfSummary.Text="Groups "+(page.Total==0?0:page.Offset+1)+"-"+Math.Min(page.Offset+page.Groups.Length,page.Total)+" / "+page.Total+" | "+page.SampleCount+" / "+page.MatchedCount+" observed samples"+(page.Truncated?" | BOUNDED SAMPLE - incomplete coverage":"");
        }
        async Task LoadRuns()
        {
            var page=await Call<PerformancePageDto>("performance/runs?"+performanceQuery+"&offset="+runOffset+"&limit="+PageSize,HttpMethod.Get);
            PerformanceRuns.ItemsSource=page.Rows;runTotal=page.Total;
            PerfRunsLabel.Text="Runs "+(page.Total==0?0:page.Offset+1)+"-"+Math.Min(page.Offset+page.Rows.Length,page.Total)+" / "+page.Total+(page.Truncated?" | BOUNDED SAMPLE":"");
        }
        async void PrevGroups(object sender,RoutedEventArgs e){if(busy||groupOffset==0||performanceQuery.Length==0)return;groupOffset=Math.Max(0,groupOffset-PageSize);await Execute(LoadGroups);}
        async void NextGroups(object sender,RoutedEventArgs e){if(busy||groupOffset+PageSize>=groupTotal||performanceQuery.Length==0)return;groupOffset+=PageSize;await Execute(LoadGroups);}
        async void PrevRuns(object sender,RoutedEventArgs e){if(busy||runOffset==0||performanceQuery.Length==0)return;runOffset=Math.Max(0,runOffset-PageSize);await Execute(LoadRuns);}
        async void NextRuns(object sender,RoutedEventArgs e){if(busy||runOffset+PageSize>=runTotal||performanceQuery.Length==0)return;runOffset+=PageSize;await Execute(LoadRuns);}
        void SelectPerformanceGroup(object sender,SelectionChangedEventArgs e)
        {
            if(PerformanceGroupDetail==null)return;
            PerformanceGroupDetail.Text=PerformanceGroups.SelectedItem is PerformanceGroupDto group?
                "Completed "+group.Passed+" pass / "+group.Failed+" fail | Interrupted / cancelled / unmeasured "+group.Other+
                " | Prompt / output tokens "+group.Tokens+" ("+group.TokenCoverage+") | Wall duration "+group.Duration :
                "Select a group for outcome counts, token coverage and wall duration.";
        }
        void SelectPerformanceRun(object sender,SelectionChangedEventArgs e)=>UpdateControls();
        void OpenPerformanceJob(object sender,RoutedEventArgs e)
        {
            if(PerformanceRuns.SelectedItem is PerformanceRunDto row && !string.IsNullOrEmpty(row.JobId))GoToJob(row.JobId);
        }
    }
}