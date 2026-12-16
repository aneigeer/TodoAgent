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
        await File.WriteAllBytesAsync(fakeWavPath, [1, 2, 3, 4]);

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
            Assert.Equal(0, vm.InboxCount);

            // Start recording.
            await vm.ToggleMeetingRecordingCommand.ExecuteAsync(null);
            Assert.True(vm.IsMeetingRecording);
            Assert.True(fakeRecorder.IsRecording);

            // Stop recording -> transcribe -> extract pending Diff plan.
            await vm.ToggleMeetingRecordingCommand.ExecuteAsync(null);
            Assert.False(vm.IsMeetingRecording);
            Assert.False(vm.IsTranscribing);
            Assert.True(vm.HasMeetingTranscript);
            Assert.True(vm.HasPendingPlan);
            Assert.Equal(2, vm.ProposedActions.Count);

            // Approve both extracted meeting tasks.
            await vm.ApplySelectedProposalsCommand.ExecuteAsync(null);
            Assert.False(vm.HasPendingPlan);
            Assert.Equal(2, vm.InboxCount);
            Assert.True(vm.IsUndoToastVisible);

            // Undo the entire meeting batch in one shot.
            await vm.UndoLatestCommand.ExecuteAsync(null);
            Assert.Equal(0, vm.InboxCount);

            // Save transcript as a permanent meeting note.
            await vm.SaveMeetingTranscriptAsNoteCommand.ExecuteAsync(null);
            Assert.Equal(1, vm.InboxCount);
            Assert.Contains("会议纪要", vm.Tasks[0].Title, StringComparison.Ordinal);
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
