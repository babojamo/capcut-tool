namespace NarravoStudio.Domain;

public enum JobStatus { Queued, Running, Completed, Paused, Cancelled, Blocked, Failed, NeedsReview }
public enum Stage { Inspect, Evidence, Analyze, Script, Voice, Timeline, Captions, Render, Quality }
public enum Failure { InvalidInput, DependencyMissing, DiskFull, CloudConsentRequired, CredentialsMissing, ModelUnavailable,
    QuotaExceeded, RateLimited, BudgetExceeded, UnknownCharge, InvalidProviderResponse, UnsafeContent,
    InsufficientEvidence, NeedsReview, RenderFailed, Busy }

public sealed class StudioException(Failure code, string message, int? retryAfterSeconds = null) : Exception(message)
{
    public Failure Code { get; } = code;
    public int? RetryAfterSeconds { get; } = retryAfterSeconds;
}

public record GenerationOptions(int Seconds = 60, bool Portrait = true, string Style = "Recap", string Language = "en",
    string Voice = "", string Captions = "Phrase", bool Preview = false, bool OpenAi = false, string? Music = null,
    CaptionDesign? CaptionStyle = null, bool AutomaticDuration = false, string? VoiceVibe = null)
{
    public long TargetMs => checked(Seconds * 1000L);
    public int Width => Portrait ? Preview ? 540 : 1080 : Preview ? 960 : 1920;
    public int Height => Portrait ? Preview ? 960 : 1920 : Preview ? 540 : 1080;

    public void Validate(bool fixture)
    {
        var manualDurationValid = fixture && Seconds == 6 ||
            (Portrait ? Seconds is 30 or 60 or 90 or 180 : Seconds is 300 or 600);
        var automaticDurationValid = AutomaticDuration && (Portrait ? Seconds is >= 30 and <= 180 : Seconds is >= 30 and <= 600);
        if (!manualDurationValid && !automaticDurationValid)
            throw new StudioException(Failure.InvalidInput, "Choose a supported duration for this profile.");
        if (Style is not ("Recap" or "Documentary" or "Energetic" or "Lively") || !NarrationLanguageCatalog.IsSupportedCode(Language) ||
            VoiceVibe is not (null or "" or "Natural" or "Calm" or "Lively" or "Energetic" or "Documentary") ||
            Captions is not ("Phrase" or "Minimal" or "Off") || !(CaptionStyle ?? new CaptionDesign()).IsValid)
            throw new StudioException(Failure.InvalidInput, "Choose a supported narration language, voice vibe, style, and caption preset.");
    }
}

public sealed record NarrationLanguage(string Name, string Code);

public static class NarrationLanguageCatalog
{
    public static readonly NarrationLanguage[] All =
    [
        new("English", "en"), new("Filipino (Tagalog)", "tl"), new("Spanish", "es"), new("French", "fr"),
        new("German", "de"), new("Italian", "it"), new("Portuguese", "pt"), new("Japanese", "ja"),
        new("Korean", "ko"), new("Chinese (Simplified)", "zh"), new("Hindi", "hi"), new("Indonesian", "id"),
        new("Vietnamese", "vi"), new("Thai", "th"), new("Arabic", "ar"), new("Russian", "ru"),
        new("Turkish", "tr"), new("Dutch", "nl"), new("Polish", "pl")
    ];

    public static bool IsSupportedCode(string code) => All.Any(item => item.Code == code);
    public static NarrationLanguage ByCode(string code) => All.FirstOrDefault(item => item.Code == code)
        ?? throw new StudioException(Failure.InvalidInput, "Choose a language from the supported narration list.");
    public static NarrationLanguage ByName(string name) => All.FirstOrDefault(item => item.Name == name)
        ?? throw new StudioException(Failure.InvalidInput, "Choose a language from the supported narration list.");
}

public sealed record NarrationTranslationLine(string SegmentId, string Narration);
public sealed record NarrationTranslationResponse(NarrationTranslationLine[] Translations);

public sealed record CaptionDesign(string FontName = "Arial", string TextColor = "#FFFFFF", int SafeAreaPercent = 10,
    bool HighlightWords = false)
{
    public static readonly string[] SupportedFonts = ["Arial", "Segoe UI", "Aptos", "Calibri", "Verdana", "Tahoma"];
    public bool IsValid => SupportedFonts.Contains(FontName, StringComparer.Ordinal) &&
        TextColor.Length == 7 && TextColor[0] == '#' && TextColor.AsSpan(1).ToString().All(Uri.IsHexDigit) &&
        SafeAreaPercent is >= 5 and <= 20;
}

public record MediaInfo(long DurationMs, int Width, int Height, bool HasAudio, int Rotation, string FrameRate,
    string VideoCodec, string? AudioCodec, long VideoMs, long AudioMs, bool Hdr, int AudioRate = 0, long? VideoFrames = null);
public record Project(Guid Id, string Name, string FileName, string SourceFile, string SourceHash, MediaInfo Media,
    DateTimeOffset UpdatedUtc);
public record Job(Guid Id, Guid ProjectId, GenerationOptions Options, bool Fixture, JobStatus Status, Stage Stage,
    DateTimeOffset UpdatedUtc, string? Message = null, Failure? Error = null);
public record Frame(string FrameId, long SourceMs, string RelativePath, string Sha256);
public record Scene(string SceneId, long StartMs, long EndMs, Frame[] Frames, string[] TranscriptIds);
public record SceneManifest(string SchemaVersion, string SourceId, long SourceDurationMs, Scene[] Scenes);
public record Speech(string Id, long StartMs, long EndMs, string Text);
public record CaptionTextOverride(string SegmentId, string SpeechId, string Text);
public record Evidence(SceneManifest Manifest, Speech[] Transcript);
public record AnalysisEvent(string EventId, string Description, string Certainty, double Confidence, string[] SceneIds,
    string[] FrameIds, string[] TranscriptIds, long StartMs, long EndMs, double Importance);
public record Analysis(string SchemaVersion, string BatchId, string Summary, AnalysisEvent[] Events, string[] Warnings);
public record CandidateClip(string SceneId, long StartMs, long EndMs);
public record CropKeyframe(long SourceMs, double X, double Y, double Confidence);
public record CropAnchor(string SceneId, double X, double Y, double Confidence, CropKeyframe[]? Track = null);
public record Beat(string SegmentId, string Narration, string[] EventIds, CandidateClip[] CandidateClips, double Importance);
public record Story(string SchemaVersion, string Status, long TargetDurationMs, string Language, string Title, string Summary,
    Beat[] Segments, string[] Warnings);
public record VoiceAsset(string AudioAssetId, long Samples, Speech[] Alignment, double Match);
public record Cut(string SceneId, long SourceStartMs, long SourceEndMs, long OutputStartFrame, long OutputFrameCount,
    string CropMode, double CropX = 0.5, double CropY = 0.5, double CropConfidence = 0, bool CropManual = false,
    CropKeyframe[]? CropPath = null);
public record TimelineBeat(string SegmentId, string AudioAssetId, long AudioStartSample, long AudioSampleCount, long OutputStartFrame,
    long OutputFrameCount, Cut[] Clips);
public record Timeline(string SchemaVersion, string SourceId, string RevisionId, long SourceDurationMs, long TargetDurationMs,
    int Width, int Height, int Fps, int SampleRate, long TotalFrames, TimelineBeat[] Segments);
public record Quality(string SchemaVersion, bool Passed, MediaInfo Media, int Clips, int Cues, string Sha256,
    string Encoder, string[] Warnings, double? IntegratedLufs, double? TruePeakDb);
public record StageProgress(Stage Stage, string Message, double? Fraction = null);
public record DoctorResult(string Ffmpeg, string Ffprobe, bool Cpu, bool Gpu, bool WhisperReady, string[] Warnings);


