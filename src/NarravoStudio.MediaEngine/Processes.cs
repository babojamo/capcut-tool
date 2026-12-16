using System.Diagnostics;
using System.Text;
using NarravoStudio.Application;
using NarravoStudio.Domain;

namespace NarravoStudio.MediaEngine;

public sealed class Processes
{
    public record Result(int Exit, string Output, string Error);

    public async Task<Result> RunAsync(string program, IEnumerable<string> arguments, string directory,
        TimeSpan timeout, CancellationToken ct, Action<string, bool>? receive = null, string? toolDirectory = null)
    {
        ct.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(program)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = true, CreateNoWindow = true, WorkingDirectory = directory,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment.Clear();
        foreach (var name in new[] { "SystemRoot", "WINDIR", "TEMP", "TMP", "LOCALAPPDATA", "USERPROFILE" })
            if (Environment.GetEnvironmentVariable(name) is { } value) start.Environment[name] = value;
        if (toolDirectory is not null) start.Environment["PATH"] = toolDirectory;
        Process process;
        try { process = Process.Start(start) ?? throw new InvalidOperationException(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new StudioException(Failure.DependencyMissing, "Could not start the configured media executable.");
        }
        using (process)
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            process.StandardInput.Close();
            deadline.CancelAfter(timeout);
            var stdout = DrainAsync(process.StandardOutput, false, receive);
            var stderr = DrainAsync(process.StandardError, true, receive);
            try
            {
                await process.WaitForExitAsync(deadline.Token);
                await Task.WhenAll(stdout, stderr).WaitAsync(deadline.Token);
                return new Result(process.ExitCode, await stdout, await stderr);
            }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
                try { await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (TimeoutException) { /* Child pipes may outlive the cancelled read. */ }
                ct.ThrowIfCancellationRequested();
                throw new StudioException(Failure.RenderFailed, "A media operation timed out.");
            }
        }
    }

    static async Task<string> DrainAsync(StreamReader stream, bool error, Action<string, bool>? receive)
    {
        const int capacity = 256 * 1024;
        var text = new StringBuilder();
        var line = new StringBuilder();
        var buffer = new char[4096];
        int count;
        while ((count = await stream.ReadAsync(buffer)) > 0)
        {
            text.Append(buffer, 0, count);
            if (text.Length > capacity) text.Remove(0, text.Length - capacity);
            if (receive is null) continue;
            foreach (var c in buffer.AsSpan(0, count))
            {
                if (c is '\n' or '\r')
                {
                    if (line.Length > 0) receive(line.ToString(), error);
                    line.Clear();
                }
                else if (line.Length < 8192) line.Append(c);
            }
        }
        if (line.Length > 0) receive?.Invoke(line.ToString(), error);
        return text.ToString();
    }

    public static string Resolve(string? configured, string name)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (!Path.IsPathFullyQualified(configured))
                throw new StudioException(Failure.DependencyMissing, $"Configure an absolute path for {name}.");
            var path = Path.GetFullPath(configured);
            Artifacts.SafePath(path);
            if (File.Exists(path) && Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase)) return path;
            throw new StudioException(Failure.DependencyMissing, $"The configured {name} executable is missing.");
        }
        var local = Path.Combine(AppContext.BaseDirectory, "tools", name + ".exe");
        if (File.Exists(local)) return local;
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var path = directory.Trim('"');
            if (!Path.IsPathFullyQualified(path)) continue;
            var file = Path.Combine(path, name + ".exe");
            if (File.Exists(file))
            {
                Artifacts.SafePath(file);
                return file;
            }
        }
        throw new StudioException(Failure.DependencyMissing, $"Configure the absolute path to {name}.exe in Settings.");
    }
}

