using NAudio.Wave;
using TodoAgent.Agent.Speech;
using TodoAgent.Desktop.Services;
using TodoAgent.Desktop.ViewModels;
using TodoAgent.Domain.Speech;
using TodoAgent.Domain.Undo;
using TodoAgent.Infrastructure.Audio;
using TodoAgent.Infrastructure.Persistence;
using TodoAgent.Infrastructure.Settings;

namespace TodoAgent.Tests.ViewModels;

public sealed class MeetingWorkflowViewModelTests
{
    private static readonly DateTimeOffset FixedUtc = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task MeetingRecordingWorkflow_ShouldRecordTranscribeExtractApplyAndUndoAsBatch()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"todoagent-meeting-vm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var fakeWavPath = Path.Combine(tempDir, "fake-meeting.wav");
        using (var writer = new WaveFileWriter(fakeWavPath, new WaveFormat(16000, 16, 1)))
        {
            writer.WriteSample(0.5f);
        }

        try
        {
            var timeProvider = new FixedTimeProvider(FixedUtc);
            using var repo = new SqliteTodoRepository("Data Source=:memory:");
            using var undo = new UndoService(repo);
            var settingsStore = new AppSettingsStore(Path.Combine(tempDir, "settings.json"));
            using var agentFactory = new AgentRunnerFactory(repo, settingsStore, timeProvider);
            var fakeRecorder = new FakeMeetingAudioRecorder(fakeWavPath);
            var fakeSpeechFactory = new FakeSpeechServiceFactory(
                new WhisperModelManager(Path.Combine(tempDir, "models")),
                """
                [00:05] 今天需要紧急修复音频混音边界问题。
                [00:15] 明天请补充会议转写模块的集成测试。
                """);

            using var vm = new MainWindowViewModel(
                repo,
                undo,
                settingsStore,
                agentFactory,
                timeProvider,
                logger: null,
                undoToastDuration: TimeSpan.FromSeconds(30),
                meetingRecorder: fakeRecorder,
                speechServiceFactory: fakeSpeechFactory);

            await vm.InitializeAsync(seedIfEmpty: false);
            Assert.Equal(0, vm.TaskWorkspace.InboxCount);

            // Start recording.
            await vm.ToggleMeetingRecordingCommand.ExecuteAsync(null);
            Assert.True(vm.Meeting.IsMeetingRecording);
            Assert.True(fakeRecorder.IsRecording);
            await vm.RunSampleOverdueTriageCommand.ExecuteAsync(null);
            await vm.RunSampleMeetingDemoCommand.ExecuteAsync(null);
            await vm.ExtractChecklistCommand.ExecuteAsync(null);
            Assert.False(vm.Assistant.HasPendingPlan);
            Assert.True(vm.Assistant.IsMeetingSection);
            Assert.True(vm.Meeting.IsMeetingRecording);

            // Stop recording -> transcribe -> extract pending Diff plan.
            await vm.ToggleMeetingRecordingCommand.ExecuteAsync(null);
            Assert.False(vm.Meeting.IsMeetingRecording);
            Assert.False(vm.Meeting.IsTranscribing);
            Assert.True(vm.Meeting.HasMeetingTranscript);
            Assert.True(vm.Assistant.HasPendingPlan);
            Assert.Equal(2, vm.Assistant.ProposedActions.Count);
            await vm.ToggleMeetingRecordingCommand.ExecuteAsync(null);
            Assert.False(fakeRecorder.IsRecording);

            // Approve both extracted meeting tasks.
            await vm.ApplySelectedProposalsCommand.ExecuteAsync(null);
            Assert.False(vm.Assistant.HasPendingPlan);
            Assert.Equal(2, vm.TaskWorkspace.InboxCount);
            Assert.True(vm.IsUndoToastVisible);

            // Undo the entire meeting batch in one shot.
            await vm.UndoLatestCommand.ExecuteAsync(null);
            Assert.Equal(0, vm.TaskWorkspace.InboxCount);

            // Save transcript as a permanent meeting note.
            vm.Meeting.MeetingTranscript += new string('文', 25_000) + "纪要结尾";
            vm.SetSearchTextWithoutAutoRefresh("旧筛选");
            await vm.SaveMeetingTranscriptAsNoteCommand.ExecuteAsync(null);
            Assert.Equal(1, vm.TaskWorkspace.InboxCount);
            Assert.Contains("会议纪要", vm.TaskWorkspace.Tasks[0].Title, StringComparison.Ordinal);
            Assert.Equal(vm.Meeting.MeetingTranscript, Assert.Single(await repo.ListAllTasksAsync()).Notes);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new DemoSpeechToTextService().TranscribeAsync(fakeWavPath));
            using (var writer = new WaveFileWriter(fakeWavPath, new WaveFormat(16000, 16, 1)))
            {
                writer.Write(new byte[32000], 0, 32000);
            }

            var savedTranscript = vm.Meeting.MeetingTranscript;
            await vm.ImportMeetingAudioAsync(fakeWavPath);
            Assert.Equal(savedTranscript, vm.Meeting.MeetingTranscript);
            Assert.False(vm.Assistant.HasPendingPlan);
            vm.Meeting.MeetingTranscript = DemoSpeechToTextService.SampleMeetingTranscript;
            await vm.ImportMeetingAudioAsync(fakeWavPath);
            Assert.False(vm.Meeting.HasMeetingTranscript);
            Assert.False(vm.Assistant.HasPendingPlan);
            Assert.Contains("静音", vm.Assistant.AgentErrorMessage, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private sealed class FakeMeetingAudioRecorder(string outputWavPath) : IMeetingAudioRecorder
    {
        public bool IsSupported => true;

        public bool IsRecording { get; private set; }

        public string PlatformNote => "Fake recorder for tests";

        public Task StartRecordingAsync(AudioCaptureSource source, CancellationToken cancellationToken = default)
        {
            IsRecording = true;
            return Task.CompletedTask;
        }

        public Task<AudioCaptureResult> StopRecordingAsync(CancellationToken cancellationToken = default)
        {
            IsRecording = false;
            return Task.FromResult(new AudioCaptureResult(
                outputWavPath,
                TimeSpan.FromSeconds(20),
                AudioCaptureSource.SystemAndMicrophone,
                4096));
        }
    }

    private sealed class FakeSpeechServiceFactory(WhisperModelManager modelManager, string transcript)
        : ISpeechServiceFactory
    {
        public WhisperModelManager ModelManager => modelManager;

        public ISpeechToTextService Create(AppSettings settings) => new StubSpeechService(transcript);

        public string FormatEngineBadge(AppSettings settings) => "Test ASR";

        private sealed class StubSpeechService(string text) : ISpeechToTextService
        {
            public string EngineName => "Test ASR";

            public Task<TranscriptionResult> TranscribeAsync(
                string wavFilePath,
                string? languageHint = null,
                CancellationToken cancellationToken = default) =>
                Task.FromResult(new TranscriptionResult(text, EngineName, TimeSpan.FromSeconds(20), 12, "zh"));
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }
}
