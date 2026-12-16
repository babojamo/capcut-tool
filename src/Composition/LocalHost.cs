using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.Versioning;
using Microsoft.Extensions.DependencyInjection;
using NarravoStudio.AI;
using NarravoStudio.Application;
using NarravoStudio.Infrastructure;
using NarravoStudio.MediaEngine;
using Serilog;

namespace NarravoStudio.Host;

[SupportedOSPlatform("windows")]
internal sealed class LocalHost : IDisposable
{
    readonly ServiceProvider services;
    public Studio Studio => services.GetRequiredService<Studio>();
    public IStore Store => services.GetRequiredService<IStore>();
    public ISecretStore Secrets => services.GetRequiredService<ISecretStore>();
    public StudioSettings Settings => services.GetRequiredService<StudioSettings>();
    public string Data { get; }
    public string Root { get; }

    public static string DefaultData => Environment.GetEnvironmentVariable("NARRAVO_DATA") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NarravoStudio");
    public static string DefaultRoot => Environment.GetEnvironmentVariable("NARRAVO_WORKSPACE") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "NarravoStudio");
    public static string SettingsFile(string data) => Artifacts.Under(data, "settings.json");

    public static async Task<StudioSettings> ReadSettingsAsync(string data, CancellationToken ct)
    {
        var file = SettingsFile(data);
        return File.Exists(file) ? await Artifacts.ReadAsync<StudioSettings>(file, ct) : new StudioSettings();
    }

    public LocalHost(string data, string root, StudioSettings settings, IProvider? fixture = null)
    {
        Data = data;
        Root = root;
        var log = Artifacts.Under(data, "logs/studio-.log");
        services = new ServiceCollection()
            .AddSingleton(settings)
            .AddSingleton<IStore>(_ => new Workspace(data, root))
            .AddSingleton<ISecretStore>(_ => new WindowsSecrets(data))
            .AddSingleton<ILogger>(_ => new LoggerConfiguration().WriteTo.File(log, rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 7, fileSizeLimitBytes: 1_000_000, rollOnFileSizeLimit: true, shared: true).CreateLogger())
            .AddSingleton(_ => new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.None,
                ConnectTimeout = TimeSpan.FromSeconds(15), PooledConnectionLifetime = TimeSpan.FromMinutes(10)
            }) { Timeout = Timeout.InfiniteTimeSpan })
            .AddSingleton<GuardedHttp>()
            .AddSingleton<Providers>()
            .AddSingleton<IProvider>(sp => fixture ?? sp.GetRequiredService<Providers>())
            .AddSingleton<ISpeech, WhisperSpeech>()
            .AddSingleton<Processes>()
            .AddSingleton<IMedia, LocalMedia>()
            .AddSingleton<ICapCutOutput, CapCutDrafts>()
            .AddSingleton(sp => new Studio(sp.GetRequiredService<IStore>(), sp.GetRequiredService<IMedia>(),
                sp.GetRequiredService<IProvider>(), settings, sp.GetRequiredService<ICapCutOutput>()))
            .BuildServiceProvider();
    }

    public void Log(string action, string status) => services.GetRequiredService<ILogger>()
        .Information("Activity {Action} finished with {Status}", action, status);

    public void Dispose() => services.Dispose();
}


