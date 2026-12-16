using System.Diagnostics;
using TodoAgent.Domain.Speech;

namespace TodoAgent.Agent.Speech;

/// <summary>
/// Zero-dependency demo transcription engine so reviewers without a local Whisper model or cloud API key
/// can test the full Meeting Audio -> Transcript -> Guarded Todo Extraction flow in one click.
/// </summary>
public sealed class DemoSpeechToTextService : ISpeechToTextService
{
    public const string SampleMeetingTranscript = """
        [00:02] 大家好，我们先快速过一下本周发布的几个关键事项。
        [00:09] 首先今天下班前需要紧急修复登录态刷新偶发超时的问题，不然会影响演示体验。
        [00:18] 第二件事，明天之前请整理好 SQLite FTS5 的中英文检索压测数据，并补充到 README 里。
        [00:29] 另外本周五前安排一次 Avalonia 暗色主题在 1280x720 屏幕上的走查，确保没有文字截断。
        [00:41] 下周我们还需要调研把 TodoReadTools 暴露为 MCP Server 的接口草案。
        [00:50] 好的，今天会议就到这里，大家辛苦了。
        """;

    public string EngineName => "Demo ASR (示例会议转写)";

    public Task<TranscriptionResult> TranscribeAsync(
        string wavFilePath,
        string? languageHint = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sw = Stopwatch.StartNew();

        var hasRealFile = !string.IsNullOrWhiteSpace(wavFilePath) && File.Exists(wavFilePath);
        var transcript = hasRealFile
            ? "[提示：当前为 Demo 转写模式；如需识别真实录音，请在「设置 → 会议语音转写」一键下载本地 Whisper 模型或配置转写 API]\n"
              + SampleMeetingTranscript
            : SampleMeetingTranscript;

        sw.Stop();
        return Task.FromResult(new TranscriptionResult(
            Transcript: transcript,
            EngineName: EngineName,
            AudioDuration: TimeSpan.FromSeconds(52),
            TranscriptionDurationMs: Math.Max(1, sw.ElapsedMilliseconds),
            DetectedLanguage: "zh"));
    }
}
