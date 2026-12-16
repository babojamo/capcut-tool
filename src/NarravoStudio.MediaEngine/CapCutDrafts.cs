using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using NarravoStudio.Application;
using NarravoStudio.Domain;

namespace NarravoStudio.MediaEngine;

public sealed class CapCutDrafts(StudioSettings settings, Processes processes) : ICapCutOutput
{
    const string ToolVersion = "0.39.1";
    const string Marker = "narravo-capcut.json";
    const string Content = "draft_content.json";
    static readonly TimeSpan Timeout = TimeSpan.FromMinutes(20);
    static readonly JsonSerializerOptions SpecJson = new(Artifacts.Json)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    sealed record Package(int Version, string Folder);

    string Drafts => Path.GetFullPath(settings.CapCutDrafts ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CapCut", "User Data", "Projects", "com.lveditor.draft"));

    string Tool => Path.GetFullPath(settings.CapCutCli ?? Environment.GetEnvironmentVariable("NARRAVO_CAPCUT_CLI") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NarravoStudio", "tools", $"capcut-cli-v{ToolVersion}-win-x64"));

    public async Task CheckAsync(CancellationToken ct)
    {
        var result = await RunAsync(["--version"], Tool, ct);
        if (!result.Output.Trim().Split(' ', '\r', '\n').Contains(ToolVersion, StringComparer.Ordinal))
            throw new StudioException(Failure.DependencyMissing, $"Install the supported capcut-cli {ToolVersion} Windows build.");
    }

    public async Task<Quality> BuildAsync(Project project, string source, string revision, Timeline timeline,
        GenerationOptions options, IReadOnlyDictionary<string, string> narration, int captionCount, CancellationToken ct)
    {
        foreach (var file in narration.Values.Append(source))
            RequireFile(file);
        var musicSeconds = options.Music is { } music ? await MusicDurationAsync(music, ct) : 0;
        var srt = await File.ReadAllTextAsync(Artifacts.Under(revision, "captions.srt"), ct);
        var spec = CapCutTimeline.Create(project, source, timeline, options, narration, musicSeconds, srt);
        var package = Artifacts.Under(revision, ICapCutOutput.Folder);
        var staging = CreateStaging(revision);
        try
        {
            var specPath = Artifacts.Under(staging, "compile.json");
            await Artifacts.WriteBytesAsync(specPath, JsonSerializer.SerializeToUtf8Bytes(spec, SpecJson), ct);
            var seed = await PrepareTemplateAsync(staging, ct);
            var draft = Artifacts.Under(staging, "draft");
            await RunAsync(["compile", specPath, "--out", draft, "--template", seed ?? "bundled"], staging, ct, probe: true);
            var built = await ReadObjectAsync(Artifacts.Under(draft, Content), ct);
            var trackCount = built["tracks"]?.AsArray().Count;
            var expectedItems = spec.Tracks.Sum(t => t.Items.Length);
            if (trackCount != spec.Tracks.Length ||
                built["tracks"]!.AsArray().Sum(t => t?["segments"]?.AsArray().Count ?? 0) != expectedItems)
                throw new StudioException(Failure.RenderFailed, "CapCut did not produce every scheduled clip and caption.");
            await Artifacts.WriteAsync(Artifacts.Under(draft, Marker), new Package(1, draft), ct);
            await RebaseAsync(draft, package, ct);
            var sha = await Artifacts.HashAsync(Artifacts.Under(draft, Content), ct);
            Publish(draft, package, Artifacts.Under(staging, "previous"));

            var duration = (long)Math.Round(timeline.TotalFrames * 1000d / timeline.Fps);
            var passed = Math.Abs(duration - timeline.TargetDurationMs) <= Math.Max(1000, timeline.TargetDurationMs / 50);
            var warnings = new List<string>();
            if (!passed) warnings.Add($"The scheduled timeline is {duration / 1000d:F1} seconds, outside the requested {timeline.TargetDurationMs / 1000d:F1} seconds. Refit the narration or choose automatic duration.");
            if (seed is null) warnings.Add("The draft uses the bundled CapCut template. Create a local CapCut project to seed drafts for your installed version.");
            if (options.CaptionStyle?.HighlightWords == true) warnings.Add("CapCut exports timed editable text with phrase highlights available in the ASS sidecar.");
            var media = new MediaInfo(duration, timeline.Width, timeline.Height, true, 0,
                $"{timeline.Fps}/1", "editable source", "separate audio tracks", duration, duration, project.Media.Hdr,
                timeline.SampleRate, timeline.TotalFrames);
            return new Quality("1.0", passed, media, spec.Tracks[0].Items.Length, captionCount, sha,
                $"capcut-cli {ToolVersion}", warnings.ToArray(), null, null);
        }
        finally { DeleteStaging(staging); }
    }

    public async Task CopyAsync(string package, string destination, string[] sidecars, CancellationToken ct)
    {
        package = Path.GetFullPath(package);
        destination = Path.GetFullPath(destination);
        if (Contains(package, destination) || Contains(destination, package))
            throw new StudioException(Failure.InvalidInput, "Choose a separate destination outside the source draft.");
        Artifacts.SafePath(destination);
        if (File.Exists(destination) || Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any())
            throw new StudioException(Failure.InvalidInput, "Choose a new or empty folder for the CapCut project.");
        var parent = Path.GetDirectoryName(destination)
            ?? throw new StudioException(Failure.InvalidInput, "Choose a folder below a local drive.");
        var staging = CreateStaging(parent);
        try
        {
            await CopyTreeAsync(package, staging, ct);
            foreach (var file in sidecars.Where(File.Exists))
                await CopyFileAsync(file, Artifacts.Under(staging, Path.GetFileName(file)), ct);
            await RebaseAsync(staging, destination, ct);
            if (Directory.Exists(destination)) Directory.Delete(destination);
            Directory.Move(staging, destination);
        }
        finally { DeleteStaging(staging); }
    }

    public Task RelinkAsync(string package, CancellationToken ct)
    {
        package = Path.GetFullPath(package);
        if (Contains(Drafts, package)) RequireClosed();
        return RebaseAsync(package, package, ct);
    }

    public async Task<string> InstallAsync(string package, CancellationToken ct)
    {
        package = Path.GetFullPath(package);
        await ReadPackageAsync(package, ct);
        var content = await ReadObjectAsync(Artifacts.Under(package, Content), ct);
        if (!Guid.TryParse(content["id"]?.GetValue<string>(), out var id))
            throw new StudioException(Failure.InvalidInput, "The draft has no valid project identifier.");
        var drafts = Drafts;
        var title = content["name"]?.GetValue<string>() ?? "";
        var safeTitle = string.Concat(title.Take(40).Select(c => char.IsLetterOrDigit(c) ? c : '-')).Trim('-');
        var folder = $"Narravo-{(safeTitle.Length == 0 ? "project" : safeTitle)}-{id.ToString("N")[..12]}";
        var installed = string.Equals(Path.GetDirectoryName(package), drafts, StringComparison.OrdinalIgnoreCase)
            ? package : Artifacts.Under(drafts, folder);
        var existing = Directory.Exists(installed);
        if (existing && !string.Equals(installed, package, StringComparison.OrdinalIgnoreCase))
        {
            await ReadPackageAsync(installed, ct);
            var index = Artifacts.Under(drafts, "root_meta_info.json");
            if (File.Exists(index) && (await ReadObjectAsync(index, ct))["all_draft_store"] is JsonArray entries &&
                entries.OfType<JsonObject>().Any(entry => string.Equals(entry["draft_fold_path"]?.GetValue<string>()?
                    .Replace('/', '\\').TrimEnd('\\'), installed, StringComparison.OrdinalIgnoreCase)))
                return installed;
        }
        RequireClosed();
        if (!existing) await CopyAsync(package, installed, [], ct);
        else await RelinkAsync(installed, ct);
        await RunAsync(["register", installed, "--drafts", drafts, "--active-timeline", "--materials", "--apply"], installed, ct);
        return installed;
    }

    async Task<double> MusicDurationAsync(string music, CancellationToken ct)
    {
        RequireFile(music);
        var result = await processes.RunAsync(Processes.Resolve(settings.Ffprobe, "ffprobe"),
            ["-v", "error", "-protocol_whitelist", "file,pipe", "-select_streams", "a:0", "-show_entries",
                "stream=duration:format=duration", "-of", "default=noprint_wrappers=1:nokey=1", music],
            Path.GetDirectoryName(music)!, TimeSpan.FromSeconds(30), ct);
        foreach (var value in result.Output.Split('\n', StringSplitOptions.TrimEntries))
            if (result.Exit == 0 && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) &&
                double.IsFinite(seconds) && seconds > 0) return seconds;
        throw new StudioException(Failure.InvalidInput, "FFprobe could not read the music duration.");
    }

    async Task<string?> PrepareTemplateAsync(string staging, CancellationToken ct)
    {
        Artifacts.SafePath(Drafts);
        if (!Directory.Exists(Drafts)) return null;
        var candidates = Directory.EnumerateDirectories(Drafts).Select(path => new DirectoryInfo(path))
            .Where(dir => (dir.Attributes & FileAttributes.ReparsePoint) == 0)
            .OrderByDescending(dir => dir.LastWriteTimeUtc).Select(dir => Artifacts.Under(dir.FullName, Content));
        foreach (var path in candidates)
        {
            if (!File.Exists(path)) continue;
            JsonObject donor;
            try { donor = await ReadObjectAsync(path, ct); }
            catch (JsonException) { continue; }
            if (donor["platform"] is not JsonObject platform || platform["app_source"]?.GetValue<string>() != "cc" ||
                !Version.TryParse(platform["app_version"]?.GetValue<string>(), out var version) || version.Major < 7 ||
                donor["materials"] is not JsonObject materials) continue;
            if (version.Major >= 10)
                throw new StudioException(Failure.DependencyMissing, "This capcut-cli release supports the verified CapCut 9.x draft workflow. The local draft uses a newer format.");
            var template = new JsonObject
            {
                ["tracks"] = new JsonArray(),
                ["materials"] = new JsonObject(materials.Select(entry => KeyValuePair.Create<string, JsonNode?>(entry.Key, new JsonArray()))),
                ["duration"] = 0,
                ["platform"] = new JsonObject(new[] { "os", "app_id", "app_version", "app_source" }
                    .Select(key => KeyValuePair.Create(key, platform[key]?.DeepClone())))
            };
            template["last_modified_platform"] = template["platform"]?.DeepClone();
            foreach (var key in new[] { "version", "new_version", "source", "draft_type", "mixed_track_mode_on",
                "render_index_track_mode_on", "free_render_index_mode_on", "color_space", "is_drop_frame_timecode" })
                template[key] = donor[key]?.DeepClone();
            var templateDir = Artifacts.Under(staging, "template");
            await Artifacts.WriteAsync(Artifacts.Under(templateDir, Content), template, ct);
            return templateDir;
        }
        return null;
    }

    async Task<Processes.Result> RunAsync(string[] arguments, string directory, CancellationToken ct, bool probe = false)
    {
        var runtime = Artifacts.Under(Tool, "runtime/node.exe");
        var entry = Artifacts.Under(Tool, "app/dist/index.js");
        if (!File.Exists(runtime) || !File.Exists(entry))
            throw new StudioException(Failure.DependencyMissing, $"Install capcut-cli {ToolVersion} with scripts/Install-CapCutCli.ps1 or select its portable folder in Settings.");
        var search = probe ? Path.GetDirectoryName(Processes.Resolve(settings.Ffprobe, "ffprobe")) : null;
        var result = await processes.RunAsync(runtime, [entry, .. arguments], directory, Timeout, ct, toolDirectory: search);
        if (result.Exit != 0)
        {
            var detail = result.Error.Trim();
            if (detail.Length == 0) detail = result.Output.Trim();
            throw new StudioException(Failure.RenderFailed, $"capcut-cli {arguments[0]} failed. {detail[..Math.Min(detail.Length, 450)]}");
        }
        return result;
    }

    static void RequireClosed()
    {
        var editors = Process.GetProcessesByName("CapCut");
        foreach (var editor in editors) editor.Dispose();
        if (editors.Length > 0)
            throw new StudioException(Failure.Busy, "Save your work and close CapCut before registering or relinking a local draft.");
    }

    static string CreateStaging(string parent)
    {
        var path = Artifacts.Under(parent, ".narravo-stage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    static void DeleteStaging(string path)
    {
        Artifacts.SafePath(path);
        if (Path.GetFileName(path).StartsWith(".narravo-stage-", StringComparison.Ordinal) && Directory.Exists(path))
            Directory.Delete(path, true);
    }

    static void Publish(string stage, string destination, string previous)
    {
        var hadPrevious = Directory.Exists(destination);
        if (hadPrevious) Directory.Move(destination, previous);
        try { Directory.Move(stage, destination); }
        catch
        {
            if (hadPrevious) Directory.Move(previous, destination);
            throw;
        }
    }

    static bool Contains(string parent, string child) =>
        string.Equals(Path.TrimEndingDirectorySeparator(parent), Path.TrimEndingDirectorySeparator(child), StringComparison.OrdinalIgnoreCase) ||
        child.StartsWith(Path.TrimEndingDirectorySeparator(parent) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    static void RequireFile(string path)
    {
        Artifacts.SafePath(path);
        if (!File.Exists(path)) throw new StudioException(Failure.InvalidInput, $"The draft asset {Path.GetFileName(path)} is missing.");
    }

    static async Task CopyFileAsync(string file, string destination, CancellationToken ct)
    {
        RequireFile(file);
        await using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, true);
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, true);
        await input.CopyToAsync(output, ct);
    }

    static async Task CopyTreeAsync(string source, string destination, CancellationToken ct)
    {
        Artifacts.SafePath(source);
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source).Where(file => !file.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)))
            await CopyFileAsync(file, Artifacts.Under(destination, Path.GetFileName(file)), ct);
        foreach (var dir in Directory.EnumerateDirectories(source).Where(dir => Path.GetFileName(dir) != ".capcut-cli-history"))
            await CopyTreeAsync(dir, Artifacts.Under(destination, Path.GetFileName(dir)), ct);
    }

    static async Task<JsonObject> ReadObjectAsync(string path, CancellationToken ct)
    {
        await using var input = File.OpenRead(path);
        return await JsonNode.ParseAsync(input, cancellationToken: ct) as JsonObject
            ?? throw new JsonException("Expected a CapCut JSON object.");
    }

    static async Task<Package> ReadPackageAsync(string folder, CancellationToken ct)
    {
        var marker = Artifacts.Under(folder, Marker);
        if (!File.Exists(marker))
            throw new StudioException(Failure.InvalidInput, "Select the CapCut project folder exported by Narravo.");
        var package = await Artifacts.ReadAsync<Package>(marker, ct);
        if (package.Version != 1 || !Path.IsPathFullyQualified(package.Folder))
            throw new StudioException(Failure.InvalidInput, "The CapCut package manifest is invalid.");
        return package;
    }

    static async Task RebaseAsync(string folder, string destination, CancellationToken ct)
    {
        var package = await ReadPackageAsync(folder, ct);
        var names = new[] { Content, "draft_info.json", "draft_meta_info.json", "template-2.tmp" };
        var files = names.Select(name => Artifacts.Under(folder, name))
            .Concat(TimelineFiles(Artifacts.Under(folder, "Timelines"), names)).Where(File.Exists).ToArray();
        var updates = new List<(string Path, JsonObject Document)>();
        var linked = 0;
        foreach (var file in files)
        {
            JsonObject document;
            try { document = await ReadObjectAsync(file, ct); }
            catch (JsonException) when (Path.GetFileName(file) == "template-2.tmp") { continue; }
            var changed = RebaseNode(document, package.Folder, destination);
            if (Path.GetFileName(file) == "draft_meta_info.json" &&
                !string.Equals(document["draft_root_path"]?.GetValue<string>(), Path.GetDirectoryName(destination),
                    StringComparison.OrdinalIgnoreCase))
            {
                document["draft_root_path"] = Path.GetDirectoryName(destination);
                changed = true;
            }
            if (document["materials"] is JsonObject materials)
                foreach (var material in new[] { "videos", "audios" }.SelectMany(key => (materials[key] as JsonArray) ?? []))
                {
                    var path = material?["path"]?.GetValue<string>();
                    if (string.IsNullOrWhiteSpace(path) || !Contains(destination, path.Replace('/', '\\')))
                        throw new StudioException(Failure.InvalidInput, "A draft asset is outside its packaged media folder.");
                    var relative = Path.GetRelativePath(destination, path);
                    RequireFile(Artifacts.Under(folder, relative));
                    linked++;
                }
            if (changed) updates.Add((file, document));
        }
        if (linked == 0 || !File.Exists(Artifacts.Under(folder, Content)))
            throw new StudioException(Failure.InvalidInput, "The draft contains no linked source media.");
        foreach (var (path, document) in updates)
            await Artifacts.WriteAsync(path, document, ct);
        if (!string.Equals(package.Folder, destination, StringComparison.Ordinal))
            await Artifacts.WriteAsync(Artifacts.Under(folder, Marker), package with { Folder = destination }, ct);
    }

    static IEnumerable<string> TimelineFiles(string directory, string[] names)
    {
        if (!Directory.Exists(directory)) yield break;
        foreach (var dir in Directory.EnumerateDirectories(directory))
            foreach (var name in names) yield return Artifacts.Under(dir, name);
    }

    static bool RebaseNode(JsonNode node, string from, string to)
    {
        var changed = false;
        if (node is JsonObject obj)
        {
            foreach (var (key, value) in obj.ToArray())
            {
                if (Translate(value, from, to) is { } path) { obj[key] = path; changed = true; }
                else if (value is not null) changed |= RebaseNode(value, from, to);
            }
        }
        else if (node is JsonArray array)
        {
            for (var i = 0; i < array.Count; i++)
            {
                if (Translate(array[i], from, to) is { } path) { array[i] = path; changed = true; }
                else if (array[i] is { } child) changed |= RebaseNode(child, from, to);
            }
        }
        return changed;
    }

    static string? Translate(JsonNode? node, string from, string to)
    {
        if (node is not JsonValue value || !value.TryGetValue<string>(out var text) ||
            string.Equals(from, to, StringComparison.Ordinal)) return null;
        var normalized = text.Replace('/', '\\');
        var oldFolder = from.Replace('/', '\\');
        return Contains(oldFolder, normalized) ? to + normalized[oldFolder.Length..] : null;
    }
}
