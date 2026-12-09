using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Media.Audio;
using Windows.Win32.System.Com;
using Windows.Win32.System.Com.StructuredStorage;
using Windows.Win32.System.Variant;

namespace CallRecorder.Services;

/// <summary>
/// Windows 10/11 の WASAPI Process Loopback API を用いて、特定プロセスツリーのみの再生音声をキャプチャするクラス
/// </summary>
[SupportedOSPlatform("windows10.0.19041.0")]
public sealed class ProcessLoopbackCapture : IDisposable
{
    private const int AudclntEUnsupportedFormat = unchecked((int)0x88890008);
    private const long BufferDuration100Ns = 1_000_000; // 100ms

    private readonly ManualResetEvent _stopEvent = new(false);
    private AutoResetEvent? _sampleReadyEvent;
    private IAudioClient? _audioClient;
    private IAudioCaptureClient? _captureClient;
    private Thread? _captureThread;
    private int _stopRequested;
    private bool _disposed;

    public NAudio.Wave.WaveFormat? WaveFormat { get; private set; }

    public event Action<byte[], int>? DataAvailable;
    public event Action<Exception?>? RecordingStopped;

    public async Task StartAsync(uint targetProcessId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_captureThread is not null)
        {
            throw new InvalidOperationException("ProcessLoopbackCapture is already started.");
        }

        _stopEvent.Reset();
        Volatile.Write(ref _stopRequested, 0);

        var audioClient = await ActivateProcessLoopbackClientAsync(targetProcessId, cancellationToken)
            .ConfigureAwait(false);

        try
        {
            var format = InitializeAudioClient(audioClient);
            WaveFormat = new NAudio.Wave.WaveFormat(
                (int)format.nSamplesPerSec,
                format.wBitsPerSample,
                format.nChannels);

            _sampleReadyEvent = new AutoResetEvent(false);
            audioClient.SetEventHandle(new HANDLE(_sampleReadyEvent.SafeWaitHandle.DangerousGetHandle()));

            _captureClient = GetAudioCaptureClient(audioClient);
            _audioClient = audioClient;

            _audioClient.Start();

            var blockAlign = format.nBlockAlign;
            _captureThread = new Thread(() => CaptureLoop(blockAlign))
            {
                Name = $"ProcessLoopback-{targetProcessId}",
                IsBackground = true
            };
            _captureThread.SetApartmentState(ApartmentState.MTA);
            _captureThread.Start();
        }
        catch
        {
            ReleaseComObjects();
            _sampleReadyEvent?.Dispose();
            _sampleReadyEvent = null;
            if (Marshal.IsComObject(audioClient))
            {
                Marshal.ReleaseComObject(audioClient);
            }
            throw;
        }
    }

    public void Stop()
    {
        if (Interlocked.Exchange(ref _stopRequested, 1) != 0)
        {
            return;
        }

        _stopEvent.Set();

        var thread = _captureThread;
        if (thread is not null && thread != Thread.CurrentThread && thread.IsAlive)
        {
            thread.Join(TimeSpan.FromSeconds(3));
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();

        ReleaseComObjects();

        _sampleReadyEvent?.Dispose();
        _sampleReadyEvent = null;
        _stopEvent.Dispose();
    }

    private static unsafe IAudioCaptureClient GetAudioCaptureClient(IAudioClient audioClient)
    {
        var captureClientIid = typeof(IAudioCaptureClient).GUID;
        audioClient.GetService(&captureClientIid, out object captureObj);
        return (IAudioCaptureClient)captureObj;
    }

    private static async Task<IAudioClient> ActivateProcessLoopbackClientAsync(
        uint targetProcessId,
        CancellationToken cancellationToken)
    {
        var handler = new ActivationCompletionHandler();
        IActivateAudioInterfaceAsyncOperation? asyncOp = null;
        var paramsPtr = Marshal.AllocHGlobal(Marshal.SizeOf<AUDIOCLIENT_ACTIVATION_PARAMS>());

        try
        {
            var activationParams = new AUDIOCLIENT_ACTIVATION_PARAMS
            {
                ActivationType = AUDIOCLIENT_ACTIVATION_TYPE.AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK,
                Anonymous = new AUDIOCLIENT_ACTIVATION_PARAMS._Anonymous_e__Union
                {
                    ProcessLoopbackParams = new AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
                    {
                        TargetProcessId = targetProcessId,
                        ProcessLoopbackMode = PROCESS_LOOPBACK_MODE.PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE
                    }
                }
            };

            Marshal.StructureToPtr(activationParams, paramsPtr, false);
            asyncOp = BeginActivateProcessLoopback(paramsPtr, handler);

            var client = await handler.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)
                .ConfigureAwait(false);
            GC.KeepAlive(asyncOp);
            return client;
        }
        finally
        {
            Marshal.FreeHGlobal(paramsPtr);
            if (asyncOp is not null && Marshal.IsComObject(asyncOp))
            {
                Marshal.ReleaseComObject(asyncOp);
            }
        }
    }

    private static unsafe IActivateAudioInterfaceAsyncOperation BeginActivateProcessLoopback(
        IntPtr paramsPtr,
        ActivationCompletionHandler handler)
    {
        var propVariant = new PROPVARIANT();
        propVariant.Anonymous.Anonymous.vt = VARENUM.VT_BLOB;
        propVariant.Anonymous.Anonymous.Anonymous.blob.cbSize = (uint)sizeof(AUDIOCLIENT_ACTIVATION_PARAMS);
        propVariant.Anonymous.Anonymous.Anonymous.blob.pBlobData = (byte*)paramsPtr;

        var hr = PInvoke.ActivateAudioInterfaceAsync(
            PInvoke.VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK,
            typeof(IAudioClient).GUID,
            propVariant,
            handler,
            out var asyncOp);

        hr.ThrowOnFailure();
        return asyncOp;
    }

    private static unsafe WAVEFORMATEX InitializeAudioClient(IAudioClient audioClient)
    {
        // Process Loopback 仮想デバイスは GetMixFormat 非対応 (E_NOTIMPL) かつ AUTOCONVERTPCM が失敗する場合があるため、
        // まず Whisper 最適な 16kHz/16-bit/Mono を試し、非対応時は 48kHz/16-bit/Stereo へフォールバックする。
        const uint streamFlags = PInvoke.AUDCLNT_STREAMFLAGS_LOOPBACK | PInvoke.AUDCLNT_STREAMFLAGS_EVENTCALLBACK;

        var preferred = CreatePcmFormat(16000, 16, 1);
        try
        {
            audioClient.Initialize(
                AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED,
                streamFlags,
                BufferDuration100Ns,
                0,
                &preferred,
                null);
            return preferred;
        }
        catch (COMException ex) when (ex.HResult == AudclntEUnsupportedFormat || ex.HResult == unchecked((int)0x80070057))
        {
            var fallback = CreatePcmFormat(48000, 16, 2);
            audioClient.Initialize(
                AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED,
                streamFlags,
                BufferDuration100Ns,
                0,
                &fallback,
                null);
            return fallback;
        }
    }

    private static WAVEFORMATEX CreatePcmFormat(uint sampleRate, ushort bitsPerSample, ushort channels)
    {
        var blockAlign = (ushort)(channels * bitsPerSample / 8);
        return new WAVEFORMATEX
        {
            wFormatTag = (ushort)PInvoke.WAVE_FORMAT_PCM,
            nChannels = channels,
            nSamplesPerSec = sampleRate,
            nAvgBytesPerSec = sampleRate * blockAlign,
            nBlockAlign = blockAlign,
            wBitsPerSample = bitsPerSample,
            cbSize = 0
        };
    }

    private unsafe void CaptureLoop(ushort blockAlign)
    {
        Exception? captureException = null;
        var buffer = new byte[16384];
        var waitHandles = new WaitHandle[] { _stopEvent, _sampleReadyEvent! };

        try
        {
            while (Volatile.Read(ref _stopRequested) == 0)
            {
                var signaled = WaitHandle.WaitAny(waitHandles, 100);
                if (signaled == 0 || Volatile.Read(ref _stopRequested) != 0)
                {
                    break;
                }

                var captureClient = _captureClient;
                if (captureClient is null)
                {
                    break;
                }

                while (Volatile.Read(ref _stopRequested) == 0)
                {
                    captureClient.GetNextPacketSize(out uint packetFrames);
                    if (packetFrames == 0)
                    {
                        break;
                    }

                    byte* dataPtr;
                    captureClient.GetBuffer(&dataPtr, out uint numFrames, out uint flags, null, null);
                    try
                    {
                        var byteCount = checked((int)(numFrames * blockAlign));
                        if (byteCount > buffer.Length)
                        {
                            buffer = new byte[byteCount];
                        }

                        if (byteCount > 0)
                        {
                            if ((flags & (uint)_AUDCLNT_BUFFERFLAGS.AUDCLNT_BUFFERFLAGS_SILENT) != 0 || dataPtr == null)
                            {
                                Array.Clear(buffer, 0, byteCount);
                            }
                            else
                            {
                                Marshal.Copy((IntPtr)dataPtr, buffer, 0, byteCount);
                            }
                        }

                        captureClient.ReleaseBuffer(numFrames);

                        if (byteCount > 0)
                        {
                            DataAvailable?.Invoke(buffer, byteCount);
                        }
                    }
                    catch
                    {
                        try
                        {
                            captureClient.ReleaseBuffer(0);
                        }
                        catch
                        {
                            // Ignore secondary error while unwinding
                        }
                        throw;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            captureException = ex;
        }
        finally
        {
            try
            {
                _audioClient?.Stop();
            }
            catch
            {
                // Ignore stop failure during teardown
            }

            ReleaseComObjects();
            RecordingStopped?.Invoke(captureException);
        }
    }

    private void ReleaseComObjects()
    {
        var captureClient = Interlocked.Exchange(ref _captureClient, null);
        if (captureClient is not null && Marshal.IsComObject(captureClient))
        {
            Marshal.ReleaseComObject(captureClient);
        }

        var audioClient = Interlocked.Exchange(ref _audioClient, null);
        if (audioClient is not null && Marshal.IsComObject(audioClient))
        {
            Marshal.ReleaseComObject(audioClient);
        }
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    private sealed class ActivationCompletionHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        private readonly TaskCompletionSource<IAudioClient> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IAudioClient> Task => _tcs.Task;

        public unsafe void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
        {
            try
            {
                HRESULT activateResult;
                activateOperation.GetActivateResult(&activateResult, out object activatedInterface);

                if (!activateResult.Succeeded)
                {
                    var ex = Marshal.GetExceptionForHR(activateResult.Value)
                        ?? new COMException("ActivateAudioInterfaceAsync failed.", activateResult.Value);
                    _tcs.TrySetException(ex);
                    return;
                }

                if (activatedInterface is IAudioClient audioClient)
                {
                    _tcs.TrySetResult(audioClient);
                }
                else
                {
                    _tcs.TrySetException(new InvalidCastException("Activated interface does not implement IAudioClient."));
                }
            }
            catch (Exception ex)
            {
                _tcs.TrySetException(ex);
            }
        }
    }
}
