using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Serilog;
using TodoAgent.Desktop.ViewModels;

namespace TodoAgent.Desktop.Views;

public sealed partial class MainWindow : Window
{
    private readonly MainWindowViewModel _viewModel;
    private bool _boundsRestored;
    private bool _allowClose;
    private bool _isSavingBoundsOnClose;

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
        NoteBody.AddHandler(KeyDownEvent, OnNoteKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        SizeChanged += (_, e) => _viewModel.IsCompact = e.NewSize.Width < 1320;
        _viewModel.IsCompact = Width < 1320;
    }

    private async void OnWindowOpened(object? sender, EventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        try
        {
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
        catch (Exception ex)
        {
            Log.Error(ex, "Unhandled error during MainWindow initialization");
            _viewModel.StatusMessage = $"初始化异常：{ex.Message}";
        }
    }

    internal Func<Task>? BeforeCloseAsync { get; set; }

    private async void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_viewModel is null || _allowClose)
        {
            return;
        }

        e.Cancel = true;
        if (_isSavingBoundsOnClose)
        {
            return;
        }

        _isSavingBoundsOnClose = true;

        var isMaximized = WindowState == WindowState.Maximized;
        var width = isMaximized ? _viewModel.CurrentSettings.Window.Width : Width;
        var height = isMaximized ? _viewModel.CurrentSettings.Window.Height : Height;
        int? posX = isMaximized ? _viewModel.CurrentSettings.Window.PositionX : Position.X;
        int? posY = isMaximized ? _viewModel.CurrentSettings.Window.PositionY : Position.Y;

        try
        {
            await _viewModel.SaveWindowBoundsAsync(width, height, posX, posY, isMaximized).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to save window bounds on exit");
        }
        try
        {
            if (BeforeCloseAsync is { } beforeClose)
            {
                await beforeClose().ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to finish service shutdown");
        }
        finally
        {
            _allowClose = true;
            Close();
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
        if (e.Key == Key.Escape && !isPrimaryModifier)
        {
            if (_viewModel.IsWritingNote)
            {
                _viewModel.IsWritingNote = false;
            }
            else if (_viewModel.IsAgentSelected)
            {
                _viewModel.IsAgentSelected = false;
            }
            else
            {
                _viewModel.ShowLibrary();
            }

            e.Handled = true;
            return;
        }

        if (!isPrimaryModifier)
        {
            return;
        }

        if (_viewModel.IsWritingNote)
        {
            if (e.Key == Key.S && _viewModel.SaveNewNoteCommand.CanExecute(null))
            {
                _viewModel.SaveNewNoteCommand.Execute(null);
                e.Handled = true;
            }
            return;
        }

        switch (e.Key)
        {
            case Key.D1:
                _viewModel.ToggleLibraryCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.D2:
                _viewModel.ToggleAgentCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.S when _viewModel.HasSelectedTask:
                if (_viewModel.SaveSelectedTaskCommand.CanExecute(null))
                {
                    _viewModel.SaveSelectedTaskCommand.Execute(null);
                }
                e.Handled = true;
                break;

            case Key.N when e.KeyModifiers.HasFlag(KeyModifiers.Shift):
                ComposeNote();
                e.Handled = true;
                break;

            case Key.N:
                _viewModel.ShowLibrary();
                QuickAddTextBox.Focus();
                QuickAddTextBox.SelectAll();
                e.Handled = true;
                break;

            case Key.F:
                _viewModel.ShowLibrary();
                SearchTextBox.Focus();
                SearchTextBox.SelectAll();
                e.Handled = true;
                break;

            case Key.Z when e.KeyModifiers.HasFlag(KeyModifiers.Shift):
            case Key.Y:
                if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not TextBox
                    && _viewModel.RedoLatestCommand.CanExecute(null))
                {
                    _viewModel.RedoLatestCommand.Execute(null);
                    e.Handled = true;
                }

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

    private void OnComposeClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        ComposeNote();
    }

    private void OnAssistantKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || !e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
        var command = _viewModel.IsTeamSection ? _viewModel.RunTeamDelegationCommand : _viewModel.RunAgentPlanCommand;
        if (command.CanExecute(null)) command.Execute(null);
        e.Handled = true;
    }

    private void OnNoteKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Shift)
            && (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta)))
        {
            ExtractChecklist();
            e.Handled = true;
        }
    }

    private void ComposeNote()
    {
        _viewModel.IsWritingNote = true;
        NewNoteEditor.Focus();
    }

    private void OnReturnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _viewModel.IsWritingNote = false;

    private void OnExtractClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => ExtractChecklist();

    private void ExtractChecklist()
    {
        var selected = NoteBody.SelectedText;
        if (_viewModel.ExtractChecklistCommand.CanExecute(selected))
        {
            AgentScroll.ScrollToHome();
            _viewModel.ExtractChecklistCommand.Execute(selected);
        }
    }

    private void OnAddClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        QuickAddTextBox.Focus();
        if (_viewModel.QuickAddTaskCommand.CanExecute(null))
        {
            _viewModel.QuickAddTaskCommand.Execute(null);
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

    private async void OnImportAudioClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_viewModel is null || StorageProvider is null)
        {
            return;
        }

        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择会议录音 WAV 文件",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("WAV 音频文件") { Patterns = ["*.wav"] },
                ],
            }).ConfigureAwait(true);

            var file = files.FirstOrDefault();
            var path = file?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path))
            {
                await _viewModel.ImportMeetingAudioAsync(path).ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Unhandled error while importing meeting audio");
            _viewModel.StatusMessage = $"导入音频失败：{ex.Message}";
        }
    }

    private async void OnOpenTeamSyncClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        try
        {
            var dialogVm = _viewModel.CreateTeamSyncDialogViewModel();
            if (dialogVm is null)
            {
                return;
            }

            var dialog = new TeamSyncWindow(dialogVm);
            await dialog.ShowDialog(this).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Unhandled error while opening Team Sync dialog");
            _viewModel.StatusMessage = $"打开团队联机设置失败：{ex.Message}";
        }
    }

    private async void OnOpenSettingsClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        try
        {
            using var dialogVm = _viewModel.CreateSettingsDialogViewModel();
            var dialog = new SettingsWindow(dialogVm);
            var saved = await dialog.ShowDialog<bool>(this).ConfigureAwait(true);
            if (saved)
            {
                await _viewModel.ApplySettingsAsync(dialogVm.BuildUpdatedSettings()).ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Unhandled error while opening Settings dialog");
            _viewModel.StatusMessage = $"打开设置失败：{ex.Message}";
        }
    }
}
