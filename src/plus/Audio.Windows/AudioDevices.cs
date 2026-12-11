using NAudio.CoreAudioApi;

namespace MwbPlus.Audio.Windows;

public sealed record RenderEndpoint(string Id, string Name, bool IsDefault);

public static class AudioDevices
{
    static readonly string[] VirtualCableMarkers = ["CABLE", "Voicemeeter"];

    public static IReadOnlyList<RenderEndpoint> ListRenderEndpoints()
    {
        using var en = new MMDeviceEnumerator();
        string? defId = null;
        try { using var d = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia); defId = d.ID; }
        catch (System.Runtime.InteropServices.COMException) { /* no default render device: list without a default */ }
        var list = new List<RenderEndpoint>();
        foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            using (d) list.Add(new RenderEndpoint(d.ID, d.FriendlyName, d.ID == defId));
        }
        return list;
    }

    public static RenderEndpoint? FindVirtualCable(IEnumerable<RenderEndpoint> endpoints) =>
        endpoints.FirstOrDefault(e => VirtualCableMarkers.Any(m => e.Name.Contains(m, StringComparison.OrdinalIgnoreCase)));

    public static RenderEndpoint? FindVirtualCable() => FindVirtualCable(ListRenderEndpoints());

    internal static MMDevice Open(string? id)
    {
        using var en = new MMDeviceEnumerator();
        return id == null ? en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia) : en.GetDevice(id);
    }
}
