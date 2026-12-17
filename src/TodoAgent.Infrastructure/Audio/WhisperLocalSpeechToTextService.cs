using System.Diagnostics;
using System.Globalization;
using System.Text;
using Serilog;
using TodoAgent.Domain.Speech;
using Whisper.net;

namespace TodoAgent.Infrastructure.Audio;

/// <summary>
/// Fully offline local speech-to-text service powered by Whisper.net (whisper.cpp).
/// Automatically normalizes arbitrary WAV files into 16 kHz mono PCM before inference.
/// </summary>
public sealed class WhisperLocalSpeechToTextService : ISpeechToTextService
{
    private readonly WhisperModelManager _modelManager;
    private readonly string _modelKey;
    private readonly ILogger? _logger;

    public WhisperLocalSpeechToTextService(
        WhisperModelManager modelManager,
        string modelKey = "base",
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(modelManager);
        _modelManager = modelManager;
        _modelKey = WhisperModelManager.GetDescriptor(modelKey).Key;
        _logger = logger;
    }

    public string EngineName => $"Local Whisper ({_modelKey})";

    public async Task<TranscriptionResult> TranscribeAsync(
        string wavFilePath,
        string? languageHint = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(wavFilePath) || !File.Exists(wavFilePath))
        {
            throw new FileNotFoundException("找不到待转写的 WAV 音频文件。", wavFilePath);
        }

        if (!_modelManager.IsModelDownloaded(_modelKey))
        {
            throw new InvalidOperationException(
                $"本地 Whisper ({_modelKey}) 模型尚未下载，请先打开「设置 → 会议语音转写」一键下载模型，或切换为云端转写 API。");
        }

        var sw = Stopwatch.StartNew();
        var modelPath = _modelManager.GetModelPath(_modelKey);
        string? tempNormalized = null;

        try
        {
            string inputForWhisper;
            if (WindowsMeetingAudioRecorder.IsAlreadyWhisperFormat(wavFilePath))
            {
                inputForWhisper = wavFilePath;
            }
            else
            {
                tempNormalized = Path.Combine(Path.GetTempPath(), $"todoagent-whisper-{Guid.NewGuid():N}.wav");
                await Task.Run(() => WindowsMeetingAudioRecorder.NormalizeWavForWhisper(wavFilePath, tempNormalized), cancellationToken)
                    .ConfigureAwait(false);
                inputForWhisper = tempNormalized;
            }

            var audioDuration = WindowsMeetingAudioRecorder.GetWavDuration(inputForWhisper);

            var factory = _modelManager.GetOrLoadFactory(modelPath);
            var builder = factory.CreateBuilder();
            var lang = string.IsNullOrWhiteSpace(languageHint) ? "auto" : languageHint.Trim().ToLowerInvariant();
            builder = builder.WithLanguage(lang);

            using var processor = builder.Build();
            await using var wavStream = File.OpenRead(inputForWhisper);

            var sb = new StringBuilder();
            string? detectedLang = lang == "auto" ? null : lang;

            await foreach (var segment in processor.ProcessAsync(wavStream, cancellationToken).ConfigureAwait(false))
            {
                var text = segment.Text?.Trim();
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }

                detectedLang ??= segment.Language;
                if (sb.Length > 0)
                {
                    sb.AppendLine();
                }

                var start = segment.Start;
                sb.AppendFormat(
                    CultureInfo.InvariantCulture,
                    "[{0:00}:{1:00}] {2}",
                    (int)start.TotalMinutes,
                    start.Seconds,
                    text);
            }

            sw.Stop();
            var transcript = sb.ToString().Trim();
            _logger?.Information(
                "Local Whisper ({Model}) transcribed {AudioDuration} in {ElapsedMs}ms (Chars={Chars})",
                _modelKey,
                audioDuration,
                sw.ElapsedMilliseconds,
                transcript.Length);

            return new TranscriptionResult(
                Transcript: transcript,
                EngineName: EngineName,
                AudioDuration: audioDuration,
                TranscriptionDurationMs: sw.ElapsedMilliseconds,
                DetectedLanguage: detectedLang);
        }
        finally
        {
            if (tempNormalized is not null && File.Exists(tempNormalized))
            {
                try
                {
                    File.Delete(tempNormalized);
                }
                catch (IOException)
                {
                    // Ignore temp cleanup failure.
                }
            }
        }
    }
}
