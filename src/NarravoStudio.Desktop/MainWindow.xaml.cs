using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Navigation;
using System.Windows.Threading;
using LibVLCSharp.Shared;

namespace NarravoStudio.Desktop;

public partial class MainWindow : Window
{
    readonly StudioViewModel model = new();
    readonly DispatcherTimer ticker = new() { Interval = TimeSpan.FromMilliseconds(300) };
    LibVLC? vlc;
    LibVLCSharp.Shared.MediaPlayer? player;
    Media? media;
    bool updatingSeek;
    bool savingView;
    bool viewSaved;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = model;
        model.PreviewRequested += LoadMedia;
        model.PreviewReleased += ReleaseMedia;
        ticker.Tick += (_, _) =>
        {
            if (player is not { Length: > 0 } p) return;
            updatingSeek = true;
            Seek.Value = Math.Clamp(p.Position, 0, 1);
            updatingSeek = false;
            model.PlaybackStatus = $"{TimeSpan.FromMilliseconds(Math.Max(0, p.Time)):mm\\:ss} / {TimeSpan.FromMilliseconds(p.Length):mm\\:ss}";
        };
    }

    void OnStudioSizeChanged(object sender, SizeChangedEventArgs e)
    {
        ApplyCompactLayout(e.NewSize.Height);
    }

    internal void ApplyCompactLayout(double availableHeight)
    {
        // Preserve useful preview space on short/high-DPI displays. The storyboard
        // remains available in the project data and reappears as soon as space returns.
        var compact = availableHeight < 440;
        StoryboardGrid.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        StoryboardRow.Height = compact ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
    }

    void OnSettingsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        ApplySettingsHeaderHeight(e.NewSize.Height);
    }

    internal void ApplySettingsHeaderHeight(double availableHeight)
    {
        // Show credential controls at ordinary sizes; preserve room for the JSON
        // editor on short/high-DPI displays while keeping the header scrollable.
        SettingsHeader.MaxHeight = Math.Clamp(availableHeight * .4, 100, 280);
    }

    async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            Core.Initialize();
            vlc = new LibVLC("--no-video-title-show", "--no-stats");
            player = new LibVLCSharp.Shared.MediaPlayer(vlc) { Volume = 80 };
            player.EncounteredError += (_, _) => Dispatcher.InvokeAsync(() => model.PlaybackStatus = "LibVLC could not play this local file.");
            Preview.MediaPlayer = player;
            model.PlaybackStatus = "LibVLC is ready for local playback.";
            ticker.Start();
        }
        catch (Exception ex) when (ex is VLCException or DllNotFoundException or BadImageFormatException or InvalidOperationException)
        {
            model.PlaybackStatus = "LibVLC initialization failed. Rebuild with the Windows x64 VideoLAN runtime.";
        }
        await model.InitializeAsync();
    }

    void LoadMedia(string path)
    {
        if (vlc is null || player is null || !File.Exists(path)) { model.PlaybackStatus = "Local playback is unavailable."; return; }
        try
        {
            ReleaseMedia();
            media = new Media(vlc, path, FromType.FromPath);
            player.Media = media;
            model.PlaybackStatus = $"{Path.GetFileName(path)} loaded. Press Play / Pause.";
        }
        catch (Exception ex) when (ex is VLCException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ReleaseMedia();
            model.PlaybackStatus = "The local voice preview could not be opened. Check the file and LibVLC status.";
        }
    }

    void ReleaseMedia()
    {
        if (player is not null)
        {
            try { player.Stop(); }
            catch (Exception ex) when (ex is VLCException or InvalidOperationException or ObjectDisposedException) { }
            try { player.Media = null; }
            catch (Exception ex) when (ex is VLCException or InvalidOperationException or ObjectDisposedException) { }
        }
        try { media?.Dispose(); }
        catch (Exception ex) when (ex is VLCException or InvalidOperationException or ObjectDisposedException) { }
        media = null;
    }

    void OnPlayPause(object sender, RoutedEventArgs e)
    {
        if (player is null || media is null) return;
        if (player.IsPlaying) player.Pause();
        else player.Play();
    }

    void OnSeek(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!updatingSeek && player is { IsSeekable: true }) player.Position = (float)e.NewValue;
    }

    void OnVolume(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (player is not null) player.Volume = (int)e.NewValue;
    }

    void OnBatchSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        model.SetBatchSelection(ProjectsGrid.SelectedItems.Cast<NarravoStudio.Domain.Project>());

    async void OnSaveKey(object sender, RoutedEventArgs e)
    {
        var key = ApiKey.Password.Trim();
        ApiKey.Clear();
        if (key.Length != 0) await model.SaveKeyAsync(Provider(), key);
    }

    async void OnClearKey(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("Clear the stored credential for this provider profile?", "Clear key", MessageBoxButton.YesNo,
            MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
            await model.SaveKeyAsync(Provider(), null);
    }

    string Provider() => ((ComboBoxItem)KeyProvider.SelectedItem).Content.ToString()!;

    void OnNavigate(object sender, RequestNavigateEventArgs e)
    {
        if (e.Uri.Scheme == "https" && e.Uri.Host == "ai.google.dev")
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true })?.Dispose();
        e.Handled = true;
    }

    async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (model.Busy)
        {
            e.Cancel = true;
            if (MessageBox.Show("Pause active generation and leave the window open until it stops?", "Local work in progress",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes) model.Stop(true);
            return;
        }
        if (!viewSaved)
        {
            e.Cancel = true;
            if (savingView) return;
            savingView = true;
            await model.SaveViewAsync();
            viewSaved = true;
            // Let the first Closing event return before requesting a second close.
            _ = Dispatcher.InvokeAsync(Close, DispatcherPriority.Normal);
            return;
        }
        ticker.Stop();
        ReleaseMedia();
        Preview.MediaPlayer = null;
        player?.Dispose();
        vlc?.Dispose();
        model.Dispose();
    }
}
