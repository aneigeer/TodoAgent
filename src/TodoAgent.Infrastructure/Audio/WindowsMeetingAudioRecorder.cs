#if ENABLE_WINDOWS_WASAPI
using NAudio.CoreAudioApi;
#endif
using NAudio.Wave;
using Serilog;
using TodoAgent.Domain.Speech;

namespace TodoAgent.Infrastructure.Audio;

/// <summary>
/// Captures Windows system meeting audio (WASAPI Loopback) and/or microphone audio via NAudio,
/// then mixes and resamples the result into 16 kHz / 16-bit / Mono PCM WAV for Whisper and cloud ASR.
/// </summary>
public sealed class WindowsMeetingAudioRecorder : IMeetingAudioRecorder, IDisposable
{
    public const int TargetSampleRate = WavAudioProcessor.TargetSampleRate;
    public const long DefaultMinFreeDiskBytes = 200L * 1024 * 1024;
    public const long DefaultMaxBytesPerTrack = 512L * 1024 * 1024;

    private readonly string _recordingsDirectory;
    private readonly ILogger? _logger;
    private readonly Func<AudioCaptureSource, IWaveIn>? _captureFactory;
    private readonly long _maxBytesPerTrack;
    private readonly long _minFreeDiskBytes;
    private readonly object _sync = new();

    private AudioCaptureTrack? _systemTrack;
    private AudioCaptureTrack? _micTrack;
    private AudioCaptureSource _activeSource;
    private bool _isRecording;

    public WindowsMeetingAudioRecorder(
        string recordingsDirectory,
        ILogger? logger = null,
        Func<AudioCaptureSource, IWaveIn>? captureFactory = null,
        long maxBytesPerTrack = DefaultMaxBytesPerTrack,
        long minFreeDiskBytes = DefaultMinFreeDiskBytes)
    {
        if (string.IsNullOrWhiteSpace(recordingsDirectory))
        {
            throw new ArgumentException("Recordings directory cannot be empty.", nameof(recordingsDirectory));
        }

        _recordingsDirectory = recordingsDirectory;
        _logger = logger;
        _captureFactory = captureFactory;
        _maxBytesPerTrack = Math.Max(64 * 1024, maxBytesPerTrack);
        _minFreeDiskBytes = Math.Max(0, minFreeDiskBytes);

        CleanupOrphanedTempTracks(TimeSpan.FromHours(1));
    }

    public bool IsSupported => _captureFactory is not null || (OperatingSystem.IsWindows() && HasWindowsWasapiSupport);

    private static bool HasWindowsWasapiSupport =>
#if ENABLE_WINDOWS_WASAPI
        true;
#else
        false;
#endif

    public bool IsRecording
    {
        get { lock (_sync)
            {
                return _isRecording;
            }
        }
    }

    public string PlatformNote => IsSupported
        ? "支持 Windows 系统会议声音（WASAPI Loopback）与麦克风双路采集"
        : "当前平台暂不支持实时系统内录，可使用「导入 WAV 音频」或「示例会议」体验转写提取";

    public Task StartRecordingAsync(AudioCaptureSource source, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsSupported)
        {
            throw new PlatformNotSupportedException("实时会议录音目前仅支持 Windows（WASAPI），其他平台请导入 .wav 文件。");
        }

        lock (_sync)
        {
            if (_isRecording)
            {
                throw new InvalidOperationException("已经在录音中，请先停止当前录音。");
            }

            Directory.CreateDirectory(_recordingsDirectory);
            EnsureSufficientDiskSpace(_recordingsDirectory, _minFreeDiskBytes);
            var sessionId = Guid.NewGuid().ToString("N");

            AudioCaptureTrack? sysTrack = null;
            AudioCaptureTrack? micTrack = null;
            try
            {
                if (source is AudioCaptureSource.SystemAndMicrophone or AudioCaptureSource.SystemAudioOnly)
                {
                    sysTrack = TryCreateTrack(
                        AudioCaptureSource.SystemAudioOnly,
                        Path.Combine(_recordingsDirectory, $"tmp-sys-{sessionId}.wav"));
                    if (sysTrack is null && source == AudioCaptureSource.SystemAudioOnly)
                    {
                        throw new InvalidOperationException("未检测到可用的系统音频输出设备（扬声器/耳机）。");
                    }
                }

                if (source is AudioCaptureSource.SystemAndMicrophone or AudioCaptureSource.MicrophoneOnly)
                {
                    micTrack = TryCreateTrack(
                        AudioCaptureSource.MicrophoneOnly,
                        Path.Combine(_recordingsDirectory, $"tmp-mic-{sessionId}.wav"));
                    if (micTrack is null && source == AudioCaptureSource.MicrophoneOnly)
                    {
                        throw new InvalidOperationException("未检测到可用的麦克风设备，请检查系统隐私权限或连接设备。");
                    }
                }

                if (sysTrack is null && micTrack is null)
                {
                    throw new InvalidOperationException("未检测到可用的系统音频或麦克风设备。");
                }

                sysTrack?.Start();
                micTrack?.Start();

                _systemTrack = sysTrack;
                _micTrack = micTrack;
                _activeSource = source;
                _isRecording = true;
            }
            catch
            {
                sysTrack?.Dispose();
                micTrack?.Dispose();
                throw;
            }
        }

        _logger?.Information("Started meeting audio recording (Source={Source})", source);
        return Task.CompletedTask;
    }

    public async Task<AudioCaptureResult> StopRecordingAsync(CancellationToken cancellationToken = default)
    {
        AudioCaptureTrack? sysTrack;
        AudioCaptureTrack? micTrack;
        AudioCaptureSource source;

        lock (_sync)
        {
            if (!_isRecording)
            {
                throw new InvalidOperationException("当前没有正在进行的录音。");
            }

            sysTrack = _systemTrack;
            micTrack = _micTrack;
            source = _activeSource;
            _systemTrack = null;
            _micTrack = null;
            _isRecording = false;
        }

        var tracks = new[] { sysTrack, micTrack }.OfType<AudioCaptureTrack>().ToArray();
        var finalPath = Path.Combine(_recordingsDirectory, $"meeting-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.wav");
        var staging = finalPath + ".partial";
        try
        {
            try
            {
                await Task.WhenAll(tracks.Select(track => track.StopAsync(cancellationToken))).ConfigureAwait(false);
            }
            finally
            {
                try { sysTrack?.Dispose(); }
                finally { micTrack?.Dispose(); }
            }

            var inputs = tracks.Select(track => track.FilePath).ToList();
            await Task.Run(() => WavAudioProcessor.MixAndNormalizeTo16kMonoWav(inputs, staging), cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            var duration = WavAudioProcessor.GetWavDuration(staging);
            if (duration <= TimeSpan.Zero)
            {
                throw new InvalidDataException("未采集到有效音频，请检查录音设备。");
            }

            var length = new FileInfo(staging).Length;
            File.Move(staging, finalPath);
            foreach (var input in inputs)
            {
                TryDeleteFile(input);
            }

            _logger?.Information("Stopped meeting recording: Path={Path} Duration={Duration} Bytes={Bytes}",
                finalPath, duration, length);
            return new AudioCaptureResult(finalPath, duration, source, length);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new IOException($"{ex.Message} 原始音轨保留在 {_recordingsDirectory}", ex);
        }
        finally
        {
            TryDeleteFile(staging);
        }
    }

    public static bool HasAudioSignal(string path, CancellationToken cancellationToken = default) =>
        WavAudioProcessor.HasAudioSignal(path, cancellationToken);

    public static bool IsAlreadyWhisperFormat(string wavPath) =>
        WavAudioProcessor.IsAlreadyWhisperFormat(wavPath);

    public static void NormalizeWavForWhisper(string inputWavPath, string outputWavPath) =>
        WavAudioProcessor.NormalizeWavForWhisper(inputWavPath, outputWavPath);

    public static TimeSpan GetWavDuration(string wavPath) =>
        WavAudioProcessor.GetWavDuration(wavPath);

    public void Dispose()
    {
        lock (_sync)
        {
            _systemTrack?.Dispose();
            _micTrack?.Dispose();
            _systemTrack = null;
            _micTrack = null;
            _isRecording = false;
        }
    }

    public int CleanupOrphanedTempTracks(TimeSpan olderThan)
    {
        if (!Directory.Exists(_recordingsDirectory))
        {
            return 0;
        }

        var cutoffUtc = DateTime.UtcNow - olderThan;
        var deleted = 0;
        foreach (var pattern in new[] { "tmp-sys-*.wav", "tmp-mic-*.wav", "*.partial" })
        {
            foreach (var file in Directory.EnumerateFiles(_recordingsDirectory, pattern))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) <= cutoffUtc)
                    {
                        File.Delete(file);
                        deleted++;
                    }
                }
                catch (IOException)
                {
                    // Skip files locked by another session.
                }
            }
        }

        if (deleted > 0)
        {
            _logger?.Information("Cleaned up {Count} orphaned temporary audio file(s) from {Dir}", deleted, _recordingsDirectory);
        }

        return deleted;
    }

    private AudioCaptureTrack? TryCreateTrack(AudioCaptureSource source, string filePath)
    {
        try
        {
            IWaveIn? capture = _captureFactory?.Invoke(source);
#if ENABLE_WINDOWS_WASAPI
            capture ??= source == AudioCaptureSource.SystemAudioOnly
                ? new WasapiLoopbackCapture()
                : new WasapiCapture();
#endif
            return capture is null ? null : new AudioCaptureTrack(capture, filePath, _maxBytesPerTrack);
        }
        catch (Exception ex)
        {
            _logger?.Warning(ex, "Could not initialize audio capture for {Source}.", source);
            return null;
        }
    }

    private static void EnsureSufficientDiskSpace(string directory, long minFreeBytes)
    {
        if (minFreeBytes <= 0)
        {
            return;
        }

        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(directory));
            if (string.IsNullOrWhiteSpace(root))
            {
                return;
            }

            var drive = new DriveInfo(root);
            if (drive.IsReady && drive.AvailableFreeSpace < minFreeBytes)
            {
                throw new IOException(
                    $"录音目录所在磁盘剩余空间不足（仅剩 {drive.AvailableFreeSpace / (1024 * 1024)} MB，至少需要 {minFreeBytes / (1024 * 1024)} MB）。");
            }
        }
        catch (Exception ex) when (ex is ArgumentException or UnauthorizedAccessException)
        {
            // Ignore virtual/network paths where DriveInfo is unsupported.
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Ignore temp cleanup failure.
        }
    }
}
