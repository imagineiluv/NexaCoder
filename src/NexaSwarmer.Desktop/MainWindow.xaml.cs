using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NexaSwarmer.Core;
namespace NexaSwarmer.Desktop
{
    public partial class MainWindow : Window
    {
        readonly string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexaSwarmer");
        readonly HttpClient client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(5) };
        readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        bool busy;
        public MainWindow()
        {
            InitializeComponent();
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
            if (!result.IsSuccessStatusCode) throw new InvalidOperationException("서버 응답: " + result.StatusCode);
            return JsonSerializer.Deserialize<T>(await result.Content.ReadAsStringAsync(), JobStore.Json)!;
        }
        async Task Reload()
        {
            if (busy) return; busy = true;
            try
            {
                var selected = (Jobs.SelectedItem as Job)?.Id; var currentProject = Projects.SelectedItem as string;
                var projects = await Call<string[]>("projects", HttpMethod.Get);
                Projects.ItemsSource = projects; Projects.SelectedItem = projects.Contains(currentProject) ? currentProject : projects.FirstOrDefault();
                var rows = await Call<Job[]>("jobs", HttpMethod.Get);
                Jobs.ItemsSource = rows; Jobs.SelectedItem = rows.FirstOrDefault(j => j.Id == selected) ?? rows.FirstOrDefault();
                Connection.Text = "● 연결됨"; Status.Text = "로컬 전용 • 프로젝트 " + projects.Length + "개 • 업무 " + rows.Length + "개";
            }
            catch (Exception) { Connection.Text = "○ 연결 안 됨"; Status.Text = "서버 시작 또는 프로젝트 설정을 확인하세요."; ApproveButton.IsEnabled = false; CancelButton.IsEnabled = false; }
            finally { busy = false; }
        }
        async void Refresh(object sender, RoutedEventArgs e) => await Reload();
        void StartServer(object sender, RoutedEventArgs e)
        {
            try { Process.Start(new ProcessStartInfo(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "NexaSwarmer.Server.exe")) { UseShellExecute = false, CreateNoWindow = true }); Status.Text = "서버 시작 요청됨."; }
            catch (Exception ex) { MessageBox.Show(ex.Message, "서버 시작 실패"); }
        }
        void OpenSettings(object sender, RoutedEventArgs e)
        {
            try
            {
                Directory.CreateDirectory(root); var p = Path.Combine(root, "server.json");
                if (!File.Exists(p)) File.WriteAllText(p, JsonSerializer.Serialize(new ServerConfig(), JobStore.Json));
                Process.Start(new ProcessStartInfo(p) { UseShellExecute = true });
                Status.Text = "설정 변경 후 서버 재시작이 필요합니다.";
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "설정 열기 실패"); }
        }
        async void CreateJob(object sender, RoutedEventArgs e)
        {
            if (busy || Projects.SelectedItem is not string p || string.IsNullOrWhiteSpace(Goal.Text)) return;
            busy = true;
            try { await Call<Job>("jobs", HttpMethod.Post, new CreateJobRequest { ProjectId = p, Goal = Goal.Text }); Goal.Clear(); }
            catch (Exception ex) { MessageBox.Show(ex.Message); }
            finally { busy = false; await Reload(); }
        }
        void Selected(object sender, SelectionChangedEventArgs e)
        {
            var j = Jobs.SelectedItem as Job;
            SelectedSummary.Text = j == null ? "업무를 선택하세요." : j.Stage + "  |  " + j.Goal + "\n후보: " + (j.CandidateSha ?? "없음") + "\n검증: " + (j.VerifiedSha ?? "미검증");
            Details.Text = j == null ? "" : string.Join("\n\n", j.History.Select(h => h.AtUtc.ToLocalTime().ToString("MM-dd HH:mm:ss") + "  " + h.Stage + "  " + (h.Result.Success ? "PASS" : "FAIL") + "\n" + h.Result.Detail +
                (h.Stage == Stage.Test ? "\n시험 " + h.Result.Tests + "개 / 실패 " + h.Result.FailedTests + " / 건너뜀 " + h.Result.SkippedTests : "")));
            ApproveButton.IsEnabled = j?.Stage == Stage.AwaitingApproval; CancelButton.IsEnabled = j != null && j.Stage != Stage.Approved && j.Stage != Stage.Failed && j.Stage != Stage.Cancelled && j.Stage != Stage.Interrupted;
        }
        async void CancelJob(object sender, RoutedEventArgs e) => await Action("cancel");
        async void ApproveJob(object sender, RoutedEventArgs e) => await Action("approve");
        async Task Action(string action)
        {
            if (busy || Jobs.SelectedItem is not Job j) return;
            if (MessageBox.Show(action == "approve" ? "이 검증된 후보를 승인하시겠습니까? 원격 병합은 하지 않습니다." : "현재 실행 단계가 종료되면 후속 업무를 중지합니다.", "NexaSwarmer", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            busy = true;
            try { await Call<Job>("jobs/" + j.Id + "/" + action, HttpMethod.Post, new ApproveJobRequest { CandidateSha = j.CandidateSha ?? "" }); }
            catch (Exception ex) { MessageBox.Show(ex.Message); }
            finally { busy = false; await Reload(); }
        }
    }
}
