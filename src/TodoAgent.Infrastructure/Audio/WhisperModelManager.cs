using System.Collections.Concurrent;
using System.Security.Cryptography;
using Whisper.net;
using Whisper.net.Ggml;

namespace TodoAgent.Infrastructure.Audio;

public sealed record WhisperModelDescriptor(
    string Key,
    string DisplayName,
    string FileName,
    long EstimatedBytes,
    GgmlType GgmlType,
    string ExpectedSha256);

/// <summary>
/// Manages on-demand download, cryptographic SHA-256 + byte-length verification, concurrency locking,
/// and cached <see cref="WhisperFactory"/> instances for GGML Whisper models under LocalApplicationData\TodoAgent\models.
/// Model weights are never committed to Git.
/// </summary>
public sealed class WhisperModelManager : IDisposable
{
    public static IReadOnlyList<WhisperModelDescriptor> SupportedModels { get; } =
    [
        new(
            "tiny",
            "Whisper Tiny (~75 MB · 最快)",
            "ggml-tiny.bin",
            77_691_713,
            GgmlType.Tiny,
            "be07e048e1e599ad46341c8d2a135645097a538221678b7acdd1b1919c6e1b21"),
        new(
            "base",
            "Whisper Base (~142 MB · 推荐)",
            "ggml-base.bin",
            147_951_465,
            GgmlType.Base,
            "60ed5bc3dd14eea856493d334349b405782ddcaf0028d4b5df4088345fba2efe"),
        new(
            "small",
            "Whisper Small (~466 MB · 中日英更准)",
            "ggml-small.bin",
            487_601_967,
            GgmlType.Small,
            "1be3a9b2063867b937e64e2ec7483364a79917e157fa98c5d94b5c1fffea987b"),
    ];

    private readonly string _modelsDirectory;
    private readonly IReadOnlyList<WhisperModelDescriptor> _descriptors;
    private readonly Func<WhisperModelDescriptor, CancellationToken, Task<Stream>> _streamProvider;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _downloadLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _factoryCacheLock = new();
    private readonly Dictionary<string, CachedWhisperFactory> _factoryCache = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public WhisperModelManager(
        string modelsDirectory,
        Func<WhisperModelDescriptor, CancellationToken, Task<Stream>>? streamProvider = null,
        IReadOnlyList<WhisperModelDescriptor>? customDescriptors = null)
    {
        if (string.IsNullOrWhiteSpace(modelsDirectory))
        {
            throw new ArgumentException("Models directory cannot be empty.", nameof(modelsDirectory));
        }

        _modelsDirectory = modelsDirectory;
        _descriptors = customDescriptors is { Count: > 0 } ? customDescriptors : SupportedModels;
        _streamProvider = streamProvider
            ?? ((descriptor, ct) => WhisperGgmlDownloader.Default.GetGgmlModelAsync(
                descriptor.GgmlType,
                QuantizationType.NoQuantization,
                ct));
    }

    public string ModelsDirectory => _modelsDirectory;

    public static WhisperModelDescriptor GetDescriptor(string? modelKey) =>
        SupportedModels.FirstOrDefault(m => string.Equals(m.Key, modelKey, StringComparison.OrdinalIgnoreCase))
        ?? SupportedModels[1];

    public WhisperModelDescriptor ResolveDescriptor(string? modelKey) =>
        _descriptors.FirstOrDefault(m => string.Equals(m.Key, modelKey, StringComparison.OrdinalIgnoreCase))
        ?? (_descriptors.Count > 1 ? _descriptors[1] : _descriptors[0]);

    public string GetModelPath(string? modelKey)
    {
        var descriptor = ResolveDescriptor(modelKey);
        return Path.Combine(_modelsDirectory, descriptor.FileName);
    }

    public bool IsModelDownloaded(string? modelKey)
    {
        var descriptor = ResolveDescriptor(modelKey);
        var path = Path.Combine(_modelsDirectory, descriptor.FileName);
        if (!File.Exists(path))
        {
            return false;
        }

        var info = new FileInfo(path);
        return descriptor.EstimatedBytes > 0
            ? info.Length == descriptor.EstimatedBytes
            : info.Length > 0;
    }

    public async Task<bool> VerifyModelIntegrityAsync(string? modelKey, CancellationToken cancellationToken = default)
    {
        var descriptor = ResolveDescriptor(modelKey);
        var path = Path.Combine(_modelsDirectory, descriptor.FileName);
        if (!File.Exists(path))
        {
            return false;
        }

        var info = new FileInfo(path);
        if (descriptor.EstimatedBytes > 0 && info.Length != descriptor.EstimatedBytes)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(descriptor.ExpectedSha256))
        {
            return true;
        }

        await using var stream = File.OpenRead(path);
        var hashBytes = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        var actualHex = Convert.ToHexString(hashBytes);
        return string.Equals(actualHex, descriptor.ExpectedSha256, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<string> DownloadModelAsync(
        string? modelKey,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var descriptor = ResolveDescriptor(modelKey);
        var modelLock = _downloadLocks.GetOrAdd(descriptor.Key, _ => new SemaphoreSlim(1, 1));
        await modelLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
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
                await using var modelStream = await _streamProvider(descriptor, cancellationToken).ConfigureAwait(false);
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

                long totalRead = 0;
                await using (var fileStream = File.Create(tempPath))
                {
                    var buffer = new byte[64 * 1024];
                    int bytesRead;

                    while ((bytesRead = await modelStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        hasher.AppendData(buffer, 0, bytesRead);
                        await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
                        totalRead += bytesRead;
                        if (progress is not null && descriptor.EstimatedBytes > 0)
                        {
                            progress.Report(Math.Clamp((double)totalRead / descriptor.EstimatedBytes, 0.0, 0.99));
                        }
                    }

                    await fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                }

                if (descriptor.EstimatedBytes > 0 && totalRead != descriptor.EstimatedBytes)
                {
                    throw new InvalidDataException(
                        $"模型文件「{descriptor.FileName}」下载不完整：实际 {totalRead} 字节，预期 {descriptor.EstimatedBytes} 字节。");
                }

                if (!string.IsNullOrWhiteSpace(descriptor.ExpectedSha256))
                {
                    var actualSha256 = Convert.ToHexString(hasher.GetHashAndReset());
                    if (!string.Equals(actualSha256, descriptor.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException(
                            $"模型文件「{descriptor.FileName}」SHA-256 校验失败，已自动清理残缺文件，请重试下载。");
                    }
                }

                InvalidateCachedFactory(targetPath);
                File.Move(tempPath, targetPath, overwrite: true);
                progress?.Report(1.0);
                return targetPath;
            }
            catch
            {
                TryDeleteFile(tempPath);
                throw;
            }
        }
        finally
        {
            modelLock.Release();
        }
    }

    internal WhisperFactory GetOrLoadFactory(string modelPath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var fullPath = Path.GetFullPath(modelPath);
        var info = new FileInfo(fullPath);
        if (!info.Exists)
        {
            throw new FileNotFoundException("找不到 Whisper 模型文件。", fullPath);
        }

        lock (_factoryCacheLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_factoryCache.TryGetValue(fullPath, out var cached)
                && cached.FileLength == info.Length
                && cached.LastWriteTimeUtc == info.LastWriteTimeUtc)
            {
                return cached.Factory;
            }

            if (cached is not null)
            {
                cached.Factory.Dispose();
                _factoryCache.Remove(fullPath);
            }

            var factory = WhisperFactory.FromPath(fullPath);
            _factoryCache[fullPath] = new CachedWhisperFactory(factory, info.Length, info.LastWriteTimeUtc);
            return factory;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        lock (_factoryCacheLock)
        {
            foreach (var entry in _factoryCache.Values)
            {
                entry.Factory.Dispose();
            }

            _factoryCache.Clear();
        }

        foreach (var sem in _downloadLocks.Values)
        {
            sem.Dispose();
        }

        _downloadLocks.Clear();
    }

    private void InvalidateCachedFactory(string modelPath)
    {
        var fullPath = Path.GetFullPath(modelPath);
        lock (_factoryCacheLock)
        {
            if (_factoryCache.Remove(fullPath, out var cached))
            {
                cached.Factory.Dispose();
            }
        }
    }

    private static void TryDeleteFile(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // Ignore partial cleanup error.
        }
    }

    private sealed record CachedWhisperFactory(
        WhisperFactory Factory,
        long FileLength,
        DateTime LastWriteTimeUtc);
}
