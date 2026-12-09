using CallRecorder.Models;
using Microsoft.Extensions.Logging;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace CallRecorder.Services;

/// <summary>
/// マイク入力 (WasapiCapture) と相手側アプリ音声 (ProcessLoopbackCapture) を同時に
/// 16kHz / 16-bit PCM / Mono の WAV ファイルとして録音・保存するコーディネータ
/// </summary>
public sealed class DualAudioRecorder : IDisposable
{
    private static readonly WaveFormat TargetWaveFormat = new(16000, 16, 1);

    private readonly uint _rootProcessId;
    private readonly string _processName;
    private readonly string? _captureDeviceId;
    private readonly string _outputDirectory;
    private readonly ILogger _logger;
    private readonly ManualResetEventSlim _micStoppedEvent = new(true);
    private readonly object _lifecycleLock = new();

    private MMDevice? _captureDevice;
    private WasapiCapture? _micCapture;
    private ProcessLoopbackCapture? _loopbackCapture;
    private ResamplingWavWriter? _micWriter;
    private ResamplingWavWriter? _remoteWriter;
    private bool _started;
    private bool _finalized;
    private bool _disposed;

    public DualAudioRecorder(
        uint rootProcessId,
        string processName,
        string? captureDeviceId,
        string outputDirectory,
        ILogger logger)
    {
        _rootProcessId = rootProcessId;
        _processName = string.IsNullOrWhiteSpace(processName) ? "app" : processName;
        _captureDeviceId = captureDeviceId;
        _outputDirectory = outputDirectory;
        _logger = logger;

        StartedAt = DateTimeOffset.UtcNow;
        SessionId = StartedAt.ToLocalTime().ToString("yyyyMMdd_HHmmss");
        var safeName = SanitizeFileName(_processName);

        MicAudioPath = Path.Combine(_outputDirectory, $"{SessionId}_{safeName}_mic.wav");
        RemoteAudioPath = Path.Combine(_outputDirectory, $"{SessionId}_{safeName}_remote.wav");
    }

    public string SessionId { get; }
    public DateTimeOffset StartedAt { get; }
    public string MicAudioPath { get; }
    public string RemoteAudioPath { get; }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_lifecycleLock)
        {
            if (_started)
            {
                throw new InvalidOperationException("DualAudioRecorder has already been started.");
            }
            _started = true;
        }

        Directory.CreateDirectory(_outputDirectory);

        try
        {
            // 1. マイク録音の初期化・開始
            _micCapture = CreateMicCapture();
            _micWriter = new ResamplingWavWriter(MicAudioPath, _micCapture.WaveFormat);
            _micStoppedEvent.Reset();
            _micCapture.DataAvailable += OnMicDataAvailable;
            _micCapture.RecordingStopped += OnMicRecordingStopped;
            _micCapture.StartRecording();

            // 2. 相手音声 (Process Loopback) の初期化・開始
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            {
                throw new PlatformNotSupportedException("WASAPI Process Loopback requires Windows 10 build 19041 or later.");
            }

            _loopbackCapture = new ProcessLoopbackCapture();
            await _loopbackCapture.StartAsync(_rootProcessId, cancellationToken).ConfigureAwait(false);

            var loopbackFormat = _loopbackCapture.WaveFormat
                ?? throw new InvalidOperationException("ProcessLoopbackCapture did not initialize WaveFormat.");

            _remoteWriter = new ResamplingWavWriter(RemoteAudioPath, loopbackFormat);
            _loopbackCapture.DataAvailable += OnRemoteDataAvailable;
            _loopbackCapture.RecordingStopped += OnRemoteRecordingStopped;

            _logger.LogInformation(
                "録音開始: Process={Process} (RootPID={Pid}), MicFormat={MicFormat}, RemoteFormat={RemoteFormat}",
                _processName,
                _rootProcessId,
                _micCapture.WaveFormat,
                loopbackFormat);
        }
        catch
        {
            CleanupInternal();
            throw;
        }
    }

    public RecordingJob StopAndFinalize()
    {
        lock (_lifecycleLock)
        {
            if (_finalized)
            {
                return new RecordingJob(
                    SessionId,
                    _processName,
                    StartedAt,
                    DateTimeOffset.UtcNow,
                    MicAudioPath,
                    RemoteAudioPath);
            }
            _finalized = true;
        }

        CleanupInternal();

        var endedAt = DateTimeOffset.UtcNow;
        _logger.LogInformation(
            "録音終了: Process={Process}, SessionId={SessionId}, MicPath={MicPath}, RemotePath={RemotePath}",
            _processName,
            SessionId,
            MicAudioPath,
            RemoteAudioPath);

        return new RecordingJob(
            SessionId,
            _processName,
            StartedAt,
            endedAt,
            MicAudioPath,
            RemoteAudioPath);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CleanupInternal();
        _micStoppedEvent.Dispose();
    }

    private WasapiCapture CreateMicCapture()
    {
        if (!string.IsNullOrWhiteSpace(_captureDeviceId))
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                _captureDevice = enumerator.GetDevice(_captureDeviceId);
                return new WasapiCapture(_captureDevice);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "指定されたマイクデバイス ({DeviceId}) の取得に失敗したためデフォルトデバイスを使用します。", _captureDeviceId);
                _captureDevice?.Dispose();
                _captureDevice = null;
            }
        }

        return new WasapiCapture();
    }

    private void OnMicDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0)
        {
            return;
        }

        try
        {
            _micWriter?.Write(e.Buffer, e.BytesRecorded);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "マイク音声のWAV書き込み中にエラーが発生しました。");
        }
    }

    private void OnMicRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception is not null)
        {
            _logger.LogWarning(e.Exception, "マイク録音が例外により停止しました。");
        }

        _micStoppedEvent.Set();
    }

    private void OnRemoteDataAvailable(byte[] buffer, int bytesRecorded)
    {
        if (bytesRecorded <= 0)
        {
            return;
        }

        try
        {
            _remoteWriter?.Write(buffer, bytesRecorded);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "相手音声のWAV書き込み中にエラーが発生しました。");
        }
    }

    private void OnRemoteRecordingStopped(Exception? exception)
    {
        if (exception is not null)
        {
            _logger.LogWarning(exception, "Process Loopback 録音が例外により停止しました。");
        }
    }

    private void CleanupInternal()
    {
        if (_micCapture is not null)
        {
            try
            {
                _micCapture.StopRecording();
                _micStoppedEvent.Wait(TimeSpan.FromSeconds(2));
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "マイク録音停止時の例外を無視します。");
            }

            _micCapture.DataAvailable -= OnMicDataAvailable;
            _micCapture.RecordingStopped -= OnMicRecordingStopped;
            _micCapture.Dispose();
            _micCapture = null;
        }

        if (_loopbackCapture is not null && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            try
            {
                _loopbackCapture.Stop();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Process Loopback 停止時の例外を無視します。");
            }

            _loopbackCapture.DataAvailable -= OnRemoteDataAvailable;
            _loopbackCapture.RecordingStopped -= OnRemoteRecordingStopped;
            _loopbackCapture.Dispose();
            _loopbackCapture = null;
        }

        _micWriter?.Dispose();
        _micWriter = null;

        _remoteWriter?.Dispose();
        _remoteWriter = null;

        _captureDevice?.Dispose();
        _captureDevice = null;
    }

    private static string SanitizeFileName(string name)
    {
        var invalidChars = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => invalidChars.Contains(c) ? '_' : c).ToArray();
        var sanitized = new string(chars).Trim();
        return string.IsNullOrEmpty(sanitized) ? "app" : sanitized;
    }

    /// <summary>
    /// 任意の入力フォーマットを 16kHz / 16-bit PCM / Mono へ変換して WAV ファイルに書き出すスレッドセーフなライター
    /// </summary>
    private sealed class ResamplingWavWriter : IDisposable
    {
        private readonly object _writeLock = new();
        private readonly WaveFileWriter _writer;
        private readonly BufferedWaveProvider? _buffered;
        private readonly IWaveProvider? _resamplerWave16;
        private readonly byte[] _drainBuffer = new byte[4096];
        private bool _disposed;

        public ResamplingWavWriter(string outputPath, WaveFormat inputFormat)
        {
            _writer = new WaveFileWriter(outputPath, TargetWaveFormat);

            var isDirectTarget =
                inputFormat.Encoding == WaveFormatEncoding.Pcm &&
                inputFormat.SampleRate == TargetWaveFormat.SampleRate &&
                inputFormat.BitsPerSample == TargetWaveFormat.BitsPerSample &&
                inputFormat.Channels == TargetWaveFormat.Channels;

            if (isDirectTarget)
            {
                return;
            }

            _buffered = new BufferedWaveProvider(inputFormat)
            {
                ReadFully = false,
                DiscardOnBufferOverflow = true,
                BufferDuration = TimeSpan.FromSeconds(10)
            };

            ISampleProvider sampleProvider = _buffered.ToSampleProvider();

            if (inputFormat.Channels == 2)
            {
                sampleProvider = new StereoToMonoSampleProvider(sampleProvider)
                {
                    LeftVolume = 0.5f,
                    RightVolume = 0.5f
                };
            }
            else if (inputFormat.Channels > 2)
            {
                sampleProvider = new MultiplexingSampleProvider([sampleProvider], 1);
            }

            if (sampleProvider.WaveFormat.SampleRate != TargetWaveFormat.SampleRate)
            {
                sampleProvider = new WdlResamplingSampleProvider(sampleProvider, TargetWaveFormat.SampleRate);
            }

            _resamplerWave16 = new SampleToWaveProvider16(sampleProvider);
        }

        public void Write(byte[] data, int count)
        {
            if (count <= 0)
            {
                return;
            }

            lock (_writeLock)
            {
                if (_disposed)
                {
                    return;
                }

                if (_buffered is null || _resamplerWave16 is null)
                {
                    _writer.Write(data, 0, count);
                    return;
                }

                _buffered.AddSamples(data, 0, count);
                DrainResampledSamples();
            }
        }

        public void Dispose()
        {
            lock (_writeLock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;

                if (_buffered is not null && _resamplerWave16 is not null)
                {
                    DrainResampledSamples();
                }

                _writer.Flush();
                _writer.Dispose();
            }
        }

        private void DrainResampledSamples()
        {
            if (_resamplerWave16 is null)
            {
                return;
            }

            int read;
            while ((read = _resamplerWave16.Read(_drainBuffer, 0, _drainBuffer.Length)) > 0)
            {
                _writer.Write(_drainBuffer, 0, read);
            }
        }
    }
}
