using System.Globalization;
using System.Text;
using NarravoStudio.Domain;

namespace NarravoStudio.Application;

public static class UsageReports
{
    public static string ToCsv(IEnumerable<UsageEntry> entries)
    {
        var output = new StringBuilder("utc,provider,profile,model,stage,input,output,cached,audio,reasoning,reserved_usd,estimated_usd,outcome\r\n");
        foreach (var entry in entries.OrderBy(e => e.At))
        {
            var meter = entry.Meter;
            var fields = new string?[]
            {
                entry.At.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), entry.Call.Provider, entry.Call.Profile,
                entry.Call.Model, entry.Call.Stage, meter?.Input.ToString(CultureInfo.InvariantCulture) ?? "",
                meter?.Output.ToString(CultureInfo.InvariantCulture) ?? "", meter?.Cached.ToString(CultureInfo.InvariantCulture) ?? "",
                meter?.Audio.ToString(CultureInfo.InvariantCulture) ?? "", meter?.Reasoning.ToString(CultureInfo.InvariantCulture) ?? "",
                entry.Reserved.ToString("0.000000", CultureInfo.InvariantCulture),
                entry.Actual?.ToString("0.000000", CultureInfo.InvariantCulture) ?? "", entry.Outcome
            };
            output.AppendJoin(',', fields.Select(Escape)).Append("\r\n");
        }
        return output.ToString();
    }

    static string Escape(string? value)
    {
        value ??= "";
        return value.IndexOfAny([',', '"', '\r', '\n']) < 0 ? value : $"\"{value.Replace("\"", "\"\"")}\"";
    }
}

public sealed record CacheInventory(long Bytes, int Files, long PrunableBytes, int PrunableDirectories);

public static class CacheManagement
{
    static readonly string[] CacheRoots = ["evidence", "analysis", "scripts", "narration", "face-crops", "video-review", "fixture/evidence", "fixture/analysis", "fixture/scripts", "fixture/narration", "fixture/face-crops", "fixture/video-review"];
    static readonly string[] PrunableRoots = ["analysis", "scripts", "fixture/analysis", "fixture/scripts"];

    public static CacheInventory Inspect(string workspaceRoot, DateTimeOffset olderThanUtc)
    {
        workspaceRoot = Path.GetFullPath(workspaceRoot);
        Artifacts.SafePath(workspaceRoot);
        long bytes = 0, prunable = 0;
        var files = 0;
        var directories = 0;
        foreach (var project in Projects(workspaceRoot))
        foreach (var relative in CacheRoots)
        {
            var path = Artifacts.Under(project, relative);
            if (!Directory.Exists(path)) continue;
            foreach (var file in TreeFiles(path))
            {
                var length = new FileInfo(file).Length;
                bytes = checked(bytes + length);
                files++;
            }
        }
        foreach (var project in Projects(workspaceRoot))
        foreach (var relative in PrunableRoots)
        {
            var path = Artifacts.Under(project, relative);
            if (!Directory.Exists(path)) continue;
            foreach (var child in Directory.EnumerateDirectories(path))
            {
                EnsureOrdinaryTree(child);
                if (Directory.GetLastWriteTimeUtc(child) >= olderThanUtc.UtcDateTime) continue;
                prunable = checked(prunable + TreeFiles(child).Sum(file => new FileInfo(file).Length));
                directories++;
            }
        }
        return new CacheInventory(bytes, files, prunable, directories);
    }

    public static long PruneStaleAnalysisAndScripts(string workspaceRoot, DateTimeOffset olderThanUtc)
    {
        workspaceRoot = Path.GetFullPath(workspaceRoot);
        Artifacts.SafePath(workspaceRoot);
        long removed = 0;
        foreach (var project in Projects(workspaceRoot))
        foreach (var relative in PrunableRoots)
        {
            var path = Artifacts.Under(project, relative);
            if (!Directory.Exists(path)) continue;
            foreach (var child in Directory.EnumerateDirectories(path))
            {
                EnsureOrdinaryTree(child);
                if (Directory.GetLastWriteTimeUtc(child) >= olderThanUtc.UtcDateTime) continue;
                removed = checked(removed + TreeFiles(child).Sum(file => new FileInfo(file).Length));
                Directory.Delete(child, true);
            }
        }
        return removed;
    }

    static IEnumerable<string> Projects(string root)
    {
        var projects = Artifacts.Under(root, "Projects");
        if (!Directory.Exists(projects)) yield break;
        foreach (var path in Directory.EnumerateDirectories(projects))
        {
            var name = Path.GetFileName(path);
            if (!Guid.TryParseExact(name, "N", out _)) continue;
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) == 0) yield return path;
        }
    }

    static IEnumerable<string> TreeFiles(string root)
    {
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new StudioException(Failure.InvalidInput, "Cache maintenance stopped at a reparse point.");
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                    throw new StudioException(Failure.InvalidInput, "Cache maintenance stopped at a reparse point.");
                yield return file;
            }
            foreach (var child in Directory.EnumerateDirectories(directory))
            {
                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0)
                    throw new StudioException(Failure.InvalidInput, "Cache maintenance stopped at a reparse point.");
                pending.Push(child);
            }
        }
    }

    static void EnsureOrdinaryTree(string root)
    {
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new StudioException(Failure.InvalidInput, "Cache maintenance stopped at a reparse point.");
        foreach (var _ in TreeFiles(root)) { }
    }
}
