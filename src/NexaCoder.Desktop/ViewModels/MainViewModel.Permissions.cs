using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;
using NexaCoder.Core.Permissions;

namespace NexaCoder.Desktop.ViewModels
{
    /// <summary>What "Always" allowed, and /permissions.</summary>
    public sealed partial class MainViewModel
    {
        readonly ObservableCollection<ApprovalEntry> _approvals = new();
        PermissionsItem? _permissions;

        /// <summary>Where "Always" answers are saved; null: the user's profile.</summary>
        public string? ApprovalsFile { get; set; }

        /// <summary>For the sidebar: "2 always allowed"; empty when there is none.</summary>
        public string ApprovalsText => _approvals.Count == 0 ? "" : $"{_approvals.Count} always allowed";

        public ICommand PermissionsCommand { get; }

        void RefreshApprovals()
        {
            var engine = _app?.Context.Permissions;
            var now = engine?.Approvals ?? (IReadOnlyList<Approval>)Array.Empty<Approval>();
            if (!_approvals.Select(e => (e.Text, e.Detail)).SequenceEqual(now.Select(a => (a.Text, a.Detail))))
            {
                _approvals.Clear();
                foreach (var approval in now) _approvals.Add(new ApprovalEntry(approval, entry => Forget(new[] { entry.Approval })));
            }

            if (engine is not null) _permissions?.Refresh(engine);
            OnPropertyChanged(nameof(ApprovalsText));
        }

        /// <summary>Also while the agent works: its next question about it comes again.</summary>
        void Forget(IReadOnlyList<Approval> approvals)
        {
            if (_app?.Context.Permissions is not { } engine) return;
            engine.Forget(approvals);
            RefreshApprovals();
        }

        /// <summary>
        /// "/permissions": what is always allowed here, and the defaults. "forget 1" and "edit allow" change them, "auto on" is /auto.
        /// </summary>
        void RunPermissions(string argument)
        {
            var words = argument.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length > 0 && words[0].Equals("auto", StringComparison.OrdinalIgnoreCase))
            {
                SetAutoApprove(string.Join(" ", words.Skip(1)));
                RefreshApprovals();
                return;
            }

            if (!Ready()) return;
            if (words.Length > 0)
            {
                var (text, ok) = _app!.ChangePermissions(argument);
                Feed.AddNotice(text, ok ? NoticeLevel.Info : NoticeLevel.Warning);
                RefreshApprovals();
                return;
            }

            _permissions ??= new PermissionsItem(_approvals, new RelayCommand(() => Forget(_approvals.Select(e => e.Approval).ToList())), SettingsCommand);
            RefreshApprovals();
            Feed.AddPermissions(_permissions);
        }
    }
}
