namespace CallRecorder.Models;

public sealed record RecordingJob(
    string SessionId,
    string ProcessName,
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt,
    string MicAudioPath,
    string RemoteAudioPath);
