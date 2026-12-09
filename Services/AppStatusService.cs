namespace CallRecorder.Services;

/// <summary>
/// アプリケーション全体の状態（録音中・送信中）を一元管理し、タスクトレイ UI へ通知する
/// </summary>
public sealed class AppStatusService
{
    private readonly object _lock = new();
    private string? _recordingApp;
    private int _uploadingCount;

    public event Action<string>? StatusChanged;

    public string CurrentStatus
    {
        get
        {
            lock (_lock)
            {
                return BuildStatusText();
            }
        }
    }

    public void SetRecording(string? appName)
    {
        string status;
        lock (_lock)
        {
            _recordingApp = string.IsNullOrWhiteSpace(appName) ? null : appName;
            status = BuildStatusText();
        }

        StatusChanged?.Invoke(status);
    }

    public void IncrementUploading()
    {
        string status;
        lock (_lock)
        {
            _uploadingCount++;
            status = BuildStatusText();
        }

        StatusChanged?.Invoke(status);
    }

    public void DecrementUploading()
    {
        string status;
        lock (_lock)
        {
            if (_uploadingCount > 0)
            {
                _uploadingCount--;
            }

            status = BuildStatusText();
        }

        StatusChanged?.Invoke(status);
    }

    private string BuildStatusText()
    {
        var hasRecording = !string.IsNullOrEmpty(_recordingApp);
        var hasUploading = _uploadingCount > 0;

        if (hasRecording && hasUploading)
        {
            return $"録音中 ({_recordingApp}) / 送信中";
        }

        if (hasRecording)
        {
            return $"録音中 ({_recordingApp})";
        }

        if (hasUploading)
        {
            return $"送信中 ({_uploadingCount}件)";
        }

        return "待機中";
    }
}
