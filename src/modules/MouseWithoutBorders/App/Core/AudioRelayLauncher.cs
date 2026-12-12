// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;

namespace MouseWithoutBorders.Core;

internal interface IRelayProcess
{
    void Kill();

    bool WaitForExit(int milliseconds);
}

// Seam over System.Diagnostics.Process so the launcher can be tested without starting anything.
internal interface IProcessRunner
{
    // onLine receives every stdout/stderr line, onExit the exit code; both may run on any thread.
    IRelayProcess Start(ProcessStartInfo startInfo, Action<string> onLine, Action<int> onExit);
}

// Starts and stops the mwbplus-audio relay from the tray. The shared key reaches the child only through its
// environment (MWBPLUS_KEY), never the command line, and at most one child runs at a time.
internal sealed partial class AudioRelayLauncher
{
    internal const string KeyVariable = "MWBPLUS_KEY";
    internal const string DefaultExeName = "mwbplus-audio.exe";
    internal const int TooltipMax = 63; // NotifyIcon.Text limit
    internal const int StopWaitMs = 5000;

    private readonly IProcessRunner runner;
    private readonly Func<string, bool> fileExists;
    private readonly Func<string, string> getEnv;
    private readonly Lock gate = new();
    private Run current;
    private string status = "Audio relay: stopped";

    internal AudioRelayLauncher(IProcessRunner runner, Func<string, bool> fileExists, Func<string, string> getEnv)
    {
        this.runner = runner;
        this.fileExists = fileExists;
        this.getEnv = getEnv;
    }

    internal event Action<string> StatusChanged;

    internal bool IsRunning
    {
        get
        {
            lock (gate)
            {
                return current != null;
            }
        }
    }

    internal string Status
    {
        get
        {
            lock (gate)
            {
                return status;
            }
        }
    }

    // The child's first "error:" line, else the last non-status line it printed (why it exited early).
    internal string LastError { get; private set; }

    internal static string ResolveExe(string setting, string appDirectory) =>
        string.IsNullOrWhiteSpace(setting) ? Path.Combine(appDirectory, DefaultExeName) : setting.Trim();

    // Returns null when the relay runs (or already ran), otherwise a message for the user; nothing is started on error.
    internal string Start(string exePath, string arguments)
    {
        arguments ??= string.Empty;

        if (string.IsNullOrWhiteSpace(exePath) || !fileExists(exePath))
        {
            return $"Audio relay: {exePath} not found. Put {DefaultExeName} next to Mouse Without Borders or set AudioRelayExePath.";
        }

        if (arguments.Contains("--key", StringComparison.OrdinalIgnoreCase))
        {
            return $"Audio relay: remove --key from AudioRelayArgs; the key is passed only through the {KeyVariable} environment variable.";
        }

        string key = getEnv(KeyVariable);
        if (string.IsNullOrEmpty(key))
        {
            return $"Audio relay: set the {KeyVariable} environment variable (the audio key, not the Mouse Without Borders key).";
        }

        var info = new ProcessStartInfo(exePath, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty,
        };
        info.Environment[KeyVariable] = key;

        Run run;
        lock (gate)
        {
            if (current != null)
            {
                return null;
            }

            run = new Run();
            current = run;
            status = "Audio relay: starting";
            LastError = null;
        }

        try
        {
            IRelayProcess process = runner.Start(info, line => OnLine(run, line), code => OnExit(run, code));
            lock (gate)
            {
                run.Process = process;
            }
        }
        catch (Exception e)
        {
            lock (gate)
            {
                if (current == run)
                {
                    current = null;
                }

                status = "Audio relay: stopped";
            }

            return $"Audio relay: could not start {exePath}: {e.Message}";
        }

        Notify("Audio relay: starting");
        return null;
    }

    internal void Stop()
    {
        Run run;
        lock (gate)
        {
            run = current;
            if (run == null)
            {
                return;
            }

            current = null;
            status = "Audio relay: stopped";
        }

        if (run.Process != null)
        {
            try
            {
                run.Process.Kill();
                _ = run.Process.WaitForExit(StopWaitMs);
            }
            catch (Exception e)
            {
                Logger.Log(e);
            }
        }

        Notify("Audio relay: stopped");
    }

    // "[udp] peer=yes sent=1 recv=2 jitter=20ms underruns=0 loss=0.0% AUTH-FAIL=3 ..." (StatusFormatter in
    // src/plus/AudioApp) becomes "AUTH-FAIL Audio: peer yes, jitter 20ms, loss 0.0% [udp]", cut to the tray limit.
    internal static string ToTooltip(string line)
    {
        Match m = StatusLine().Match(line ?? string.Empty);
        if (!m.Success)
        {
            return null;
        }

        string flags = (line.Contains("AUTH-FAIL=", StringComparison.Ordinal) ? "AUTH-FAIL " : string.Empty)
            + (line.Contains("PEER-RESTARTED", StringComparison.Ordinal) ? "PEER-RESTARTED " : string.Empty);
        string text = string.Format(
            CultureInfo.InvariantCulture,
            "{0}Audio: peer {1}, jitter {2}ms, loss {3}% [{4}]",
            flags,
            m.Groups["peer"].Value,
            m.Groups["jitter"].Value,
            m.Groups["loss"].Value,
            m.Groups["transport"].Value);
        return Truncate(text);
    }

    private static string Truncate(string text) => text.Length <= TooltipMax ? text : text[..TooltipMax];

    private void OnLine(Run run, string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        string tip = ToTooltip(line);
        lock (gate)
        {
            if (current != run)
            {
                return;
            }

            if (tip == null)
            {
                // Keep an "error:" line; mwbplus-audio prints a device list after it.
                if (LastError == null || !LastError.StartsWith("error", StringComparison.OrdinalIgnoreCase))
                {
                    LastError = line.Trim();
                }

                return;
            }

            status = tip;
        }

        Notify(tip);
    }

    private void OnExit(Run run, int exitCode)
    {
        string text;
        lock (gate)
        {
            if (current != run)
            {
                return; // stopped on purpose, or a stale child
            }

            current = null;
            text = Truncate(string.Format(CultureInfo.InvariantCulture, "Audio relay exited ({0}) {1}", exitCode, LastError).TrimEnd());
            status = text;
        }

        Notify(text);
    }

    private void Notify(string text) => StatusChanged?.Invoke(text);

    [GeneratedRegex(@"^\[(?<transport>[^\]]*)\] peer=(?<peer>\w+) .*?jitter=(?<jitter>\d+)ms .*?loss=(?<loss>[\d.,]+)%")]
    private static partial Regex StatusLine();

    private sealed class Run
    {
        internal IRelayProcess Process { get; set; }
    }
}

// Real runner: a hidden child whose output is drained so its periodic status lines never block it.
internal sealed class SystemProcessRunner : IProcessRunner
{
    public IRelayProcess Start(ProcessStartInfo startInfo, Action<string> onLine, Action<int> onExit)
    {
        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data != null)
            {
                onLine(e.Data);
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data != null)
            {
                onLine(e.Data);
            }
        };
        process.Exited += (_, _) =>
        {
            process.WaitForExit(); // drains the redirected output, so the child's last error line arrives before onExit
            onExit(process.ExitCode);
        };
        _ = process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return new ProcessHandle(process);
    }

    private sealed class ProcessHandle(Process process) : IRelayProcess
    {
        public void Kill()
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }

        public bool WaitForExit(int milliseconds) => process.WaitForExit(milliseconds);
    }
}
