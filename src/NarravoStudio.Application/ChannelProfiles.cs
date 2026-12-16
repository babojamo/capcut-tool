using NarravoStudio.Domain;

namespace NarravoStudio.Application;

public sealed record ChannelProfile(string Name, bool Portrait, int DurationSeconds, string Style, string Voice,
    string CaptionPreset, string? MusicPath = null, string MusicRights = "", CaptionDesign? CaptionStyle = null,
    bool AutomaticDuration = false, string? Language = null);

/// <summary>Local reusable output presets. The file contains user preferences and music-rights notes, never credentials.</summary>
public static class ChannelProfiles
{
    public static string PathFor(string dataDirectory) => Artifacts.Under(dataDirectory, "channel-profiles.json");

    public static async Task<ChannelProfile[]> ReadAsync(string dataDirectory, CancellationToken ct)
    {
        var path = PathFor(dataDirectory);
        if (!File.Exists(path)) return [];
        var values = await Artifacts.ReadAsync<ChannelProfile[]>(path, ct);
        if (values.Length > 100 || values.Any(p => !Valid(p)) || values.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != values.Length)
            throw new StudioException(Failure.InvalidInput, "Saved channel profiles are invalid. Review channel-profiles.json.");
        return values.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static async Task<ChannelProfile[]> SaveAsync(string dataDirectory, ChannelProfile profile, CancellationToken ct)
    {
        if (!Valid(profile)) throw new StudioException(Failure.InvalidInput, "Channel profile fields are invalid.");
        var values = await ReadAsync(dataDirectory, ct);
        var next = values.Where(p => !p.Name.Equals(profile.Name.Trim(), StringComparison.OrdinalIgnoreCase)).Append(profile with { Name = profile.Name.Trim() })
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        if (next.Length > 100) throw new StudioException(Failure.InvalidInput, "The local channel profile limit is 100.");
        await Artifacts.WriteAsync(PathFor(dataDirectory), next, ct);
        return next;
    }

    public static async Task<ChannelProfile[]> DeleteAsync(string dataDirectory, string name, CancellationToken ct)
    {
        var values = await ReadAsync(dataDirectory, ct);
        var next = values.Where(p => !p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
        await Artifacts.WriteAsync(PathFor(dataDirectory), next, ct);
        return next;
    }

    static bool Valid(ChannelProfile profile) => !string.IsNullOrWhiteSpace(profile.Name) && profile.Name.Trim().Length <= 80 &&
        profile.DurationSeconds is 30 or 60 or 90 or 180 or 300 or 600 &&
        (profile.Portrait ? profile.DurationSeconds is 30 or 60 or 90 or 180 : profile.DurationSeconds is 300 or 600) &&
        profile.Style is "Recap" or "Documentary" or "Energetic" or "Lively" && profile.Language is null or "en" or "tl" &&
        profile.CaptionPreset is "Phrase" or "Minimal" or "Off" &&
        profile.Voice.Length <= 50 && profile.MusicRights.Length <= 1000 && (profile.CaptionStyle ?? new CaptionDesign()).IsValid &&
        (profile.MusicPath is null || Path.IsPathFullyQualified(profile.MusicPath));
}
