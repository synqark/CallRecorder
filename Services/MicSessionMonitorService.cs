using System.Runtime.InteropServices;
using CallRecorder.Models;
using CallRecorder.Utils;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace CallRecorder.Services;

/// <summary>
/// 録音デバイス（マイク）のオーディオセッションを定期監視し、対象アプリの通話開始・終了を検知して録音ライフサイクルを制御するサービス
/// </summary>
public sealed class MicSessionMonitorService : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    private readonly IOptionsMonitor<RecorderConfig> _configMonitor;
    private readonly RecordingQueue _queue;
    private readonly AppStatusService _statusService;
    private readonly ILogger<MicSessionMonitorService> _logger;

    private DualAudioRecorder? _activeRecorder;
    private uint _activeRootPid;
    private DateTimeOffset? _inactiveSince;

    public MicSessionMonitorService(
        IOptionsMonitor<RecorderConfig> configMonitor,
        RecordingQueue queue,
        AppStatusService statusService,
        ILogger<MicSessionMonitorService> logger)
    {
        _configMonitor = configMonitor;
        _queue = queue;
        _statusService = statusService;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("マイクセッション監視サービスを開始しました。");
        using var timer = new PeriodicTimer(PollInterval);

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await PollOnceAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // 正常終了
        }
        finally
        {
            await FinalizeActiveRecorderOnShutdownAsync().ConfigureAwait(false);
            _logger.LogInformation("マイクセッション監視サービスを停止しました。");
        }
    }

    private async Task PollOnceAsync(CancellationToken stoppingToken)
    {
        var config = _configMonitor.CurrentValue;
        var detection = DetectActiveTargetSession(config.TargetProcessNames);

        if (_activeRecorder is null)
        {
            if (detection is null)
            {
                return;
            }

            await StartRecordingAsync(detection.Value.Target, detection.Value.CaptureDeviceId, config, stoppingToken)
                .ConfigureAwait(false);
            return;
        }

        // 録音中の場合：対象アプリのアクティブなマイクセッションが継続しているか確認
        if (detection is not null && detection.Value.Target.RootProcessId == _activeRootPid)
        {
            _inactiveSince = null;
            return;
        }

        _inactiveSince ??= DateTimeOffset.UtcNow;
        var debounceSeconds = Math.Max(1, config.DebounceSeconds);
        if (DateTimeOffset.UtcNow - _inactiveSince.Value < TimeSpan.FromSeconds(debounceSeconds))
        {
            return;
        }

        await StopRecordingAndEnqueueAsync(stoppingToken).ConfigureAwait(false);

        // 別プロセスが既に通話中なら次のサイクルで検知できるよう即座に再開チェックも可能
        if (detection is not null)
        {
            await StartRecordingAsync(detection.Value.Target, detection.Value.CaptureDeviceId, config, stoppingToken)
                .ConfigureAwait(false);
        }
    }

    private (TargetProcessInfo Target, string CaptureDeviceId)? DetectActiveTargetSession(
        IReadOnlyCollection<string> targetProcessNames)
    {
        if (targetProcessNames.Count == 0)
        {
            return null;
        }

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);

            foreach (var device in devices)
            {
                using (device)
                {
                    var sessions = device.AudioSessionManager.Sessions;
                    for (var i = 0; i < sessions.Count; i++)
                    {
                        using var session = sessions[i];
                        if (session.State != AudioSessionState.AudioSessionStateActive)
                        {
                            continue;
                        }

                        var pid = session.GetProcessID;
                        if (pid == 0)
                        {
                            continue;
                        }

                        var target = ProcessTreeHelper.ResolveTargetRootProcess(pid, targetProcessNames);
                        if (target is not null)
                        {
                            return (target, device.ID);
                        }
                    }
                }
            }
        }
        catch (COMException ex)
        {
            _logger.LogWarning(ex, "オーディオデバイスの列挙中に COM エラーが発生しました。");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "マイクセッションの監視中に予期しないエラーが発生しました。");
        }

        return null;
    }

    private async Task StartRecordingAsync(
        TargetProcessInfo target,
        string captureDeviceId,
        RecorderConfig config,
        CancellationToken stoppingToken)
    {
        var outputDir = config.ResolveOutputDirectory();
        var recorder = new DualAudioRecorder(
            target.RootProcessId,
            target.ProcessName,
            captureDeviceId,
            outputDir,
            _logger);

        try
        {
            await recorder.StartAsync(stoppingToken).ConfigureAwait(false);
            _activeRecorder = recorder;
            _activeRootPid = target.RootProcessId;
            _inactiveSince = null;
            _statusService.SetRecording(target.ProcessName);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            recorder.Dispose();
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "録音の開始に失敗しました: Process={Process} (RootPID={Pid})",
                target.ProcessName,
                target.RootProcessId);
            recorder.Dispose();
            _activeRecorder = null;
            _activeRootPid = 0;
            _inactiveSince = null;
            _statusService.SetRecording(null);
        }
    }

    private async Task StopRecordingAndEnqueueAsync(CancellationToken cancellationToken)
    {
        var recorder = _activeRecorder;
        if (recorder is null)
        {
            return;
        }

        _activeRecorder = null;
        _activeRootPid = 0;
        _inactiveSince = null;

        try
        {
            var job = recorder.StopAndFinalize();
            await _queue.EnqueueAsync(job, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            recorder.Dispose();
            _statusService.SetRecording(null);
        }
    }

    private async Task FinalizeActiveRecorderOnShutdownAsync()
    {
        if (_activeRecorder is null)
        {
            return;
        }

        try
        {
            await StopRecordingAndEnqueueAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "シャットダウン時の録音終了処理でエラーが発生しました。");
        }
    }
}
