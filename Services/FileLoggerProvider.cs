using System.Text;
using Microsoft.Extensions.Logging;

namespace CallRecorder.Services;

/// <summary>
/// 日別ローテーションでテキストログを出力するシンプルなファイルロガープロバイダ
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly string _logDirectory;
    private readonly object _writeLock = new();
    private bool _disposed;

    public FileLoggerProvider(string logDirectory)
    {
        _logDirectory = logDirectory;
        Directory.CreateDirectory(_logDirectory);
    }

    public string LogDirectory => _logDirectory;

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    public void Dispose()
    {
        _disposed = true;
    }

    internal void WriteLine(string categoryName, LogLevel logLevel, string message, Exception? exception)
    {
        if (_disposed)
        {
            return;
        }

        var now = DateTime.Now;
        var levelText = logLevel switch
        {
            LogLevel.Trace => "TRC",
            LogLevel.Debug => "DBG",
            LogLevel.Information => "INF",
            LogLevel.Warning => "WRN",
            LogLevel.Error => "ERR",
            LogLevel.Critical => "CRT",
            _ => "UNK"
        };

        var shortCategory = categoryName.Contains('.')
            ? categoryName[(categoryName.LastIndexOf('.') + 1)..]
            : categoryName;

        var sb = new StringBuilder();
        sb.Append('[').Append(now.ToString("yyyy-MM-dd HH:mm:ss.fff")).Append("] ");
        sb.Append('[').Append(levelText).Append("] ");
        sb.Append('[').Append(shortCategory).Append("] ");
        sb.AppendLine(message);

        if (exception is not null)
        {
            sb.AppendLine(exception.ToString());
        }

        var logPath = Path.Combine(_logDirectory, $"callrecorder_{now:yyyyMMdd}.log");

        lock (_writeLock)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                Directory.CreateDirectory(_logDirectory);
                using var stream = new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                using var writer = new StreamWriter(stream, Utf8NoBom);
                writer.Write(sb.ToString());
            }
            catch
            {
                // ロギング自体の失敗でアプリを落とさない
            }
        }
    }

    private sealed class FileLogger(FileLoggerProvider provider, string categoryName) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel)
        {
            if (logLevel == LogLevel.None)
            {
                return false;
            }

            if (categoryName.StartsWith("CallRecorder.", StringComparison.Ordinal))
            {
                return logLevel >= LogLevel.Debug;
            }

            return logLevel >= LogLevel.Information;
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            var message = formatter(state, exception);
            if (string.IsNullOrEmpty(message) && exception is null)
            {
                return;
            }

            provider.WriteLine(categoryName, logLevel, message, exception);
        }
    }
}
