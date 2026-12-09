using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using CallRecorder.Models;
using CallRecorder.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CallRecorder.Forms;

/// <summary>
/// appsettings.json の編集および日本語テスト音声を用いた Whisper 接続テストを行う設定ウィンドウ
/// </summary>
public sealed class SettingsForm : Form
{
    private static readonly JsonSerializerOptions JsonWriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string _settingsFilePath;
    private readonly IOptionsMonitor<RecorderConfig> _recorderConfigMonitor;
    private readonly IOptionsMonitor<WhisperConfig> _whisperConfigMonitor;
    private readonly WhisperApiClient _apiClient;
    private readonly ILogger<SettingsForm> _logger;

    private readonly TextBox _targetProcessesBox;
    private readonly NumericUpDown _debounceNumeric;
    private readonly TextBox _outputDirBox;
    private readonly CheckBox _deleteAfterUploadCheck;
    private readonly NumericUpDown _silenceRmsNumeric;

    private readonly TextBox _endpointUrlBox;
    private readonly TextBox _modelBox;
    private readonly TextBox _languageBox;
    private readonly TextBox _apiKeyBox;
    private readonly CheckBox _showApiKeyCheck;
    private readonly NumericUpDown _timeoutNumeric;

    private readonly Button _testButton;
    private readonly TextBox _testResultBox;
    private readonly Button _saveButton;
    private readonly Button _cancelButton;

    private CancellationTokenSource? _testCts;

    public SettingsForm(
        string settingsFilePath,
        IOptionsMonitor<RecorderConfig> recorderConfigMonitor,
        IOptionsMonitor<WhisperConfig> whisperConfigMonitor,
        WhisperApiClient apiClient,
        ILogger<SettingsForm> logger)
    {
        _settingsFilePath = settingsFilePath;
        _recorderConfigMonitor = recorderConfigMonitor;
        _whisperConfigMonitor = whisperConfigMonitor;
        _apiClient = apiClient;
        _logger = logger;

        Text = "CallRecorder 設定";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(620, 680);
        Size = new Size(660, 720);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Yu Gothic UI", 9.5f);

        var rootLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(12),
            ColumnCount = 1,
            RowCount = 5
        };
        rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // config path
        rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // recorder group
        rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // whisper group
        rootLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f)); // connection test group
        rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // buttons

        var pathLabel = new Label
        {
            Text = $"設定ファイル: {_settingsFilePath}",
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            Margin = new Padding(0, 0, 0, 8)
        };
        rootLayout.Controls.Add(pathLabel, 0, 0);

        // --- Recorder Group ---
        var recorderGroup = new GroupBox
        {
            Text = "録音設定 (Recorder)",
            Dock = DockStyle.Fill,
            AutoSize = true,
            Padding = new Padding(10)
        };
        var recorderTable = CreateFormTable(5);

        _targetProcessesBox = new TextBox
        {
            Multiline = true,
            ScrollBars = ScrollBars.Vertical,
            Dock = DockStyle.Fill,
            Height = 76
        };
        AddRow(recorderTable, 0, "監視対象プロセス名\n(1行に1つ・.exe不要)", _targetProcessesBox);

        _debounceNumeric = new NumericUpDown
        {
            Minimum = 1,
            Maximum = 300,
            Width = 100
        };
        AddRow(recorderTable, 1, "デバウンス秒数", _debounceNumeric);

        var outputDirPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            AutoSize = true,
            Margin = Padding.Empty
        };
        outputDirPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        outputDirPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        _outputDirBox = new TextBox { Dock = DockStyle.Fill };
        var browseButton = new Button { Text = "参照...", AutoSize = true, Margin = new Padding(6, 0, 0, 0) };
        browseButton.Click += OnBrowseOutputDir;
        outputDirPanel.Controls.Add(_outputDirBox, 0, 0);
        outputDirPanel.Controls.Add(browseButton, 1, 0);
        AddRow(recorderTable, 2, "出力フォルダ", outputDirPanel);

        _silenceRmsNumeric = new NumericUpDown
        {
            DecimalPlaces = 4,
            Increment = 0.0005M,
            Minimum = 0M,
            Maximum = 0.5M,
            Width = 100
        };
        AddRow(recorderTable, 3, "無音判定 RMS 閾値\n(0 で無音チェック無効)", _silenceRmsNumeric);

        _deleteAfterUploadCheck = new CheckBox
        {
            Text = "送信完了後（または無音スキップ時）にローカルWAVを削除する",
            AutoSize = true
        };
        AddRow(recorderTable, 4, string.Empty, _deleteAfterUploadCheck);

        recorderGroup.Controls.Add(recorderTable);
        rootLayout.Controls.Add(recorderGroup, 0, 1);

        // --- Whisper Group ---
        var whisperGroup = new GroupBox
        {
            Text = "Whisper 配信設定 (Whisper)",
            Dock = DockStyle.Fill,
            AutoSize = true,
            Padding = new Padding(10),
            Margin = new Padding(0, 8, 0, 0)
        };
        var whisperTable = CreateFormTable(5);

        _endpointUrlBox = new TextBox { Dock = DockStyle.Fill };
        AddRow(whisperTable, 0, "エンドポイント URL", _endpointUrlBox);

        _modelBox = new TextBox { Dock = DockStyle.Fill, PlaceholderText = "whisper-1" };
        AddRow(whisperTable, 1, "モデル名", _modelBox);

        _languageBox = new TextBox { Dock = DockStyle.Fill, PlaceholderText = "空欄で自動判定（例: ja）" };
        AddRow(whisperTable, 2, "言語コード", _languageBox);

        var apiKeyPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            AutoSize = true,
            Margin = Padding.Empty
        };
        apiKeyPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        apiKeyPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        _apiKeyBox = new TextBox { Dock = DockStyle.Fill, UseSystemPasswordChar = true };
        _showApiKeyCheck = new CheckBox { Text = "表示", AutoSize = true, Margin = new Padding(6, 3, 0, 0) };
        _showApiKeyCheck.CheckedChanged += (_, _) => _apiKeyBox.UseSystemPasswordChar = !_showApiKeyCheck.Checked;
        apiKeyPanel.Controls.Add(_apiKeyBox, 0, 0);
        apiKeyPanel.Controls.Add(_showApiKeyCheck, 1, 0);
        AddRow(whisperTable, 3, "API キー (任意)", apiKeyPanel);

        _timeoutNumeric = new NumericUpDown
        {
            Minimum = 10,
            Maximum = 3600,
            Width = 100
        };
        AddRow(whisperTable, 4, "タイムアウト秒数", _timeoutNumeric);

        whisperGroup.Controls.Add(whisperTable);
        rootLayout.Controls.Add(whisperGroup, 0, 2);

        // --- Connection Test Group ---
        var testGroup = new GroupBox
        {
            Text = "接続テスト（日本語音声送信）",
            Dock = DockStyle.Fill,
            Padding = new Padding(10),
            Margin = new Padding(0, 8, 0, 0)
        };
        var testLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2
        };
        testLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        testLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        var testHeader = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            Margin = new Padding(0, 0, 0, 6)
        };
        _testButton = new Button
        {
            Text = "接続テスト（日本語音声を送信）",
            AutoSize = true,
            Padding = new Padding(8, 4, 8, 4)
        };
        _testButton.Click += OnRunConnectionTestAsync;

        var testHint = new Label
        {
            Text = "入力中の設定で「こんにちは、接続テストです。」(16kHz/16bit/Mono) を送信します",
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            Margin = new Padding(8, 7, 0, 0)
        };
        testHeader.Controls.Add(_testButton);
        testHeader.Controls.Add(testHint);

        _testResultBox = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Dock = DockStyle.Fill,
            BackColor = SystemColors.Window,
            Font = new Font("Consolas", 9f)
        };

        testLayout.Controls.Add(testHeader, 0, 0);
        testLayout.Controls.Add(_testResultBox, 0, 1);
        testGroup.Controls.Add(testLayout);
        rootLayout.Controls.Add(testGroup, 0, 3);

        // --- Bottom Buttons ---
        var buttonPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            FlowDirection = FlowDirection.RightToLeft,
            Margin = new Padding(0, 10, 0, 0)
        };
        _cancelButton = new Button
        {
            Text = "キャンセル",
            DialogResult = DialogResult.Cancel,
            Width = 100,
            Height = 32
        };
        _saveButton = new Button
        {
            Text = "保存",
            Width = 100,
            Height = 32,
            Margin = new Padding(0, 0, 8, 0)
        };
        _saveButton.Click += OnSave;

        buttonPanel.Controls.Add(_cancelButton);
        buttonPanel.Controls.Add(_saveButton);
        rootLayout.Controls.Add(buttonPanel, 0, 4);

        Controls.Add(rootLayout);
        CancelButton = _cancelButton;

        LoadCurrentConfig();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _testCts?.Cancel();
        _testCts?.Dispose();
        _testCts = null;
        base.OnFormClosing(e);
    }

    private void LoadCurrentConfig()
    {
        var recorder = _recorderConfigMonitor.CurrentValue;
        var whisper = _whisperConfigMonitor.CurrentValue;

        _targetProcessesBox.Text = string.Join(Environment.NewLine, recorder.TargetProcessNames);
        _debounceNumeric.Value = Math.Clamp(recorder.DebounceSeconds, (int)_debounceNumeric.Minimum, (int)_debounceNumeric.Maximum);
        _outputDirBox.Text = recorder.OutputDirectory;
        _deleteAfterUploadCheck.Checked = recorder.DeleteAfterUpload;
        _silenceRmsNumeric.Value = Math.Clamp((decimal)recorder.SilenceRmsThreshold, _silenceRmsNumeric.Minimum, _silenceRmsNumeric.Maximum);

        _endpointUrlBox.Text = whisper.EndpointUrl;
        _modelBox.Text = string.IsNullOrWhiteSpace(whisper.Model) ? "whisper-1" : whisper.Model;
        _languageBox.Text = whisper.Language;
        _apiKeyBox.Text = whisper.ApiKey;
        _timeoutNumeric.Value = Math.Clamp(whisper.TimeoutSeconds, (int)_timeoutNumeric.Minimum, (int)_timeoutNumeric.Maximum);
    }

    private RecorderConfig BuildRecorderConfigFromUi()
    {
        var processNames = _targetProcessesBox.Text
            .Split(['\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? p[..^4] : p)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new RecorderConfig
        {
            TargetProcessNames = processNames,
            DebounceSeconds = (int)_debounceNumeric.Value,
            OutputDirectory = string.IsNullOrWhiteSpace(_outputDirBox.Text) ? "recordings" : _outputDirBox.Text.Trim(),
            DeleteAfterUpload = _deleteAfterUploadCheck.Checked,
            SilenceRmsThreshold = (double)_silenceRmsNumeric.Value
        };
    }

    private WhisperConfig BuildWhisperConfigFromUi() =>
        new()
        {
            EndpointUrl = _endpointUrlBox.Text.Trim(),
            Model = string.IsNullOrWhiteSpace(_modelBox.Text) ? "whisper-1" : _modelBox.Text.Trim(),
            Language = _languageBox.Text.Trim(),
            ApiKey = _apiKeyBox.Text.Trim(),
            TimeoutSeconds = (int)_timeoutNumeric.Value
        };

    private void OnBrowseOutputDir(object? sender, EventArgs e)
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "録音ファイルの保存先フォルダを選択してください"
        };

        var current = _outputDirBox.Text.Trim();
        var resolved = string.IsNullOrEmpty(current)
            ? AppContext.BaseDirectory
            : (Path.IsPathRooted(current) ? current : Path.Combine(AppContext.BaseDirectory, current));

        if (Directory.Exists(resolved))
        {
            dialog.SelectedPath = resolved;
        }

        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            _outputDirBox.Text = dialog.SelectedPath;
        }
    }

    private async void OnRunConnectionTestAsync(object? sender, EventArgs e)
    {
        var whisperConfig = BuildWhisperConfigFromUi();
        if (string.IsNullOrWhiteSpace(whisperConfig.EndpointUrl)
            || !Uri.TryCreate(whisperConfig.EndpointUrl, UriKind.Absolute, out _))
        {
            _testResultBox.Text = "[エラー] 有効なエンドポイント URL (http://... または https://...) を入力してください。";
            return;
        }

        _testCts?.Cancel();
        _testCts?.Dispose();
        _testCts = new CancellationTokenSource();

        _testButton.Enabled = false;
        _testResultBox.Text = $"送信中...\r\nエンドポイント: {whisperConfig.EndpointUrl}\r\nテスト音声: 「こんにちは、接続テストです。」 (16kHz / 16-bit / Mono)";

        try
        {
            _logger.LogInformation("接続テスト開始: Endpoint={Endpoint}, Model={Model}", whisperConfig.EndpointUrl, whisperConfig.Model);

            using var testStream = WhisperApiClient.OpenEmbeddedJapaneseTestAudio();
            var result = await _apiClient.TranscribeAsync(
                testStream,
                "connection_test_ja.wav",
                whisperConfig,
                _testCts.Token);

            var sb = new StringBuilder();
            if (result.IsSuccess)
            {
                var statusCode = result.StatusCode.HasValue ? $"{(int)result.StatusCode.Value} ({result.StatusCode.Value})" : "OK";
                sb.AppendLine($"[成功] HTTP {statusCode} / 所要時間: {result.Elapsed.TotalSeconds:F2} 秒");
                sb.AppendLine($"エンドポイント: {whisperConfig.EndpointUrl}");
                sb.AppendLine("--- サーバー応答 ---");
                sb.AppendLine(string.IsNullOrWhiteSpace(result.ResponseBody) ? "(空のレスポンス)" : result.ResponseBody);

                _logger.LogInformation(
                    "接続テスト成功: Status={StatusCode}, ElapsedMs={ElapsedMs:F0}, Response={Response}",
                    statusCode,
                    result.Elapsed.TotalMilliseconds,
                    result.ResponseBody);
            }
            else
            {
                var statusText = result.StatusCode.HasValue
                    ? $"HTTP {(int)result.StatusCode.Value} ({result.StatusCode.Value})"
                    : "通信エラー / タイムアウト";
                sb.AppendLine($"[失敗] {statusText} / 所要時間: {result.Elapsed.TotalSeconds:F2} 秒");
                sb.AppendLine($"エンドポイント: {whisperConfig.EndpointUrl}");
                if (result.Exception is not null)
                {
                    sb.AppendLine($"例外: {result.Exception.GetType().Name}: {result.Exception.Message}");
                }
                if (!string.IsNullOrWhiteSpace(result.ResponseBody))
                {
                    sb.AppendLine("--- 応答本文 ---");
                    sb.AppendLine(result.ResponseBody);
                }

                _logger.LogWarning(
                    result.Exception,
                    "接続テスト失敗: {StatusText}, Body={Body}",
                    statusText,
                    result.ResponseBody);
            }

            _testResultBox.Text = sb.ToString();
        }
        catch (OperationCanceledException)
        {
            _testResultBox.Text = "[キャンセル] 接続テストがキャンセルされました。";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "接続テスト中に予期しないエラーが発生しました。");
            _testResultBox.Text = $"[エラー] {ex.GetType().Name}: {ex.Message}";
        }
        finally
        {
            if (!IsDisposed)
            {
                _testButton.Enabled = true;
            }
        }
    }

    private void OnSave(object? sender, EventArgs e)
    {
        var recorderConfig = BuildRecorderConfigFromUi();
        var whisperConfig = BuildWhisperConfigFromUi();

        if (!string.IsNullOrWhiteSpace(whisperConfig.EndpointUrl)
            && !Uri.TryCreate(whisperConfig.EndpointUrl, UriKind.Absolute, out _))
        {
            MessageBox.Show(
                this,
                "エンドポイント URL の形式が正しくありません。",
                "入力エラー",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            return;
        }

        try
        {
            JsonObject root;
            if (File.Exists(_settingsFilePath))
            {
                var existingJson = File.ReadAllText(_settingsFilePath, Encoding.UTF8);
                root = JsonNode.Parse(existingJson)?.AsObject() ?? new JsonObject();
            }
            else
            {
                root = new JsonObject();
            }

            root["Recorder"] = JsonSerializer.SerializeToNode(recorderConfig);
            root["Whisper"] = JsonSerializer.SerializeToNode(whisperConfig);

            var dir = Path.GetDirectoryName(_settingsFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var outputJson = root.ToJsonString(JsonWriteOptions);
            File.WriteAllText(_settingsFilePath, outputJson, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            _logger.LogInformation("設定を保存しました: {SettingsPath}", _settingsFilePath);

            MessageBox.Show(
                this,
                "設定を保存しました。\n変更内容は自動的にアプリへ反映されます。",
                "CallRecorder",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);

            DialogResult = DialogResult.OK;
            Close();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "設定の保存に失敗しました: {SettingsPath}", _settingsFilePath);
            MessageBox.Show(
                this,
                $"設定の保存に失敗しました:\n{ex.Message}",
                "エラー",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
    }

    private static TableLayoutPanel CreateFormTable(int rowCount)
    {
        var table = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 2,
            RowCount = rowCount
        };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 165f));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        for (var i = 0; i < rowCount; i++)
        {
            table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        }

        return table;
    }

    private static void AddRow(TableLayoutPanel table, int row, string labelText, Control control)
    {
        var label = new Label
        {
            Text = labelText,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 5, 8, 5)
        };
        control.Margin = new Padding(0, 3, 0, 3);
        table.Controls.Add(label, 0, row);
        table.Controls.Add(control, 1, row);
    }
}
