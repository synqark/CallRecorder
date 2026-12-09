using CallRecorder.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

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
                config.AddJsonFile("appsettings.json", optional: false, reloadOnChange: true);
            })
            .ConfigureServices((context, services) =>
            {
                // 設定のバインド
                services.Configure<RecorderConfig>(context.Configuration.GetSection("Recorder"));
                services.Configure<WhisperConfig>(context.Configuration.GetSection("Whisper"));

                // HTTPクライアント（Whisper送信用）
                services.AddHttpClient("WhisperClient");

                // 今後ここに各サービスを登録していく
                // services.AddHostedService<MicSessionMonitorService>();
                // services.AddHostedService<WhisperDispatcherService>();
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
    private readonly IHost _host;
    private readonly NotifyIcon _trayIcon;

    public TrayApplicationContext(IHost host)
    {
        _host = host;

        var contextMenu = new ContextMenuStrip();
        contextMenu.Items.Add("ステータス: 待機中", null, null).Enabled = false;
        contextMenu.Items.Add(new ToolStripSeparator());
        contextMenu.Items.Add("終了", null, OnExit);

        _trayIcon = new NotifyIcon
        {
            // とりあえずシステム標準アイコンを使用（後で独自.icoに差し替え可能）
            Icon = SystemIcons.Application,
            Text = "CallRecorder - 待機中",
            ContextMenuStrip = contextMenu,
            Visible = true
        };
    }

    private async void OnExit(object? sender, EventArgs e)
    {
        _trayIcon.Visible = false;
        _trayIcon.Dispose();

        // バックグラウンドサービスを安全に停止（録音中ならフラッシュ処理等）
        await _host.StopAsync(TimeSpan.FromSeconds(5));
        _host.Dispose();

        Application.Exit();
    }
}