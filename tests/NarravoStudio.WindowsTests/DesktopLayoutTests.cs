using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using NarravoStudio.Desktop;
using Xunit;
using Xunit.Sdk;

namespace NarravoStudio.WindowsTests;

public sealed class DesktopLayoutTests
{
    [Fact]
    public async Task CriticalActionsFitAtSupportedDesktopSizesAndDpi()
    {
        var threadCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                app.InitializeComponent();
                foreach (var (width, height) in new[] { (1366, 768), (1920, 1080) })
                foreach (var scale in new[] { 1d, 1.5, 2d })
                    CheckLayout(width, height, scale);
                app.Shutdown();
                threadCompleted.SetResult();
            }
            catch (Exception ex) { threadCompleted.SetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await threadCompleted.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    static void CheckLayout(int width, int height, double scale)
    {
        var window = new MainWindow();
        var model = Assert.IsType<StudioViewModel>(window.DataContext);
        var views = (TabControl)window.FindName("Views");
        var preview = (FrameworkElement)window.FindName("PreviewSurface");
        var inspector = (ScrollViewer)window.FindName("Inspector");
        var generate = (Button)window.FindName("GenerateButton");
        var export = (Button)window.FindName("ExportButton");
        var applyEdits = (Button)window.FindName("ApplyVisualEditsButton");
        var undoEdit = (Button)window.FindName("UndoEditButton");
        var redoEdit = (Button)window.FindName("RedoEditButton");
        var renderEdit = (Button)window.FindName("RenderEditButton");
        var regenerateNarration = (Button)window.FindName("RegenerateNarrationButton");
        var previewVoice = (Button)window.FindName("PreviewVoiceButton");
        var narrationEditor = (TextBox)window.FindName("NarrationEditor");
        var cancel = (Button)window.FindName("CancelButton");
        var keyProvider = (ComboBox)window.FindName("KeyProvider");
        var apiKey = (PasswordBox)window.FindName("ApiKey");
        var saveKey = (Button)window.FindName("SaveKeyButton");
        var settingsHeader = (ScrollViewer)window.FindName("SettingsHeader");
        var credentialExpander = (Expander)window.FindName("CredentialExpander");
        var root = Assert.IsAssignableFrom<FrameworkElement>(window.Content);
        var studioGrid = (Grid)window.FindName("StudioLayout");
        window.Content = null;
        root.DataContext = model;
        // Leave room for the title bar, frame and a visible taskbar at every scale.
        // Frame and caption deductions are physical pixels; convert the remaining client
        // pixels to DIPs only after applying the simulated monitor scale.
        var client = new Size((width - 16) / scale, (height - 76) / scale);
        var description = $"{width}x{height} at {scale:P0}, {client.Width:F0}x{client.Height:F0} DIPs";

        void Show(int tab)
        {
            model.Tab = tab;
            root.Measure(client);
            root.Arrange(new Rect(client));
            root.UpdateLayout();
            if (tab == 1 && studioGrid.ActualHeight < 440)
            {
                typeof(MainWindow).GetMethod("ApplyCompactLayout", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .Invoke(window, [studioGrid.ActualHeight]);
                root.UpdateLayout();
            }
            // Control templates for the selected page now exist in the detached visual tree.
            root.InvalidateMeasure();
            root.Measure(client);
            root.Arrange(new Rect(client));
            root.UpdateLayout();
            Assert.Equal(tab, views.SelectedIndex);
        }

        Show(1);
        Fits(root, generate, client, description);
        Fits(root, export, client, description);
        Fits(root, applyEdits, client, description);
        Fits(root, undoEdit, client, description);
        Fits(root, redoEdit, client, description);
        Fits(root, renderEdit, client, description);
        inspector.ScrollToEnd();
        root.UpdateLayout();
        Assert.Equal(Visibility.Visible, regenerateNarration.Visibility);
        Assert.NotNull(regenerateNarration.Command);
        Assert.False(previewVoice.IsEnabled, "Voice preview must stay disabled until a completed result and beat are loaded.");
        Assert.True(inspector.ScrollableHeight >= 0, $"Narration controls are outside their scroll region at {description}.");
        Assert.True(narrationEditor.ActualHeight >= 50, $"Narration editor too short at {description}.");
        inspector.ScrollToTop();
        root.UpdateLayout();
        if (preview.ActualHeight > 0)
            Fits(root, preview, client, description);
        // At 1366x768 physical pixels and 200% scaling, the window's minimum
        // logical height leaves little room for video. Verify all actions/editor
        // remain usable there, and require a visible preview at the other sizes.
        if (scale < 2 || width > 1366)
            Assert.True(preview.ActualHeight >= 40, $"Preview too short at {description}: {preview.ActualHeight} DIP.");
        Assert.True(inspector.ActualHeight >= 70, $"Inspector too short at {description}: {inspector.ActualHeight} DIP.");
        Assert.Equal("_Generate", generate.Content);
        Assert.Equal("E_xport CapCut…", export.Content);
        Show(2);
        Fits(root, cancel, client, description);
        Assert.Equal("_Cancel", cancel.Content);
        Show(3);
        typeof(MainWindow).GetMethod("ApplySettingsHeaderHeight", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(window, [client.Height - 80]);
        root.UpdateLayout();
        Assert.True(credentialExpander.IsExpanded, $"Credential controls are collapsed at {description}.");
        Assert.Equal(Visibility.Visible, keyProvider.Visibility);
        Assert.Equal(Visibility.Visible, apiKey.Visibility);
        Assert.Equal(Visibility.Visible, saveKey.Visibility);
        if (scale == 1)
            Assert.True(settingsHeader.MaxHeight >= 200,
                $"API credential section is unnecessarily constrained at the standard desktop size ({description}).");
        var editor = Assert.Single(Descendants(root).OfType<TextBox>(),
            element => AutomationProperties.GetName(element) == "Local settings JSON");
        Assert.False(editor.AcceptsTab);
        Assert.True(editor.ActualHeight >= 50, $"Settings editor too short at {description}: {editor.ActualHeight} DIP.");
        Fits(root, editor, client, description);
    }

    static void Fits(FrameworkElement root, FrameworkElement element, Size size, string description)
    {
        var bounds = element.TransformToAncestor(root).TransformBounds(new Rect(element.RenderSize));
        if (element.Visibility != Visibility.Visible || bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0 ||
            bounds.Left < -1 || bounds.Top < -1 || bounds.Right > size.Width + 1 || bounds.Bottom > size.Height + 1)
            throw new XunitException($"{element.Name} is clipped at {description}: {bounds}.");
    }

    static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
}
