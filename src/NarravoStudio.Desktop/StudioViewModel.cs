using System.Diagnostics;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using NarravoStudio.Application;
using NarravoStudio.Domain;
using NarravoStudio.Host;

namespace NarravoStudio.Desktop;

public partial class StudioViewModel : ObservableObject, IDisposable
{
    LocalHost? host;
    CancellationTokenSource? active;
    bool pauseRequested;
    Story? editStory;
    Timeline? editTimeline;
    EditHistory? editHistory;
    Guid? editHistoryJobId;
    readonly string data = LocalHost.DefaultData;
    readonly string root = LocalHost.DefaultRoot;
    Project[] projects = [];
    Project[] batchSelection = [];

    [ObservableProperty] string status = "Opening local workspace…";
    [ObservableProperty] string playbackStatus = "Choose Source or Result to open a local video.";
    [ObservableProperty] string doctorDetails = "";
    [ObservableProperty] string settingsJson = "";
    [ObservableProperty] string search = "";
    [ObservableProperty] Project? selectedProject;
    [ObservableProperty] Job? selectedJob;
    [ObservableProperty] Project[] visibleProjects = [];
    [ObservableProperty] Job[] jobs = [];
    [ObservableProperty] UsageEntry[] usage = [];
    [ObservableProperty] StoryboardRow[] storyboard = [];
    [ObservableProperty] StoryboardRow? selectedStoryboard;
    public ObservableCollection<CaptionEditRow> CaptionEdits { get; } = [];
    [ObservableProperty] string narrationDraft = "";
    [ObservableProperty] string translationLanguage = "Spanish";
    [ObservableProperty] string translationVoiceVibe = "Lively";
    [ObservableProperty] bool canUndoEdit;
    [ObservableProperty] bool canRedoEdit;
    [ObservableProperty] bool canPreviewVoice;
    [ObservableProperty] string usageSummary = "No cloud requests recorded.";
    [ObservableProperty] string cacheSummary = "Cache size is not measured.";
    [ObservableProperty] int tab = 1;
    [ObservableProperty] string profile = "Reel · 9:16";
    [ObservableProperty] int[] durations = [30, 60, 90, 180];
    [ObservableProperty] int duration = 60;
    [ObservableProperty] string style = "Lively";
    [ObservableProperty] string narrationLanguage = "English";
    [ObservableProperty] bool automaticDuration;
    [ObservableProperty] string captionPreset = "Phrase";
    [ObservableProperty] string voice = "";
    [ObservableProperty] bool lowResolution;
    [ObservableProperty] bool openAi;
    [ObservableProperty] string? musicPath;
    [ObservableProperty] string musicRights = "";
    [ObservableProperty] string captionFont = "Arial";
    [ObservableProperty] string captionColor = "#FFFFFF";
    [ObservableProperty] int captionSafeAreaPercent = 10;
    [ObservableProperty] bool highlightWords;
    [ObservableProperty] string channelName = "";
    [ObservableProperty] ChannelProfile? selectedChannelProfile;
    [ObservableProperty] MusicLibraryEntry? selectedMusicEntry;
    [ObservableProperty] bool indeterminate;
    [ObservableProperty] double fraction;
    [ObservableProperty] bool busy;

    public string[] Profiles { get; } = ["Reel · 9:16", "Recap · 16:9"];
    public Project[] TranslationProjects => projects;
    public string[] Styles { get; } = ["Recap", "Documentary", "Lively"];
    public string[] NarrationLanguages { get; } = ["English", "Tagalog"];
    public string[] TranslationLanguages { get; } = NarrationLanguageCatalog.All.Select(language => language.Name).ToArray();
    public string[] VoiceVibes { get; } = ["Natural", "Calm", "Lively", "Energetic", "Documentary"];
    public bool CanTranslateVideo => !Busy && SelectedProject?.Media.HasAudio == true;
    public bool CanImportVideo => !Busy;
    public bool CanInstallSelectedJob => !Busy && (SelectedJob?.Status is JobStatus.Completed or JobStatus.NeedsReview);
    public string TranslationSourceInfo => SelectedProject is { } source
        ? source.Media.HasAudio ? $"{source.Name} · {TimeSpan.FromMilliseconds(source.Media.DurationMs):g}" : "This video has no audio track to translate."
        : "No video selected. Choose a video to get started.";
    string LanguageCode => NarrationLanguage == "Tagalog" ? "tl" : "en";
    public bool ManualDurationEnabled => !AutomaticDuration;
    public string[] CaptionPresets { get; } = ["Phrase", "Minimal", "Off"];
    public string[] CaptionFonts { get; } = CaptionDesign.SupportedFonts;
    public int[] CaptionSafeAreas { get; } = [5, 8, 10, 12, 15, 20];
    public ObservableCollection<ChannelProfile> ChannelPresets { get; } = [];
    public ObservableCollection<MusicLibraryEntry> MusicEntries { get; } = [];
    public string ProjectName => SelectedProject?.Name ?? "No project selected";
    public string ProjectInfo => SelectedProject is { } p
        ? $"{p.Media.Width} × {p.Media.Height} · {TimeSpan.FromMilliseconds(p.Media.DurationMs):g} · {(p.Media.HasAudio ? "Source audio" : "Silent source")}"
        : "Import or select a project to preview the source.";
    public string MusicName => MusicPath is null ? "Music is off" : Path.GetFileName(MusicPath);
    public string CloudSummary => host?.Settings is { } s
        ? $"Analysis: {ModelLabel(s.AnalysisModel)}. Story: {ModelLabel(OpenAi ? s.OpenAiModel : s.StoryModel)}. Gemini TTS: {ModelLabel(s.TtsModel)}. No app-side quota or spending caps; provider account limits and charges apply."
        : "Configure verified models in Settings.";

    public string RequestEstimate => SelectedProject is { } p
        ? $"Allow roughly {Math.Max(1, (p.Media.DurationMs + 119999) / 120000)} analysis batches, one story request, and {(AutomaticDuration ? "an analysis-selected narration length" : $"about {Math.Max(1, (Duration + 14) / 15)} speech requests")}. Shot count, cache hits, and a bounded revision can change usage."
        : "Select footage to estimate request counts.";

    public event Action<string>? PreviewRequested;
    public event Action? PreviewReleased;

    public void SetBatchSelection(IEnumerable<Project> selection) => batchSelection = selection.DistinctBy(p => p.Id).ToArray();

    [RelayCommand]
    Task GenerateBatchAsync() => WorkAsync(async () =>
    {
        var selected = batchSelection.Where(p => projects.Any(current => current.Id == p.Id)).ToArray();
        if (selected.Length == 0) throw new StudioException(Failure.InvalidInput, "Select one or more source projects in the Projects list.");
        if (selected.Length > 12) throw new StudioException(Failure.Busy, "A batch can contain at most 12 sources.");
        if (MusicPath is not null && string.IsNullOrWhiteSpace(MusicRights))
            throw new StudioException(Failure.InvalidInput, "Add local music rights or license notes before using this track.");
        var queued = Jobs.Where(j => j.Status is JobStatus.Queued or JobStatus.Running or JobStatus.Paused)
            .Select(j => (j.ProjectId, Options: Artifacts.Key(j.Options))).ToHashSet();
        var options = new GenerationOptions(Duration, Profile == Profiles[0], Style, Language: LanguageCode, Voice: Voice.Trim(), Captions: CaptionPreset,
            Preview: LowResolution, OpenAi: OpenAi, Music: MusicPath,
            CaptionStyle: new CaptionDesign(CaptionFont, CaptionColor, CaptionSafeAreaPercent, HighlightWords),
            AutomaticDuration: AutomaticDuration);
        var pending = selected.Where(project => !queued.Contains((project.Id, Artifacts.Key(options)))).ToArray();
        if (Jobs.Count(j => j.Status == JobStatus.Queued) + pending.Length > 12)
            throw new StudioException(Failure.Busy, "The selected batch would exceed the 12-job queue limit. Finish or remove queued jobs and try again.");
        if (MessageBox.Show($"Queue sequential generation for {selected.Length} selected sources? Each source's frames, transcript excerpts, and story text may be sent to the configured AI providers after each job starts. Narravo applies no provider quota or spending caps; account limits and charges apply.",
                "Generate batch", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        var added = new List<Guid>();
        var skipped = new List<string>();
        foreach (var project in pending)
        {
            var key = (project.Id, Artifacts.Key(options));
            if (queued.Contains(key)) { skipped.Add(project.Name); continue; }
            var job = await Task.Run(() => Host().Studio.EnqueueAsync(project, options, false, default));
            queued.Add(key);
            added.Add(job.Id);
        }
        await ReloadAsync();
        if (added.Count == 0)
        {
            Status = $"No new batch jobs were created. Matching active jobs already exist: {string.Join(", ", skipped)}.";
            return;
        }
        foreach (var id in added)
        {
            await RunAsync(id);
            var completed = Jobs.FirstOrDefault(j => j.Id == id);
            if (completed?.Status is not JobStatus.Completed) break;
        }
        if (skipped.Count > 0) Status += $" Skipped existing active jobs: {string.Join(", ", skipped)}.";
    });
    public partial class StoryboardRow(string segmentId, int cutIndex, string output, string narration,
        string sceneId, long sourceStartMs, long sourceEndMs, string[] sceneChoices, bool useSmartCrop, double cropX, double cropY) : ObservableObject
    {
        public string SegmentId { get; } = segmentId;
        public int CutIndex { get; } = cutIndex;
        public string Output { get; } = output;
        public string Narration { get; } = narration;
        public string[] SceneChoices { get; } = sceneChoices;
        [ObservableProperty] string sceneId = sceneId;
        [ObservableProperty] long sourceStartMs = sourceStartMs;
        [ObservableProperty] long sourceEndMs = sourceEndMs;
        [ObservableProperty] bool useSmartCrop = useSmartCrop;
        [ObservableProperty] double cropX = cropX;
        [ObservableProperty] double cropY = cropY;
    }

    public partial class CaptionEditRow(string segmentId, string speechId, string output, string originalText, string text) : ObservableObject
    {
        public string SegmentId { get; } = segmentId;
        public string SpeechId { get; } = speechId;
        public string Output { get; } = output;
        public string OriginalText { get; } = originalText;
        [ObservableProperty] string text = text;
    }

    partial void OnProfileChanged(string value)
    {
        Durations = value == Profiles[0] ? [30, 60, 90, 180] : [300, 600];
        Duration = value == Profiles[0] ? 60 : 300;
    }
    partial void OnDurationChanged(int value) => OnPropertyChanged(nameof(RequestEstimate));
    partial void OnAutomaticDurationChanged(bool value)
    {
        OnPropertyChanged(nameof(RequestEstimate));
        OnPropertyChanged(nameof(ManualDurationEnabled));
    }
    partial void OnNarrationLanguageChanged(string value) => OnPropertyChanged(nameof(RequestEstimate));
    partial void OnBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanTranslateVideo));
        OnPropertyChanged(nameof(CanImportVideo));
        OnPropertyChanged(nameof(CanInstallSelectedJob));
    }
    partial void OnMusicPathChanged(string? value) => OnPropertyChanged(nameof(MusicName));
    partial void OnOpenAiChanged(bool value) => OnPropertyChanged(nameof(CloudSummary));
    partial void OnSearchChanged(string value) => FilterProjects();
    partial void OnSelectedStoryboardChanged(StoryboardRow? value)
    {
        NarrationDraft = value?.Narration ?? "";
        UpdateEditControls();
    }
    partial void OnSelectedProjectChanged(Project? value)
    {
        OnPropertyChanged(nameof(ProjectName));
        OnPropertyChanged(nameof(ProjectInfo));
        OnPropertyChanged(nameof(TranslationSourceInfo));
        OnPropertyChanged(nameof(CanTranslateVideo));
        OnPropertyChanged(nameof(RequestEstimate));
        Storyboard = [];
        SelectedJob = value is null ? null : Jobs.FirstOrDefault(j => j.ProjectId == value.Id);
    }
    partial void OnSelectedJobChanged(Job? value)
    {
        if (value?.Id == editHistoryJobId) return;
        editHistoryJobId = null;
        editHistory = null;
        editStory = null;
        editTimeline = null;
        Storyboard = [];
        SelectedStoryboard = null;
        UpdateEditControls();
    }

    public Task InitializeAsync() => WorkAsync(async () =>
    {
        var settings = await Task.Run(() => LocalHost.ReadSettingsAsync(data, default));
        host = new LocalHost(data, root, settings);
        SettingsJson = JsonSerializer.Serialize(settings, Artifacts.Json);
        OnPropertyChanged(nameof(CloudSummary));
        await Task.Run(() => host.Studio.InitializeAsync(default));
        foreach (var preset in await Task.Run(() => ChannelProfiles.ReadAsync(data, default))) ChannelPresets.Add(preset);
        foreach (var entry in await Task.Run(() => MusicLibrary.ReadAsync(data, default))) MusicEntries.Add(entry);
        await ReloadAsync();
        Status = "Workspace ready. Import a video to begin.";
        await RestoreViewAsync();
    });

    sealed record ViewState(int Tab, Guid? ProjectId, Guid? JobId, string Profile, int Duration,
        string Style, string CaptionPreset, bool LowResolution, bool AutomaticDuration = false, string NarrationLanguage = "English");

    string ViewStatePath => Artifacts.Under(data, "desktop-view.json");

    async Task RestoreViewAsync()
    {
        ViewState? saved;
        try
        {
            saved = await Task.Run(async () => File.Exists(ViewStatePath)
                ? await Artifacts.ReadAsync<ViewState>(ViewStatePath, default) : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Status = "Workspace ready. Previous view preferences could not be restored.";
            return;
        }
        if (saved is null) return;
        SelectedProject = projects.FirstOrDefault(project => project.Id == saved.ProjectId) ?? SelectedProject;
        SelectedJob = Jobs.FirstOrDefault(job => job.Id == saved.JobId) ?? SelectedJob;
        if (Profiles.Contains(saved.Profile)) Profile = saved.Profile;
        if (Durations.Contains(saved.Duration)) Duration = saved.Duration;
        if (Styles.Contains(saved.Style)) Style = saved.Style;
        if (CaptionPresets.Contains(saved.CaptionPreset)) CaptionPreset = saved.CaptionPreset;
        AutomaticDuration = saved.AutomaticDuration;
        if (NarrationLanguages.Contains(saved.NarrationLanguage)) NarrationLanguage = saved.NarrationLanguage;
        LowResolution = saved.LowResolution;
        Tab = Math.Clamp(saved.Tab, 0, 3);
    }

    public async Task SaveViewAsync()
    {
        if (host is null) return;
        var saved = new ViewState(Tab, SelectedProject?.Id, SelectedJob?.Id, Profile, Duration, Style, CaptionPreset,
            LowResolution, AutomaticDuration, NarrationLanguage);
        try { await Task.Run(() => Artifacts.WriteAsync(ViewStatePath, saved, default)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or StudioException)
        { Trace.TraceWarning("Narravo could not save view preferences."); }
    }

    [RelayCommand]
    Task ImportAsync() => WorkAsync(async () =>
    {
        var picker = new OpenFileDialog { Title = "Import authorized footage", Filter = "Video files|*.mp4;*.mov;*.mkv;*.webm" };
        if (picker.ShowDialog() != true) return;
        var current = Host();
        Status = "Checking and copying source footage…";
        var project = await Task.Run(() => current.Studio.ImportAsync(picker.FileName, default));
        await ReloadAsync();
        SelectedProject = projects.Single(p => p.Id == project.Id);
        Tab = 1;
        Status = "Video added. Choose a target language and voice vibe, then translate.";
    });

    [RelayCommand]
    void Open()
    {
        if (SelectedProject is null) { Status = "Select a project first."; return; }
        Tab = 1;
    }

    [RelayCommand]
    Task RenameAsync() => WorkAsync(async () =>
    {
        if (SelectedProject is not { } project) return;
        var dialog = new Window { Title = "Rename project", SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = System.Windows.Application.Current.MainWindow, ResizeMode = ResizeMode.NoResize };
        var name = new System.Windows.Controls.TextBox { Text = project.Name, MinWidth = 275, MaxLength = 150 };
        var save = new System.Windows.Controls.Button { Content = "Rename", IsDefault = true, HorizontalAlignment = HorizontalAlignment.Right };
        save.Click += (_, _) => dialog.DialogResult = true;
        var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(name); panel.Children.Add(save);
        dialog.Content = panel;
        name.SelectAll(); name.Focus();
        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(name.Text)) return;
        var store = Host().Store;
        await Task.Run(async () =>
        {
            using var lease = store.Lock();
            await store.SaveAsync(project with { Name = name.Text.Trim(), UpdatedUtc = DateTimeOffset.UtcNow }, default);
        });
        await ReloadAsync();
        Status = "Project renamed.";
    });

    [RelayCommand]
    void OpenFolder()
    {
        if (SelectedProject is not { } project || host is null) return;
        try { Process.Start(new ProcessStartInfo(host.Store.ProjectPath(project.Id)) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or StudioException) { Status = "Windows could not open the project folder."; }
    }

    [RelayCommand]
    Task DeleteAsync() => WorkAsync(async () =>
    {
        if (SelectedProject is not { } project) return;
        if (MessageBox.Show($"Delete the local copy, revisions, and cache for {project.Name}?", "Delete project",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        PreviewReleased?.Invoke();
        var store = Host().Store;
        await Task.Run(() => store.DeleteAsync(project.Id, default));
        SelectedProject = null;
        SelectedJob = null;
        PlaybackStatus = "Project media closed.";
        await ReloadAsync();
        Status = "Project deleted. Usage history is retained.";
    });

    [RelayCommand]
    Task GenerateAsync() => WorkAsync(async () =>
    {
        var project = SelectedProject ?? throw new StudioException(Failure.InvalidInput, "Import or select a project.");
        if (MusicPath is not null && string.IsNullOrWhiteSpace(MusicRights))
            throw new StudioException(Failure.InvalidInput, "Add local music rights or license notes before using this track.");
        var current = Host();
        var options = new GenerationOptions(Duration, Profile == Profiles[0], Style, Language: LanguageCode, Voice: Voice.Trim(),
            Captions: CaptionPreset, Preview: LowResolution, OpenAi: OpenAi, Music: MusicPath,
            CaptionStyle: new CaptionDesign(CaptionFont, CaptionColor, CaptionSafeAreaPercent, HighlightWords),
            AutomaticDuration: AutomaticDuration);
        var queued = await Task.Run(() => current.Studio.EnqueueAsync(project, options, false, default));
        await RunAsync(queued.Id);
    });

    [RelayCommand]
    Task TranslateVideoAsync() => WorkAsync(async () =>
    {
        var project = SelectedProject ?? throw new StudioException(Failure.InvalidInput, "Choose a video in Projects first.");
        if (!project.Media.HasAudio) throw new StudioException(Failure.InvalidInput, "This video has no audio track to translate.");
        if (!TranslationLanguages.Contains(TranslationLanguage, StringComparer.Ordinal))
            throw new StudioException(Failure.InvalidInput, "Choose a target language.");
        if (MessageBox.Show(
                $"Translate the spoken audio in {project.Name} to {TranslationLanguage}? The video and visuals stay on this computer. Narravo transcribes speech locally, sends transcript text to the selected writing provider, and sends translated text to Gemini TTS. Provider charges may apply.",
                "Translate video", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;

        var current = Host();
        Tab = 2;
        Fraction = 0;
        Indeterminate = true;
        using var token = new CancellationTokenSource();
        active = token;
        var progress = new Progress<StageProgress>(value =>
        {
            Status = value.Message;
            Indeterminate = value.Fraction is null;
            if (value.Fraction is { } fraction) Fraction = fraction;
        });
        try
        {
            var job = await Task.Run(() => current.Studio.TranslateVideoAsync(project, TranslationLanguage,
                TranslationVoiceVibe, Voice.Trim(), OpenAi,
                new CaptionDesign(CaptionFont, CaptionColor, CaptionSafeAreaPercent, HighlightWords), progress, token.Token), token.Token);
            current.Log("Source video translation", job.Status.ToString());
            await ReloadAsync();
            SelectedProject = projects.FirstOrDefault(item => item.Id == job.ProjectId);
            SelectedJob = Jobs.FirstOrDefault(item => item.Id == job.Id);
            if (job.Status != JobStatus.Completed)
            {
                Status = $"{job.Status} · {job.Message}";
                return;
            }
            var package = Artifacts.Under(current.Store.ProjectPath(job.ProjectId),
                $"{Studio.Revision(job.Id)}/{ICapCutOutput.Folder}");
            try
            {
                var installed = await Task.Run(() => current.Studio.InstallCapCutAsync(package, token.Token), token.Token);
                Status = $"Translated and installed in CapCut. Open {Path.GetFileName(installed)} from CapCut Home.";
            }
            catch (StudioException ex) when (ex.Code == Failure.Busy)
            {
                Status = "Translation is ready. Save and close CapCut, then choose Open selected in CapCut in Jobs.";
            }
        }
        finally
        {
            active = null;
            Fraction = 1;
            Indeterminate = false;
        }
    });

    [RelayCommand]
    Task InstallSelectedJobAsync() => WorkAsync(async () =>
    {
        if (SelectedJob is not { Status: JobStatus.Completed or JobStatus.NeedsReview } job)
            throw new StudioException(Failure.InvalidInput, "Select a completed translation project in Jobs.");
        if (job.Status == JobStatus.NeedsReview && MessageBox.Show(job.Message + "\n\nOpen this review project in CapCut?",
                "Review project", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        var current = Host();
        var package = Artifacts.Under(current.Store.ProjectPath(job.ProjectId), $"{Studio.Revision(job.Id)}/{ICapCutOutput.Folder}");
        var installed = await Task.Run(() => current.Studio.InstallCapCutAsync(package, default));
        Status = $"Installed {Path.GetFileName(installed)}. Open the project from CapCut Home.";
    });

    [RelayCommand]
    Task ResumeAsync() => WorkAsync(async () =>
    {
        var job = SelectedJob ?? throw new StudioException(Failure.InvalidInput, "Select a job in Queue.");
        await RunAsync(job.Id);
    });

    [RelayCommand] Task AddPortraitVariantAsync() => CreateVariantAsync(true);
    [RelayCommand] Task AddLandscapeVariantAsync() => CreateVariantAsync(false);

    [RelayCommand] Task MoveQueuedUpAsync() => MoveQueuedAsync(-1);
    [RelayCommand] Task MoveQueuedDownAsync() => MoveQueuedAsync(1);

    Task MoveQueuedAsync(int direction) => WorkAsync(async () =>
    {
        var job = SelectedJob ?? throw new StudioException(Failure.InvalidInput, "Select a queued job first.");
        await Task.Run(() => Host().Store.ReorderQueuedJobAsync(job.Id, direction, default));
        await ReloadAsync();
        SelectedJob = Jobs.FirstOrDefault(j => j.Id == job.Id);
        Status = "Queued job order saved.";
    });

    [RelayCommand]
    Task SaveChannelPresetAsync() => WorkAsync(async () =>
    {
        if (MusicPath is not null && string.IsNullOrWhiteSpace(MusicRights))
            throw new StudioException(Failure.InvalidInput, "Add local music rights or license notes before saving this preset.");
        var name = ChannelName.Trim();
        var saved = await Task.Run(() => ChannelProfiles.SaveAsync(data,
            new ChannelProfile(name, Profile == Profiles[0], Duration, Style, Voice.Trim(), CaptionPreset, MusicPath,
                MusicRights.Trim(), new CaptionDesign(CaptionFont, CaptionColor, CaptionSafeAreaPercent, HighlightWords),
                AutomaticDuration, LanguageCode), default));
        ChannelPresets.Clear();
        foreach (var preset in saved) ChannelPresets.Add(preset);
        SelectedChannelProfile = ChannelPresets.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        Status = "Channel preset saved locally. No credentials are included.";
    });

    [RelayCommand]
    Task SaveProjectPreferencesAsync() => WorkAsync(async () =>
    {
        var project = SelectedProject ?? throw new StudioException(Failure.InvalidInput, "Select a project before saving its rendering preferences.");
        if (MusicPath is not null && string.IsNullOrWhiteSpace(MusicRights))
            throw new StudioException(Failure.InvalidInput, "Add local music rights or license notes before saving the project preference.");
        var value = new ProjectPreferences(Profile == Profiles[0], Duration, Style, Voice.Trim(), CaptionPreset, MusicPath,
            MusicRights.Trim(), new CaptionDesign(CaptionFont, CaptionColor, CaptionSafeAreaPercent, HighlightWords),
            AutomaticDuration, LanguageCode);
        await Task.Run(() => ProjectPreferenceStore.SaveAsync(Host().Store.ProjectPath(project.Id), value, default));
        Status = $"Rendering preferences saved locally for {project.Name}.";
    });

    [RelayCommand]
    Task ApplyProjectPreferencesAsync() => WorkAsync(async () =>
    {
        var project = SelectedProject ?? throw new StudioException(Failure.InvalidInput, "Select a project first.");
        var value = await Task.Run(() => ProjectPreferenceStore.ReadAsync(Host().Store.ProjectPath(project.Id), default))
            ?? throw new StudioException(Failure.InvalidInput, "This project has no saved rendering preferences yet.");
        Profile = value.Portrait ? Profiles[0] : Profiles[1];
        Duration = value.DurationSeconds;
        AutomaticDuration = value.AutomaticDuration;
        NarrationLanguage = value.Language == "tl" ? "Tagalog" : "English";
        Style = value.Style;
        Voice = value.Voice;
        CaptionPreset = value.CaptionPreset;
        MusicPath = value.MusicPath;
        MusicRights = value.MusicRights;
        CaptionFont = value.CaptionStyle.FontName;
        CaptionColor = value.CaptionStyle.TextColor;
        CaptionSafeAreaPercent = value.CaptionStyle.SafeAreaPercent;
        HighlightWords = value.CaptionStyle.HighlightWords;
        Status = $"Applied rendering preferences saved for {project.Name}. Review the selected source and music rights.";
    });

    [RelayCommand]
    void ApplyChannelPreset()
    {
        if (SelectedChannelProfile is not { } preset) return;
        ChannelName = preset.Name;
        Profile = preset.Portrait ? Profiles[0] : Profiles[1];
        Duration = preset.DurationSeconds;
        AutomaticDuration = preset.AutomaticDuration;
        NarrationLanguage = preset.Language == "tl" ? "Tagalog" : "English";
        Style = preset.Style;
        Voice = preset.Voice;
        CaptionPreset = preset.CaptionPreset;
        MusicPath = preset.MusicPath;
        MusicRights = preset.MusicRights;
        CaptionFont = preset.CaptionStyle?.FontName ?? "Arial";
        CaptionColor = preset.CaptionStyle?.TextColor ?? "#FFFFFF";
        CaptionSafeAreaPercent = preset.CaptionStyle?.SafeAreaPercent ?? 10;
        HighlightWords = preset.CaptionStyle?.HighlightWords ?? false;
        Status = $"Applied local channel preset: {preset.Name}. Review its music path and rights notes before generating.";
    }

    [RelayCommand]
    Task DeleteChannelPresetAsync() => WorkAsync(async () =>
    {
        var preset = SelectedChannelProfile ?? throw new StudioException(Failure.InvalidInput, "Select a saved channel preset.");
        var saved = await Task.Run(() => ChannelProfiles.DeleteAsync(data, preset.Name, default));
        ChannelPresets.Clear();
        foreach (var item in saved) ChannelPresets.Add(item);
        SelectedChannelProfile = null;
        Status = "Local channel preset deleted. Project data was not changed.";
    });

    Task CreateVariantAsync(bool portrait) => WorkAsync(async () =>
    {
        var sourceJob = SelectedJob ?? throw new StudioException(Failure.InvalidInput, "Select a job to create another format.");
        var project = projects.SingleOrDefault(p => p.Id == sourceJob.ProjectId)
            ?? throw new StudioException(Failure.InvalidInput, "The source project is no longer available.");
        var seconds = portrait ? 60 : 300;
        if (project.Media.DurationMs < seconds * 1000L - Math.Max(1000, seconds * 20L))
            throw new StudioException(Failure.InsufficientEvidence, $"This source is too short for the {seconds}-second {(portrait ? "portrait" : "landscape")} variant.");
        var options = sourceJob.Options with { Portrait = portrait, Seconds = seconds, Preview = false };
        options.Validate(false);
        if (options.Music is { } music && !Path.IsPathRooted(music))
            options = options with { Music = Artifacts.Under(Host().Store.ProjectPath(project.Id),
                $"{Studio.Revision(sourceJob.Id)}/{music}") };
        var queued = await Task.Run(() => Host().Studio.EnqueueAsync(project, options, sourceJob.Fixture, default));
        await ReloadAsync();
        SelectedJob = Jobs.Single(j => j.Id == queued.Id);
        Tab = 2;
        Status = $"Queued a {(portrait ? "9:16 portrait" : "16:9 landscape")} variant. Existing source evidence and compatible analysis checkpoints will be reused.";
    });

    async Task RunAsync(Guid id)
    {
        var current = Host();
        Tab = 2;
        Fraction = 0;
        Indeterminate = true;
        pauseRequested = false;
        using var token = new CancellationTokenSource();
        active = token;
        var progress = new Progress<StageProgress>(value =>
        {
            Status = $"{value.Stage} · {value.Message}";
            Indeterminate = value.Fraction is null;
            if (value.Fraction is { } f) Fraction = f;
        });
        try
        {
            await ReloadAsync();
            SelectedJob = Jobs.FirstOrDefault(j => j.Id == id);
            var outcome = await Task.Run(() => current.Studio.RunAsync(id, false, progress, token.Token, () => pauseRequested));
            current.Log("Generation", outcome.Status.ToString());
            await ReloadAsync();
            SelectedJob = Jobs.FirstOrDefault(j => j.Id == id);
            Status = $"{outcome.Status} · {outcome.Message}";
        }
        finally
        {
            active = null;
            Indeterminate = false;
        }
    }

    [RelayCommand] void Pause() => Stop(true);
    [RelayCommand] void Cancel() => Stop(false);

    public void Stop(bool pause)
    {
        if (active is null) return;
        pauseRequested = pause;
        Status = pause ? "Pausing at a safe checkpoint…" : "Cancelling and preserving completed checkpoints…";
        if (!pause) active.Cancel();
    }

    [RelayCommand]
    void Source()
    {
        if (host is null || SelectedProject is not { } project) return;
        PreviewRequested?.Invoke(Artifacts.Under(host.Store.ProjectPath(project.Id), project.SourceFile));
    }

    [RelayCommand]
    Task ResultAsync() => WorkAsync(async () =>
    {
        var job = SelectedJob ?? throw new StudioException(Failure.InvalidInput, "Select a result in Queue.");
        var directory = Artifacts.Under(Host().Store.ProjectPath(job.ProjectId), Studio.Revision(job.Id));
        var draft = Artifacts.Under(directory, ICapCutOutput.Folder + "/draft_content.json");
        if (!File.Exists(draft) || !File.Exists(Path.Combine(directory, "qc.json")))
            throw new StudioException(Failure.InvalidInput, "This job has no validated result to open.");
        var timeline = await Task.Run(() => Artifacts.ReadAsync<Timeline>(Path.Combine(directory, "timeline.json"), default));
        var story = await Task.Run(() => Artifacts.ReadAsync<Story>(Path.Combine(directory, "script.json"), default));
        SelectedProject = projects.FirstOrDefault(p => p.Id == job.ProjectId);
        SelectedJob = job;
        editHistory = await RevisionHistory.OpenAsync(Host().Store.ProjectPath(job.ProjectId), job.ProjectId, job.Id, story, timeline, default);
        editHistoryJobId = job.Id;
        LoadEditSnapshot(editHistory.Current);
        await LoadCaptionEditsAsync(job, editHistory.Current);
        UpdateEditControls();
        Tab = 1;
        Source();
        Status = "Storyboard loaded. Use Install in CapCut to preview the editable timeline.";
    });

    void LoadEditSnapshot(EditRevision revision)
    {
        editStory = revision.Story;
        editTimeline = revision.Timeline;
        var sceneChoices = editTimeline.Segments.SelectMany(s => s.Clips).Select(c => c.SceneId)
            .Concat(editStory?.Segments.SelectMany(s => s.CandidateClips).Select(c => c.SceneId) ?? [])
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        Storyboard = editTimeline.Segments.SelectMany((beat, i) => beat.Clips.Select((cut, ci) =>
            new StoryboardRow(beat.SegmentId, ci, Stamp(cut.OutputStartFrame * 1000 / 30), revision.Story.Segments[i].Narration,
                cut.SceneId, cut.SourceStartMs, cut.SourceEndMs, sceneChoices, cut.CropMode == "smart", cut.CropX, cut.CropY))).ToArray();
        SelectedStoryboard = Storyboard.FirstOrDefault();
    }

    async Task LoadCaptionEditsAsync(Job job, EditRevision revision)
    {
        CaptionEdits.Clear();
        var projectRoot = Host().Store.ProjectPath(job.ProjectId);
        var cache = Artifacts.Under(projectRoot, job.Fixture ? "fixture/narration" : "narration");
        var overrides = (revision.CaptionOverrides ?? []).ToDictionary(o => (o.SegmentId, o.SpeechId), o => o.Text);
        foreach (var segment in revision.Timeline.Segments)
        {
            var voice = await Artifacts.TryReadCachedAsync<VoiceAsset>(cache, segment.AudioAssetId, default);
            if (voice is null) continue;
            foreach (var cue in voice.Alignment)
            {
                var original = cue.Text;
                var text = overrides.GetValueOrDefault((segment.SegmentId, cue.Id), original);
                var outputMs = segment.AudioStartSample / 48 + cue.StartMs;
                CaptionEdits.Add(new CaptionEditRow(segment.SegmentId, cue.Id, Stamp(outputMs), original, text));
            }
        }
    }

    void UpdateEditControls()
    {
        OnPropertyChanged(nameof(CanInstallSelectedJob));
        CanUndoEdit = editHistory?.CanUndo == true;
        CanRedoEdit = editHistory?.CanRedo == true;
        CanPreviewVoice = SelectedJob is { Status: JobStatus.Completed } job && editHistory is not null &&
            editHistoryJobId == job.Id && SelectedStoryboard is not null;
    }

    [RelayCommand]
    Task ExportAsync() => WorkAsync(async () =>
    {
        var job = SelectedJob ?? throw new StudioException(Failure.InvalidInput, "Select a result in Queue.");
        var review = job.Status == JobStatus.NeedsReview && MessageBox.Show(job.Message + "\n\nExport this review output?",
            "Review output", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
        if (job.Status != JobStatus.Completed && !review) return;
        var folder = new OpenFolderDialog { Title = "Choose a destination for the CapCut project folder" };
        if (folder.ShowDialog() != true) return;
        var current = Host();
        var destination = Artifacts.Under(folder.FolderName, $"Narravo-{job.Id.ToString("N")[..12]}");
        await Task.Run(() => current.Studio.ExportAsync(job, destination, review, default));
        try
        {
            var installed = await Task.Run(() => current.Studio.InstallCapCutAsync(destination, default));
            Status = $"Exported and installed the editable project with its media. Open {Path.GetFileName(installed)} from CapCut Home.";
        }
        catch (StudioException ex) when (ex.Code == Failure.Busy)
        {
            Status = $"Exported the project and all source files to {destination}. Save and close CapCut, then choose Install exported project from Jobs.";
        }
    });

    [RelayCommand]
    Task InstallCapCutAsync() => WorkAsync(async () =>
    {
        var folder = new OpenFolderDialog { Title = "Select the exported CapCut project to install" };
        if (folder.ShowDialog() != true) return;
        var current = Host();
        var installed = await Task.Run(() => current.Studio.InstallCapCutAsync(folder.FolderName, default));
        Status = $"Installed {Path.GetFileName(installed)}. Open the project from CapCut Home.";
    });

    [RelayCommand]
    Task RelinkCapCutAsync() => WorkAsync(async () =>
    {
        var folder = new OpenFolderDialog { Title = "Select the CapCut project folder at its new location" };
        if (folder.ShowDialog() != true) return;
        var current = Host();
        await Task.Run(() => current.Studio.RelinkCapCutAsync(folder.FolderName, default));
        Status = "Relinked the project to the media in its current folder.";
    });

    [RelayCommand]
    Task ApplyVisualEditsAsync() => WorkAsync(async () =>
    {
        if (SelectedJob is not { Status: JobStatus.Completed } job || editHistory is null || editHistoryJobId != job.Id || editStory is null || editTimeline is null)
            throw new StudioException(Failure.InvalidInput, "Open a completed result before editing its storyboard.");
        var revised = editTimeline;
        foreach (var row in Storyboard)
        {
            var current = revised.Segments.Single(s => s.SegmentId == row.SegmentId).Clips[row.CutIndex];
            var originalCut = current;
            revised = current.SceneId == row.SceneId
                ? Editing.Trim(revised, row.SegmentId, row.CutIndex, row.SourceStartMs, row.SourceEndMs)
                : Editing.Replace(revised, row.SegmentId, row.CutIndex,
                    new CandidateClip(row.SceneId, row.SourceStartMs, row.SourceEndMs));
            if (!row.UseSmartCrop) revised = Editing.SetCropFit(revised, row.SegmentId, row.CutIndex);
            else if (originalCut.CropMode != "smart" || row.CropX != originalCut.CropX || row.CropY != originalCut.CropY)
                revised = Editing.SetManualCropAnchor(revised, row.SegmentId, row.CutIndex, row.CropX, row.CropY);
        }
        editHistory = await RevisionHistory.CommitAsync(Host().Store.ProjectPath(job.ProjectId), editHistory,
            editStory, revised, "Trim or replace source clips", default, editHistory.Current.CaptionOverrides);
        editTimeline = revised;
        UpdateEditControls();
        Status = "Visual edit saved. Render it to create a new result; the original remains intact.";
    });

    [RelayCommand]
    Task ShortenSelectedClipAsync() => WorkAsync(async () =>
    {
        if (SelectedJob is not { Status: JobStatus.Completed } job || editHistory is null || editHistoryJobId != job.Id ||
            editStory is null || editTimeline is null || SelectedStoryboard is not { } row)
            throw new StudioException(Failure.InvalidInput, "Open a completed render and select a storyboard clip first.");
        var currentCut = editTimeline.Segments.Single(s => s.SegmentId == row.SegmentId).Clips[row.CutIndex];
        var firstFrames = (int)Math.Round((row.SourceEndMs - row.SourceStartMs) * 30d / 1000, MidpointRounding.AwayFromZero);
        var continuationMs = ((currentCut.OutputFrameCount - firstFrames) * 1000L + 29) / 30;
        var used = editTimeline.Segments.SelectMany((beat, beatIndex) => beat.Clips
            .Select((cut, clipIndex) => (cut, beatIndex, clipIndex)))
            .Where(item => item.beatIndex != Array.FindIndex(editTimeline.Segments, s => s.SegmentId == row.SegmentId) || item.clipIndex != row.CutIndex)
            .Select(item => item.cut).ToArray();
        var candidates = editStory.Segments.Single(s => s.SegmentId == row.SegmentId).CandidateClips
            .Where(c => c.SceneId != row.SceneId && c.EndMs - c.StartMs >= continuationMs)
            .Where(c => !used.Any(cut => c.StartMs < cut.SourceEndMs && c.StartMs + continuationMs > cut.SourceStartMs))
            .OrderBy(c => c.StartMs).ToArray();
        if (candidates.Length == 0)
            throw new StudioException(Failure.InsufficientEvidence, "This beat has no distinct analyzed shot to fill the shortened time.");
        var revised = Editing.SplitCut(editTimeline, row.SegmentId, row.CutIndex, row.SceneId,
            row.SourceStartMs, row.SourceEndMs, candidates[0]);
        editHistory = await RevisionHistory.CommitAsync(Host().Store.ProjectPath(job.ProjectId), editHistory,
            editHistory.Current.Story, revised, "Shorten source shot and add continuation", default, editHistory.Current.CaptionOverrides);
        LoadEditSnapshot(editHistory.Current);
        await LoadCaptionEditsAsync(job, editHistory.Current);
        UpdateEditControls();
        Status = $"Shortened the selected shot and filled the remaining beat with {candidates[0].SceneId}. Review its scene choice, then render the revision.";
    });

    [RelayCommand]
    Task SaveCaptionEditsAsync() => WorkAsync(async () =>
    {
        if (SelectedJob is not { Status: JobStatus.Completed } job || editHistory is null || editHistoryJobId != job.Id)
            throw new StudioException(Failure.InvalidInput, "Open a completed result before editing captions.");
        if (CaptionEdits.Any(row => string.IsNullOrWhiteSpace(row.Text) || row.Text.Length > 500 || row.Text.Contains('{') || row.Text.Contains('}')))
            throw new StudioException(Failure.InvalidInput, "Caption text must be 1–500 characters and cannot contain ASS override braces.");
        var overrides = CaptionEdits.Where(row => !string.Equals(row.Text.Trim(), row.OriginalText.Trim(), StringComparison.Ordinal))
            .Select(row => new CaptionTextOverride(row.SegmentId, row.SpeechId, row.Text.Trim())).ToArray();
        editHistory = await RevisionHistory.CommitAsync(Host().Store.ProjectPath(job.ProjectId), editHistory,
            editHistory.Current.Story, editHistory.Current.Timeline, "Edit subtitle phrases", default, overrides);
        UpdateEditControls();
        Status = "Subtitle edits saved locally. Build a revision to update the CapCut captions.";
    });

    [RelayCommand]
    Task PreviewSelectedVoiceAsync() => WorkAsync(() =>
    {
        if (SelectedJob is not { } job || editHistory is null || SelectedStoryboard is not { } row || editHistoryJobId != job.Id)
            throw new StudioException(Failure.InvalidInput, "Open a completed result and select a storyboard beat first.");
        var beat = editHistory.Current.Timeline.Segments.FirstOrDefault(s => s.SegmentId == row.SegmentId)
            ?? throw new StudioException(Failure.InvalidInput, "The selected beat has no saved narration asset.");
        var cache = Artifacts.Under(Host().Store.ProjectPath(job.ProjectId), job.Fixture ? "fixture/narration" : "narration");
        var audio = Artifacts.Under(Artifacts.Under(cache, beat.AudioAssetId), "voice.wav");
        if (!File.Exists(audio)) throw new StudioException(Failure.InvalidInput, "The local narration preview file is unavailable.");
        PreviewRequested?.Invoke(audio);
        Status = "Playing the selected cached Gemini narration segment locally.";
        return Task.CompletedTask;
    });

    [RelayCommand]
    Task UndoEditAsync() => WorkAsync(async () =>
    {
        if (SelectedJob is not { } job || editHistory is null || editHistoryJobId != job.Id) return;
        editHistory = await RevisionHistory.UndoAsync(Host().Store.ProjectPath(job.ProjectId), editHistory, default);
        LoadEditSnapshot(editHistory.Current);
        await LoadCaptionEditsAsync(job, editHistory.Current);
        UpdateEditControls();
        Status = "Earlier saved revision restored.";
    });

    [RelayCommand]
    Task RedoEditAsync() => WorkAsync(async () =>
    {
        if (SelectedJob is not { } job || editHistory is null || editHistoryJobId != job.Id) return;
        editHistory = await RevisionHistory.RedoAsync(Host().Store.ProjectPath(job.ProjectId), editHistory, default);
        LoadEditSnapshot(editHistory.Current);
        await LoadCaptionEditsAsync(job, editHistory.Current);
        UpdateEditControls();
        Status = "Later saved revision restored.";
    });

    [RelayCommand]
    Task RegenerateNarrationAsync() => WorkAsync(async () =>
    {
        if (SelectedJob is not { Status: JobStatus.Completed } job || editHistory is null || editHistoryJobId != job.Id || SelectedStoryboard is null)
            throw new StudioException(Failure.InvalidInput, "Open a completed result and select a storyboard segment.");
        var selectedSegmentId = SelectedStoryboard.SegmentId;
        var current = editHistory.Current;
        var edited = await Task.Run(() => Host().Studio.RegenerateNarrationEditAsync(job, current.Story,
            current.Timeline, SelectedStoryboard.SegmentId, NarrationDraft, default));
        editHistory = await RevisionHistory.CommitAsync(Host().Store.ProjectPath(job.ProjectId), editHistory,
            edited.Story, edited.Timeline, "Regenerate one narration segment", default,
            (current.CaptionOverrides ?? []).Where(o => o.SegmentId != selectedSegmentId).ToArray());
        LoadEditSnapshot(editHistory.Current);
        await LoadCaptionEditsAsync(job, editHistory.Current);
        SelectedStoryboard = Storyboard.FirstOrDefault(row => row.SegmentId == selectedSegmentId);
        UpdateEditControls();
        Status = "Changed Gemini TTS segment cached. Unchanged speech assets were reused; render the revision to measure captions and final timing.";
    });

    [RelayCommand]
    Task RenderEditAsync() => WorkAsync(async () =>
    {
        if (SelectedJob is not { } job || editHistory is null || editHistoryJobId != job.Id)
            throw new StudioException(Failure.InvalidInput, "Open a completed result before building a revision.");
        var current = Host();
        var rendered = await Task.Run(() => current.Studio.RenderVisualEditAsync(job, editHistory.Current.Story,
            editHistory.Current.Timeline, null, default, editHistory.Current.CaptionOverrides));
        current.Log("Visual edit", rendered.Status.ToString());
        await ReloadAsync();
        SelectedJob = Jobs.Single(j => j.Id == rendered.Id);
        Status = rendered.Message ?? "Visual revision built.";
    });

    [RelayCommand]
    Task AddMusicToLibraryAsync() => WorkAsync(async () =>
    {
        var picker = new OpenFileDialog { Filter = "Music files|*.wav;*.mp3;*.m4a;*.flac;*.ogg" };
        if (picker.ShowDialog() != true) return;
        if (string.IsNullOrWhiteSpace(MusicRights))
            throw new StudioException(Failure.InvalidInput, "Enter the track's rights or license notes before adding it to the library.");
        var entries = await Task.Run(() => MusicLibrary.AddAsync(data, picker.FileName, MusicRights, default));
        MusicEntries.Clear();
        foreach (var entry in entries) MusicEntries.Add(entry);
        SelectedMusicEntry = entries.FirstOrDefault(entry => string.Equals(entry.Path, picker.FileName, StringComparison.OrdinalIgnoreCase));
        Status = "Authorized local music reference added to the library. The file remains in its current folder.";
    });

    [RelayCommand]
    void ApplyMusicEntry()
    {
        if (SelectedMusicEntry is not { } entry) return;
        if (!File.Exists(entry.Path)) throw new StudioException(Failure.InvalidInput, "That library file is missing; remove it or restore the file path.");
        MusicPath = entry.Path;
        MusicRights = entry.Rights;
        Status = "Local music track selected. Its rights notes will be stored with this project profile.";
    }

    [RelayCommand]
    Task RemoveMusicEntryAsync() => WorkAsync(async () =>
    {
        if (SelectedMusicEntry is not { } entry) return;
        var entries = await Task.Run(() => MusicLibrary.DeleteAsync(data, entry.Id, default));
        MusicEntries.Clear();
        foreach (var item in entries) MusicEntries.Add(item);
        SelectedMusicEntry = null;
        Status = "Removed the track reference from the local library. The audio file was left untouched.";
    });

    [RelayCommand] void RemoveMusic() => MusicPath = null;
    [RelayCommand] void Ffmpeg() => PickTool("FFmpeg|ffmpeg.exe", s => Config() with { Ffmpeg = s });
    [RelayCommand] void Ffprobe() => PickTool("FFprobe|ffprobe.exe", s => Config() with { Ffprobe = s });
    [RelayCommand]
    void CapCutCli()
    {
        var picker = new OpenFolderDialog { Title = "Select the extracted capcut-cli Windows portable folder" };
        if (picker.ShowDialog() == true)
            SettingsJson = JsonSerializer.Serialize(Config() with { CapCutCli = picker.FolderName }, Artifacts.Json);
    }
    [RelayCommand] void Model() => PickTool("Whisper model|*.bin", s => Config() with { WhisperModel = s });
    [RelayCommand] Task RefreshAsync() => WorkAsync(ReloadAsync);

    [RelayCommand]
    Task ExportUsageCsvAsync() => WorkAsync(async () =>
    {
        var picker = new SaveFileDialog { Title = "Export local usage journal", Filter = "CSV file|*.csv", FileName = "narravo-usage.csv", AddExtension = true };
        if (picker.ShowDialog() != true) return;
        await File.WriteAllTextAsync(picker.FileName, UsageReports.ToCsv(Usage), new UTF8Encoding(false));
        Status = "Usage journal exported as CSV.";
    });

    [RelayCommand]
    Task PruneCacheAsync() => WorkAsync(async () =>
    {
        var current = Host();
        var cutoff = DateTimeOffset.UtcNow.AddDays(-60);
        var inventory = await Task.Run(() =>
        {
            using var lease = current.Store.Lock();
            return CacheManagement.Inspect(current.Store.Root, cutoff);
        });
        if (inventory.PrunableDirectories == 0)
        {
            Status = "No analysis or script cache older than 60 days is available to prune.";
            return;
        }
        var mib = inventory.PrunableBytes / (1024d * 1024d);
        if (MessageBox.Show($"Delete {inventory.PrunableDirectories} analysis/script cache folders older than 60 days ({mib:F1} MiB)? " +
            "Sources, CapCut projects, evidence, and Gemini TTS audio are preserved. Future generations may need new provider requests.",
            "Prune stale caches", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        var removed = await Task.Run(() =>
        {
            using var lease = current.Store.Lock();
            return CacheManagement.PruneStaleAnalysisAndScripts(current.Store.Root, cutoff);
        });
        Status = $"Pruned {removed / (1024d * 1024d):F1} MiB of stale analysis/script cache.";
        await ReloadAsync();
    });

    [RelayCommand]
    Task SaveSettingsAsync() => WorkAsync(async () =>
    {
        var settings = Config();
        await Task.Run(() => Artifacts.WriteAsync(LocalHost.SettingsFile(data), settings, default));
        var old = host;
        host = new LocalHost(data, root, settings);
        old?.Dispose();
        OnPropertyChanged(nameof(CloudSummary));
        await Task.Run(() => host.Studio.InitializeAsync(default));
        await ReloadAsync();
        Status = "Settings saved. Verify availability and quota in the provider dashboard.";
    });

    [RelayCommand]
    Task DoctorAsync() => WorkAsync(async () =>
    {
        var current = Host();
        var result = await Task.Run(() => current.Studio.DoctorAsync(default));
        DoctorDetails = $"{result.Ffmpeg}\n{result.Ffprobe}\nCPU encode {(result.Cpu ? "passed" : "failed")} · " +
            $"NVENC {(result.Gpu ? "passed" : "unavailable or disabled")} · Whisper model {(result.WhisperReady ? "found" : "missing")}\n" +
            string.Join(" ", result.Warnings);
        Status = "Local media diagnostics finished.";
    });

    public Task SaveKeyAsync(string provider, string? key) => WorkAsync(async () =>
    {
        var current = Host();
        var profileId = provider == "Gemini" ? current.Settings.GeminiProfile : current.Settings.OpenAiProfile;
        if (string.IsNullOrWhiteSpace(profileId))
            throw new StudioException(Failure.InvalidInput, "Save the provider billing profile in settings first.");
        await Task.Run(() => current.Secrets.SaveAsync(provider, profileId, key, default));
        Status = key is null ? "Credential cleared." : "Credential saved for this Windows user.";
    });

    void PickTool(string filter, Func<string, StudioSettings> update)
    {
        try
        {
            var picker = new OpenFileDialog { Filter = filter };
            if (picker.ShowDialog() == true) SettingsJson = JsonSerializer.Serialize(update(picker.FileName), Artifacts.Json);
        }
        catch (JsonException) { Status = "Correct the settings JSON before changing tool paths."; }
    }

    async Task ReloadAsync()
    {
        var current = Host();
        var projectId = SelectedProject?.Id;
        var jobId = SelectedJob?.Id;
        var state = await Task.Run(async () => (await current.Store.ProjectsAsync(default), await current.Store.JobsAsync(default),
            await current.Store.UsageAsync(default)));
        projects = state.Item1;
        OnPropertyChanged(nameof(TranslationProjects));
        Jobs = state.Item2;
        Usage = state.Item3;
        FilterProjects();
        SelectedProject = projects.FirstOrDefault(p => p.Id == projectId) ?? projects.FirstOrDefault();
        SelectedJob = Jobs.FirstOrDefault(j => j.Id == jobId) ?? Jobs.FirstOrDefault(j => j.ProjectId == SelectedProject?.Id);
        var known = Usage.Sum(u => u.Actual ?? 0);
        var unknown = Usage.Where(u => u.Outcome is "unknown" or "reserved").Sum(u => u.Reserved);
        UsageSummary = $"{Usage.Length} recorded attempts · Estimated known API spend {known:F4} USD · Unresolved reservations {unknown:F4} USD. " +
            "Check the provider dashboard for account totals.";
        var cache = await Task.Run(() =>
        {
            using var lease = current.Store.Lock();
            return CacheManagement.Inspect(current.Store.Root, DateTimeOffset.UtcNow.AddDays(-60));
        });
        CacheSummary = $"{cache.Bytes / (1024d * 1024d):F1} MiB across {cache.Files} cache files · " +
            $"{cache.PrunableBytes / (1024d * 1024d):F1} MiB in {cache.PrunableDirectories} analysis/script folders older than 60 days.";
    }

    void FilterProjects() => VisibleProjects = projects.Where(p => p.Name.Contains(Search, StringComparison.OrdinalIgnoreCase) ||
        p.FileName.Contains(Search, StringComparison.OrdinalIgnoreCase)).ToArray();

    async Task WorkAsync(Func<Task> work)
    {
        if (Busy) return;
        Busy = true;
        try { await work(); }
        catch (StudioException ex) { Status = $"{ex.Code} · {ex.Message}"; }
        catch (JsonException) { Status = "The settings or local artifact could not be parsed. Check the JSON fields."; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or
            Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or FormatException)
        { Status = "The local operation failed. Check workspace access, file permissions, and settings."; }
        finally { Busy = false; }
    }

    StudioSettings Config() => JsonSerializer.Deserialize<StudioSettings>(SettingsJson, Artifacts.Json) ?? throw new JsonException();
    LocalHost Host() => host ?? throw new StudioException(Failure.InvalidInput, "The workspace is not open.");
    static string ModelLabel(string model) => string.IsNullOrWhiteSpace(model) ? "setup required" : model;
    static string Stamp(long ms) => TimeSpan.FromMilliseconds(ms).ToString(@"mm\:ss\.fff", CultureInfo.InvariantCulture);
    public void Dispose() => host?.Dispose();
}
