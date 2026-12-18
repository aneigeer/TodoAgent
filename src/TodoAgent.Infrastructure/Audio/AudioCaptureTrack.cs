using NAudio.Wave;

namespace TodoAgent.Infrastructure.Audio;

/// <summary>
/// Wraps a single NAudio <see cref="IWaveIn"/> stream and writes captured PCM frames up to a byte cap.
/// </summary>
internal sealed class AudioCaptureTrack : IDisposable
{
    private readonly IWaveIn _capture;
    private readonly WaveFileWriter _writer;
    private readonly long _maxBytes;
    private readonly TaskCompletionSource _stoppedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _writeSync = new();
    private long _bytesWritten;
    private bool _capReached;
    private bool _disposed;

    public AudioCaptureTrack(IWaveIn capture, string filePath, long maxBytes)
    {
        _capture = capture;
        _maxBytes = maxBytes;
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
        await _stoppedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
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

        var shouldStop = false;
        lock (_writeSync)
        {
            if (_disposed || _capReached)
            {
                return;
            }

            var remaining = _maxBytes - _bytesWritten;
            if (remaining <= 0)
            {
                _capReached = true;
                shouldStop = true;
            }
            else
            {
                var toWrite = (int)Math.Min(e.BytesRecorded, remaining);
                _writer.Write(e.Buffer, 0, toWrite);
                _bytesWritten += toWrite;
                if (_bytesWritten >= _maxBytes)
                {
                    _capReached = true;
                    shouldStop = true;
                }
            }
        }

        if (shouldStop)
        {
            try { _capture.StopRecording(); } catch { /* Ignore duplicate stop errors. */ }
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception is { } error)
        {
            _stoppedTcs.TrySetException(error);
        }
        else
        {
            _stoppedTcs.TrySetResult();
        }
    }
}
