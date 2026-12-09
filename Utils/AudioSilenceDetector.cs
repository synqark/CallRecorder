using NAudio.Wave;

namespace CallRecorder.Utils;

/// <summary>
/// WAV ファイルが実質的に無音かどうかを 500ms 窓単位の最大 RMS で判定するユーティリティ
/// </summary>
public static class AudioSilenceDetector
{
    private const int WindowDurationMilliseconds = 500;

    public static bool IsSilentWav(string wavFilePath, double rmsThreshold, out double maxWindowRms)
    {
        maxWindowRms = 0d;

        using var reader = new WaveFileReader(wavFilePath);
        if (reader.SampleCount <= 0)
        {
            return true;
        }

        var sampleProvider = reader.ToSampleProvider();
        var format = sampleProvider.WaveFormat;
        var windowSampleCount = Math.Max(1, format.SampleRate * format.Channels * WindowDurationMilliseconds / 1000);
        var buffer = new float[windowSampleCount];

        var hasSamples = false;
        int samplesRead;
        while ((samplesRead = sampleProvider.Read(buffer, 0, buffer.Length)) > 0)
        {
            hasSamples = true;
            double sumSquares = 0;
            for (var i = 0; i < samplesRead; i++)
            {
                double s = buffer[i];
                sumSquares += s * s;
            }

            var rms = Math.Sqrt(sumSquares / samplesRead);
            if (rms > maxWindowRms)
            {
                maxWindowRms = rms;
            }
        }

        if (!hasSamples)
        {
            return true;
        }

        return maxWindowRms < rmsThreshold;
    }
}
