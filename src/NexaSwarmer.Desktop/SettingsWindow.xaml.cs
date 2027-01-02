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
        bool saving;
        public ObservableCollection<ProjectEditor> Projects { get; }
        public SettingsWindow(ConfigSnapshot snapshot, Func<ConfigSnapshot, Task<ConfigSnapshot>> save)
        {
            original = snapshot; this.save = save;
            Projects = new ObservableCollection<ProjectEditor>(snapshot.Config.Projects.Select(p => new ProjectEditor(p)));
            InitializeComponent(); DataContext = this;
            ProjectList.SelectedIndex = Projects.Count > 0 ? 0 : -1;
            Closing += (_, e) => { if (saving) e.Cancel = true; };
        }
        void SelectProject(object sender, SelectionChangedEventArgs e)
        {
            Editor.DataContext = ProjectList.SelectedItem;
            Editor.Visibility = ProjectList.SelectedItem == null ? Visibility.Collapsed : Visibility.Visible;
            EmptyHint.Visibility = ProjectList.SelectedItem == null ? Visibility.Visible : Visibility.Collapsed;
        }
        void AddProject(object sender, RoutedEventArgs e)
        {
            if (saving || Projects.Count >= 32) return;
            int n = 1;
            while (Projects.Any(p => p.Id.Equals("project-" + n, StringComparison.OrdinalIgnoreCase))) n++;
            var p = new ProjectEditor(new ProjectProfile { Id = "project-" + n, ModelEndpoint = "http://127.0.0.1:1234/v1", EnableQaPlan = true });
            Projects.Add(p); ProjectList.SelectedItem = p;
        }
        void RemoveProject(object sender, RoutedEventArgs e)
        {
            if (saving || ProjectList.SelectedItem is not ProjectEditor p) return;
            if (MessageBox.Show(this, "설정에서 이 프로젝트를 제거합니다. 작업 폴더나 실행 이력은 삭제하지 않습니다.", "프로젝트 제거", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            Projects.Remove(p); ProjectList.SelectedIndex = Projects.Count > 0 ? 0 : -1;
        }
        async void SaveSettings(object sender, RoutedEventArgs e)
        {
            if (saving) return;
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
        void CloseDialog(object sender, RoutedEventArgs e) { if (!saving) DialogResult = false; }

        public sealed class ProjectEditor : INotifyPropertyChanged
        {
            string id;
            public string Id { get => id; set { id = value ?? ""; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Id))); } }
            public event PropertyChangedEventHandler? PropertyChanged;
            public string Repository { get; set; }
            public string GitExecutable { get; set; }
            public string TestExecutable { get; set; }
            public string ArgumentsText { get; set; }
            public string TimeoutText { get; set; }
            public string ModelEndpoint { get; set; }
            public string Model { get; set; }
            public string? ApiKeyEnvironment { get; set; }
            public bool AllowTrustedExecution { get; set; }
            public bool EnableQaPlan { get; set; }
            public RoleEditor[] Roles { get; }
            public ProjectEditor(ProjectProfile p)
            {
                id = p.Id; Repository = p.Repository; GitExecutable = p.GitExecutable; TestExecutable = p.TestExecutable;
                ArgumentsText = string.Join("\r\n", p.TestArguments); TimeoutText = p.StageTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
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
                    RoleModels = Roles.Where(r => r.Override).ToDictionary(r => r.Stage, r => r.Build())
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
            public bool Override { get => useOverride; set { useOverride = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Override))); } }
            public string Endpoint { get; set; }
            public string Model { get; set; }
            public string? ApiKeyEnvironment { get; set; }
            public RoleEditor(ProjectProfile p, Stage stage, string label, string responsibility)
            {
                Stage = stage; Label = label; Responsibility = responsibility;
                Override = p.RoleModels.TryGetValue(stage, out var model);
                Endpoint = model?.Endpoint ?? ""; Model = model?.Model ?? ""; ApiKeyEnvironment = model?.ApiKeyEnvironment;
            }
            public RoleModel Build() => new RoleModel { Endpoint = Endpoint.Trim(), Model = Model.Trim(), ApiKeyEnvironment = Optional(ApiKeyEnvironment) };
        }
        static string? Optional(string? s) => string.IsNullOrWhiteSpace(s) ? null : s!.Trim();
    }
}
