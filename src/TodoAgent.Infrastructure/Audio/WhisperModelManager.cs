using Whisper.net.Ggml;

namespace TodoAgent.Infrastructure.Audio;

public sealed record WhisperModelDescriptor(
    string Key,
    string DisplayName,
    string FileName,
    long EstimatedBytes,
    GgmlType GgmlType);

/// <summary>
/// Manages on-demand download and local lookup of GGML Whisper models under LocalApplicationData\TodoAgent\models.
/// Model weights are never committed to Git.
/// </summary>
public sealed class WhisperModelManager
{
    public static IReadOnlyList<WhisperModelDescriptor> SupportedModels { get; } =
    [
        new("tiny", "Whisper Tiny (~75 MB · 最快)", "ggml-tiny.bin", 77_700_000, GgmlType.Tiny),
        new("base", "Whisper Base (~142 MB · 推荐)", "ggml-base.bin", 148_000_000, GgmlType.Base),
        new("small", "Whisper Small (~466 MB · 中日英更准)", "ggml-small.bin", 488_000_000, GgmlType.Small),
    ];

    private readonly string _modelsDirectory;

    public WhisperModelManager(string modelsDirectory)
    {
        if (string.IsNullOrWhiteSpace(modelsDirectory))
        {
            throw new ArgumentException("Models directory cannot be empty.", nameof(modelsDirectory));
        }

        _modelsDirectory = modelsDirectory;
    }

    public string ModelsDirectory => _modelsDirectory;

    public static WhisperModelDescriptor GetDescriptor(string? modelKey) =>
        SupportedModels.FirstOrDefault(m => string.Equals(m.Key, modelKey, StringComparison.OrdinalIgnoreCase))
        ?? SupportedModels[1];

    public string GetModelPath(string? modelKey)
    {
        var descriptor = GetDescriptor(modelKey);
        return Path.Combine(_modelsDirectory, descriptor.FileName);
    }

    public bool IsModelDownloaded(string? modelKey)
    {
        var path = GetModelPath(modelKey);
        return File.Exists(path) && new FileInfo(path).Length > 10 * 1024 * 1024;
    }

    public async Task<string> DownloadModelAsync(
        string? modelKey,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var descriptor = GetDescriptor(modelKey);
        Directory.CreateDirectory(_modelsDirectory);

        var targetPath = Path.Combine(_modelsDirectory, descriptor.FileName);
        if (IsModelDownloaded(descriptor.Key))
        {
            progress?.Report(1.0);
            return targetPath;
        }

        var tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using var modelStream = await WhisperGgmlDownloader.Default
                .GetGgmlModelAsync(descriptor.GgmlType, QuantizationType.NoQuantization, cancellationToken)
                .ConfigureAwait(false);

            await using (var fileStream = File.Create(tempPath))
            {
                var buffer = new byte[64 * 1024];
                long totalRead = 0;
                int bytesRead;

                while ((bytesRead = await modelStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
                    totalRead += bytesRead;
                    if (progress is not null && descriptor.EstimatedBytes > 0)
                    {
                        progress.Report(Math.Clamp((double)totalRead / descriptor.EstimatedBytes, 0.0, 0.99));
                    }
                }
            }

            File.Move(tempPath, targetPath, overwrite: true);
            progress?.Report(1.0);
            return targetPath;
        }
        catch
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch (IOException)
                {
                    // Ignore partial cleanup error.
                }
            }

            throw;
        }
    }
}
