using Avalonia.Controls;
using Avalonia.Interactivity;
using Serilog;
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
            try
            {
                await _viewModel.LoadAsync().ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Unable to load Team Sync dialog");
                _viewModel.TeamErrorMessage = "无法加载团队数据，请关闭窗口后重试。";
            }
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
