using NarravoStudio.Domain;

namespace NarravoStudio.Application;

public sealed record ProjectPreferences(bool Portrait, int DurationSeconds, string Style, string Voice,
    string CaptionPreset, string? MusicPath, string MusicRights, CaptionDesign CaptionStyle,
    bool AutomaticDuration = false, string? Language = null);

/// <summary>Project-specific local rendering preferences, independent from channel templates and credentials.</summary>
public static class ProjectPreferenceStore
{
    static string FilePath(string projectDirectory) => Artifacts.Under(projectDirectory, "project-preferences.json");

    public static async Task<ProjectPreferences?> ReadAsync(string projectDirectory, CancellationToken ct)
    {
        var path = FilePath(projectDirectory);
        if (!File.Exists(path)) return null;
        var value = await Artifacts.ReadAsync<ProjectPreferences>(path, ct);
        if (!Valid(value)) throw new StudioException(Failure.InvalidInput, "Saved project rendering preferences are invalid.");
        return value;
    }

    public static async Task SaveAsync(string projectDirectory, ProjectPreferences value, CancellationToken ct)
    {
        if (!Valid(value)) throw new StudioException(Failure.InvalidInput, "Choose valid project rendering preferences before saving.");
        await Artifacts.WriteAsync(FilePath(projectDirectory), value, ct);
    }

    static bool Valid(ProjectPreferences value) =>
        (value.Portrait ? value.DurationSeconds is 30 or 60 or 90 or 180 : value.DurationSeconds is 300 or 600) &&
        value.Style is "Recap" or "Documentary" or "Energetic" or "Lively" && value.Language is null or "en" or "tl" &&
        value.Voice is { Length: <= 50 } &&
        value.CaptionPreset is "Phrase" or "Minimal" or "Off" && value.CaptionStyle is { IsValid: true } &&
        value.MusicRights is { Length: <= 1000 } && (value.MusicPath is null || Path.IsPathFullyQualified(value.MusicPath) && !string.IsNullOrWhiteSpace(value.MusicRights));
}
