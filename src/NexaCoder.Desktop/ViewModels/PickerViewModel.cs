using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace NexaCoder.Desktop.ViewModels
{
    /// <summary>A searchable list in a centered dialog: the command palette, saved sessions, recent folders.</summary>
    public sealed class PickerViewModel : ObservableObject
    {
        readonly IReadOnlyList<PickerEntry> _all;
        readonly Action<PickerEntry> _choose;
        string _query = "";
        PickerEntry? _selected;

        public PickerViewModel(string title, string placeholder, IReadOnlyList<PickerEntry> entries, Action<PickerEntry> choose)
        {
            Title = title;
            Placeholder = placeholder;
            _all = entries;
            _choose = choose;
            Filter();
        }

        public string Title { get; }
        public string Placeholder { get; }
        public ObservableCollection<PickerEntry> Visible { get; } = new();
        public bool IsEmpty => Visible.Count == 0;

        public string Query
        {
            get => _query;
            set
            {
                if (Set(ref _query, value ?? "")) Filter();
            }
        }

        public PickerEntry? Selected
        {
            get => _selected;
            set => Set(ref _selected, value);
        }

        public void Move(int delta)
        {
            if (Visible.Count == 0) return;
            int index = _selected is null ? -1 : Visible.IndexOf(_selected);
            index = Math.Max(0, Math.Min(Visible.Count - 1, index + delta));
            Selected = Visible[index];
        }

        public void Choose(PickerEntry? entry = null)
        {
            var chosen = entry ?? _selected;
            if (chosen is not null) _choose(chosen);
        }

        void Filter()
        {
            var query = _query.Trim();
            Visible.Clear();
            foreach (var entry in _all.Where(e => e.Matches(query))) Visible.Add(entry);
            Selected = Visible.FirstOrDefault();
            OnPropertyChanged(nameof(IsEmpty));
        }
    }
}
