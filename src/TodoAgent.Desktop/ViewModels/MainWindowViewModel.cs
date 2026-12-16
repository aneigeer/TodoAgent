using CommunityToolkit.Mvvm.ComponentModel;

namespace TodoAgent.Desktop.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject
{
    [ObservableProperty]
    private string _title = "TodoAgent";

    [ObservableProperty]
    private string _statusMessage = "Local-first Todo Desktop App · Avalonia 11 Skeleton Ready";
}
