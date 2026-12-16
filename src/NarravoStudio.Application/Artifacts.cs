using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using NarravoStudio.Domain;

namespace NarravoStudio.Application;

public static class Artifacts
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true, PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static Task WriteAsync<T>(string path, T value, CancellationToken ct) =>
        WriteBytesAsync(path, JsonSerializer.SerializeToUtf8Bytes(value, Json), ct);

    public static async Task<T> ReadAsync<T>(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<T>(stream, Json, ct) ?? throw new JsonException("Empty artifact.");
    }

    public static async Task<T?> TryReadCachedAsync<T>(string directory, string key, CancellationToken ct) where T : class
    {
        directory = Under(directory, key);
        var marker = Under(directory, "checkpoint.json");
        if (!File.Exists(marker)) return null;
        try
        {
            var saved = await ReadAsync<Checkpoint<T>>(marker, ct);
            if (saved.Key != key || saved.ValueHash != Key(saved.Value)) return null;
            foreach (var item in saved.Files)
            {
                var path = Under(directory, item.Key);
                if (!File.Exists(path) || await HashAsync(path, ct) != item.Value) return null;
            }
            return saved.Value;
        }
        catch (JsonException) { return null; }
    }

    public static async Task WriteBytesAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        SafePath(Path.GetDirectoryName(path)!);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(bytes, ct);
                await stream.FlushAsync(ct);
            }
            File.Move(temporary, path, true);
        }
        finally { File.Delete(temporary); }
    }

    public static string Key<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, Json)));

    public static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
    }

    public static string Under(string root, string relative)
    {
        var path = Path.GetFullPath(relative, Path.GetFullPath(root));
        if (!Path.GetRelativePath(root, path).StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            Path.GetRelativePath(root, path) != ".." && !Path.IsPathRooted(Path.GetRelativePath(root, path)))
        {
            SafePath(path);
            return path;
        }
        throw new StudioException(Failure.InvalidInput, "Path escapes the workspace.");
    }

    public static void SafePath(string path)
    {
        var part = Path.GetFullPath(path);
        if (part.StartsWith(@"\\", StringComparison.Ordinal))
            throw new StudioException(Failure.InvalidInput, "Use a local file path.");
        while (part is not null)
        {
            try
            {
                if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                    throw new StudioException(Failure.InvalidInput, "Workspace and media paths cannot traverse reparse points.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            part = Path.GetDirectoryName(part);
        }
    }

    public static async Task<T> CachedAsync<T>(string directory, string key, Func<Task<(T Value, string[] Files)>> create,
        CancellationToken ct, Action? cacheHit = null) where T : class
    {
        directory = Under(directory, key);
        var marker = Under(directory, "checkpoint.json");
        if (File.Exists(marker))
        {
            try
            {
                var saved = await ReadAsync<Checkpoint<T>>(marker, ct);
                var complete = saved.Key == key && saved.ValueHash == Key(saved.Value);
                foreach (var item in saved.Files)
                {
                    var path = Under(directory, item.Key);
                    complete &= File.Exists(path) && await HashAsync(path, ct) == item.Value;
                }
                if (complete)
                {
                    cacheHit?.Invoke();
                    return saved.Value;
                }
            }
            catch (JsonException) { File.Delete(marker); }
        }
        Directory.CreateDirectory(directory);
        var output = await create();
        Dictionary<string, string> files = [];
        foreach (var file in output.Files)
            files[file] = await HashAsync(Under(directory, file), ct);
        await WriteAsync(marker, new Checkpoint<T>(key, output.Value, Key(output.Value), files), ct);
        return output.Value;
    }

    record Checkpoint<T>(string Key, T Value, string ValueHash, Dictionary<string, string> Files);
}


