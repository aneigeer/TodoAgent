using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using TodoAgent.Desktop.ViewModels;

namespace TodoAgent.Desktop.Views.Controls;

public sealed partial class TaskLibrary : UserControl
{
    public TaskLibrary() => InitializeComponent();

    public event EventHandler<RoutedEventArgs>? ComposeRequested;
    public event EventHandler<RoutedEventArgs>? OpenTeamSyncRequested;
    public event EventHandler<RoutedEventArgs>? OpenSettingsRequested;

    private void OnComposeClick(object? sender, RoutedEventArgs e) => ComposeRequested?.Invoke(this, e);
    private void OnOpenTeamSyncClick(object? sender, RoutedEventArgs e) => OpenTeamSyncRequested?.Invoke(this, e);
    private void OnOpenSettingsClick(object? sender, RoutedEventArgs e) => OpenSettingsRequested?.Invoke(this, e);

    public void FocusQuickAdd() => FocusAndSelect(QuickAddTextBox);
    public void FocusSearch() => FocusAndSelect(SearchTextBox);

    private static void FocusAndSelect(TextBox box)
    {
        box.Focus();
        box.SelectAll();
    }

    private void OnAddClick(object? sender, RoutedEventArgs e)
    {
        QuickAddTextBox.Focus();
        AddTask();
    }

    private void OnQuickAddKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = AddTask();
        }
    }

    private bool AddTask()
    {
        if (DataContext is not MainWindowViewModel vm || !vm.QuickAddTaskCommand.CanExecute(null))
        {
            return false;
        }

        vm.QuickAddTaskCommand.Execute(null);
        return true;
    }
}
