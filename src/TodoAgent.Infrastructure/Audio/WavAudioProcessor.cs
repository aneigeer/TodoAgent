using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace TodoAgent.Infrastructure.Audio;

/// <summary>
/// Pure WAV inspection, signal detection, mixing, and 16 kHz / 16-bit / Mono PCM normalization helpers.
/// </summary>
internal static class WavAudioProcessor
{
    public const int TargetSampleRate = 16_000;

    public static bool HasAudioSignal(string path, CancellationToken cancellationToken = default)
    {
        using var reader = new WaveFileReader(path);
        var samples = reader.ToSampleProvider();
        var buffer = new float[4096 * reader.WaveFormat.Channels];
        int count;
        while ((count = samples.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (var i = 0; i < count; i++)
            {
                if (float.IsFinite(buffer[i]) && Math.Abs(buffer[i]) > 0.0001f)
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static bool IsAlreadyWhisperFormat(string wavPath)
    {
        if (string.IsNullOrWhiteSpace(wavPath) || !File.Exists(wavPath))
        {
            return false;
        }

        try
        {
            using var reader = new WaveFileReader(wavPath);
            var format = reader.WaveFormat;
            return format.Encoding == WaveFormatEncoding.Pcm
                && format.SampleRate == TargetSampleRate
                && format.BitsPerSample == 16
                && format.Channels == 1;
        }
        catch (Exception)
        {
            return false;
        }
    }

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

    public static void MixAndNormalizeTo16kMonoWav(IReadOnlyList<string> inputPaths, string outputPath)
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
                throw new InvalidDataException("音轨为空，请检查录音设备。");
            }

            ISampleProvider finalProvider = providers.Count == 1
                ? providers[0]
                : new VolumeSampleProvider(new MixingSampleProvider(providers)) { Volume = 0.85f };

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
}
