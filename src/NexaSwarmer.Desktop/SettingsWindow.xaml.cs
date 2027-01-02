using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NexaSwarmer.Core;

namespace NexaSwarmer.Desktop
{
    public partial class SettingsWindow : Window
    {
        readonly ConfigSnapshot original;
        readonly Func<ConfigSnapshot, Task<ConfigSnapshot>> save;
        readonly Func<ModelProbeRequest, Task<ModelProbeResult>> probe;
        bool saving;
        bool probing;
        public ObservableCollection<ProjectEditor> Projects { get; }
        public SettingsWindow(ConfigSnapshot snapshot, Func<ConfigSnapshot, Task<ConfigSnapshot>> save, Func<ModelProbeRequest, Task<ModelProbeResult>> probe)
        {
            original = snapshot; this.save = save; this.probe = probe;
            Projects = new ObservableCollection<ProjectEditor>(snapshot.Config.Projects.Select(p => new ProjectEditor(p)));
            InitializeComponent(); DataContext = this;
            ProjectList.SelectedIndex = Projects.Count > 0 ? 0 : -1;
            Closing += (_, e) => { if (saving || probing) e.Cancel = true; };
        }
        void SelectProject(object sender, SelectionChangedEventArgs e)
        {
            Editor.DataContext = ProjectList.SelectedItem;
            ProbeStatus.Text = "";
            Editor.Visibility = ProjectList.SelectedItem == null ? Visibility.Collapsed : Visibility.Visible;
            EmptyHint.Visibility = ProjectList.SelectedItem == null ? Visibility.Visible : Visibility.Collapsed;
        }
        void AddProject(object sender, RoutedEventArgs e)
        {
            if (saving || probing || Projects.Count >= 32) return;
            int n = 1;
            while (Projects.Any(p => p.Id.Equals("project-" + n, StringComparison.OrdinalIgnoreCase))) n++;
            var p = new ProjectEditor(new ProjectProfile { Id = "project-" + n, ModelEndpoint = "http://127.0.0.1:1234/v1", EnableQaPlan = true });
            Projects.Add(p); ProjectList.SelectedItem = p;
        }
        void RemoveProject(object sender, RoutedEventArgs e)
        {
            if (saving || probing || ProjectList.SelectedItem is not ProjectEditor p) return;
            if (MessageBox.Show(this, "설정에서 이 프로젝트를 제거합니다. 작업 폴더나 실행 이력은 삭제하지 않습니다.", "프로젝트 제거", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            Projects.Remove(p); ProjectList.SelectedIndex = Projects.Count > 0 ? 0 : -1;
        }
        async void SaveSettings(object sender, RoutedEventArgs e)
        {
            if (saving || probing) return;
            try
            {
                var configuration = new ServerConfig { Port = original.Config.Port, Projects = Projects.Select(p => p.Build()).ToList() };
                configuration.Validate();
                saving = true; Save.IsEnabled = Cancel.IsEnabled = false;
                StatusText.Text = "서버에서 설정을 검증하고 저장하고 있습니다…";
                await save(new ConfigSnapshot { Revision = original.Revision, Config = configuration });
                saving = false; DialogResult = true;
            }
            catch (Exception ex)
            {
                StatusText.Foreground = (Brush)new BrushConverter().ConvertFromString("#F0BC78")!;
                StatusText.Text = "저장하지 않았습니다. " + ex.Message;
            }
            finally { saving = false; Save.IsEnabled = Cancel.IsEnabled = true; }
        }
        void CloseDialog(object sender, RoutedEventArgs e) { if (!saving && !probing) DialogResult = false; }

        async void ProbeSaved(object sender, RoutedEventArgs e)
        {
            if (saving || probing || ProjectList.SelectedItem is not ProjectEditor p || ProbeRole.SelectedItem is not ComboBoxItem item ||
                !Enum.TryParse<Stage>(item.Tag?.ToString(), out var role)) return;
            if (!original.Config.Projects.Any(x => x.Id == p.Id))
            { ProbeStatus.Text = "프로젝트 설정을 먼저 저장한 뒤 다시 여세요."; return; }
            if (MessageBox.Show(this, "저장된 기존 설정으로만 모델 목록을 조회합니다. 미저장 변경은 적용되지 않으며 추론 요청은 보내지 않습니다.", "모델 연결 확인", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
            try
            {
                probing = true; ProbeButton.IsEnabled = Save.IsEnabled = Cancel.IsEnabled = ProjectList.IsEnabled = false;
                ProbeStatus.Text = "저장된 연결 확인 중…";
                var result = await probe(new ModelProbeRequest { ProjectId = p.Id, Revision = original.Revision, Role = role });
                ProbeStatus.Text = result.Status switch
                {
                    "listed" => "모델 목록 확인 성공 · 실제 추론 성능은 미검증",
                    "notListed" => "서버 응답 확인 · 지정 모델은 목록에 없음",
                    "authenticationRejected" => "인증 실패 · 서버의 키 설정을 확인하세요.",
                    "missingCredential" => "서버 환경변수에 키가 없습니다. 설정 후 서버를 재시작하세요.",
                    "policyDenied" => "HTTPS/로컬 연결 또는 회사 정책에 의해 차단되었습니다.",
                    _ => "연결 또는 모델 목록 미검증 · 주소/서버 상태/목록 API 지원 여부 확인"
                } + (result.HttpStatus.HasValue ? " (HTTP " + result.HttpStatus + ")" : "");
            }
            catch (Exception) { ProbeStatus.Text = "확인 실패 · 서버 연결 또는 설정 리비전을 확인하세요."; }
            finally { probing = false; ProbeButton.IsEnabled = Save.IsEnabled = Cancel.IsEnabled = ProjectList.IsEnabled = true; }
        }

        void BrowseExecutable(object sender, RoutedEventArgs e)
        {
            if (ProjectList.SelectedItem is not ProjectEditor p || sender is not Button button) return;
            var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "실행 파일 (*.exe)|*.exe", CheckFileExists = true };
            if (dialog.ShowDialog(this) != true) return;
            if ((string)button.Tag == "git") GitPath.Text = dialog.FileName; else TestPath.Text = dialog.FileName;
        }

        public sealed class ProjectEditor : INotifyPropertyChanged
        {
            string id;
            public string Id { get => id; set { id = value ?? ""; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Id))); } }
            public event PropertyChangedEventHandler? PropertyChanged;
            public string? TeamName { get; set; }
            public string Repository { get; set; }
            public string GitExecutable { get; set; }
            public string TestExecutable { get; set; }
            public string ArgumentsText { get; set; }
            public string ProtectedPathsText { get; set; }
            public string TimeoutText { get; set; }
            public string ModelEndpoint { get; set; }
            public string Model { get; set; }
            public string? ApiKeyEnvironment { get; set; }
            public bool AllowTrustedExecution { get; set; }
            public bool EnableQaPlan { get; set; }
            public RoleEditor[] Roles { get; }
            public ProjectEditor(ProjectProfile p)
            {
                id = p.Id; TeamName = p.TeamName; Repository = p.Repository; GitExecutable = p.GitExecutable; TestExecutable = p.TestExecutable;
                ArgumentsText = string.Join("\r\n", p.TestArguments); ProtectedPathsText = string.Join("\r\n", p.ProtectedTestPaths ?? new System.Collections.Generic.List<string>()); TimeoutText = p.StageTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
                ModelEndpoint = p.ModelEndpoint; Model = p.Model; ApiKeyEnvironment = p.ApiKeyEnvironment;
                AllowTrustedExecution = p.AllowTrustedExecution; EnableQaPlan = p.EnableQaPlan;
                Roles = new[]
                {
                    new RoleEditor(p, Stage.Plan, "PM / Architect", "요구사항과 구현 계획 · 읽기 전용"),
                    new RoleEditor(p, Stage.QaPlan, "QA Designer", "독립 시험 설계 · 읽기 전용"),
                    new RoleEditor(p, Stage.Develop, "Developer", "구현 · 제한된 작업 폴더 편집"),
                    new RoleEditor(p, Stage.Review, "Reviewer", "독립 코드 리뷰 · 읽기 전용")
                };
            }
            public ProjectProfile Build()
            {
                if (!int.TryParse(TimeoutText, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)) throw new ArgumentException("단계 제한 시간을 숫자로 입력하세요.");
                return new ProjectProfile
                {
                    Id = Id.Trim(), Repository = Repository.Trim(), GitExecutable = GitExecutable.Trim(), TestExecutable = TestExecutable.Trim(),
                    TestArguments = ArgumentsText.Replace("\r\n", "\n").Split('\n').ToList(), StageTimeoutSeconds = seconds,
                    ModelEndpoint = ModelEndpoint.Trim(), Model = Model.Trim(), ApiKeyEnvironment = Optional(ApiKeyEnvironment),
                    AllowTrustedExecution = AllowTrustedExecution, EnableQaPlan = EnableQaPlan,
                    RoleModels = Roles.Where(r => r.Override).ToDictionary(r => r.Stage, r => r.Build()),
                    TeamName = Optional(TeamName),
                    ProtectedTestPaths = string.IsNullOrWhiteSpace(ProtectedPathsText) ? null : ProtectedPathsText.Replace("\r\n", "\n").Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0).ToList(),
                    RoleGuidance = Roles.Any(r => Optional(r.DisplayName) != null || Optional(r.Guidance) != null)
                        ? Roles.Where(r => Optional(r.DisplayName) != null || Optional(r.Guidance) != null)
                            .ToDictionary(r => r.Stage, r => new RoleGuidance { DisplayName = Optional(r.DisplayName), Guidance = Optional(r.Guidance) }) : null
                };
            }
        }
        public sealed class RoleEditor : INotifyPropertyChanged
        {
            bool useOverride;
            public event PropertyChangedEventHandler? PropertyChanged;
            public Stage Stage { get; }
            public string Label { get; }
            public string Responsibility { get; }
            public string? DisplayName { get; set; }
            public string? Guidance { get; set; }
            public bool Override { get => useOverride; set { useOverride = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Override))); } }
            public string Endpoint { get; set; }
            public string Model { get; set; }
            public string? ApiKeyEnvironment { get; set; }
            public RoleEditor(ProjectProfile p, Stage stage, string label, string responsibility)
            {
                Stage = stage; Label = label; Responsibility = responsibility;
                var info = p.GuidanceFor(stage); DisplayName = info.DisplayName; Guidance = info.Guidance;
                Override = p.RoleModels.TryGetValue(stage, out var model);
                Endpoint = model?.Endpoint ?? ""; Model = model?.Model ?? ""; ApiKeyEnvironment = model?.ApiKeyEnvironment;
            }
            public RoleModel Build() => new RoleModel { Endpoint = Endpoint.Trim(), Model = Model.Trim(), ApiKeyEnvironment = Optional(ApiKeyEnvironment) };
        }
        static string? Optional(string? s) => string.IsNullOrWhiteSpace(s) ? null : s!.Trim();
    }
}
