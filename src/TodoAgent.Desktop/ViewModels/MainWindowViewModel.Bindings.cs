using System.Collections.ObjectModel;
using System.ComponentModel;
using TodoAgent.Domain.Models;
using TodoAgent.Domain.Team;

namespace TodoAgent.Desktop.ViewModels;

/// <summary>
/// Compiled-binding forwarding properties and change-notification bridges from
/// <see cref="TaskWorkspace"/>, <see cref="Assistant"/>, <see cref="Meeting"/>, and <see cref="Team"/>
/// onto <see cref="MainWindowViewModel"/> so existing XAML bindings stay flat and concise.
/// </summary>
public sealed partial class MainWindowViewModel
{
    // --- TaskWorkspace pass-throughs ---
    public ObservableCollection<TodoItemRowViewModel> Tasks => TaskWorkspace.Tasks;

    public ObservableCollection<SubTaskItemViewModel> EditSubTasks => TaskWorkspace.EditSubTasks;

    public TodoViewFilter SelectedView
    {
        get => TaskWorkspace.SelectedView;
        set => TaskWorkspace.SelectedView = value;
    }

    public string SearchText
    {
        get => TaskWorkspace.SearchText;
        set => TaskWorkspace.SearchText = value;
    }

    public string QuickAddTitle
    {
        get => TaskWorkspace.QuickAddTitle;
        set => TaskWorkspace.QuickAddTitle = value;
    }

    public int QuickAddPriorityIndex
    {
        get => TaskWorkspace.QuickAddPriorityIndex;
        set => TaskWorkspace.QuickAddPriorityIndex = value;
    }

    public TodoItemRowViewModel? SelectedTask
    {
        get => TaskWorkspace.SelectedTask;
        set => TaskWorkspace.SelectedTask = value;
    }

    public bool IsWritingNote
    {
        get => TaskWorkspace.IsWritingNote;
        set => TaskWorkspace.IsWritingNote = value;
    }

    public string NewNoteTitle
    {
        get => TaskWorkspace.NewNoteTitle;
        set => TaskWorkspace.NewNoteTitle = value;
    }

    public string NewNoteBody
    {
        get => TaskWorkspace.NewNoteBody;
        set => TaskWorkspace.NewNoteBody = value;
    }

    public string? NewNoteError
    {
        get => TaskWorkspace.NewNoteError;
        set => TaskWorkspace.NewNoteError = value;
    }

    public int InboxCount => TaskWorkspace.InboxCount;

    public int TodayCount => TaskWorkspace.TodayCount;

    public int OverdueCount => TaskWorkspace.OverdueCount;

    public int CompletedCount => TaskWorkspace.CompletedCount;

    public int ArchivedCount => TaskWorkspace.ArchivedCount;

    public string EditTitle
    {
        get => TaskWorkspace.EditTitle;
        set => TaskWorkspace.EditTitle = value;
    }

    public string EditNotes
    {
        get => TaskWorkspace.EditNotes;
        set => TaskWorkspace.EditNotes = value;
    }

    public int EditStatusIndex
    {
        get => TaskWorkspace.EditStatusIndex;
        set => TaskWorkspace.EditStatusIndex = value;
    }

    public int EditPriorityIndex
    {
        get => TaskWorkspace.EditPriorityIndex;
        set => TaskWorkspace.EditPriorityIndex = value;
    }

    public string EditDueDateText
    {
        get => TaskWorkspace.EditDueDateText;
        set => TaskWorkspace.EditDueDateText = value;
    }

    public string EditTagsText
    {
        get => TaskWorkspace.EditTagsText;
        set => TaskWorkspace.EditTagsText = value;
    }

    public string NewSubTaskTitle
    {
        get => TaskWorkspace.NewSubTaskTitle;
        set => TaskWorkspace.NewSubTaskTitle = value;
    }

    public string? DetailErrorMessage
    {
        get => TaskWorkspace.DetailErrorMessage;
        set => TaskWorkspace.DetailErrorMessage = value;
    }

    public AssigneeOptionViewModel? EditSelectedAssignee
    {
        get => TaskWorkspace.EditSelectedAssignee;
        set => TaskWorkspace.EditSelectedAssignee = value;
    }

    public bool HasSelectedTask => TaskWorkspace.HasSelectedTask;

    public bool HasUnsavedText => TaskWorkspace.HasUnsavedText;

    public int NoteCharacterCount => TaskWorkspace.NoteCharacterCount;

    public string PropertySummary => TaskWorkspace.PropertySummary;

    public bool HasVisibleTags => TaskWorkspace.HasVisibleTags;

    public IReadOnlyList<string> VisibleTags => TaskWorkspace.VisibleTags;

    public bool IsTaskListEmpty => TaskWorkspace.IsTaskListEmpty;

    public bool IsInboxSelected => TaskWorkspace.IsInboxSelected;

    public bool IsTodaySelected => TaskWorkspace.IsTodaySelected;

    public bool IsOverdueSelected => TaskWorkspace.IsOverdueSelected;

    public bool IsCompletedSelected => TaskWorkspace.IsCompletedSelected;

    public bool IsArchivedSelected => TaskWorkspace.IsArchivedSelected;

    public string CurrentViewTitle => TaskWorkspace.CurrentViewTitle;

    // --- Assistant pass-throughs ---
    public ObservableCollection<ProposedActionItemViewModel> ProposedActions => Assistant.ProposedActions;

    public ObservableCollection<TraceStepViewModel> TraceSteps => Assistant.TraceSteps;

    public string AgentPrompt
    {
        get => Assistant.AgentPrompt;
        set => Assistant.AgentPrompt = value;
    }

    public bool IsAgentRunning => Assistant.IsAgentRunning;

    public string AssistantSection
    {
        get => Assistant.AssistantSection;
        set => Assistant.AssistantSection = value;
    }

    public bool IsNotesSection => Assistant.IsNotesSection;

    public bool IsMeetingSection => Assistant.IsMeetingSection;

    public bool IsTeamSection => Assistant.IsTeamSection;

    public string? AgentErrorMessage
    {
        get => Assistant.AgentErrorMessage;
        set => Assistant.AgentErrorMessage = value;
    }

    public string CurrentPlanSummary => Assistant.CurrentPlanSummary;

    public bool HasPendingPlan => Assistant.HasPendingPlan;

    public int SelectedProposalCount => Assistant.SelectedProposalCount;

    public bool HasTrace => Assistant.HasTrace;

    public string TraceSummaryLine => Assistant.TraceSummaryLine;

    public bool IsChecklistPlan => Assistant.IsChecklistPlan;

    public bool CanApplyProposal => Assistant.CanApplyProposal;

    public string ApplyProposalButtonText => Assistant.ApplyProposalButtonText;

    // --- Meeting pass-throughs ---
    public bool IsMeetingRecording => Meeting.IsMeetingRecording;

    public bool IsChangingRecording => Meeting.IsChangingRecording;

    public bool IsTranscribing => Meeting.IsTranscribing;

    public string RecordingDurationDisplay => Meeting.RecordingDurationDisplay;

    public int MeetingCaptureSourceIndex
    {
        get => Meeting.MeetingCaptureSourceIndex;
        set => Meeting.MeetingCaptureSourceIndex = value;
    }

    public string MeetingTranscript
    {
        get => Meeting.MeetingTranscript;
        set => Meeting.MeetingTranscript = value;
    }

    public string SpeechEngineBadgeText => Meeting.SpeechEngineBadgeText;

    public bool HasMeetingTranscript => Meeting.HasMeetingTranscript;

    public string RecordingSourceLabel => Meeting.RecordingSourceLabel;

    public string MeetingRecordButtonText => Meeting.MeetingRecordButtonText;

    public string MeetingToolbarLabel => Meeting.MeetingToolbarLabel;

    // --- Team pass-throughs ---
    public ObservableCollection<TeamMember> TeamMembers => Team.TeamMembers;

    public ObservableCollection<AssigneeOptionViewModel> MemberFilterOptions => Team.MemberFilterOptions;

    public ObservableCollection<AssigneeOptionViewModel> AssigneePickerOptions => Team.AssigneePickerOptions;

    public bool IsEnterpriseModeEnabled => Team.IsEnterpriseModeEnabled;

    public TeamMember? ActiveTeamMember => Team.ActiveTeamMember;

    public bool IsLeaderUnlocked => Team.IsLeaderUnlocked;

    public AssigneeOptionViewModel? SelectedMemberFilter
    {
        get => Team.SelectedMemberFilter;
        set => Team.SelectedMemberFilter = value;
    }

    public string DelegationGoalPrompt
    {
        get => Team.DelegationGoalPrompt;
        set => Team.DelegationGoalPrompt = value;
    }

    public string SyncStatusBadge => Team.SyncStatusBadge;

    public bool IsSyncActive => Team.IsSyncActive;

    public bool IsCurrentUserLeader => Team.IsCurrentUserLeader;

    public bool IsEnterpriseLeader => Team.IsEnterpriseLeader;

    public bool IsEnterpriseSubordinate => Team.IsEnterpriseSubordinate;

    public string EnterpriseModeToggleText => Team.EnterpriseModeToggleText;

    public string ActivePersonaBadge => Team.ActivePersonaBadge;

    // --- Child PropertyChanged bridges ---
    private void OnTaskWorkspacePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.PropertyName))
        {
            OnPropertyChanged(e.PropertyName);
        }
    }

    private void OnAssistantPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.PropertyName))
        {
            OnPropertyChanged(e.PropertyName);
        }

        if (e.PropertyName is nameof(AssistantPanelViewModel.IsAgentRunning)
            or nameof(AssistantPanelViewModel.HasPendingPlan))
        {
            OnPropertyChanged(nameof(IsMeetingBusy));
            OnPropertyChanged(nameof(CanStartAssistantAction));
        }
    }

    private void OnMeetingPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.PropertyName))
        {
            OnPropertyChanged(e.PropertyName);
        }

        if (e.PropertyName is nameof(MeetingRecorderViewModel.IsMeetingRecording)
            or nameof(MeetingRecorderViewModel.IsChangingRecording)
            or nameof(MeetingRecorderViewModel.IsTranscribing))
        {
            OnPropertyChanged(nameof(IsMeetingBusy));
            OnPropertyChanged(nameof(CanStartAssistantAction));
        }
    }

    private void OnTeamPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TeamCollaborationViewModel.IsLeaderUnlocked)
            && !Team.IsLeaderUnlocked
            && Assistant.IsTeamSection)
        {
            Assistant.AssistantSection = "Notes";
        }

        if (!string.IsNullOrEmpty(e.PropertyName))
        {
            OnPropertyChanged(e.PropertyName);
        }
    }
}
