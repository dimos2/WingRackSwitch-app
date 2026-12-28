using System.Globalization;
using System.Text.RegularExpressions;

namespace WingRackSwitch.Config;

/// <summary>
/// WING strips in the order of "/$ctl/$stat/selidx": 40 channels, 8 aux, 16 buses, 4 mains, 8 matrices.
/// A patch entry's channel is the 1-based strip number, so CH 1–40 keep their old numbers.
/// </summary>
/// <remarks>
/// FW 3.1 reports 76 strips (selidx position = index / 75) and CH 40 is index 39; the order past the
/// channels follows WING's strip order and is not yet checked on a live console.
/// </remarks>
public static partial class Strips
{
    public const int Inputs = 40;

    static readonly (string Label, string Node, int Count)[] Groups =
    {
        ("CH", "ch", Inputs),
        ("AUX", "aux", 8),
        ("BUS", "bus", 16),
        ("MAIN", "main", 4),
        ("MTX", "mtx", 8),
    };

    public static int Count { get; } = Groups.Sum(g => g.Count);

    /// <summary>Input channel counts offered in the patch header; one set some other way stays in the list.</summary>
    public static IReadOnlyList<int> InputChoices(int current) =>
        new[] { 8, 16, 24, 32, Inputs, current }.Distinct().Order().ToList();

    /// <summary>Patch rows: the first <paramref name="inputs"/> channels, then every other strip.</summary>
    public static IReadOnlyList<int> Rows(int inputs) =>
        Enumerable.Range(1, Math.Clamp(inputs, 1, Inputs)).Concat(Enumerable.Range(Inputs + 1, Count - Inputs)).ToList();

    public static bool InPatch(int strip, int inputs) => strip >= 1 && (strip <= inputs || strip > Inputs && strip <= Count);

    /// <summary>"CH 3", "BUS 2", "MTX 8".</summary>
    public static string Label(int strip) => Find(strip) is var (g, n) ? $"{g.Label} {n}" : $"#{strip}";

    /// <summary>
    /// "/bus/2/$name": the name the console shows. With "Link Customization to Source" (clink) on,
    /// it is the source's name, while "…/name" keeps the strip's own (checked live 2026-11-20).
    /// </summary>
    public static string NameAddress(int strip) => Find(strip) is var (g, n) ? $"/{g.Node}/{n}/$name" : "";

    /// <summary>Strip number for a name address such as "/mtx/3/$name".</summary>
    public static int? FromNameAddress(string address)
    {
        var m = NameAddressPattern().Match(address);
        if (!m.Success) return null;
        int n = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture), first = 1;
        foreach (var g in Groups)
        {
            if (g.Node == m.Groups[1].Value) return n >= 1 && n <= g.Count ? first + n - 1 : null;
            first += g.Count;
        }
        return null;
    }

    /// <summary>True when <paramref name="strip"/> starts a new group (AUX 1, BUS 1…).</summary>
    public static bool StartsGroup(int strip) => Find(strip) is (_, 1);

    static ((string Label, string Node, int Count) Group, int Number)? Find(int strip)
    {
        int first = 1;
        foreach (var g in Groups)
        {
            if (strip >= first && strip < first + g.Count) return (g, strip - first + 1);
            first += g.Count;
        }
        return null;
    }

    [GeneratedRegex(@"^/(ch|aux|bus|main|mtx)/(\d+)/\$name$")]
    private static partial Regex NameAddressPattern();
}
