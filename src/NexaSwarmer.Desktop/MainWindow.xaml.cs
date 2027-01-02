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
using System.Windows.Threading;
using NexaSwarmer.Core;
namespace NexaSwarmer.Desktop
{
    public partial class MainWindow : Window
    {
        readonly string root = Path.GetFullPath(Environment.GetEnvironmentVariable("NEXASWARMER_DATA_DIR") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexaSwarmer"));
        readonly HttpClient client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(5) };
        readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        bool busy;
        bool hasConnected;
        bool connectedNow;
        string lastJobRevision = "";
        public MainWindow()
        {
            InitializeComponent();
            ShowRoleCards(null);
            Projects.SelectionChanged += async (_, __) => { if (TeamView.Visibility == Visibility.Visible) await RefreshTeam(); };
            timer.Tick += async (_, __) => await Reload();
            Loaded += async (_, __) => { await Reload(); timer.Start(); };
            Closed += (_, __) => { timer.Stop(); client.Dispose(); };
        }
        async Task<T> Call<T>(string route, HttpMethod method, object? data = null)
        {
            var cfg = JsonSerializer.Deserialize<ServerConfig>(File.ReadAllText(Path.Combine(root, "server.json")), JobStore.Json) ?? throw new IOException("설정 파일을 읽을 수 없습니다.");
            if (cfg.Port < 1024 || cfg.Port > 65535) throw new IOException("잘못된 포트.");
            using var req = new HttpRequestMessage(method, "http://127.0.0.1:" + cfg.Port + "/api/v1/" + route);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", File.ReadAllText(Path.Combine(root, "local.token")).Trim());
            if (data != null) req.Content = new StringContent(JsonSerializer.Serialize(data, JobStore.Json), Encoding.UTF8, "application/json");
            using var result = await client.SendAsync(req);
            if (!result.IsSuccessStatusCode)
            {
                if (result.StatusCode == System.Net.HttpStatusCode.Conflict && route == "config") throw new InvalidOperationException("다른 설정 변경 또는 진행 중 업무가 있습니다. 업무 완료/취소 후 설정을 다시 여세요.");
                if (result.StatusCode == System.Net.HttpStatusCode.BadRequest && route == "jobs") throw new InvalidOperationException("업무를 등록하지 않았습니다. 프로젝트 설정, 독립 테스트 보호 경로 및 모델 키 환경변수(서버 시작 시 적용)를 확인하세요.");
                throw new InvalidOperationException("서버 응답: " + result.StatusCode);
            }
            return JsonSerializer.Deserialize<T>(await result.Content.ReadAsStringAsync(), JobStore.Json)!;
        }
        async Task Reload()
        {
            if (busy) return; busy = true;
            try
            {
                var selected = (Jobs.SelectedItem as Job)?.Id; var currentProject = Projects.SelectedItem as string;
                var projects = await Call<string[]>("projects", HttpMethod.Get);
                if (!(Projects.ItemsSource is string[] current) || !current.SequenceEqual(projects))
                { Projects.ItemsSource = projects; Projects.SelectedItem = projects.Contains(currentProject) ? currentProject : projects.FirstOrDefault(); }
                var rows = await Call<Job[]>("jobs", HttpMethod.Get);
                string revision = string.Join("|", rows.Select(j => j.Id + ":" + j.UpdatedUtc.ToString("o")));
                if (revision != lastJobRevision)
                {
                    Jobs.ItemsSource = rows; Jobs.SelectedItem = rows.FirstOrDefault(j => j.Id == selected) ?? rows.FirstOrDefault();
                    lastJobRevision = revision;
                }
                TotalCount.Text = rows.Length.ToString();
                ActiveCount.Text = rows.Count(j => j.Lease != null && j.Stage != Stage.Cancelled).ToString();
                AttentionCount.Text = rows.Count(j => j.Stage == Stage.AwaitingApproval || j.Stage == Stage.Interrupted || j.Stage == Stage.Failed).ToString();
                ApprovedCount.Text = rows.Count(j => j.Stage == Stage.Approved).ToString();
                bool reconnected = !connectedNow; connectedNow = true; hasConnected = true;
                if (reconnected) Selected(Jobs, null!);
                Connection.Foreground = (Brush)new BrushConverter().ConvertFromString("#70D3B3")!;
                Connection.Text = "● 연결됨"; Status.Text = "로컬 전용 • 프로젝트 " + projects.Length + "개 • 업무 " + rows.Length + "개";
            }
            catch (Exception) { connectedNow = false; Connection.Text = hasConnected ? "○ 재연결 중" : "○ 연결 안 됨"; Connection.Foreground = (Brush)new BrushConverter().ConvertFromString("#EDB76A")!; Status.Text = "서버 시작 또는 프로젝트 설정을 확인하세요."; ApproveButton.IsEnabled = false; CancelButton.IsEnabled = false; }
            finally { busy = false; }
        }
        void ShowBoard(object sender, RoutedEventArgs e) => SelectView(false);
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
            if (busy || Projects.SelectedItem is not string p || string.IsNullOrWhiteSpace(Goal.Text)) return;
            busy = true;
            try { await Call<Job>("jobs", HttpMethod.Post, new CreateJobRequest { ProjectId = p, Goal = Goal.Text }); Goal.Clear(); }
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
                bool active = job != null && job.Stage == stage;
                bool approved = job?.Stage == Stage.Approved && stage == Stage.AwaitingApproval;
                string state = active ? "진행 / 대기" : approved || last?.Result.Success == true ? "완료" : last != null ? "재검증 필요" : "대기";
                string shade = active ? "#245B87" : approved || last?.Result.Success == true ? "#245B52" : last != null ? "#773C42" : "#25364A";
                // A historical success is not a current qualification after a repair clears verified SHA.
                if (job != null && job.VerifiedSha == null && (stage == Stage.Test || stage == Stage.Review) && last?.Result.Success == true && !active)
                { state = "이전 결과"; shade = "#42536A"; }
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
        static string ShortSha(string? sha) => string.IsNullOrEmpty(sha) ? "—" : sha!.Substring(0, Math.Min(12, sha.Length));
        void Selected(object sender, SelectionChangedEventArgs e)
        {
            var j = Jobs.SelectedItem as Job;
            SetStages(j);
            SelectedSummary.Text = j?.Goal ?? "업무를 선택하세요.";
            JobState.Text = j == null ? "업무 미선택" : StageName(j.Stage);
            CandidateText.Text = ShortSha(j?.CandidateSha);
            CandidateText.ToolTip = j?.CandidateSha;
            VerifiedText.Text = ShortSha(j?.VerifiedSha);
            VerifiedText.ToolTip = j?.VerifiedSha;
            History.ItemsSource = j?.History.Select(h => new HistoryCard
            {
                Headline = StageName(h.Stage) + (h.Result.Success ? "  ·  통과" : "  ·  점검 필요"),
                Time = h.AtUtc.ToLocalTime().ToString("HH:mm:ss"),
                Detail = h.Result.Detail + Usage(h.Result) + (h.Stage == Stage.Test ? "\n시험 " + h.Result.Tests + " · 실패 " + h.Result.FailedTests + " · 건너뜀 " + h.Result.SkippedTests : ""),
                DotColor = h.Result.Success ? "#70D3B3" : "#E4A16D"
            }).Reverse().ToArray();
            Details.Text = j == null ? "" : string.Join("\n\n", j.History.Select(h => h.AtUtc.ToLocalTime().ToString("MM-dd HH:mm:ss") + "  " + h.Stage + "  " + (h.Result.Success ? "PASS" : "FAIL") + "\n" + h.Result.Detail +
                (h.Stage == Stage.Test ? "\n시험 " + h.Result.Tests + "개 / 실패 " + h.Result.FailedTests + " / 건너뜀 " + h.Result.SkippedTests : "")));
            ApproveButton.IsEnabled = connectedNow && j?.Stage == Stage.AwaitingApproval; CancelButton.IsEnabled = connectedNow && j != null && j.Stage != Stage.Approved && j.Stage != Stage.Failed && j.Stage != Stage.Cancelled; CancelButton.Content = j?.Stage == Stage.Interrupted ? "점검 후 폐기" : "취소 (현재 단계 종료 후)";
        }
        async void CancelJob(object sender, RoutedEventArgs e) => await Action((Jobs.SelectedItem as Job)?.Stage == Stage.Interrupted ? "retire" : "cancel");
        async void ApproveJob(object sender, RoutedEventArgs e) => await Action("approve");
        async Task Action(string action)
        {
            if (busy || Jobs.SelectedItem is not Job j) return;
            if (MessageBox.Show(action == "approve" ? "이 검증된 후보를 승인하시겠습니까? 원격 병합은 하지 않습니다." : action == "retire" ? "작업 Worker와 하위 프로세스가 모두 종료되었고 작업 폴더를 확인했습니까? 이 업무는 폐기하되 파일은 유지합니다." : "현재 실행 단계가 종료되면 후속 업무를 중지합니다.", "NexaSwarmer", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            busy = true;
            try { await Call<Job>("jobs/" + j.Id + "/" + action, HttpMethod.Post, action == "retire" ? (object)new RetireJobRequest { Acknowledged = true } : new ApproveJobRequest { CandidateSha = j.CandidateSha ?? "" }); }
            catch (Exception ex) { MessageBox.Show(ex.Message); }
            finally { busy = false; await Reload(); }
        }
    }
    public sealed class LocalDateConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            value is DateTimeOffset date ? date.ToLocalTime().ToString("MM-dd HH:mm", culture) : "";
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
    }
}
