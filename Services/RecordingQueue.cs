using System.Threading.Channels;
using CallRecorder.Models;

namespace CallRecorder.Services;

/// <summary>
/// 録音完了ジョブを WhisperDispatcherService へ受け渡す非同期キュー
/// </summary>
public sealed class RecordingQueue
{
    private readonly Channel<RecordingJob> _channel = Channel.CreateUnbounded<RecordingJob>(
        new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

    public ValueTask EnqueueAsync(RecordingJob job, CancellationToken cancellationToken = default) =>
        _channel.Writer.WriteAsync(job, cancellationToken);

    public IAsyncEnumerable<RecordingJob> ReadAllAsync(CancellationToken cancellationToken) =>
        _channel.Reader.ReadAllAsync(cancellationToken);
}
