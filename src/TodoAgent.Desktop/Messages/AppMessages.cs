namespace TodoAgent.Desktop.Messages;

/// <summary>
/// Cross-ViewModel messages routed via CommunityToolkit.Mvvm's <see cref="CommunityToolkit.Mvvm.Messaging.IMessenger"/>
/// so child ViewModels stay decoupled from the shell <see cref="ViewModels.MainWindowViewModel"/>.
/// </summary>
public sealed record TasksRefreshRequestedMessage(Guid? PreserveSelectionId = null);

public sealed record StatusMessageChangedMessage(string Message);
