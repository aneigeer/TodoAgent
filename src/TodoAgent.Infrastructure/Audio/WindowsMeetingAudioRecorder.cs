using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Serilog;
using TodoAgent.Domain.Speech;

namespace TodoAgent.Infrastructure.Audio;

/// <summary>
/// Captures Windows system meeting audio (WASAPI Loopback) and/or microphone audio via NAudio,
/// then mixes and resamples the result into 16 kHz / 16-bit / Mono PCM WAV ready for Whisper &amp; cloud ASR.
/// On non-Windows platforms, compiles cleanly and degrades gracefully (file import and Demo remain available).
/// </summary>
public sealed class WindowsMeetingAudioRecorder : IMeetingAudioRecorder, IDisposable
{
    public const int TargetSampleRate = 16_000;

    private readonly string _recordingsDirectory;
    private readonly ILogger? _logger;
    private readonly object _sync = new();

    private CaptureTrack? _systemTrack;
    private CaptureTrack? _micTrack;
    private AudioCaptureSource _activeSource;
    private Stopwatch? _recordingStopwatch;
    private bool _isRecording;

    public WindowsMeetingAudioRecorder(string recordingsDirectory, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(recordingsDirectory))
        {
            throw new ArgumentException("Recordings directory cannot be empty.", nameof(recordingsDirectory));
        }

        _recordingsDirectory = recordingsDirectory;
        _logger = logger;
    }

    public bool IsSupported => OperatingSystem.IsWindows();

    public bool IsRecording
    {
        get
        {
            lock (_sync)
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

        if (!OperatingSystem.IsWindows())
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
            var sessionId = Guid.NewGuid().ToString("N");

            CaptureTrack? sysTrack = null;
            CaptureTrack? micTrack = null;

            try
            {
                if (source is AudioCaptureSource.SystemAndMicrophone or AudioCaptureSource.SystemAudioOnly)
                {
                    var sysPath = Path.Combine(_recordingsDirectory, $"tmp-sys-{sessionId}.wav");
                    sysTrack = TryCreateLoopbackTrack(sysPath);
                    if (sysTrack is null && source == AudioCaptureSource.SystemAudioOnly)
                    {
                        throw new InvalidOperationException("未检测到可用的系统音频输出设备（扬声器/耳机）。");
                    }
                }

                if (source is AudioCaptureSource.SystemAndMicrophone or AudioCaptureSource.MicrophoneOnly)
                {
                    var micPath = Path.Combine(_recordingsDirectory, $"tmp-mic-{sessionId}.wav");
                    micTrack = TryCreateMicrophoneTrack(micPath);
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
                _recordingStopwatch = Stopwatch.StartNew();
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
        CaptureTrack? sysTrack;
        CaptureTrack? micTrack;
        AudioCaptureSource source;
        TimeSpan duration;

        lock (_sync)
        {
            if (!_isRecording)
            {
                throw new InvalidOperationException("当前没有正在进行的录音。");
            }

            sysTrack = _systemTrack;
            micTrack = _micTrack;
            source = _activeSource;
            duration = _recordingStopwatch?.Elapsed ?? TimeSpan.Zero;

            _systemTrack = null;
            _micTrack = null;
            _recordingStopwatch = null;
            _isRecording = false;
        }

        var tempFiles = new List<string>();
        try
        {
            if (sysTrack is not null)
            {
                await sysTrack.StopAsync(cancellationToken).ConfigureAwait(false);
                tempFiles.Add(sysTrack.FilePath);
            }

            if (micTrack is not null)
            {
                await micTrack.StopAsync(cancellationToken).ConfigureAwait(false);
                tempFiles.Add(micTrack.FilePath);
            }

            var validInputs = tempFiles
                .Where(path => File.Exists(path) && new FileInfo(path).Length > 128)
                .ToList();

            var finalPath = Path.Combine(
                _recordingsDirectory,
                $"meeting-{DateTime.Now:yyyyMMdd-HHmmss}.wav");

            if (validInputs.Count == 0)
            {
                // Write a minimal valid 16kHz mono silent WAV so downstream checks can cleanly report silence.
                WriteSilentWav(finalPath, TimeSpan.FromSeconds(1));
            }
            else
            {
                await Task.Run(() => MixAndNormalizeTo16kMonoWav(validInputs, finalPath), cancellationToken)
                    .ConfigureAwait(false);
            }

            var fileInfo = new FileInfo(finalPath);
            var actualDuration = GetWavDuration(finalPath);
            if (actualDuration <= TimeSpan.Zero)
            {
                actualDuration = duration;
            }

            _logger?.Information(
                "Stopped meeting recording: Path={Path} Duration={Duration} Bytes={Bytes}",
                finalPath,
                actualDuration,
                fileInfo.Length);

            return new AudioCaptureResult(finalPath, actualDuration, source, fileInfo.Length);
        }
        finally
        {
            sysTrack?.Dispose();
            micTrack?.Dispose();
            foreach (var temp in tempFiles)
            {
                TryDeleteFile(temp);
            }
        }
    }

    /// <summary>
    /// Converts any standard PCM/IEEE-float WAV file into 16 kHz / 16-bit / Mono PCM WAV required by Whisper.net.
    /// </summary>
    public static void NormalizeWavForWhisper(string inputWavPath, string outputWavPath)
    {
        if (string.IsNullOrWhiteSpace(inputWavPath) || !File.Exists(inputWavPath))
        {
            throw new FileNotFoundException("找不到指定的 WAV 音频文件。", inputWavPath);
        }

        MixAndNormalizeTo16kMonoWav([inputWavPath], outputWavPath);
    }

    public static TimeSpan GetWavDuration(string wavPath)
    {
        try
        {
            using var reader = new WaveFileReader(wavPath);
            return reader.TotalTime;
        }
        catch (Exception)
        {
            return TimeSpan.Zero;
        }
    }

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

    private CaptureTrack? TryCreateLoopbackTrack(string filePath)
    {
        try
        {
            var capture = new WasapiLoopbackCapture();
            return new CaptureTrack(capture, filePath);
        }
        catch (Exception ex)
        {
            _logger?.Warning(ex, "Could not initialize WASAPI loopback capture.");
            return null;
        }
    }

    private CaptureTrack? TryCreateMicrophoneTrack(string filePath)
    {
        try
        {
            var capture = new WasapiCapture();
            return new CaptureTrack(capture, filePath);
        }
        catch (Exception ex)
        {
            _logger?.Warning(ex, "Could not initialize WASAPI microphone capture.");
            return null;
        }
    }

    private static void MixAndNormalizeTo16kMonoWav(IReadOnlyList<string> inputPaths, string outputPath)
    {
        var readers = new List<WaveFileReader>(inputPaths.Count);
        try
        {
            var providers = new List<ISampleProvider>(inputPaths.Count);
            foreach (var path in inputPaths)
            {
                var reader = new WaveFileReader(path);
                if (reader.Length == 0)
                {
                    reader.Dispose();
                    continue;
                }

                readers.Add(reader);
                ISampleProvider sampleProvider = reader.ToSampleProvider();

                if (sampleProvider.WaveFormat.Channels > 1)
                {
                    sampleProvider = new StereoToMonoSampleProvider(sampleProvider)
                    {
                        LeftVolume = 0.5f,
                        RightVolume = 0.5f,
                    };
                }

                if (sampleProvider.WaveFormat.SampleRate != TargetSampleRate)
                {
                    sampleProvider = new WdlResamplingSampleProvider(sampleProvider, TargetSampleRate);
                }

                providers.Add(sampleProvider);
            }

            if (providers.Count == 0)
            {
                WriteSilentWav(outputPath, TimeSpan.FromSeconds(1));
                return;
            }

            ISampleProvider finalProvider = providers.Count == 1
                ? providers[0]
                : new MixingSampleProvider(providers);

            if (providers.Count > 1)
            {
                finalProvider = new VolumeSampleProvider(finalProvider) { Volume = 0.85f };
            }

            var directory = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            WaveFileWriter.CreateWaveFile16(outputPath, finalProvider);
        }
        finally
        {
            foreach (var reader in readers)
            {
                reader.Dispose();
            }
        }
    }

    private static void WriteSilentWav(string outputPath, TimeSpan duration)
    {
        var directory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var format = new WaveFormat(TargetSampleRate, 16, 1);
        using var writer = new WaveFileWriter(outputPath, format);
        var byteCount = (int)(format.AverageBytesPerSecond * duration.TotalSeconds);
        writer.Write(new byte[Math.Max(byteCount, 3200)], 0, Math.Max(byteCount, 3200));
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

    private sealed class CaptureTrack : IDisposable
    {
        private readonly IWaveIn _capture;
        private readonly WaveFileWriter _writer;
        private readonly TaskCompletionSource _stoppedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object _writeSync = new();
        private bool _disposed;

        public CaptureTrack(IWaveIn capture, string filePath)
        {
            _capture = capture;
            FilePath = filePath;
            _writer = new WaveFileWriter(filePath, capture.WaveFormat);

            _capture.DataAvailable += OnDataAvailable;
            _capture.RecordingStopped += OnRecordingStopped;
        }

        public string FilePath { get; }

        public void Start() => _capture.StartRecording();

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            _capture.StopRecording();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await _stoppedTcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Proceed to flush/dispose safely.
            }

            lock (_writeSync)
            {
                _writer.Flush();
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _capture.DataAvailable -= OnDataAvailable;
            _capture.RecordingStopped -= OnRecordingStopped;

            lock (_writeSync)
            {
                _writer.Dispose();
            }

            _capture.Dispose();
        }

        private void OnDataAvailable(object? sender, WaveInEventArgs e)
        {
            if (e.BytesRecorded <= 0)
            {
                return;
            }

            lock (_writeSync)
            {
                if (!_disposed)
                {
                    _writer.Write(e.Buffer, 0, e.BytesRecorded);
                }
            }
        }

        private void OnRecordingStopped(object? sender, StoppedEventArgs e)
        {
            _stoppedTcs.TrySetResult();
        }
    }
}
