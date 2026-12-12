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
public sealed class InputPacingTests
{
    [TestMethod]
    public void ReleaseSleepsTenMillisecondsWhenLowLatencyIsOff()
    {
        var sleeps = new List<int>();
        InputPacing.AfterRelease(false, sleeps.Add);
        CollectionAssert.AreEqual(new[] { 10 }, sleeps);
    }

    [TestMethod]
    public void ReleaseDoesNotSleepWhenLowLatencyIsOn()
    {
        var sleeps = new List<int>();
        InputPacing.AfterRelease(true, sleeps.Add);
        Assert.AreEqual(0, sleeps.Count);
    }

    [TestMethod]
    public void OnlyLeftAndRightButtonUpAndKeyUpAreReleases()
    {
        Assert.IsTrue(InputPacing.IsMouseRelease(WM.WM_LBUTTONUP));
        Assert.IsTrue(InputPacing.IsMouseRelease(WM.WM_RBUTTONUP));
        Assert.IsFalse(InputPacing.IsMouseRelease(WM.WM_MBUTTONUP));
        Assert.IsFalse(InputPacing.IsMouseRelease(WM.WM_MOUSEMOVE));
        Assert.IsFalse(InputPacing.IsMouseRelease(WM.WM_LBUTTONDOWN));
        Assert.IsTrue(InputPacing.IsKeyRelease(WM.WM_KEYUP));
        Assert.IsTrue(InputPacing.IsKeyRelease(WM.WM_SYSKEYUP));
        Assert.IsFalse(InputPacing.IsKeyRelease(WM.WM_KEYDOWN));
        Assert.IsFalse(InputPacing.IsKeyRelease(WM.WM_SYSKEYDOWN));
    }

    [TestMethod]
    public void MeasuredReleaseCostOffVersusOn()
    {
        const int n = 20;
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < n; i++)
        {
            InputPacing.AfterRelease(false, System.Threading.Thread.Sleep);
        }

        double offMs = sw.Elapsed.TotalMilliseconds / n;
        sw.Restart();
        for (int i = 0; i < n; i++)
        {
            InputPacing.AfterRelease(true, System.Threading.Thread.Sleep);
        }

        double onMs = sw.Elapsed.TotalMilliseconds / n;
        Console.WriteLine($"PACING per release: OFF={offMs:F3} ms ON={onMs:F4} ms");
        Assert.IsTrue(offMs >= 9.5, $"OFF {offMs}");
        Assert.IsTrue(onMs < 1, $"ON {onMs}");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void PollKeepsLegacySixteenMillisecondSlicesAndPumpsOnlyWhenAsked(bool pump)
    {
        int checks = 0;
        var sleeps = new List<int>();
        int pumps = 0;
        UiWait.Poll(() => ++checks > 3, pump, sleeps.Add, () => pumps++);
        CollectionAssert.AreEqual(new[] { 16, 16, 16 }, sleeps);
        Assert.AreEqual(pump ? 3 : 0, pumps);
    }

    [TestMethod]
    public void PollDoesNotSleepWhenAlreadyDone()
    {
        var sleeps = new List<int>();
        UiWait.Poll(() => true, true, sleeps.Add, () => Assert.Fail("no pump expected"));
        Assert.AreEqual(0, sleeps.Count);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void SignalledWaitReturnsPromptlyAfterSignal(bool pump)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long setAt = 0;
        using var started = new ManualResetEventSlim();
        var setter = new System.Threading.Thread(() =>
        {
            started.Set();
            System.Threading.Thread.Sleep(30);
            setAt = Stopwatch.GetTimestamp();
            done.TrySetResult();
        });
        int pumps = 0;
        setter.Start();
        started.Wait();
        UiWait.Signalled(done.Task, pump, () => pumps++);
        double lagMs = (Stopwatch.GetTimestamp() - Volatile.Read(ref setAt)) * 1000.0 / Stopwatch.Frequency;
        setter.Join();
        Console.WriteLine($"SIGNAL set->return pump={pump}: {lagMs:F3} ms, pumps={pumps}");
        Assert.IsTrue(lagMs < 50, $"lag {lagMs} ms");
        if (!pump)
        {
            Assert.AreEqual(0, pumps);
        }
    }

    [TestMethod]
    public void SignalledWaitAlreadyCompleteDoesNotPump()
    {
        UiWait.Signalled(Task.CompletedTask, true, () => Assert.Fail("no pump expected"));
    }

    [TestMethod]
    public void PercentilesUseNearestRank()
    {
        var samples = Enumerable.Range(1, 100).Select(i => (long)i).Reverse().ToArray();
        var (p50, p95, max) = LatencyProbe.Percentiles(samples);
        Assert.AreEqual(50, p50);
        Assert.AreEqual(95, p95);
        Assert.AreEqual(100, max);
        CollectionAssert.AreEqual(Enumerable.Range(1, 100).Select(i => (long)i).Reverse().ToArray(), samples, "input must not be reordered");
    }

    [TestMethod]
    public void PercentilesOfEmptyAndSingleSample()
    {
        Assert.AreEqual((0L, 0L, 0L), LatencyProbe.Percentiles(Array.Empty<long>()));
        Assert.AreEqual((7L, 7L, 7L), LatencyProbe.Percentiles(new long[] { 7 }));
    }

    [TestMethod]
    public void ProbeReportsOncePerIntervalAndKeepsTrueMaxAfterRingWraps()
    {
        var reports = new List<(long[] Samples, long Max, long Total)>();
        var probe = new LatencyProbe(4, 100, (s, max, total) => reports.Add((s, max, total)));

        probe.Record(1000, 1000 + 50); // starts window at 1050
        probe.Record(1100, 1103);
        probe.Record(1100, 1104);
        probe.Record(1100, 1105);
        Assert.AreEqual(0, reports.Count);
        probe.Record(1149, 1150); // now 1150 = window start + 100 -> report

        Assert.AreEqual(1, reports.Count);
        CollectionAssert.AreEquivalent(new long[] { 3, 4, 5, 1 }, reports[0].Samples);
        Assert.AreEqual(50, reports[0].Max, "max survives the ring overwrite");
        Assert.AreEqual(5, reports[0].Total);

        probe.Record(1200, 1209);
        probe.Record(1240, 1250); // now 1250 = window start 1150 + 100
        Assert.AreEqual(2, reports.Count);
        CollectionAssert.AreEquivalent(new long[] { 9, 10 }, reports[1].Samples);
        Assert.AreEqual(10, reports[1].Max);
    }

    [TestMethod]
    public void SummaryIsInMicroseconds()
    {
        string line = LatencyProbe.Summarize(new long[] { 10, 20 }, 20, 2, 10_000_000);
        StringAssert.Contains(line, "p50=1us");
        StringAssert.Contains(line, "p95=2us");
        StringAssert.Contains(line, "max=2us");
        StringAssert.Contains(line, "n=2");
    }

    [TestMethod]
    public void NewSettingsDefaultOffAndOldFilesLoadAsOff()
    {
        var props = new MouseWithoutBordersProperties();
        Assert.IsFalse(props.LowLatencyInput);
        Assert.IsFalse(props.LatencyProbe);

        var json = JsonSerializer.Serialize(new MouseWithoutBordersSettings());
        using (var doc = JsonDocument.Parse(json))
        {
            var p = doc.RootElement.GetProperty("properties");
            Assert.IsFalse(p.GetProperty("LowLatencyInput").GetProperty("value").GetBoolean());
            Assert.IsFalse(p.GetProperty("LatencyProbe").GetProperty("value").GetBoolean());
        }

        var legacy = JsonSerializer.Deserialize<MouseWithoutBordersSettings>("{\"properties\":{\"MoveMouseRelatively\":{\"value\":true}}}")!;
        Assert.IsTrue(legacy.Properties.MoveMouseRelatively);
        Assert.IsFalse(legacy.Properties.LowLatencyInput);
        Assert.IsFalse(legacy.Properties.LatencyProbe);
    }

    [TestMethod]
    public void InputPathFlagsDoNotWaitForTheSettingsLock()
    {
        var settings = new MwbSettings(new SettingsUtils(new FileSystem()), new MouseWithoutBordersSettings(), new PassthroughPairingKeyCodec(), TaskScheduler.Default);
        var settingsLock = (Lock)typeof(MwbSettings).GetField("_loadingSettingsLock", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(settings)!;
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = new System.Threading.Thread(() =>
        {
            lock (settingsLock)
            {
                held.Set();
                release.Wait();
            }
        });
        holder.Start();
        held.Wait();

        var read = Task.Run(() => settings.LowLatencyInput || settings.LatencyProbe);
        bool finished = read.Wait(2000);
        release.Set();
        holder.Join();

        Assert.IsTrue(finished, "the hook thread must not block while a settings save holds the lock");
    }

    [TestMethod]
    public void SettingsRoundTripThroughJsonAndWrapper()
    {
        var stored = new MouseWithoutBordersSettings();
        stored.Properties.LowLatencyInput = true;
        stored.Properties.LatencyProbe = true;
        var loaded = JsonSerializer.Deserialize<MouseWithoutBordersSettings>(JsonSerializer.Serialize(stored))!;
        Assert.IsTrue(loaded.Properties.LowLatencyInput);
        Assert.IsTrue(loaded.Properties.LatencyProbe);

        var original = new MouseWithoutBordersSettings();
        var settings = new MwbSettings(new SettingsUtils(new FileSystem()), original, new PassthroughPairingKeyCodec(), TaskScheduler.Default);
        Assert.IsFalse(settings.LowLatencyInput);
        Assert.IsFalse(settings.LatencyProbe);
        settings.LowLatencyInput = true;
        settings.LatencyProbe = true;
        Assert.IsTrue(original.Properties.LowLatencyInput);
        Assert.IsTrue(original.Properties.LatencyProbe);
    }
}
