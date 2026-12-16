using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using TodoAgent.Desktop.ViewModels;

namespace TodoAgent.Desktop.Views;

public sealed partial class MainWindow : Window
{
    private readonly MainWindowViewModel _viewModel;
    private bool _boundsRestored;

    public MainWindow()
    {
        InitializeComponent();
        _viewModel = null!;
    }

    public MainWindow(MainWindowViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        _viewModel = viewModel;
        DataContext = viewModel;

        InitializeComponent();

        Opened += OnWindowOpened;
        Closing += OnWindowClosing;
        KeyDown += OnWindowKeyDown;
    }

    private async void OnWindowOpened(object? sender, EventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        await _viewModel.InitializeAsync(seedIfEmpty: true).ConfigureAwait(true);

        if (!_boundsRestored)
        {
            _boundsRestored = true;
            var window = _viewModel.CurrentSettings.Window;
            Width = Math.Clamp(window.Width, MinWidth, 3840);
            Height = Math.Clamp(window.Height, MinHeight, 2160);

            if (window.PositionX is { } x && window.PositionY is { } y
                && x is >= -2000 and <= 8000
                && y is >= -2000 and <= 4000)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Position = new PixelPoint(x, y);
            }

            if (window.IsMaximized)
            {
                WindowState = WindowState.Maximized;
            }
        }
    }

    private async void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        var isMaximized = WindowState == WindowState.Maximized;
        var width = isMaximized ? _viewModel.CurrentSettings.Window.Width : Width;
        var height = isMaximized ? _viewModel.CurrentSettings.Window.Height : Height;
        int? posX = isMaximized ? _viewModel.CurrentSettings.Window.PositionX : Position.X;
        int? posY = isMaximized ? _viewModel.CurrentSettings.Window.PositionY : Position.Y;

        try
        {
            await _viewModel.SaveWindowBoundsAsync(width, height, posX, posY, isMaximized).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // Avoid blocking app shutdown if local disk is temporarily unavailable.
        }
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        var isPrimaryModifier = e.KeyModifiers.HasFlag(KeyModifiers.Control)
                                || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        if (!isPrimaryModifier)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.N:
                QuickAddTextBox.Focus();
                QuickAddTextBox.SelectAll();
                e.Handled = true;
                break;

            case Key.F:
                SearchTextBox.Focus();
                SearchTextBox.SelectAll();
                e.Handled = true;
                break;

            case Key.Z:
                // Only trigger app-level undo when user is not actively typing inside a TextBox.
                if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not TextBox
                    && _viewModel.UndoLatestCommand.CanExecute(null))
                {
                    _viewModel.UndoLatestCommand.Execute(null);
                    e.Handled = true;
                }

                break;
        }
    }

    private void OnQuickAddKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _viewModel?.QuickAddTaskCommand.CanExecute(null) == true)
        {
            _viewModel.QuickAddTaskCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnNewSubTaskKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _viewModel?.AddSubTaskCommand.CanExecute(null) == true)
        {
            _viewModel.AddSubTaskCommand.Execute(null);
            e.Handled = true;
        }
    }

    private async void OnOpenSettingsClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        var dialogVm = _viewModel.CreateSettingsDialogViewModel();
        var dialog = new SettingsWindow(dialogVm);
        var saved = await dialog.ShowDialog<bool>(this).ConfigureAwait(true);
        if (saved)
        {
            await _viewModel.ApplySettingsAsync(dialogVm.BuildUpdatedSettings()).ConfigureAwait(true);
        }
    }
}
