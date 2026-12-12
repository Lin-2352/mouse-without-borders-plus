// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Diagnostics;
using System.IO.Abstractions;
using System.Text.Json;
using Microsoft.PowerToys.Settings.UI.Library;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MouseWithoutBorders.Class;
using MouseWithoutBorders.Core;
using MwbSettings = MouseWithoutBorders.Class.Settings;

namespace MouseWithoutBorders.UnitTests.Core;

[TestClass]
public sealed class AudioRelayLauncherTests
{
    private const string Exe = @"C:\apps\mwbplus-audio.exe";
    private const string Key = "unit-test-secret-key-7f3a";
    private const string Args = "--peer 10.0.0.2:5000 --direction send --render \"Speakers\"";

    private sealed class FakeProcess : IRelayProcess
    {
        internal int Kills;
        internal int Waits;
        internal Action<string> OnLine = _ => { };
        internal Action<int> OnExit = _ => { };

        public void Kill() => Kills++;

        public bool WaitForExit(int milliseconds)
        {
            Waits++;
            return true;
        }
    }

    private sealed class FakeRunner : IProcessRunner
    {
        internal readonly List<(ProcessStartInfo Info, FakeProcess Process)> Started = new();

        public IRelayProcess Start(ProcessStartInfo startInfo, Action<string> onLine, Action<int> onExit)
        {
            var process = new FakeProcess { OnLine = onLine, OnExit = onExit };
            Started.Add((startInfo, process));
            return process;
        }
    }

    private static AudioRelayLauncher Create(FakeRunner runner, string? key = Key, bool exeExists = true) =>
        new(runner, path => exeExists && path == Exe, name => name == AudioRelayLauncher.KeyVariable ? key : null);

    [TestMethod]
    public void StartPassesArgumentsWithoutKeyAndKeyOnlyThroughChildEnvironment()
    {
        var runner = new FakeRunner();
        var launcher = Create(runner);

        Assert.IsNull(launcher.Start(Exe, Args));

        Assert.AreEqual(1, runner.Started.Count);
        var info = runner.Started[0].Info;
        Assert.AreEqual(Exe, info.FileName);
        Assert.AreEqual(Args, info.Arguments);
        Assert.AreEqual(0, info.ArgumentList.Count);
        Assert.IsFalse(info.Arguments.Contains(Key, StringComparison.Ordinal), "the key must never be on the command line");
        Assert.AreEqual(Key, info.Environment[AudioRelayLauncher.KeyVariable]);
        Assert.IsFalse(info.UseShellExecute);
        Assert.IsTrue(info.CreateNoWindow);
        Assert.IsTrue(info.RedirectStandardOutput);
        Assert.IsTrue(info.RedirectStandardError);
        Assert.IsTrue(launcher.IsRunning);
    }

    [TestMethod]
    public void MissingExeGivesClearErrorAndStartsNothing()
    {
        var runner = new FakeRunner();
        var launcher = Create(runner, exeExists: false);

        string? error = launcher.Start(Exe, Args);

        Assert.IsNotNull(error);
        StringAssert.Contains(error, Exe);
        StringAssert.Contains(error, "not found");
        Assert.AreEqual(0, runner.Started.Count);
        Assert.IsFalse(launcher.IsRunning);
    }

    [TestMethod]
    public void MissingKeyGivesClearErrorAndStartsNothing()
    {
        var runner = new FakeRunner();
        var launcher = Create(runner, key: null);

        string? error = launcher.Start(Exe, Args);

        Assert.IsNotNull(error);
        StringAssert.Contains(error, AudioRelayLauncher.KeyVariable);
        Assert.AreEqual(0, runner.Started.Count);
    }

    [TestMethod]
    [DataRow("--peer 10.0.0.2:5000 --key abcdefghijklmnop")]
    [DataRow("--KEY=abcdefghijklmnop --peer 10.0.0.2:5000")]
    public void KeyInArgumentsIsRejected(string arguments)
    {
        var runner = new FakeRunner();
        var launcher = Create(runner);

        string? error = launcher.Start(Exe, arguments);

        Assert.IsNotNull(error);
        StringAssert.Contains(error, AudioRelayLauncher.KeyVariable);
        Assert.AreEqual(0, runner.Started.Count);
    }

    [TestMethod]
    public void DoubleStartRunsOneProcess()
    {
        var runner = new FakeRunner();
        var launcher = Create(runner);

        Assert.IsNull(launcher.Start(Exe, Args));
        Assert.IsNull(launcher.Start(Exe, Args));

        Assert.AreEqual(1, runner.Started.Count);
    }

    [TestMethod]
    public void StopKillsChildAndWaits()
    {
        var runner = new FakeRunner();
        var launcher = Create(runner);
        var changes = new List<string>();
        launcher.StatusChanged += changes.Add;
        Assert.IsNull(launcher.Start(Exe, Args));
        var process = runner.Started[0].Process;

        launcher.Stop();

        Assert.AreEqual(1, process.Kills);
        Assert.AreEqual(1, process.Waits);
        Assert.IsFalse(launcher.IsRunning);
        Assert.AreEqual("Audio relay: stopped", launcher.Status);

        process.OnExit(-1); // the exit event of the killed child must not overwrite the status
        Assert.AreEqual("Audio relay: stopped", launcher.Status);
        Assert.AreEqual("Audio relay: stopped", changes[^1]);

        launcher.Stop(); // stopping again is a no-op
        Assert.AreEqual(1, process.Kills);
    }

    [TestMethod]
    public void ChildExitUpdatesStatusAndAllowsRestart()
    {
        var runner = new FakeRunner();
        var launcher = Create(runner);
        var changes = new List<string>();
        launcher.StatusChanged += changes.Add;
        Assert.IsNull(launcher.Start(Exe, Args));
        var process = runner.Started[0].Process;

        process.OnLine("error: exactly one of --listen, --peer, --relay is required");
        process.OnExit(2);

        Assert.IsFalse(launcher.IsRunning);
        StringAssert.StartsWith(launcher.Status, "Audio relay exited (2)");
        Assert.IsTrue(launcher.Status.Length <= AudioRelayLauncher.TooltipMax, launcher.Status);
        Assert.AreEqual(launcher.Status, changes[^1]);
        Assert.IsNotNull(launcher.LastError);
        StringAssert.Contains(launcher.LastError, "exactly one of --listen");

        Assert.IsNull(launcher.Start(Exe, Args));
        Assert.AreEqual(2, runner.Started.Count);
    }

    [TestMethod]
    public void ExitReportsTheErrorLineNotTheDeviceListAfterIt()
    {
        var runner = new FakeRunner();
        var launcher = Create(runner);
        Assert.IsNull(launcher.Start(Exe, Args));
        var process = runner.Started[0].Process;

        process.OnLine("error: no virtual cable (CABLE/Voicemeeter) output found; install VB-CABLE or pass --capture <device>. Devices:");
        process.OnLine("  Speakers (Realtek(R) Audio)  (default)");
        process.OnLine("  Speakers (USB)");
        process.OnExit(1);

        StringAssert.StartsWith(launcher.LastError, "error: no virtual cable");
        StringAssert.StartsWith(launcher.Status, "Audio relay exited (1) error: no virtual cable");
    }

    [TestMethod]
    public void StatusLineUpdatesShortTooltip()
    {
        var runner = new FakeRunner();
        var launcher = Create(runner);
        Assert.IsNull(launcher.Start(Exe, Args));

        runner.Started[0].Process.OnLine("[udp 10.0.0.2:5000] peer=yes sent=1200 recv=1180 jitter=20ms underruns=1 loss=0.5%");

        Assert.AreEqual("Audio: peer yes, jitter 20ms, loss 0.5% [udp 10.0.0.2:5000]", launcher.Status);
    }

    [TestMethod]
    public void TooltipPutsFailuresFirstAndFitsTheNotifyIconLimit()
    {
        string line = "[relay wss://a-very-long-relay-host-name.example.com/relay] peer=no sent=10 recv=0 jitter=0ms underruns=0 loss=0.0% AUTH-FAIL=3 (wrong --key on one side?) send-errors=2 PEER-RESTARTED (restart this side)";

        string? tip = AudioRelayLauncher.ToTooltip(line);

        Assert.IsNotNull(tip);
        Assert.IsTrue(tip.Length <= AudioRelayLauncher.TooltipMax, tip);
        StringAssert.StartsWith(tip, "AUTH-FAIL PEER-RESTARTED Audio: peer no");
    }

    [TestMethod]
    public void NonStatusLinesAreNotTooltips()
    {
        Assert.IsNull(AudioRelayLauncher.ToTooltip("warning: --key on the command line is visible"));
        Assert.IsNull(AudioRelayLauncher.ToTooltip(string.Empty));
        Assert.IsNull(AudioRelayLauncher.ToTooltip("[udp] no fields here"));
    }

    [TestMethod]
    public void ExePathSettingWinsOverTheDefaultNextToTheApp()
    {
        Assert.AreEqual(Path.Combine(@"C:\mwb", "mwbplus-audio.exe"), AudioRelayLauncher.ResolveExe(string.Empty, @"C:\mwb"));
        Assert.AreEqual(Path.Combine(@"C:\mwb", "mwbplus-audio.exe"), AudioRelayLauncher.ResolveExe("  ", @"C:\mwb"));
        Assert.AreEqual(@"D:\tools\audio.exe", AudioRelayLauncher.ResolveExe(@" D:\tools\audio.exe ", @"C:\mwb"));
    }

    [TestMethod]
    public void RealRunnerDeliversOutputEnvironmentAndExitCode()
    {
        string cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var launcher = new AudioRelayLauncher(new SystemProcessRunner(), File.Exists, name => name == AudioRelayLauncher.KeyVariable ? Key : null);
        using var exited = new ManualResetEventSlim();
        launcher.StatusChanged += text =>
        {
            if (text.StartsWith("Audio relay exited", StringComparison.Ordinal))
            {
                exited.Set();
            }
        };

        Assert.IsNull(launcher.Start(cmd, "/c \"echo [udp] peer=yes sent=1 recv=1 jitter=5ms underruns=0 loss=0.0%& if \"%MWBPLUS_KEY%\"==\"" + Key + "\" echo child-has-key& exit 3\""));

        Assert.IsTrue(exited.Wait(10_000), "exit was not reported");
        StringAssert.StartsWith(launcher.Status, "Audio relay exited (3)");
        Assert.AreEqual("child-has-key", launcher.LastError);
        Assert.IsFalse(launcher.IsRunning);
    }

    [TestMethod]
    public void AudioRelaySettingsDefaultEmptyAndOldFilesStillLoad()
    {
        var props = new MouseWithoutBordersProperties();
        Assert.AreEqual(string.Empty, props.AudioRelayExePath.Value);
        Assert.AreEqual(string.Empty, props.AudioRelayArgs.Value);

        var legacy = JsonSerializer.Deserialize<MouseWithoutBordersSettings>("{\"properties\":{\"MoveMouseRelatively\":{\"value\":true}}}")!;
        Assert.IsTrue(legacy.Properties.MoveMouseRelatively);
        Assert.AreEqual(string.Empty, legacy.Properties.AudioRelayExePath.Value);
        Assert.AreEqual(string.Empty, legacy.Properties.AudioRelayArgs.Value);

        var stored = new MouseWithoutBordersSettings();
        var settings = new MwbSettings(new SettingsUtils(new FileSystem()), stored, new PassthroughPairingKeyCodec(), TaskScheduler.Default);
        Assert.AreEqual(string.Empty, settings.AudioRelayExePath);
        Assert.AreEqual(string.Empty, settings.AudioRelayArgs);
        settings.AudioRelayExePath = @"D:\tools\mwbplus-audio.exe";
        settings.AudioRelayArgs = Args;
        var loaded = JsonSerializer.Deserialize<MouseWithoutBordersSettings>(JsonSerializer.Serialize(stored))!;
        Assert.AreEqual(@"D:\tools\mwbplus-audio.exe", loaded.Properties.AudioRelayExePath.Value);
        Assert.AreEqual(Args, loaded.Properties.AudioRelayArgs.Value);
    }
}
