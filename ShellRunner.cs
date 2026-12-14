using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;

namespace FreeHandSharp;

internal sealed class ShellRunner : IDisposable
{
    private const int OutputLimit = 40_000;
    private readonly string _directory;
    private readonly string _executable;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Lock _gate = new();
    private bool _disposed;

    public string Name { get; }

    public ShellRunner(string workingDirectory)
    {
        _directory = Path.GetFullPath(workingDirectory);
        _executable = OperatingSystem.IsWindows() ? WindowsShell() : "bash";
        Name = Path.GetFileNameWithoutExtension(_executable).Equals("bash", StringComparison.OrdinalIgnoreCase)
            ? "bash" : "powershell";
    }

    [SupportedOSPlatform("windows")]
    private static string WindowsShell()
    {
        var path = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';')
            .Select(s => s.Trim().Trim('"')).Where(Path.IsPathFullyQualified).ToArray();
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var roots = new List<string>
        {
            Path.Combine(programs, "Git"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Git"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Git")
        };
        foreach (var hive in new[] { "HKEY_CURRENT_USER", "HKEY_LOCAL_MACHINE" })
        {
            if (Registry.GetValue(hive + @"\SOFTWARE\GitForWindows", "InstallPath", null) is string root)
                roots.Add(root);
        }
        // Only accept Git installations, never System32 or WindowsApps WSL bash shims.
        foreach (var dir in path)
        {
            if (File.Exists(Path.Combine(dir, "git.exe")) || File.Exists(Path.Combine(dir, "bash.exe")))
            {
                roots.Add(Path.Combine(dir, ".."));
                roots.Add(Path.Combine(dir, "..", ".."));
            }
        }
        foreach (var root in roots.Where(Path.IsPathFullyQualified))
        {
            var bash = Path.Combine(root, "bin", "bash.exe");
            if (File.Exists(bash) && File.Exists(Path.Combine(root, "usr", "bin", "msys-2.0.dll")))
                return Path.GetFullPath(bash);
        }
        foreach (var dir in path.Append(Path.Combine(programs, "PowerShell", "7")))
        {
            var pwsh = Path.Combine(dir, "pwsh.exe");
            if (File.Exists(pwsh)) return pwsh;
        }
        return Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
    }

    private ProcessStartInfo StartInfo(string command)
    {
        var info = new ProcessStartInfo(_executable)
        {
            WorkingDirectory = _directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var key in info.Environment.Keys.ToArray())
        {
            if (key.Contains("KEY", StringComparison.OrdinalIgnoreCase) ||
                key.Contains("TOKEN", StringComparison.OrdinalIgnoreCase) ||
                key.Contains("SECRET", StringComparison.OrdinalIgnoreCase) ||
                key.Contains("PASSWORD", StringComparison.OrdinalIgnoreCase))
                info.Environment.Remove(key);
        }
        if (Name == "bash")
        {
            info.Environment.Remove("BASH_ENV");
            if (OperatingSystem.IsWindows()) info.Environment["LC_ALL"] = "C.UTF-8";
            // Do not let login profiles change the working directory or reload credentials.
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add("exec 2>&1\n" + command.Replace("\r\n", "\n"));
        }
        else
        {
            // Windows PowerShell treats brackets in the initial directory as wildcards.
            info.Environment["FREEHAND_SHELL_CWD"] = _directory;
            var script = "$OutputEncoding = [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)\n" +
                         "Set-Location -LiteralPath $env:FREEHAND_SHELL_CWD -ErrorAction Stop\n" +
                         command + "\nif (!$?) { if ($LASTEXITCODE) { exit $LASTEXITCODE }; exit 1 }";
            foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", script })
                info.ArgumentList.Add(arg);
        }
        return info;
    }

    public Task<string> RunAsync(string command, int timeoutSeconds, bool background, CancellationToken token)
    {
        if (timeoutSeconds is < 1 or > 86400)
            return Task.FromResult($"{Name}: timeout must be between 1 and 86400 seconds; nothing was run");

        // The monitor owns all handles, even when the caller only waits for startup.
        var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(() => ExecuteAsync(command, timeoutSeconds, background, token, result));
        return result.Task;
    }

    private async Task ExecuteAsync(string command, int timeoutSeconds, bool background, CancellationToken token,
        TaskCompletionSource<string> result)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var shutdown = _shutdown.Token;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, shutdown);
            using var process = new Process { StartInfo = StartInfo(command) };
            string? path = background ? Path.Combine(Path.GetTempPath(), $"freehand-{Guid.NewGuid():N}.log") : null;
            using var log = path == null ? null : new StreamWriter(new FileStream(path, FileMode.CreateNew,
                FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
            var output = new StringBuilder();
            var truncated = false;
            async Task DrainAsync(StreamReader reader)
            {
                var buffer = new char[4096];
                int n;
                while ((n = await reader.ReadAsync(buffer, stop.Token).ConfigureAwait(false)) > 0)
                {
                    lock (output)
                    {
                        if (log != null) log.Write(buffer, 0, n);
                        else
                        {
                            output.Append(buffer, 0, n);
                            if (output.Length > OutputLimit)
                            {
                                output.Remove(OutputLimit / 2, output.Length - OutputLimit);
                                truncated = true;
                            }
                        }
                    }
                }
            }

            var watch = Stopwatch.StartNew();
            CancellationTokenRegistration registration;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                stop.Token.ThrowIfCancellationRequested();
                process.Start();
                registration = stop.Token.Register(() => KillTree(process));
            }
            using var kill = registration;
            stop.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            process.StandardInput.Close();
            if (background) result.TrySetResult($"[background PID {process.Id}, log: {path}]");

            try
            {
                await Task.WhenAll(DrainAsync(process.StandardOutput), DrainAsync(process.StandardError),
                    process.WaitForExitAsync(stop.Token)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                KillTree(process);
                process.WaitForExit(2000);
            }
            bool canceled = token.IsCancellationRequested || shutdown.IsCancellationRequested;
            string status = canceled ? "[canceled]" : stop.IsCancellationRequested
                ? $"[killed after {timeoutSeconds}s timeout]" : $"[exit {process.ExitCode}, {watch.Elapsed.TotalSeconds:F1}s]";
            if (log != null) log.WriteLine("\n" + status);
            else
            {
                token.ThrowIfCancellationRequested();
                shutdown.ThrowIfCancellationRequested();
                if (truncated) output.Insert(OutputLimit / 2, "\n…[output truncated]…\n");
                var text = output.ToString().TrimEnd('\r', '\n');
                result.TrySetResult(text.Length == 0 ? status : text + "\n" + status);
            }
        }
        catch (OperationCanceledException e) { result.TrySetCanceled(e.CancellationToken); }
        catch (Exception e) { result.TrySetResult($"{Name}: {e.Message}"); }
    }

    private static void KillTree(Process process)
    {
        try { process.Kill(entireProcessTree: true); }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or AggregateException) { }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _shutdown.Cancel();
        _shutdown.Dispose();
    }
}
