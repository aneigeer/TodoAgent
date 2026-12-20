using CommunityToolkit.Mvvm.ComponentModel;

namespace TodoAgent.Desktop.ViewModels;

public sealed partial class SubTaskItemViewModel : ObservableObject
{
    public SubTaskItemViewModel(Guid id, string title, bool isCompleted)
    {
        Id = id;
        _title = title;
        _isCompleted = isCompleted;
    }

    public Guid Id { get; }

    [ObservableProperty]
    private string _title;

    [ObservableProperty]
    private bool _isCompleted;

    [ObservableProperty]
    private bool _isExecuting;

    [ObservableProperty]
    private string? _executionResult;

    [ObservableProperty]
    private string? _executionError;
}
