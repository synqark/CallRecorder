namespace CallRecorder.Models;

public class RecorderConfig
{
    public List<string> TargetProcessNames { get; set; } = new();
    public int DebounceSeconds { get; set; } = 8;
    public string OutputDirectory { get; set; } = "recordings";
    public bool DeleteAfterUpload { get; set; } = true;
    public double SilenceRmsThreshold { get; set; } = 0.001;

    public string ResolveOutputDirectory() =>
        Path.IsPathRooted(OutputDirectory)
            ? OutputDirectory
            : Path.Combine(AppContext.BaseDirectory, OutputDirectory);
}

public class WhisperConfig
{
    public string EndpointUrl { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
    public int TimeoutSeconds { get; set; } = 300;
    public string Model { get; set; } = "whisper-1";
    public string Language { get; set; } = string.Empty;
}