using System.Diagnostics;
using WingRackSwitch.Osc;

namespace WingRackSwitch.Core;

/// <summary>
/// Tells a WING scene load from a scene save by what came with "$active".
/// A load sends the values it changes, each once: before "$active" (2026-11-20, FW 3.1.2) or after
/// it (2026-10-27). A save sends "$active" alone, adding a scene to a show also "$scenes" and
/// "$actidx" after it. Meanwhile somebody may be moving a fader: the same address again and again.
/// Times are in seconds, from <see cref="Now"/>.
/// </summary>
internal sealed class SceneTraffic
{
    internal enum Verdict { Loaded, Saved, Unclear }

    /// <summary>How long before and after "$active" the scene's own values come.</summary>
    internal const double Before = 0.15, After = 0.3;
    /// <summary>An address that also came this long before is probably being moved by hand.</summary>
    internal const double Earlier = 2.0;
    /// <summary>More different addresses than this are a load, whatever else is going on.</summary>
    internal const int Few = 3;
    const string Library = "/$ctl/lib/";

    readonly List<(string Address, string Value, double At)> _recent = new();

    /// <summary>Seconds of a clock fine enough to order messages of one burst (TickCount64 steps by 15 ms).</summary>
    internal static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    internal void Add(OscMessage message, double now)
    {
        // Trimmed now and then rather than on every message.
        if (_recent.Count > 0 && now - _recent[0].At > 2 * Earlier) _recent.RemoveAll(m => now - m.At > Earlier + Before + After);
        _recent.Add((message.Address, message.PrimaryValue ?? "", now));
    }

    /// <param name="activeAt">When "$active" came.</param>
    /// <param name="final">Nothing more is waited for. Before that, null until it is certain to be a load.</param>
    internal Verdict? Decide(double activeAt, bool final)
    {
        var counts = new Dictionary<string, int>();
        var seenEarlier = new HashSet<string>();
        bool listEdited = false;
        foreach (var (address, value, at) in _recent)
        {
            if (at > activeAt + After) continue;
            bool inWindow = at >= activeAt - Before;
            if (address.StartsWith(Library, StringComparison.Ordinal))
            {
                if (!inWindow) continue;
                // GO, or the library cursor moving first: only a recall does that.
                if (address == Library + "$action" && value == "GO") return Verdict.Loaded;
                if (address == Library + "$actidx")
                {
                    if (at < activeAt) return Verdict.Loaded;
                    // A separate .snap was loaded, or the first scene of a show was added.
                    if (value == "0") listEdited = true;
                }
            }
            else if (inWindow)
                counts[address] = counts.GetValueOrDefault(address) + 1;
            else if (at >= activeAt - Earlier)
                seenEarlier.Add(address);
        }
        var once = counts.Where(kv => kv.Value == 1).Select(kv => kv.Key).ToList();
        if (once.Count > Few) return Verdict.Loaded;
        if (!final) return null;
        if (once.Any(a => !seenEarlier.Contains(a))) return Verdict.Loaded;
        return once.Count > 0 || counts.Count > Few || listEdited ? Verdict.Unclear : Verdict.Saved;
    }
}
