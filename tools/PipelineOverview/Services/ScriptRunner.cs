using System.Diagnostics;

namespace PipelineOverview.Services;

public sealed class ScriptRunner : IDisposable
{
    // A bare "bash" resolves through PATH, and on this machine that can hit the WSL
    // shim (C:\Windows\System32\bash.exe) before Git Bash - WSL's loopback network
    // is separate from Windows', so it can't reach a "kubectl port-forward" tunnel.
    // Pointing at Git Bash's own bash.exe directly avoids that PATH-order gamble.
    private static readonly string BashExecutable = FindGitBash();

    private static string FindGitBash()
    {
        string[] candidates =
        [
            @"C:\Program Files\Git\bin\bash.exe",
            @"C:\Program Files\Git\usr\bin\bash.exe",
        ];
        return candidates.FirstOrDefault(File.Exists) ?? "bash";
    }

    private Process? _process;
    private bool _stopRequested;

    public bool IsRunning => _process is { HasExited: false };

    public async Task RunAsync(
        string scriptRelativePath,
        IReadOnlyList<string> args,
        Action<string> onOutputLine)
    {
        _stopRequested = false;

        var startInfo = new ProcessStartInfo
        {
            FileName = BashExecutable,
            WorkingDirectory = RepoPaths.Root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add(scriptRelativePath);
        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        _process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        _process.OutputDataReceived += (_, e) => { if (e.Data is not null) onOutputLine(e.Data); };
        _process.ErrorDataReceived += (_, e) => { if (e.Data is not null) onOutputLine(e.Data); };

        _process.Start();
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
        await _process.WaitForExitAsync();

        onOutputLine(_stopRequested
            ? "-- zastaveno uživatelem --"
            : _process.ExitCode == 0
                ? "-- skript skončil úspěšně --"
                : $"-- skript skončil s kódem {_process.ExitCode} --");
    }

    public void Stop()
    {
        if (_process is { HasExited: false })
        {
            _stopRequested = true;
            _process.Kill(entireProcessTree: true);
        }
    }

    public void Dispose() => Stop();
}
