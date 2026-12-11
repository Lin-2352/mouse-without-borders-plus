using MwbPlus.Audio;
using MwbPlus.Audio.Windows;
using Xunit;

namespace MwbPlus.Audio.Tests;

/// <summary>Compile-level and device-smoke tests; device tests are skipped when no render endpoint exists. No audio is asserted.</summary>
public class WindowsSmokeTests
{
    [Fact]
    public void FindVirtualCableMatchesByName()
    {
        RenderEndpoint[] eps = [new("1", "Speakers (Realtek)", true), new("2", "CABLE Input (VB-Audio Virtual Cable)", false)];
        Assert.Equal("2", AudioDevices.FindVirtualCable(eps)?.Id);
        Assert.Equal("3", AudioDevices.FindVirtualCable([new("3", "VoiceMeeter Input", false)])?.Id);
        Assert.Null(AudioDevices.FindVirtualCable([eps[0]]));
    }

    [SkippableFact]
    public void EnumerateAndCreateLoopbackWithoutStarting()
    {
        var eps = AudioDevices.ListRenderEndpoints();
        Skip.If(eps.Count == 0, "no active render endpoint on this machine");
        using var src = new WasapiLoopbackSource(eps[0].Id);
        Assert.Equal(eps[0].Id, src.EndpointId);
    }

    [SkippableFact]
    public void LoopbackOfRenderEndpointIsRefusedByEchoGuard()
    {
        var eps = AudioDevices.ListRenderEndpoints();
        Skip.If(eps.Count == 0, "no active render endpoint on this machine");
        using var src = new WasapiLoopbackSource(eps[0].Id);
        var salt = new byte[16];
        Assert.Throws<AudioSessionException>(() => new AudioSession(
            new AudioSessionOptions("AbCdEfGh12345678", 1, 2, true, salt, salt, eps[0].Id), null!, new SystemClock(), src));
    }
}
