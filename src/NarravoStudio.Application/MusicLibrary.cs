using NarravoStudio.Domain;

namespace NarravoStudio.Application;

public sealed record MusicLibraryEntry(string Id, string Name, string Path, string Rights, DateTimeOffset AddedUtc);

/// <summary>Personal local catalog of authorized music files; never uploaded as a catalog.</summary>
public static class MusicLibrary
{
    static string CatalogPath(string dataDirectory) => Artifacts.Under(dataDirectory, "music-library.json");

    public static async Task<MusicLibraryEntry[]> ReadAsync(string dataDirectory, CancellationToken ct)
    {
        var path = CatalogPath(dataDirectory);
        if (!File.Exists(path)) return [];
        var entries = await Artifacts.ReadAsync<MusicLibraryEntry[]>(path, ct);
        return entries.Where(IsValid).OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public static async Task<MusicLibraryEntry[]> AddAsync(string dataDirectory, string path, string rights, CancellationToken ct)
    {
        path = Path.GetFullPath(path);
        Artifacts.SafePath(path);
        rights = rights.Trim();
        var file = new FileInfo(path);
        if (!file.Exists || file.Length is <= 0 or > (256L << 20) ||
            Path.GetExtension(path).ToLowerInvariant() is not (".wav" or ".mp3" or ".m4a" or ".flac" or ".ogg") ||
            rights.Length is < 3 or > 1000)
            throw new StudioException(Failure.InvalidInput, "Choose a supported local music file (up to 256 MiB) and enter its rights or license basis.");
        var entries = await ReadAsync(dataDirectory, ct);
        if (entries.Any(e => string.Equals(e.Path, path, StringComparison.OrdinalIgnoreCase)))
            throw new StudioException(Failure.InvalidInput, "This music file is already in the local library.");
        var next = entries.Append(new MusicLibraryEntry(Guid.NewGuid().ToString("N"), Path.GetFileNameWithoutExtension(path),
            path, rights, DateTimeOffset.UtcNow)).ToArray();
        await Artifacts.WriteAsync(CatalogPath(dataDirectory), next, ct);
        return next;
    }

    public static async Task<MusicLibraryEntry[]> DeleteAsync(string dataDirectory, string id, CancellationToken ct)
    {
        var entries = await ReadAsync(dataDirectory, ct);
        if (!entries.Any(e => e.Id == id)) throw new StudioException(Failure.InvalidInput, "Select a music library entry to remove.");
        var next = entries.Where(e => e.Id != id).ToArray();
        await Artifacts.WriteAsync(CatalogPath(dataDirectory), next, ct);
        return next;
    }

    static bool IsValid(MusicLibraryEntry entry) => !string.IsNullOrWhiteSpace(entry.Id) && entry.Id.Length <= 64 &&
        !string.IsNullOrWhiteSpace(entry.Name) && entry.Name.Length <= 200 && Path.IsPathFullyQualified(entry.Path) &&
        entry.Rights.Length is >= 3 and <= 1000;
}
