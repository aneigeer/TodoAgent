namespace TodoAgent.Domain.Speech;

public enum AudioCaptureSource
{
    SystemAndMicrophone = 0,
    SystemAudioOnly = 1,
    MicrophoneOnly = 2,
}

public sealed record AudioCaptureResult(
    string WavFilePath,
    TimeSpan Duration,
    AudioCaptureSource Source,
    long FileSizeBytes);

public sealed record TranscriptionResult(
    string Transcript,
    string EngineName,
    TimeSpan AudioDuration,
    long TranscriptionDurationMs,
    string? DetectedLanguage = null);

public interface IMeetingAudioRecorder
{
    bool IsSupported { get; }

    bool IsRecording { get; }

    string PlatformNote { get; }

    Task StartRecordingAsync(AudioCaptureSource source, CancellationToken cancellationToken = default);

    Task<AudioCaptureResult> StopRecordingAsync(CancellationToken cancellationToken = default);
}

public interface ISpeechToTextService
{
    string EngineName { get; }

    Task<TranscriptionResult> TranscribeAsync(
        string wavFilePath,
        string? languageHint = null,
        CancellationToken cancellationToken = default);
}
