using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;
using NexaCoder.Core.Permissions;
using NexaCoder.Desktop.Controls;

namespace NexaCoder.Desktop.ViewModels
{
    /// <summary>One "Always" answer that still holds.</summary>
    public sealed class ApprovalEntry
    {
        public ApprovalEntry(Approval approval, Action<ApprovalEntry> forget)
        {
            Approval = approval;
            ForgetCommand = new RelayCommand(() => forget(this));
        }

        public Approval Approval { get; }

        public string Text => Approval.Text;
        public string Detail => Approval.Detail;

        public string Icon => Approval.Action switch
        {
            PermissionEngine.CommandAction => Glyphs.Terminal,
            PermissionEngine.McpAction => Glyphs.Plug,
            PermissionEngine.WebAction => Glyphs.Web,
            PermissionEngine.ScreenAction or PermissionEngine.ScreenActAction => Glyphs.Screen,
            "edit" => Glyphs.Edit,
            "build" => Glyphs.Build,
            "test" => Glyphs.Checklist,
            _ => Glyphs.Folder,
        };

        public ICommand ForgetCommand { get; }
    }

    /// <summary>The answer to /permissions: what "Always" allowed in this project, to be deleted there, and the defaults.</summary>
    public sealed class PermissionsItem : ChatItem
    {
        string _defaults = "";
        string _problem = "";

        public PermissionsItem(ObservableCollection<ApprovalEntry> approvals, ICommand forgetAll, ICommand settings)
        {
            Approvals = approvals;
            ForgetAllCommand = forgetAll;
            SettingsCommand = settings;
            approvals.CollectionChanged += (_, _) =>
            {
                OnPropertyChanged(nameof(Summary));
                OnPropertyChanged(nameof(HasSeveral));
            };
        }

        public ObservableCollection<ApprovalEntry> Approvals { get; }

        public ICommand ForgetAllCommand { get; }
        public ICommand SettingsCommand { get; }

        public string Summary => Approvals.Count == 0 ? "nothing is always allowed in this project" : $"{Approvals.Count} always allowed in this project";

        public bool HasSeveral => Approvals.Count > 1;

        /// <summary>"Asks first: edit, command. Without asking: read."</summary>
        public string Defaults { get => _defaults; private set => Set(ref _defaults, value); }

        public string Problem { get => _problem; private set => Set(ref _problem, value); }

        public void Refresh(PermissionEngine engine)
        {
            string Listed(string title, PermissionEffect effect)
            {
                var actions = PermissionEngine.ConfigurableActions.Where(a => engine.DefaultEffects[a] == effect).ToList();
                return actions.Count == 0 ? "" : $"{title}: {string.Join(", ", actions)}";
            }

            Defaults = string.Join("\n", new[]
            {
                Listed("Asks first", PermissionEffect.Ask), Listed("Without asking", PermissionEffect.Allow), Listed("Blocked", PermissionEffect.Deny),
                engine.CustomRules.Count == 0 ? "" : $"Rules from nexacoder.json: {engine.CustomRules.Count}",
                engine.AutoApprove ? "Auto-approve is on: ordinary edits, builds and tests proceed; commands, MCP and protected actions are still guarded." : "",
            }.Where(line => line.Length > 0));
            Problem = engine.Saved?.Problem ?? "";
        }
    }
}
