using System.Diagnostics;
using CallRecorder.Models;
using CallRecorder.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace CallRecorder;

internal static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        // 二重起動防止
        using var mutex = new Mutex(true, "Global\\CallRecorderAppMutex", out bool isNewInstance);
        if (!isNewInstance)
        {
            return;
        }

        ApplicationConfiguration.Initialize();

        // Generic Hostの構築（DI・設定・バックグラウンドサービス管理）
        var host = Host.CreateDefaultBuilder(args)
            .ConfigureAppConfiguration((context, config) =>
            {
                config.SetBasePath(AppContext.BaseDirectory);
                config.AddJsonFile("appsettings.json", optional: false, reloadOnChange: true);
            })
            .ConfigureServices((context, services) =>
            {
                // 設定のバインド
                services.Configure<RecorderConfig>(context.Configuration.GetSection("Recorder"));
                services.Configure<WhisperConfig>(context.Configuration.GetSection("Whisper"));

                // HTTPクライアント（Whisper送信用）
                services.AddHttpClient("WhisperClient");

                // 状態管理・キュー・バックグラウンドサービス
                services.AddSingleton<AppStatusService>();
                services.AddSingleton<RecordingQueue>();
                services.AddHostedService<MicSessionMonitorService>();
                services.AddHostedService<WhisperDispatcherService>();
            })
            .Build();

        // バックグラウンドサービスを非同期開始
        host.Start();

        // タスクトレイ常駐コンテキストでUIスレッドを実行
        Application.Run(new TrayApplicationContext(host));
    }
}

/// <summary>
/// ウィンドウを持たないタスクトレイ常駐用のコンテキスト
/// </summary>
public class TrayApplicationContext : ApplicationContext
{
    private const int MaxNotifyIconTextLength = 63;

    private readonly IHost _host;
    private readonly AppStatusService _statusService;
    private readonly IOptionsMonitor<RecorderConfig> _recorderConfigMonitor;
    private readonly Control _uiInvoker;
    private readonly NotifyIcon _trayIcon;
    private readonly ToolStripItem _statusMenuItem;
    private bool _isExiting;

    public TrayApplicationContext(IHost host)
    {
        _host = host;
        _statusService = host.Services.GetRequiredService<AppStatusService>();
        _recorderConfigMonitor = host.Services.GetRequiredService<IOptionsMonitor<RecorderConfig>>();

        _uiInvoker = new Control();
        _ = _uiInvoker.Handle;

        var initialStatus = _statusService.CurrentStatus;

        var contextMenu = new ContextMenuStrip();
        _statusMenuItem = contextMenu.Items.Add($"ステータス: {initialStatus}", null, null);
        _statusMenuItem.Enabled = false;
        contextMenu.Items.Add("録音フォルダを開く", null, OnOpenRecordingsFolder);
        contextMenu.Items.Add(new ToolStripSeparator());
        contextMenu.Items.Add("終了", null, OnExit);

        _trayIcon = new NotifyIcon
        {
            // とりあえずシステム標準アイコンを使用（後で独自.icoに差し替え可能）
            Icon = SystemIcons.Application,
            Text = TruncateNotifyText($"CallRecorder - {initialStatus}"),
            ContextMenuStrip = contextMenu,
            Visible = true
        };

        _statusService.StatusChanged += OnStatusChanged;
    }

    private void OnStatusChanged(string status)
    {
        if (_isExiting || _uiInvoker.IsDisposed || !_uiInvoker.IsHandleCreated)
        {
            return;
        }

        try
        {
            _uiInvoker.BeginInvoke(() => ApplyStatus(status));
        }
        catch (ObjectDisposedException)
        {
            // 終了処理中は無視
        }
        catch (InvalidOperationException)
        {
            // ハンドル破棄済み時は無視
        }
    }

    private void ApplyStatus(string status)
    {
        if (_isExiting)
        {
            return;
        }

        _statusMenuItem.Text = $"ステータス: {status}";
        _trayIcon.Text = TruncateNotifyText($"CallRecorder - {status}");
    }

    private void OnOpenRecordingsFolder(object? sender, EventArgs e)
    {
        try
        {
            var outputDir = _recorderConfigMonitor.CurrentValue.ResolveOutputDirectory();
            Directory.CreateDirectory(outputDir);
            Process.Start(new ProcessStartInfo("explorer.exe", outputDir)
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"録音フォルダを開けませんでした:\n{ex.Message}",
                "CallRecorder",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
    }

    private async void OnExit(object? sender, EventArgs e)
    {
        if (_isExiting)
        {
            return;
        }

        _isExiting = true;
        _statusService.StatusChanged -= OnStatusChanged;

        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _uiInvoker.Dispose();

        // バックグラウンドサービスを安全に停止（録音中ならフラッシュ処理等）
        try
        {
            await _host.StopAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            _host.Dispose();
            Application.Exit();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _statusService.StatusChanged -= OnStatusChanged;
            _trayIcon.Dispose();
            _uiInvoker.Dispose();
        }

        base.Dispose(disposing);
    }

    private static string TruncateNotifyText(string text) =>
        text.Length <= MaxNotifyIconTextLength
            ? text
            : text[..(MaxNotifyIconTextLength - 3)] + "...";
}