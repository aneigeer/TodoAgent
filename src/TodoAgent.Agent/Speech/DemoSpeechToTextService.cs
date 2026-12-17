using TodoAgent.Domain.Speech;

namespace TodoAgent.Agent.Speech;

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
        throw new InvalidOperationException("请在设置中下载本地 Whisper 模型或配置转写 API，再导入录音。示例会议仅用于演示。");
    }
}
