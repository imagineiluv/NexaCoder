using System;
using System.Diagnostics;
using System.Globalization;
using System.Windows.Data;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Threading;
using NexaSwarmer.Core;
namespace NexaSwarmer.Desktop
{
    public partial class MainWindow : Window
    {
        readonly string root = Path.GetFullPath(Environment.GetEnvironmentVariable("NEXASWARMER_DATA_DIR") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexaSwarmer"));
        readonly HttpClient client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(5) };
        readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        readonly DispatcherTimer filterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        readonly Func<string,HttpMethod,object?,Task<string>>? mockTransport;
        bool busy;
        bool hasConnected;
        bool connectedNow;
        string lastJobRevision = ""; private Job[] snapshot = Array.Empty<Job>(); private string? selectedJobId; private bool updatingRows;
        private int pageOffset,pageTotal; private Job? selectedDetail; private bool detailCurrent, refreshPending, operationsOpen, closed; private long boardGeneration;
        public MainWindow() : this(null) { }
        public MainWindow(Func<string,HttpMethod,object?,Task<string>>? mockTransport)
        {
            this.mockTransport=mockTransport;
            InitializeComponent();
            ShowRoleCards(null);
            Projects.SelectionChanged += async (_, __) => { if (TeamView.Visibility == Visibility.Visible) await RefreshTeam(); };
            timer.Tick += async (_, __) => { if (!operationsOpen && BoardView.Visibility==Visibility.Visible) await Reload(); };
            filterTimer.Tick += async (_, __) => { filterTimer.Stop(); await Reload(); };
            Loaded += async (_, __) => { await Reload(); timer.Start(); };
            Closed += (_, __) => { closed=true; timer.Stop(); filterTimer.Stop(); client.Dispose(); };
        }
        async Task<T> Call<T>(string route, HttpMethod method, object? data = null, bool longOperation = false)
        {
            if (mockTransport != null) return JsonSerializer.Deserialize<T>(await mockTransport(route,method,data),JobStore.Json)!;
            var cfg = JsonSerializer.Deserialize<ServerConfig>(File.ReadAllText(Path.Combine(root, "server.json")), JobStore.Json) ?? throw new IOException("설정 파일을 읽을 수 없습니다.");
            if (cfg.Port < 1024 || cfg.Port > 65535) throw new IOException("잘못된 포트.");
            using var req = new HttpRequestMessage(method, "http://127.0.0.1:" + cfg.Port + "/api/v1/" + route);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", File.ReadAllText(Path.Combine(root, "local.token")).Trim());
            if (data != null) req.Content = new StringContent(JsonSerializer.Serialize(data, JobStore.Json), Encoding.UTF8, "application/json");
            using var longer = longOperation ? new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(90) } : null; using var result = await (longer ?? client).SendAsync(req);
            if (!result.IsSuccessStatusCode)
            {
                if (result.StatusCode == System.Net.HttpStatusCode.Conflict && route == "config") throw new InvalidOperationException("다른 설정 변경 또는 진행 중 업무가 있습니다. 업무 완료/취소 후 설정을 다시 여세요.");
                if (result.StatusCode == System.Net.HttpStatusCode.BadRequest && route == "jobs") throw new InvalidOperationException("업무를 등록하지 않았습니다. 프로젝트 설정, 독립 테스트 보호 경로 및 모델 키 환경변수(서버 시작 시 적용)를 확인하세요.");
                throw new InvalidOperationException("서버 응답: " + result.StatusCode);
            }
            var payload = await result.Content.ReadAsStringAsync(); return await Task.Run(() => JsonSerializer.Deserialize<T>(payload, JobStore.Json)!);
        }
        public sealed class BoardCounts
        {
            public int Queued { get; set; }
            public int Running { get; set; }
            public int Cancelling { get; set; }
            public int Approval { get; set; }
            public int Interrupted { get; set; }
            public int Failed { get; set; }
            public int Approved { get; set; }
            public int Cancelled { get; set; }
        }
        public sealed class BoardPage
        {
            public int Total { get; set; }
            public int AllTotal { get; set; }
            public int Offset { get; set; }
            public int Limit { get; set; }
            public bool Compact { get; set; }
            public BoardCounts? Counts { get; set; }
            public Job[] Jobs { get; set; } = Array.Empty<Job>();
        }
        string StatusFilterValue => (StatusFilter.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "All";
        static bool SameSummary(Job a,Job b) => a.Id==b.Id && a.UpdatedUtc==b.UpdatedUtc && a.Stage==b.Stage &&
            a.Lease==b.Lease && a.CandidateSha==b.CandidateSha && a.VerifiedSha==b.VerifiedSha;
        Job? CurrentDetail()
        {
            return connectedNow && detailCurrent && selectedDetail!=null && Jobs.SelectedItem is Job row && SameSummary(selectedDetail,row) ? selectedDetail : null;
        }
        async Task Reload()
        {
            if(closed || operationsOpen || BoardView.Visibility!=Visibility.Visible)return;
            if(busy){refreshPending=true;return;}
            busy=true;refreshPending=false;filterTimer.Stop();
            long generation=boardGeneration;
            string query=SearchJobs.Text, filter=StatusFilterValue;
            int offset=pageOffset;
            try
            {
                var currentProject=Projects.SelectedItem as string;
                var projects=await Call<string[]>("projects",HttpMethod.Get);
                if(closed || operationsOpen || BoardView.Visibility!=Visibility.Visible || generation!=boardGeneration)return;
                if (!(Projects.ItemsSource is string[] current) || !current.SequenceEqual(projects))
                {Projects.ItemsSource=projects; Projects.SelectedItem=projects.Contains(currentProject)?currentProject:projects.FirstOrDefault();}
                var page=await Call<BoardPage>(DashboardProjection.PageQuery(offset,query,filter),HttpMethod.Get);
                if(closed || operationsOpen || BoardView.Visibility!=Visibility.Visible || generation!=boardGeneration)return;
                if(page==null || !page.Compact || page.Counts==null || page.Offset!=offset || page.Limit!=50 ||
                    page.Total<0 || page.AllTotal<page.Total || page.Jobs==null || page.Jobs.Length>50 ||
                    page.Jobs.Any(j=>j.History.Count!=0))throw new InvalidDataException("Compact page not supported.");
                pageTotal=page.Total;
                if(offset>0 && offset>=pageTotal)
                {
                    pageOffset=pageTotal==0?0:((pageTotal-1)/50)*50;
                    boardGeneration++;refreshPending=true;return;
                }
                snapshot=page.Jobs;
                connectedNow=true;hasConnected=true;
                TotalCount.Text=page.AllTotal.ToString(CultureInfo.InvariantCulture);
                var counts=page.Counts;
                ActiveCount.Text=((long)counts.Running+counts.Cancelling).ToString(CultureInfo.InvariantCulture);
                QueuedCount.Text=counts.Queued.ToString(CultureInfo.InvariantCulture);
                AttentionCount.Text=((long)counts.Approval+counts.Interrupted+counts.Failed).ToString(CultureInfo.InvariantCulture);
                ApprovedCount.Text=counts.Approved.ToString(CultureInfo.InvariantCulture);
                ApplyFilter();
                FilterCount.Text=(pageTotal==0?0:offset+1)+"-"+Math.Min(offset+snapshot.Length,pageTotal)+" / "+pageTotal+" matching jobs";
                PageLabel.Text="Page "+(offset/50+1)+" / "+Math.Max(1,((long)pageTotal+49)/50);
                PreviousJobs.IsEnabled=offset>0;NextJobs.IsEnabled=offset+50<pageTotal;
                if(Jobs.SelectedItem is Job row)
                {
                    if(!detailCurrent || selectedDetail==null || !SameSummary(selectedDetail,row))
                    {
                        detailCurrent=false;selectedDetail=null;RenderSelected();
                        var id=row.Id;
                        var detail=await Call<Job>("jobs/"+Uri.EscapeDataString(id),HttpMethod.Get);
                        if(closed || operationsOpen || BoardView.Visibility!=Visibility.Visible || generation!=boardGeneration || Jobs.SelectedItem is not Job selected || selected.Id!=id)return;
                        if(detail==null || !SameSummary(detail,selected))
                        { NextActionText.Text="Job changed during refresh. Await next snapshot before taking action."; return; }
                        selectedDetail=detail;detailCurrent=true;RenderSelected();
                    }
                    await RefreshProgress();
                }
                else {detailCurrent=false;selectedDetail=null;RenderSelected();}
                if(closed || operationsOpen || BoardView.Visibility!=Visibility.Visible || generation!=boardGeneration)return;
                LastSync.Text="Updated "+DateTime.Now.ToString("HH:mm:ss");
                Connection.Foreground=(Brush)new BrushConverter().ConvertFromString("#7FD88F")!;
                Connection.Text="Server connected";
                Status.Text="Local API | "+projects.Length+" projects | "+page.AllTotal+" total jobs";
            }
            catch(Exception)
            {
                if(closed)return;
                connectedNow=false;detailCurrent=false;
                LiveProgress.Text="Progress unavailable; snapshot is stale.";
                LastSync.Text="STALE | "+LastSync.Text.Replace("STALE | ","");
                Connection.Text=hasConnected?"Disconnected / stale":"Server unavailable";
                Connection.Foreground=(Brush)new BrushConverter().ConvertFromString("#F5A742")!;
                Status.Text="Refresh to reconcile the compact page and selected job.";
                RenderSelected();PreviousJobs.IsEnabled=false;NextJobs.IsEnabled=false;
            }
            finally
            {
                busy=false;
                if(!closed && refreshPending && !operationsOpen){refreshPending=false;filterTimer.Start();}
            }
        }
        public sealed class ProgressReport
        {
            public Stage Stage { get; set; }
            public string? ExecutionId { get; set; }
            public DateTimeOffset UpdatedUtc { get; set; }
            public long? ElapsedMilliseconds { get; set; }
            public string? ToolName { get; set; }
            public string? RelativePath { get; set; }
            public int? Steps { get; set; }
            public long? PromptTokens { get; set; }
            public long? CompletionTokens { get; set; }
        }
        async Task RefreshProgress()
        {
            if (CurrentDetail() is not Job j || j.Lease == null) return;
            try
            {
                var report = await Call<ProgressReport>("jobs/" + j.Id + "/progress", HttpMethod.Get);
                if (report == null || report.ExecutionId != j.Lease || report.Stage != j.Stage ||
                    CurrentDetail() is not Job current || current.Id != j.Id || current.Lease != j.Lease ||
                    report.UpdatedUtc == default || report.UpdatedUtc > DateTimeOffset.UtcNow.AddSeconds(5))
                    return;
                var delay = DateTimeOffset.UtcNow - report.UpdatedUtc;
                string age = delay.TotalSeconds > 12 ? "Last report (stale) " : "Last report ";
                LiveProgress.Text = age + report.UpdatedUtc.ToLocalTime().ToString("HH:mm:ss") +
                    " | " + (report.ToolName ?? "Working") +
                    (string.IsNullOrWhiteSpace(report.RelativePath) ? "" : " | " + report.RelativePath) +
                    (report.Steps.HasValue ? " | steps " + report.Steps : "") +
                    (report.ElapsedMilliseconds >= 0 ? " | " + (report.ElapsedMilliseconds.Value / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + " s" : "") +
                    (report.PromptTokens >= 0 && report.CompletionTokens >= 0 ? " | tokens " + report.PromptTokens + " / " + report.CompletionTokens : "");
            }
            catch (Exception)
            {
                if (CurrentDetail() is Job current && current.Id == j.Id && current.Lease == j.Lease)
                    LiveProgress.Text = "Active lease; live progress not reported.";
            }
        }
        void InvalidateBoard()
        {
            boardGeneration++;detailCurrent=false;selectedDetail=null;RenderSelected();
            filterTimer.Stop();filterTimer.Start();
        }
        void FilterChanged(object sender, RoutedEventArgs e)
        {
            if (Jobs == null || SearchJobs == null || StatusFilter == null || FilterCount == null) return;
            pageOffset=0;InvalidateBoard();
        }
        void PrevPage(object sender,RoutedEventArgs e){if(pageOffset==0)return;pageOffset=Math.Max(0,pageOffset-50);InvalidateBoard();}
        void NextPage(object sender,RoutedEventArgs e){if(pageOffset+50>=pageTotal)return;pageOffset+=50;InvalidateBoard();}
        void ApplyFilter()
        {
            var revision=DashboardProjection.Revision(snapshot,SearchJobs.Text,StatusFilterValue)+"|"+pageOffset;
            if(revision==lastJobRevision)return;
            var desired=selectedJobId;
            var previous=Jobs.SelectedItem as Job;
            updatingRows=true;
            try
            {
                Jobs.ItemsSource=snapshot;
                Jobs.SelectedItem=snapshot.FirstOrDefault(j=>j.Id==desired)??snapshot.FirstOrDefault(j=>j.Id==previous?.Id)??snapshot.FirstOrDefault();
                if(desired==null && Jobs.SelectedItem is Job chosen)selectedJobId=chosen.Id;
                lastJobRevision=revision;
            }
            finally{updatingRows=false;}
        }
        void DetailSizeChanged(object sender,SizeChangedEventArgs e)
        { if(SummaryScroll!=null)SummaryScroll.MaxHeight=Math.Max(90,e.NewSize.Height*0.43); }
        async void OnShortcut(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.F5) { e.Handled = true; await Reload(); }
            else if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
            { e.Handled = true; SelectView(false); SearchJobs.Focus(); SearchJobs.SelectAll(); }
        }
        void OpenWorkflows(object sender, RoutedEventArgs e) => OpenOperations(false);
        void OpenPerformance(object sender, RoutedEventArgs e) => OpenOperations(true);
        void OpenOperations(bool performance)
        {
            var panel = new OperationsWindow(async (route, method, data) => (await Call<JsonElement>(route, method, data)).GetRawText(), OpenObservedJob, performance) { Owner = this };
            operationsOpen=true;boardGeneration++;detailCurrent=false;RenderSelected();try{panel.ShowDialog();}finally{operationsOpen=false;filterTimer.Start();}
        }
        async void OpenObservedJob(string id)
        {
            SelectView(false);
            selectedJobId = id; lastJobRevision = ""; pageOffset=0;
            StatusFilter.SelectedIndex = 0; SearchJobs.Text = id;
            InvalidateBoard();
            await Reload();
        }
        async void ShowBoard(object sender, RoutedEventArgs e) { SelectView(false); await Reload(); }
        async void ShowTeam(object sender, RoutedEventArgs e) { SelectView(true); await RefreshTeam(); }
        void SelectView(bool team)
        {
            BoardView.Visibility = team ? Visibility.Collapsed : Visibility.Visible;
            TeamView.Visibility = team ? Visibility.Visible : Visibility.Collapsed;
            TitleText.Text = team ? "개발팀 관리" : "개발 운영 센터";
            SubtitleText.Text = team ? "기본 개발팀의 역할과 실행 범위를 확인합니다." : "개발 목표부터 독립 검증과 승인까지 한곳에서 관리합니다.";
            var on = (Brush)new BrushConverter().ConvertFromString("#243E42")!;
            var edge = (Brush)new BrushConverter().ConvertFromString("#34645E")!;
            BoardNav.Background = team ? Brushes.Transparent : on;
            BoardNav.BorderBrush = team ? Brushes.Transparent : edge;
            TeamNav.Background = team ? on : Brushes.Transparent;
            TeamNav.BorderBrush = team ? edge : Brushes.Transparent;
        }
        async void Refresh(object sender, RoutedEventArgs e) => await Reload();
        void StartServer(object sender, RoutedEventArgs e)
        {
            try { Process.Start(new ProcessStartInfo(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "NexaSwarmer.Server.exe")) { UseShellExecute = false, CreateNoWindow = true }); Status.Text = "서버 시작 요청됨."; }
            catch (Exception ex) { MessageBox.Show(ex.Message, "서버 시작 실패"); }
        }
        async void OpenSettings(object sender, RoutedEventArgs e)
        {
            if (busy) { Status.Text = "서버 조회 중입니다. 잠시 후 다시 선택하세요."; return; }
            busy = true;
            try
            {
                if (!connectedNow)
                {
                    MessageBox.Show(this, "로컬 서버를 먼저 시작한 후 프로젝트 설정을 여세요.", "프로젝트 설정");
                    return;
                }
                var snapshot = await Call<ConfigSnapshot>("config", HttpMethod.Get);
                var dialog = new SettingsWindow(snapshot, next => Call<ConfigSnapshot>("config", HttpMethod.Put, next), request => Call<ModelProbeResult>("model-probe", HttpMethod.Post, request)) { Owner = this };
                if (dialog.ShowDialog() == true) Status.Text = "설정이 저장되었습니다.";
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "설정 열기 실패"); }
            finally { busy = false; await Reload(); if (TeamView.Visibility == Visibility.Visible) await RefreshTeam(); }
        }
        async Task RefreshTeam()
        {
            try
            {
                var project = Projects.SelectedItem as string;
                var snapshot = await Call<ConfigSnapshot>("config", HttpMethod.Get);
                if ((Projects.SelectedItem as string) == project)
                    ShowRoleCards(snapshot.Config.Projects.FirstOrDefault(p => p.Id == project));
            }
            catch { ShowRoleCards(null); }
        }
        void ShowRoleCards(ProjectProfile? profile)
        {
            TeamTitle.Text = profile == null ? "소프트웨어 개발팀 · 프로젝트 미선택" : (profile.TeamName ?? "소프트웨어 개발팀") + " · " + profile.Id;
            string Model(Stage stage, string mode)
            {
                if (profile == null) return mode + " · 프로젝트 미선택";
                if (stage == Stage.QaPlan && !profile.EnableQaPlan) return "미사용 · 프로젝트 설정에서 활성화";
                return mode + " · " + profile.ModelFor(stage).Model + (profile.RoleModels.ContainsKey(stage) ? " (독립 연결)" : " (기본 모델)");
            }
            TeamRoles.ItemsSource = new[]
            {
                new { Badge = "PM", Name = profile?.GuidanceFor(Stage.Plan).DisplayName ?? "PM / Architect", Detail = "요구사항을 분석하고 구현 계획과 수용 기준을 작성합니다.", Mode = Model(Stage.Plan, "읽기 전용") },
                new { Badge = "QAD", Name = profile?.GuidanceFor(Stage.QaPlan).DisplayName ?? "QA Designer", Detail = "구현 전 독립적으로 시험 항목, 경계 조건과 실패 시나리오를 설계합니다. 실제 시험 증거와는 구별됩니다.", Mode = Model(Stage.QaPlan, "읽기 전용") },
                new { Badge = "DEV", Name = profile?.GuidanceFor(Stage.Develop).DisplayName ?? "Developer", Detail = "소스 작업은 독립 Git Worktree에서 수행하고 결과를 로컬 커밋으로 남깁니다.", Mode = Model(Stage.Develop, "제한된 편집") },
                new { Badge = "QA", Name = "QA Tester", Detail = "소스 변경 없이 승인된 시험 명령을 실행하고 TRX, 결과 해시, 정확한 커밋을 기록합니다.", Mode = "결정론적 시험 Worker" },
                new { Badge = "REV", Name = profile?.GuidanceFor(Stage.Review).DisplayName ?? "Reviewer", Detail = "독립 모델로 변경 내역과 품질·보안·검증 약화 여부를 확인합니다.", Mode = Model(Stage.Review, "읽기 전용") },
                new { Badge = "REL", Name = "Release Approval", Detail = "검증된 후보를 담당자가 승인합니다. 이 미리보기는 원격 병합하지 않습니다.", Mode = "사람 승인 · 원격 변경 없음" }
            };
        }
        async void CreateJob(object sender, RoutedEventArgs e)
        {
            if (!connectedNow || busy || Projects.SelectedItem is not string p || string.IsNullOrWhiteSpace(Goal.Text)) return;
            busy = true;
            try { await Call<Job>("jobs", HttpMethod.Post, new { projectId = p, goal = Goal.Text, provenance = (JobProvenance.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "unclassified" }); Goal.Clear(); }
            catch (Exception ex) { MessageBox.Show(ex.Message); }
            finally { busy = false; await Reload(); }
        }
        public sealed class StageCard { public string Label { get; set; } = ""; public string State { get; set; } = ""; public string Shade { get; set; } = ""; }
        void SetStages(Job? job)
        {
            var stages = job?.RequiresQaPlan == true ? new[] { Stage.Plan, Stage.QaPlan, Stage.Develop, Stage.Test, Stage.Review, Stage.AwaitingApproval } : new[] { Stage.Plan, Stage.Develop, Stage.Test, Stage.Review, Stage.AwaitingApproval };
            var labels = stages.Select((stage, i) => (i + 1).ToString("00") + "  " + (stage == Stage.AwaitingApproval ? "승인" : stage == Stage.Test ? "QA" : StageName(stage))).ToArray();
            Stages.ItemsSource = stages.Select((stage, i) =>
            {
                var last = job?.History.LastOrDefault(h => h.Stage == stage);
                string state = DashboardProjection.StepState(job, stage);
                string shade = state == "Running" || state == "Repair running" ? "#25466B" :
                    state == "Complete" ? "#284633" :
                    state == "Interrupted" || state == "Attention" || state == "Cancelled" ? "#68343D" :
                    state == "Queued" || state == "Repair queued" || state == "Approval" || state == "Recheck" || state == "Cancelling" ? "#593E22" : "#303030";
                return new StageCard { Label = labels[i], State = state, Shade = shade };
            }).ToArray();
        }
        public sealed class HistoryCard
        {
            public string Headline { get; set; } = "";
            public string Time { get; set; } = "";
            public string Detail { get; set; } = "";
            public string DotColor { get; set; } = "";
        }
        static string StageName(Stage stage)
        {
            switch (stage)
            {
                case Stage.Plan: return "계획";
                case Stage.QaPlan: return "QA 설계";
                case Stage.Develop: return "개발";
                case Stage.Test: return "QA 검증";
                case Stage.Review: return "리뷰";
                case Stage.AwaitingApproval: return "승인 대기";
                case Stage.Approved: return "검증 · 승인 완료";
                case Stage.Interrupted: return "실행 중단 · 결과 미확정";
                case Stage.Failed: return "검증 실패";
                case Stage.Cancelled: return "취소";
                default: return stage.ToString();
            }
        }
        static string Usage(StageResult result)
        {
            if (result.RoleModel == null) return result.ElapsedMilliseconds.HasValue ? "\n소요 " + (result.ElapsedMilliseconds.Value / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + "초" : "";
            return "\n모델 " + result.RoleModel + " · " + (result.Steps?.ToString() ?? "?") + " 단계 · 토큰 " + (result.PromptTokens.HasValue && result.CompletionTokens.HasValue ? result.PromptTokens + " / " + result.CompletionTokens : "미보고") + " · " + (result.ElapsedMilliseconds.HasValue ? (result.ElapsedMilliseconds.Value / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + "초" : "시간 미기록");
        }
        static string Preview(string? text,int max) => string.IsNullOrEmpty(text)?"":text!.Length<=max?text:text.Substring(0,max)+" … [preview]";
        static string ShortSha(string? sha) => string.IsNullOrEmpty(sha) ? "—" : sha!.Substring(0, Math.Min(12, sha.Length));
        void Selected(object sender,SelectionChangedEventArgs e)
        {
            if(updatingRows || NextActionText==null || QaEvidenceText==null)return;
            if(Jobs.SelectedItem is Job row)selectedJobId=row.Id;
            InvalidateBoard();
        }
        void RenderSelected()
        { if(NextActionText==null || QaEvidenceText==null || History==null || Details==null || ApproveButton==null)return;
            var current=CurrentDetail();
            var j=current??Jobs.SelectedItem as Job;
            NextActionText.Text=DashboardProjection.NextAction(j,current!=null);
            QaEvidenceText.Text=DashboardProjection.QaSummary(current);
            SetStages(j); LiveProgress.Text = j?.Lease != null ? "Active lease; waiting for progress report." : "";
            SelectedSummary.Text = j?.Goal ?? "업무를 선택하세요.";
            JobState.Text = j == null ? "업무 미선택" : StageName(j.Stage);
            JobIdentity.Text = j == null ? "-" : j.ProjectId + " / " + j.Id + "  |  " + DashboardProjection.State(j);
            JobIdentity.ToolTip = JobIdentity.Text;
            JobTokens.Text = DashboardProjection.Tokens(j).Text;
            JobElapsed.Text = DashboardProjection.Elapsed(j).Text;
            JobAttempts.Text = j?.Attempts.ToString(CultureInfo.InvariantCulture) ?? "-";
            JobTokens.ToolTip = "Completed stage usage only; + means partial. Live usage is not reported.";
            JobElapsed.ToolTip = "Completed recorded stage duration only; + means partial.";
            var failed = j?.History.LastOrDefault(h => !h.Result.Success);
            AttentionBanner.Text = j?.Stage == Stage.Interrupted ? "Interrupted: inspect owned worker and worktree before retirement." :
                j?.Stage == Stage.Cancelled && j.Lease != null ? "Cancellation requested; active worker has not finished." :
                failed != null && (j?.Stage == Stage.Failed || j?.Stage == Stage.Develop || j?.Stage == Stage.Test || j?.Stage == Stage.Review)
                    ? "Last issue (" + StageName(failed.Stage) + "): " + failed.Result.Detail : "";
            AttentionBanner.Visibility = string.IsNullOrEmpty(AttentionBanner.Text) ? Visibility.Collapsed : Visibility.Visible;
            CandidateText.Text = ShortSha(j?.CandidateSha);
            CandidateText.ToolTip = j?.CandidateSha;
            VerifiedText.Text = ShortSha(j?.VerifiedSha);
            VerifiedText.ToolTip = j?.VerifiedSha;
            History.ItemsSource = current?.History.AsEnumerable().Reverse().Take(50).Select(h => new HistoryCard
            {
                Headline = StageName(h.Stage) + " | " + DashboardProjection.HistoricalState(h),
                Time = h.AtUtc.ToLocalTime().ToString("HH:mm:ss"),
                Detail = Preview(h.Result.Detail,2000) + Usage(h.Result) + (h.Stage == Stage.Test ? "\n시험 " + h.Result.Tests + " · 실패 " + h.Result.FailedTests + " · 건너뜀 " + h.Result.SkippedTests : ""),
                DotColor = DashboardProjection.HistoricalState(h) == "Complete" ? "#70D3B3" : "#E4A16D"
            }).ToArray();
            Details.Text = current == null ? "" : string.Join("\n\n", current.History.AsEnumerable().Reverse().Take(50).Select(h => h.AtUtc.ToLocalTime().ToString("MM-dd HH:mm:ss") + "  " + h.Stage + "  " + DashboardProjection.HistoricalState(h) + "\n" + Preview(h.Result.Detail,3000) +
                (h.Stage == Stage.Test ? "\n시험 " + h.Result.Tests + "개 / 실패 " + h.Result.FailedTests + " / 건너뜀 " + h.Result.SkippedTests : "")));
            ReleaseButton.IsEnabled = DashboardProjection.ReleaseRequest(current) != null; ApproveButton.IsEnabled = DashboardProjection.CanApprove(current,current!=null); CancelButton.IsEnabled = current != null && current.Stage != Stage.Approved && current.Stage != Stage.Failed && current.Stage != Stage.Cancelled; CancelButton.Content = j?.Stage == Stage.Interrupted ? "점검 후 폐기" : "취소 (현재 단계 종료 후)";
        }
        async void CancelJob(object sender, RoutedEventArgs e) => await Action((Jobs.SelectedItem as Job)?.Stage == Stage.Interrupted ? "retire" : "cancel");
        async void PrepareReleaseJob(object sender, RoutedEventArgs e)
        {
            if (busy || CurrentDetail() is not Job j) return;
            var request = DashboardProjection.ReleaseRequest(j);
            if (request == null) return;
            if (MessageBox.Show(this, "검증된 커밋 " + request.CandidateSha + "\n기준 " + request.TargetSha +
                "\n로컬 릴리즈 및 롤백 자료만 생성합니다. 병합·푸시하지 않습니다.", "릴리즈 준비", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            busy = true; ReleaseButton.IsEnabled = false;
            try
            {
                var result = await Call<ReleaseManifest>("jobs/" + j.Id + "/prepare-release", HttpMethod.Post, request, true);
                MessageBox.Show(this, "자료 생성 완료 · " + result.ChangedFiles.Length + "개 파일\n" + result.ManifestPath +
                    "\nSHA-256: " + result.PatchSha256, "릴리즈 준비 완료");
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message + "\n기준 커밋·검증 증거·로컬 작업 상태를 확인하세요.", "릴리즈 준비 실패"); }
            finally { busy = false; await Reload(); }
        }
        async void ApproveJob(object sender, RoutedEventArgs e) => await Action("approve");
        async Task Action(string action)
        {
            if (busy || CurrentDetail() is not Job j || (action=="approve" && !DashboardProjection.CanApprove(j,true))) return;
            if (MessageBox.Show(action == "approve" ? "이 검증된 후보를 승인하시겠습니까? 원격 병합은 하지 않습니다." : action == "retire" ? "작업 Worker와 하위 프로세스가 모두 종료되었고 작업 폴더를 확인했습니까? 이 업무는 폐기하되 파일은 유지합니다." : "현재 실행 단계가 종료되면 후속 업무를 중지합니다.", "NexaSwarmer", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            busy = true;
            try { await Call<Job>("jobs/" + j.Id + "/" + action, HttpMethod.Post, action == "retire" ? (object)new RetireJobRequest { Acknowledged = true } : new ApproveJobRequest { CandidateSha = j.CandidateSha ?? "" }); }
            catch (Exception ex) { MessageBox.Show(ex.Message); }
            finally { busy = false; await Reload(); }
        }
    }
    public sealed class JobStatusConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            value is Job job ? DashboardProjection.State(job) : "";
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
    }
    public sealed class LocalDateConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            value is DateTimeOffset date ? date.ToLocalTime().ToString("MM-dd HH:mm", culture) : "";
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
    }
}
