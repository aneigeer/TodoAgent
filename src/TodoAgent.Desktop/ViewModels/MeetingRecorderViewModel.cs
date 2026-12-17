using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Serilog;
using TodoAgent.Agent.Speech;
using TodoAgent.Desktop.Services;
using TodoAgent.Domain.Speech;
using TodoAgent.Infrastructure.Audio;
using TodoAgent.Infrastructure.Settings;

namespace TodoAgent.Desktop.ViewModels;

/// <summary>
/// Manages meeting audio capture state, duration timer, WAV audio transcription,
/// and meeting transcript draft state.
/// </summary>
public sealed partial class MeetingRecorderViewModel : ObservableObject, IDisposable
{
    private readonly IMeetingAudioRecorder? _meetingRecorder;
    private readonly ISpeechServiceFactory? _speechServiceFactory;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger? _logger;

    private CancellationTokenSource? _recordingTimerCts;
    private DateTimeOffset _recordingStartedUtc;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MeetingRecordButtonText))]
    [NotifyPropertyChangedFor(nameof(MeetingToolbarLabel))]
    private bool _isMeetingRecording;

    [ObservableProperty]
    private bool _isChangingRecording;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MeetingRecordButtonText))]
    private bool _isTranscribing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MeetingRecordButtonText))]
    [NotifyPropertyChangedFor(nameof(MeetingToolbarLabel))]
    private string _recordingDurationDisplay = "00:00";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RecordingSourceLabel))]
    private int _meetingCaptureSourceIndex;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMeetingTranscript))]
    private string _meetingTranscript = string.Empty;

    [ObservableProperty]
    private string _speechEngineBadgeText = "未配置转写";

    public MeetingRecorderViewModel(
        IMeetingAudioRecorder? meetingRecorder,
        ISpeechServiceFactory? speechServiceFactory,
        TimeProvider timeProvider,
        ILogger? logger = null)
    {
        _meetingRecorder = meetingRecorder;
        _speechServiceFactory = speechServiceFactory;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public bool HasMeetingTranscript => !string.IsNullOrWhiteSpace(MeetingTranscript);

    public string RecordingSourceLabel => (AudioCaptureSource)MeetingCaptureSourceIndex switch
    {
        AudioCaptureSource.SystemAudioOnly => "系统声音",
        AudioCaptureSource.MicrophoneOnly => "麦克风",
        _ => "系统声音和麦克风",
    };

    public string MeetingRecordButtonText => IsMeetingRecording
        ? $"停止录音  {RecordingDurationDisplay}"
        : IsTranscribing
            ? "正在语音转文字…"
            : "开始会议录音";

    public string MeetingToolbarLabel => IsMeetingRecording
        ? $"停止 {RecordingDurationDisplay}"
        : "会议录音";

    public void SyncSettings(AppSettings settings)
    {
        SpeechEngineBadgeText = _speechServiceFactory?.FormatEngineBadge(settings) ?? "未配置转写";
        MeetingCaptureSourceIndex = (int)settings.Speech.CaptureSource;
    }

    public async Task<(bool Started, string? ErrorMessage, string? StatusMessage)> StartRecordingAsync()
    {
        if (_meetingRecorder is null || !_meetingRecorder.IsSupported)
        {
            var msg = _meetingRecorder?.PlatformNote
                ?? "当前环境未启用系统录音设备，可点击「导入 WAV」或「示例会议」体验自动转写与待办提取。";
            return (false, msg, null);
        }

        try
        {
            var source = Enum.IsDefined(typeof(AudioCaptureSource), MeetingCaptureSourceIndex)
                ? (AudioCaptureSource)MeetingCaptureSourceIndex
                : AudioCaptureSource.SystemAndMicrophone;

            IsChangingRecording = true;
            await _meetingRecorder.StartRecordingAsync(source).ConfigureAwait(true);
            _recordingStartedUtc = _timeProvider.GetUtcNow();
            RecordingDurationDisplay = "00:00";
            IsMeetingRecording = true;
            StartRecordingTimer();
            return (true, null, "正在录音，点击停止后保存音频并尝试转写");
        }
        catch (Exception ex)
        {
            IsMeetingRecording = false;
            _logger?.Warning(ex, "Failed to start meeting audio recording");
            return (false, $"无法启动录音：{ex.Message}", "启动会议录音失败");
        }
        finally
        {
            IsChangingRecording = false;
        }
    }

    public async Task<AudioCaptureResult?> StopRecordingAsync()
    {
        IsChangingRecording = true;
        StopRecordingTimer();
        IsMeetingRecording = false;

        if (_meetingRecorder is null)
        {
            IsChangingRecording = false;
            return null;
        }

        try
        {
            return await _meetingRecorder.StopRecordingAsync().ConfigureAwait(true);
        }
        finally
        {
            IsChangingRecording = false;
        }
    }

    public async Task<(bool Succeeded, string? ErrorMessage, string StatusMessage)> TranscribeAudioAsync(
        string wavFilePath,
        AppSettings settings,
        CancellationToken cancellationToken)
    {
        if (MeetingTranscript == DemoSpeechToTextService.SampleMeetingTranscript)
        {
            MeetingTranscript = string.Empty;
        }

        IsTranscribing = true;
        try
        {
            if (!await Task.Run(() => WindowsMeetingAudioRecorder.HasAudioSignal(wavFilePath, cancellationToken), cancellationToken)
                    .ConfigureAwait(true))
            {
                return (false, "这段录音是静音，未生成待办。请检查声音来源。", "未检测到音频信号");
            }

            var speechService = _speechServiceFactory is not null
                ? _speechServiceFactory.Create(settings)
                : new DemoSpeechToTextService();

            var result = await speechService
                .TranscribeAsync(wavFilePath, settings.Speech.LanguageHint, cancellationToken)
                .ConfigureAwait(true);

            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(result.Transcript))
            {
                return (false, "未识别到清晰人声（可能是静音或设备未开启播放）。", "语音转写结果为空");
            }

            MeetingTranscript = result.Transcript;
            return (true, null, $"语音转写完成（{result.EngineName} · {result.TranscriptionDurationMs} ms），正在提取待办…");
        }
        catch (OperationCanceledException)
        {
            return (false, null, "已取消语音转写");
        }
        catch (Exception ex)
        {
            _logger?.Warning(ex, "Speech transcription failed for {Path}", wavFilePath);
            return (false, $"语音转写失败：{ex.Message}", "语音转写失败");
        }
        finally
        {
            IsTranscribing = false;
        }
    }

    public void StopRecordingTimer()
    {
        _recordingTimerCts?.Cancel();
        _recordingTimerCts?.Dispose();
        _recordingTimerCts = null;
    }

    public void Dispose()
    {
        StopRecordingTimer();
    }

    private void StartRecordingTimer()
    {
        StopRecordingTimer();
        var cts = new CancellationTokenSource();
        _recordingTimerCts = cts;
        _ = RunRecordingTimerAsync(cts);
    }

    private async Task RunRecordingTimerAsync(CancellationTokenSource cts)
    {
        try
        {
            while (!cts.IsCancellationRequested && IsMeetingRecording)
            {
                var elapsed = _timeProvider.GetUtcNow() - _recordingStartedUtc;
                if (elapsed < TimeSpan.Zero)
                {
                    elapsed = TimeSpan.Zero;
                }

                RecordingDurationDisplay = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0:00}:{1:00}",
                    (int)elapsed.TotalMinutes,
                    elapsed.Seconds);
                await Task.Delay(TimeSpan.FromSeconds(1), cts.Token).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped cleanly.
        }
    }
}
