using NarravoStudio.Domain;

namespace NarravoStudio.Application;

public record FreeVerification(string Profile, string Model, string Stage, DateTimeOffset VerifiedUtc, int RequestsPerDay,
    bool Unbilled, string? PricingSource = null, int RequestsPerMinute = 0, int TokensPerMinute = 0);
public record Price(string Profile, string Provider, string Model, string Stage, DateTimeOffset VerifiedUtc, string Source,
    decimal InputPerMillionUsd, decimal OutputPerMillionUsd);
public record StudioSettings
{
    public string? Ffmpeg { get; init; }
    public string? Ffprobe { get; init; }
    public string? CapCutCli { get; init; }
    public string? CapCutDrafts { get; init; }
    public string? WhisperModel { get; init; }
    public bool PreferGpu { get; init; } = true;
    public int MaxInputMinutes { get; init; } = 120;
    public long MaxInputBytes { get; init; } = 20L << 30;
    public string GeminiProfile { get; init; } = "";
    public string OpenAiProfile { get; init; } = "";
    public string AnalysisModel { get; init; } = "";
    public string StoryModel { get; init; } = "";
    public string TtsModel { get; init; } = "";
    public string OpenAiModel { get; init; } = "";
    public string Voice { get; init; } = "";
    public bool PaidEnabled { get; init; }
    public decimal DailyUsd { get; init; }
    public decimal MonthlyUsd { get; init; }
    public decimal JobUsd { get; init; }
    public FreeVerification[] Free { get; init; } = [];
    public Price[] Prices { get; init; } = [];
}

public interface ICapCutOutput
{
    const string Folder = "CapCut";
    Task CheckAsync(CancellationToken ct);
    Task<Quality> BuildAsync(Project project, string source, string revision, Timeline timeline, GenerationOptions options,
        IReadOnlyDictionary<string, string> narration, int captionCount, CancellationToken ct);
    Task CopyAsync(string package, string destination, string[] sidecars, CancellationToken ct);
    Task RelinkAsync(string package, CancellationToken ct);
    Task<string> InstallAsync(string package, CancellationToken ct);
}

public record CloudUse(Guid JobId, string Stage, string Provider, string Profile, string Model,
    int MaxInputUnits, int MaxOutputUnits, string CacheKey, bool AudioOutput = false, string Operation = "generateContent");
public record Meter(int Input, int Output, int Cached = 0, int Audio = 0, string? RequestId = null, int Reasoning = 0);
public record UsageEntry(Guid Id, CloudUse Call, DateTimeOffset At, decimal Reserved, decimal? Actual, string Outcome,
    Meter? Meter, Price? Snapshot = null, int? RetrySeconds = null);

public interface IStore
{
    string Root { get; }
    string ProjectPath(Guid id);
    IDisposable Lock();
    Task InitializeAsync(CancellationToken ct);
    Task<Project[]> ProjectsAsync(CancellationToken ct);
    Task<Job[]> JobsAsync(CancellationToken ct);
    Task SaveAsync(Project project, CancellationToken ct);
    Task SaveAsync(Job job, CancellationToken ct);
    Task ReorderQueuedJobAsync(Guid jobId, int direction, CancellationToken ct);
    Task DeleteAsync(Guid projectId, CancellationToken ct);
    Task<UsageEntry[]> UsageAsync(CancellationToken ct);
    Task SaveAsync(UsageEntry usage, CancellationToken ct);
}

public record Credential(string Value, DateTimeOffset SavedUtc);

public interface ISecretStore
{
    Task<Credential?> ReadAsync(string provider, string profile, CancellationToken ct);
    Task SaveAsync(string provider, string profile, string? value, CancellationToken ct);
}

public interface IProvider
{
    string Provenance { get; }
    Task CheckAsync(GenerationOptions options, CancellationToken ct);
    Task<Analysis> AnalyzeAsync(AiContext context, Scene[] scenes, Speech[] speech, string batch, string? repair, CancellationToken ct);
    Task<Analysis> AnalyzeVideoChunkAsync(AiContext context, string videoPath, Scene[] scenes, Speech[] speech, string batch,
        long chunkStartMs, string? repair, CancellationToken ct) => Task.FromException<Analysis>(
            new StudioException(Failure.ModelUnavailable, "Targeted Gemini video analysis is unavailable for this provider."));
    Task<Story> StoryAsync(AiContext context, GenerationOptions options, AnalysisEvent[] events, Scene[] scenes, int wordGoal,
        string? repair, Story? previous, CancellationToken ct);
    Task<NarrationTranslationResponse> TranslateNarrationAsync(AiContext context, GenerationOptions options,
        string sourceLanguage, string targetLanguage, NarrationTranslationLine[] segments, CancellationToken ct) =>
        Task.FromException<NarrationTranslationResponse>(new StudioException(Failure.ModelUnavailable,
            "The configured provider does not support narration translation."));
    Task<byte[]> SynthesizeAsync(AiContext context, GenerationOptions options, string text, CancellationToken ct);
}

public record AiContext(Guid Job, string Key, string EvidenceDirectory);
public interface ISpeech
{
    Task<Speech[]> TranscribeAsync(string wav, string language, CancellationToken ct);
}

public interface IMedia
{
    Task<DoctorResult> DoctorAsync(CancellationToken ct);
    Task<MediaInfo> ProbeAsync(string path, CancellationToken ct);
    Task VerifyInputAsync(string path, CancellationToken ct);
    Task<Evidence> EvidenceAsync(string source, Project project, string directory, bool fixture, CancellationToken ct);
    Task<Speech[]> TranscribeSourceAsync(string source, Project project, string directory, CancellationToken ct) =>
        Task.FromException<Speech[]>(new StudioException(Failure.DependencyMissing,
            "Local transcription of the source video's speech is unavailable."));
    Task ExtractReviewClipAsync(string source, long startMs, long endMs, string destination, CancellationToken ct);
    Task<CropAnchor[]> SubjectAnchorsAsync(string evidenceDirectory, Scene[] scenes, double targetAspect, CancellationToken ct);
    Task<VoiceAsset> PrepareVoiceAsync(byte[] wav, string approved, string id, string directory, bool fixture, CancellationToken ct);
    Task<VoiceAsset> MeasureVoiceAsync(string path, VoiceAsset voice, CancellationToken ct) => Task.FromResult(voice);
    Task<VoiceAsset> AdjustVoiceTempoAsync(string path, VoiceAsset voice, double speed, CancellationToken ct) =>
        Task.FromResult(voice);
    // Kept for the isolated legacy renderer fixtures. Desktop and CLI always inject ICapCutOutput.
    Task<Quality> RenderAsync(string source, string directory, Timeline timeline, GenerationOptions options,
        IReadOnlyDictionary<string, string> audioPaths, int cueCount, IProgress<StageProgress>? progress, CancellationToken ct);
}



