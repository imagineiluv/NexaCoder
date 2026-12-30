using System;
using System.Windows.Input;

namespace Desk.Wpf.ViewModels
{
    public sealed class RelayCommand : ICommand
    {
        readonly Action _run;
        readonly Func<bool>? _can;

        public RelayCommand(Action run, Func<bool>? can = null)
        {
            _run = run;
            _can = can;
        }

        public event EventHandler? CanExecuteChanged
        {
            add => CommandManager.RequerySuggested += value;
            remove => CommandManager.RequerySuggested -= value;
        }

        public bool CanExecute(object? parameter) => _can?.Invoke() ?? true;

        public void Execute(object? parameter) => _run();
    }
}
