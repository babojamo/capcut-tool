using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using NarravoStudio.Application;
using NarravoStudio.Cli;
using NarravoStudio.Domain;
using NarravoStudio.Host;

[assembly: SupportedOSPlatform("windows")]

using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
var ct = cancel.Token;
try
{
    return await ExecuteAsync(args, ct);
}
catch (StudioException e) { Console.Error.WriteLine($"{e.Code}: {e.Message}"); return 2; }
catch (OperationCanceledException) { Console.Error.WriteLine("Cancelled."); return 130; }
catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or FormatException)
{ Console.Error.WriteLine("Could not read settings, arguments, or local files. Check the README and workspace permissions."); return 2; }

static async Task<int> ExecuteAsync(string[] args, CancellationToken ct)
{
    if (args.Length == 0 || args[0] is "help" or "--help")
    {
        Console.WriteLine("""
            Narravo Studio CLI
              doctor   [--data PATH] [--workspace PATH] [--speech-sample WAV]
              projects [--data PATH] [--workspace PATH]
              usage    [--data PATH] [--workspace PATH]
              generate --input PATH | --project GUID [--profile reel|recap] [--duration SECONDS]
                       [--automatic-duration] [--language en|tl]
                       [--style Recap|Documentary|Lively] [--voice NAME] [--captions Phrase|Minimal|Off]
                       [--preview] [--music PATH --music-rights] [--output DIRECTORY]
                       [--provider gemini|openai]
                       [--dry-run] [--fake-providers]
              export   --job GUID --output DIRECTORY [--allow-review]
              resume   --job GUID [--output DIRECTORY] [--fake-providers] [--allow-review]
              capcut-relink  --folder DIRECTORY
              capcut-install --folder DIRECTORY
            Provider billing, quotas, and content transfer are not capped or confirmed by Narravo. Provider account limits and charges apply.
            Configure models and credentials in Desktop Settings. Synthetic fixture mode sends no cloud requests.
            """);
        return 0;
    }

    var command = args[0];
    if (command is not ("doctor" or "projects" or "usage" or "generate" or "resume" or "export" or "capcut-relink" or "capcut-install"))
        throw new StudioException(Failure.InvalidInput, "Unknown command. Run help.");
    var values = new Dictionary<string, string?>(StringComparer.Ordinal);
    string[] switches = ["preview", "automatic-duration", "music-rights", "dry-run", "fake-providers", "allow-review"];
    string[] options = ["data", "workspace", "input", "project", "profile", "duration", "style", "voice", "captions",
        "music", "output", "provider", "job", "speech-sample", "folder", "language"];
    for (var i = 1; i < args.Length; i++)
    {
        var flag = args[i];
        if (!flag.StartsWith("--", StringComparison.Ordinal)) throw InvalidFlag();
        var name = flag[2..];
        if (values.ContainsKey(name)) throw InvalidFlag();
        if (switches.Contains(name)) values.Add(name, null);
        else if (options.Contains(name) && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            values.Add(name, args[++i]);
        else throw InvalidFlag();
    }

    var data = Path.GetFullPath(values.GetValueOrDefault("data") ?? LocalHost.DefaultData);
    var workspace = Path.GetFullPath(values.GetValueOrDefault("workspace") ?? LocalHost.DefaultRoot);
    var settings = await LocalHost.ReadSettingsAsync(data, ct);
    var fixture = values.ContainsKey("fake-providers");
    using var host = new LocalHost(data, workspace, settings, fixture ? new FixtureProvider() : null);
    if (command is "capcut-relink" or "capcut-install")
    {
        var folder = values.GetValueOrDefault("folder") ?? throw InvalidFlag();
        if (command == "capcut-relink") await host.Studio.RelinkCapCutAsync(folder, ct);
        else Print(new { draft = await host.Studio.InstallCapCutAsync(folder, ct) });
        return 0;
    }
    if (command == "doctor")
    {
        var doctor = await host.Studio.DoctorAsync(ct);
        Print(doctor);
        if (values.GetValueOrDefault("speech-sample") is { } speechSample)
        {
            var recognizer = new NarravoStudio.AI.WhisperSpeech(settings);
            var speech = await recognizer.TranscribeAsync(Path.GetFullPath(speechSample), "en", ct);
            Print(speech);
            if (speech.Length == 0)
                throw new StudioException(Failure.NeedsReview, "Whisper decoded the test file but found no speech.");
        }
        return doctor.Cpu ? 0 : 2;
    }
    if (values.ContainsKey("dry-run") && command == "generate")
    {
        var plan = Options();
        plan.Validate(fixture);
        var doctor = await host.Studio.DoctorAsync(ct);
        var file = values.GetValueOrDefault("input");
        var source = file is null ? null : await new NarravoStudio.MediaEngine.LocalMedia(settings,
            new NarravoStudio.AI.WhisperSpeech(settings), new NarravoStudio.MediaEngine.Processes()).ProbeAsync(file, ct);
        Print(new { plan, doctor, source, fixture, CloudRequestsSent = 0, LocalApiGates = "none",
            settings.AnalysisModel, settings.StoryModel, settings.TtsModel });
        return doctor.Cpu ? 0 : 2;
    }

    await host.Studio.InitializeAsync(ct);
    if (command == "projects") { Print(await host.Store.ProjectsAsync(ct)); return 0; }
    if (command == "usage") { Print(await host.Store.UsageAsync(ct)); return 0; }

    if (command == "export")
    {
        var id = Guid.Parse(values.GetValueOrDefault("job") ?? throw InvalidFlag());
        var exportJob = (await host.Store.JobsAsync(ct)).FirstOrDefault(j => j.Id == id)
            ?? throw new StudioException(Failure.InvalidInput, "Unknown job ID.");
        await host.Studio.ExportAsync(exportJob, values.GetValueOrDefault("output") ?? throw InvalidFlag(),
            values.ContainsKey("allow-review"), ct);
        return 0;
    }

    Guid jobId;
    if (command == "generate")
    {
        var plan = Options();
        plan.Validate(fixture);
        var existing = values.GetValueOrDefault("project");
        var input = values.GetValueOrDefault("input");
        if ((existing is null) == (input is null)) throw InvalidFlag();
        var project = existing is not null
            ? (await host.Store.ProjectsAsync(ct)).FirstOrDefault(p => p.Id == Guid.Parse(existing))
                ?? throw new StudioException(Failure.InvalidInput, "Unknown project ID.")
            : await host.Studio.ImportAsync(input!, ct);
        var queued = await host.Studio.EnqueueAsync(project, plan, fixture, ct);
        jobId = queued.Id;
        Console.Error.WriteLine($"Project {project.Id}  Job {jobId}");
    }
    else jobId = Guid.Parse(values.GetValueOrDefault("job") ?? throw InvalidFlag());

    var progress = new ConsoleProgress();
    var job = await host.Studio.RunAsync(jobId, fixture, progress, ct);
    host.Log(fixture ? "Fixture" : "Generation", job.Status.ToString());
    Print(job);
    if (values.GetValueOrDefault("output") is { } output &&
        (job.Status == JobStatus.Completed || job.Status == JobStatus.NeedsReview && values.ContainsKey("allow-review")))
        await host.Studio.ExportAsync(job, output, values.ContainsKey("allow-review"), ct);
    return job.Status == JobStatus.Completed ? 0 : job.Status == JobStatus.Cancelled ? 130 : 2;

    GenerationOptions Options()
    {
        var profile = values.GetValueOrDefault("profile") ?? "reel";
        var provider = values.GetValueOrDefault("provider") ?? "gemini";
        if (profile is not ("reel" or "recap") || provider is not ("gemini" or "openai")) throw InvalidFlag();
        var music = values.GetValueOrDefault("music");
        if (music is not null && !values.ContainsKey("music-rights"))
            throw new StudioException(Failure.InvalidInput, "Confirm authorization for the local music with --music-rights.");
        return new GenerationOptions(int.Parse(values.GetValueOrDefault("duration") ?? (profile == "reel" ? "60" : "300"),
            CultureInfo.InvariantCulture), profile == "reel", values.GetValueOrDefault("style") ?? "Lively",
            Language: values.GetValueOrDefault("language") ?? "en",
            Voice: values.GetValueOrDefault("voice") ?? "", Captions: values.GetValueOrDefault("captions") ?? "Phrase",
            Preview: values.ContainsKey("preview"), OpenAi: provider == "openai", Music: music is null ? null : Path.GetFullPath(music),
            AutomaticDuration: values.ContainsKey("automatic-duration"));
    }
}

static StudioException InvalidFlag() => new(Failure.InvalidInput, "Invalid or missing CLI argument. Run help.");
static void Print<T>(T value) => Console.WriteLine(JsonSerializer.Serialize(value, Artifacts.Json));

internal sealed class ConsoleProgress : IProgress<StageProgress>
{
    public void Report(StageProgress value) => Console.Error.WriteLine($"{value.Stage}  {value.Message}" +
        (value.Fraction is { } percent ? $"  {percent:P0}" : ""));
}



