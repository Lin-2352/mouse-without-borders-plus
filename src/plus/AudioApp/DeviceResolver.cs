using MwbPlus.Audio.Windows;

namespace MwbPlus.AudioApp;

public sealed class DeviceException(string message) : Exception(message);

public sealed record ResolvedDevices(RenderEndpoint? Capture, RenderEndpoint? Render);

public static class DeviceResolver
{
    /// <summary>Capture loops back a render endpoint (default: first CABLE/Voicemeeter one); render defaults to the default output.</summary>
    public static ResolvedDevices Resolve(IReadOnlyList<RenderEndpoint> endpoints, string? capture, string? render, Direction dir)
    {
        RenderEndpoint? cap = null, ren = null;
        if (dir != Direction.Receive)
        {
            cap = capture != null ? Pick(endpoints, capture, "--capture")
                : AudioDevices.FindVirtualCable(endpoints)
                  ?? throw new DeviceException("no virtual cable (CABLE/Voicemeeter) output found; install VB-CABLE or pass --capture <device>. Devices:" + Listing(endpoints));
        }
        if (dir != Direction.Send)
        {
            ren = render != null ? Pick(endpoints, render, "--render")
                : endpoints.FirstOrDefault(e => e.IsDefault) ?? throw new DeviceException("no default render device; pass --render <device>");
        }
        if (cap != null && ren != null && cap.Id == ren.Id)
            throw new DeviceException($"echo guard: capture and render are both '{cap.Name}'. Set the Windows default output to the virtual cable and render to the real speakers (--render), never the same device.");
        return new(cap, ren);
    }

    static RenderEndpoint Pick(IReadOnlyList<RenderEndpoint> endpoints, string needle, string flag)
    {
        var m = endpoints.Where(e => e.Name.Contains(needle, StringComparison.OrdinalIgnoreCase)).ToList();
        if (m.Count == 1) return m[0];
        var exact = m.Where(e => string.Equals(e.Name, needle, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count == 1) return exact[0];
        throw new DeviceException(m.Count == 0
            ? $"{flag} '{needle}' matches no device. Devices:" + Listing(endpoints)
            : $"{flag} '{needle}' is ambiguous; use a longer name. Matches:" + Listing(m));
    }

    public static string Listing(IEnumerable<RenderEndpoint> eps) =>
        string.Concat(eps.Select(e => $"{Environment.NewLine}  {e.Name}{(e.IsDefault ? "  (default)" : "")}"));
}
