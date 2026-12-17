using Avalonia.Controls;
using Avalonia.Interactivity;
using TodoAgent.Desktop.ViewModels;

namespace TodoAgent.Desktop.Views;

public sealed partial class TeamSyncWindow : Window
{
    private readonly TeamSyncDialogViewModel? _viewModel;

    public TeamSyncWindow()
    {
        InitializeComponent();
    }

    public TeamSyncWindow(TeamSyncDialogViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        _viewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
        Opened += OnWindowOpened;
    }

    private async void OnWindowOpened(object? sender, EventArgs e)
    {
        if (_viewModel is not null)
        {
            await _viewModel.LoadMembersAsync().ConfigureAwait(true);
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
