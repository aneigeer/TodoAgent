using NAudio.Wave;
using TodoAgent.Domain.Speech;
using TodoAgent.Infrastructure.Audio;

namespace TodoAgent.Tests.Infrastructure;

public sealed class MeetingAudioRecorderTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stop_ClosesBothTracks_AndPreservesSourcesOnFailure(bool fail)
    {
        var directory = Directory.CreateTempSubdirectory("todo-audio-");
        try
        {
            using var recorder = new WindowsMeetingAudioRecorder(directory.FullName,
                captureFactory: source => new TestInput(fail && source == AudioCaptureSource.MicrophoneOnly));
            await recorder.StartRecordingAsync(AudioCaptureSource.SystemAndMicrophone);
            if (fail)
            {
                await Assert.ThrowsAsync<IOException>(() => recorder.StopRecordingAsync());
                Assert.Equal(2, directory.GetFiles("tmp-*.wav").Length);
                Assert.Empty(directory.GetFiles("meeting-*"));
                return;
            }

            var result = await recorder.StopRecordingAsync();
            Assert.Empty(directory.GetFiles("tmp-*.wav"));
            Assert.True(WindowsMeetingAudioRecorder.HasAudioSignal(result.WavFilePath));
            using var reader = new WaveFileReader(result.WavFilePath);
            Assert.Equal(16000, reader.WaveFormat.SampleRate);
            Assert.Equal(1, reader.WaveFormat.Channels);
            Assert.Equal(16, reader.WaveFormat.BitsPerSample);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public void IsAlreadyWhisperFormat_ShouldRecognize16kMonoPcmAndReject48kStereo()
    {
        var directory = Directory.CreateTempSubdirectory("todo-wav-fmt-");
        try
        {
            var compliantPath = Path.Combine(directory.FullName, "compliant.wav");
            using (var w = new WaveFileWriter(compliantPath, new WaveFormat(16_000, 16, 1)))
            {
                w.Write(new byte[3200], 0, 3200);
            }

            var nonCompliantPath = Path.Combine(directory.FullName, "stereo48k.wav");
            using (var w = new WaveFileWriter(nonCompliantPath, new WaveFormat(48_000, 16, 2)))
            {
                w.Write(new byte[3200], 0, 3200);
            }

            Assert.True(WindowsMeetingAudioRecorder.IsAlreadyWhisperFormat(compliantPath));
            Assert.False(WindowsMeetingAudioRecorder.IsAlreadyWhisperFormat(nonCompliantPath));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task WhisperModelManager_ShouldRejectTruncatedOrCorruptedStream_VerifySha256_AndDeduplicateConcurrentDownloads()
    {
        var directory = Directory.CreateTempSubdirectory("todo-whisper-mgr-");
        try
        {
            var validPayload = new byte[4096];
            for (var i = 0; i < validPayload.Length; i++)
            {
                validPayload[i] = (byte)(i % 251);
            }

            var expectedSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(validPayload));
            var descriptor = new WhisperModelDescriptor(
                "test-tiny",
                "Test Tiny",
                "ggml-test.bin",
                validPayload.Length,
                Whisper.net.Ggml.GgmlType.Tiny,
                expectedSha256);

            // 1. Truncated stream (early EOF) must throw and leave IsModelDownloaded == false.
            using (var truncatedMgr = new WhisperModelManager(
                directory.FullName,
                streamProvider: (_, _) => Task.FromResult<Stream>(new MemoryStream(validPayload[..1024])),
                customDescriptors: [descriptor]))
            {
                await Assert.ThrowsAsync<InvalidDataException>(() => truncatedMgr.DownloadModelAsync("test-tiny"));
                Assert.False(truncatedMgr.IsModelDownloaded("test-tiny"));
            }

            // 2. Corrupted stream (same length, flipped byte) must fail SHA-256 verification.
            var corruptedPayload = validPayload.ToArray();
            corruptedPayload[100] ^= 0xFF;
            using (var corruptedMgr = new WhisperModelManager(
                directory.FullName,
                streamProvider: (_, _) => Task.FromResult<Stream>(new MemoryStream(corruptedPayload)),
                customDescriptors: [descriptor]))
            {
                await Assert.ThrowsAsync<InvalidDataException>(() => corruptedMgr.DownloadModelAsync("test-tiny"));
                Assert.False(corruptedMgr.IsModelDownloaded("test-tiny"));
            }

            // 3. Valid concurrent downloads must serialize via lock and invoke streamProvider only ONCE.
            var downloadCalls = 0;
            using var validMgr = new WhisperModelManager(
                directory.FullName,
                streamProvider: async (_, ct) =>
                {
                    Interlocked.Increment(ref downloadCalls);
                    await Task.Delay(50, ct);
                    return new MemoryStream(validPayload);
                },
                customDescriptors: [descriptor]);

            var paths = await Task.WhenAll(
                validMgr.DownloadModelAsync("test-tiny"),
                validMgr.DownloadModelAsync("test-tiny"),
                validMgr.DownloadModelAsync("test-tiny"));

            Assert.Equal(1, downloadCalls);
            Assert.All(paths, p => Assert.Equal(validMgr.GetModelPath("test-tiny"), p));
            Assert.True(validMgr.IsModelDownloaded("test-tiny"));
            Assert.True(await validMgr.VerifyModelIntegrityAsync("test-tiny"));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public void CleanupOrphanedTempTracks_ShouldDeleteStaleTmpFilesAndPreserveRecentOnes()
    {
        var directory = Directory.CreateTempSubdirectory("todo-orphan-wav-");
        try
        {
            var staleFile = Path.Combine(directory.FullName, "tmp-sys-old.wav");
            var freshFile = Path.Combine(directory.FullName, "tmp-mic-new.wav");
            File.WriteAllBytes(staleFile, [1, 2, 3]);
            File.WriteAllBytes(freshFile, [4, 5, 6]);
            File.SetLastWriteTimeUtc(staleFile, DateTime.UtcNow.AddHours(-3));

            using var recorder = new WindowsMeetingAudioRecorder(directory.FullName);
            Assert.False(File.Exists(staleFile));
            Assert.True(File.Exists(freshFile));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    private sealed class TestInput(bool fail) : IWaveIn
    {
        public WaveFormat WaveFormat { get; set; } = new(48000, 16, 2);
        public event EventHandler<WaveInEventArgs>? DataAvailable;
        public event EventHandler<StoppedEventArgs>? RecordingStopped;

        public void StartRecording()
        {
            var buffer = new byte[192000];
            Array.Fill(buffer, (byte)15);
            DataAvailable?.Invoke(this, new WaveInEventArgs(buffer, buffer.Length));
        }

        public void StopRecording() => RecordingStopped?.Invoke(this,
            fail ? new StoppedEventArgs(new IOException("Device stopped")) : new StoppedEventArgs());

        public void Dispose() { }
    }
}
