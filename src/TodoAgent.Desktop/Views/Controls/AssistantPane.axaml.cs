using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using TodoAgent.Desktop.ViewModels;

namespace TodoAgent.Desktop.Views.Controls;

public sealed partial class AssistantPane : UserControl
{
    public AssistantPane() => InitializeComponent();

    public event EventHandler<RoutedEventArgs>? ExtractRequested;
    public event EventHandler<RoutedEventArgs>? OpenSettingsRequested;
    public event EventHandler<RoutedEventArgs>? OpenTeamSyncRequested;
    public event EventHandler<RoutedEventArgs>? ImportAudioRequested;

    private void OnExtractClick(object? sender, RoutedEventArgs e) => ExtractRequested?.Invoke(this, e);
    private void OnOpenSettingsClick(object? sender, RoutedEventArgs e) => OpenSettingsRequested?.Invoke(this, e);
    private void OnOpenTeamSyncClick(object? sender, RoutedEventArgs e) => OpenTeamSyncRequested?.Invoke(this, e);
    private void OnImportAudioClick(object? sender, RoutedEventArgs e) => ImportAudioRequested?.Invoke(this, e);

    public void ScrollToHome() => AgentScroll.ScrollToHome();

    private void OnAssistantKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || !e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            return;
        }

        if (DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        var command = vm.Assistant.IsTeamSection ? vm.RunTeamDelegationCommand : vm.RunAgentPlanCommand;
        if (command.CanExecute(null))
        {
            command.Execute(null);
        }

        e.Handled = true;
    }
}
