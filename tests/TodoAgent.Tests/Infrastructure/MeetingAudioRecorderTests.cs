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
