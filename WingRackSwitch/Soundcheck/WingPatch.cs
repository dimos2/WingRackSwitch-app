using System.Globalization;
using System.Text.Json;
using static WingRackSwitch.Core.Lang;

namespace WingRackSwitch.Soundcheck;

/// <summary>A file the soundcheck could not read or write, with the text to show.</summary>
public sealed class SoundcheckException : Exception
{
    public SoundcheckException(string message) : base(message) { }
}

/// <summary>Where an output takes its signal: input group and number ("A", 17).</summary>
public readonly record struct WingSource(string Group, int Index)
{
    public string Label => $"{Group}{Index}";
}

/// <summary>An input as the console names it: mode "M" or "ST" (the odd input of a stereo pair), colour 0…12.</summary>
public sealed record WingInput(string Name = "", string Mode = "M", int Color = 0);

/// <summary>An input channel's main source, and whether it listens to ALT instead.</summary>
public sealed record WingChannel
{
    public string Name { get; init; } = "";
    public string Group { get; init; } = "OFF";
    public int Input { get; init; } = 1;
    public bool AltOn { get; init; }

    public WingSource? Source => WingPatch.InputGroups.Contains(Group) ? new WingSource(Group, Input) : null;
}

/// <summary>
/// One REAPER track per SoundGrid output with a source. <see cref="Output"/> is the first SoundGrid
/// output, the same number as the recording input of the driver.
/// </summary>
public sealed record WingTrack(int Output, bool Stereo, string Name, int Color, WingSource Source)
{
    public string OutputLabel => Stereo ? $"{Output}/{Output + 1}" : $"{Output}";
    public string SourceLabel => Stereo ? $"{Source.Label}/{Source.Index + 1}" : Source.Label;
}

/// <summary>
/// The part of a WING patch the soundcheck needs: what feeds each output and what each input is
/// called. A scene file (.snap) holds it as JSON whose tree mirrors the OSC addresses
/// (<c>ae_data.io.out.MOD.4.grp</c> ↔ <c>/io/out/MOD/4/grp</c>), so a file and the live console fill the same model.
/// </summary>
public sealed class WingPatch
{
    /// <summary>Output group → output number → source. Outputs fed from something other than an input (a bus send, a matrix) are left out.</summary>
    public Dictionary<string, Dictionary<int, WingSource>> Outputs { get; } = new();

    /// <summary>Input group → input number → name, mode, colour.</summary>
    public Dictionary<string, Dictionary<int, WingInput>> Inputs { get; } = new();

    public Dictionary<int, WingChannel> Channels { get; } = new();

    public const int ChannelCount = 40;

    /// <summary>Groups an output can take an input from, as WING names them.</summary>
    public static readonly HashSet<string> InputGroups = new(StringComparer.Ordinal)
        { "LCL", "AUX", "A", "B", "C", "SC", "USB", "CRD", "MOD", "PLAY", "AES", "USR", "OSC" };

    /// <summary>Output groups that carry the multitrack to the computer: module, expansion card, USB.</summary>
    public static readonly string[] OutputGroups = { "MOD", "CRD", "USB" };

    /// <summary>The largest output group (MOD and CRD have 64 outputs).</summary>
    public const int OutputsPerGroup = 64;

    public static int OutputCount(string group) => group == "USB" ? 48 : OutputsPerGroup;

    public static string GroupTitle(string group) => group switch
    {
        "MOD" => "Module",
        "CRD" => "ExpCrd",
        _ => group,
    };

    /// <summary>A copy to change, e.g. in tests.</summary>
    public WingPatch Clone()
    {
        var p = new WingPatch();
        foreach (var (g, outs) in Outputs) p.Outputs[g] = new Dictionary<int, WingSource>(outs);
        foreach (var (g, ins) in Inputs) p.Inputs[g] = new Dictionary<int, WingInput>(ins);
        foreach (var (n, c) in Channels) p.Channels[n] = c;
        return p;
    }

    /// <summary>Same outputs, inputs and channels: the plan made from both is the same.</summary>
    public bool SameAs(WingPatch? other)
    {
        if (other == null) return false;
        static bool Same<TK, TV>(Dictionary<TK, TV> a, Dictionary<TK, TV> b) where TK : notnull =>
            a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && EqualityComparer<TV>.Default.Equals(kv.Value, v));
        static bool SameNested<TV>(Dictionary<string, Dictionary<int, TV>> a, Dictionary<string, Dictionary<int, TV>> b) =>
            a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && Same(kv.Value, v));
        return SameNested(Outputs, other.Outputs) && SameNested(Inputs, other.Inputs) && Same(Channels, other.Channels);
    }

    /// <summary>Reads the patch out of a WING scene file.</summary>
    public static WingPatch Scene(string json)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            throw new SoundcheckException(L("Это не сцена WING", "Not a WING scene"));
        }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("ae_data", out var ae) || ae.ValueKind != JsonValueKind.Object
                || !ae.TryGetProperty("io", out var io) || io.ValueKind != JsonValueKind.Object)
                throw new SoundcheckException(L("Это не сцена WING", "Not a WING scene"));
            var p = new WingPatch();
            foreach (var (group, value) in Members(io, "out"))
            {
                foreach (var (n, conn) in Members(value))
                {
                    if (!int.TryParse(n, NumberStyles.Integer, CultureInfo.InvariantCulture, out int output)) continue;
                    if (Text(conn, "grp") is not { } g || Number(conn, "in") is not int i) continue;
                    p.SetOutput(group, output, g, i);
                }
            }
            var linked = new List<int>();
            if (ae.TryGetProperty("ch", out var chs))
            {
                foreach (var (n, ch) in Members(chs))
                {
                    if (!int.TryParse(n, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index)) continue;
                    if (ch.ValueKind != JsonValueKind.Object || !ch.TryGetProperty("in", out var inp) || inp.ValueKind != JsonValueKind.Object) continue;
                    var conn = Child(inp, "conn");
                    var set = Child(inp, "set");
                    bool altOn = set is { } s && s.TryGetProperty("altsrc", out var alt)
                        && (alt.ValueKind == JsonValueKind.True || (NumberOf(alt) ?? 0) != 0);
                    if (ch.TryGetProperty("clink", out var clink) && (clink.ValueKind == JsonValueKind.True || (NumberOf(clink) ?? 0) != 0))
                        linked.Add(index);
                    p.Channels[index] = new WingChannel
                    {
                        Name = Text(ch, "name") ?? "",
                        Group = (conn is { } c1 ? Text(c1, "grp") : null) ?? "OFF",
                        Input = (conn is { } c2 ? Number(c2, "in") : null) ?? 1,
                        AltOn = altOn,
                    };
                }
            }
            foreach (var (group, value) in Members(io, "in"))
            {
                foreach (var (n, info) in Members(value))
                {
                    if (!int.TryParse(n, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i) || info.ValueKind != JsonValueKind.Object) continue;
                    p.InputsOf(group)[i] = new WingInput(Text(info, "name") ?? "", Text(info, "mode") ?? "M", Number(info, "col") ?? 0);
                }
            }
            // "Link Customization to Source": the console shows the source's name, not the channel's own.
            foreach (int i in linked)
            {
                var c = p.Channels[i];
                p.Channels[i] = c with { Name = p.Inputs.TryGetValue(c.Group, out var ins) && ins.TryGetValue(c.Input, out var src) ? src.Name : "" };
            }
            return p;
        }
    }

    static IEnumerable<(string Name, JsonElement Value)> Members(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var child) ? Members(child) : Array.Empty<(string, JsonElement)>();

    static IEnumerable<(string Name, JsonElement Value)> Members(JsonElement e) =>
        e.ValueKind == JsonValueKind.Object ? e.EnumerateObject().Select(p => (p.Name, p.Value)).ToList() : new List<(string, JsonElement)>();

    static JsonElement? Child(JsonElement e, string name) =>
        e.TryGetProperty(name, out var c) && c.ValueKind == JsonValueKind.Object ? c : null;

    static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static int? Number(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? NumberOf(v) : null;

    static int? NumberOf(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Number => v.TryGetInt32(out int i) ? i : (int)v.GetDouble(),
        JsonValueKind.String => int.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int s) ? s : null,
        _ => null,
    };

    internal Dictionary<int, WingInput> InputsOf(string group)
    {
        if (!Inputs.TryGetValue(group, out var d)) Inputs[group] = d = new();
        return d;
    }

    internal void SetOutput(string outGroup, int output, string group, int input)
    {
        if (InputGroups.Contains(group) && input > 0)
        {
            if (!Outputs.TryGetValue(outGroup, out var d)) Outputs[outGroup] = d = new();
            d[output] = new WingSource(group, input);
        }
        else if (Outputs.TryGetValue(outGroup, out var d))
            d.Remove(output);
    }

    // ---------------------------------------------------------------- SoundGrid tracks

    /// <summary>The output group with the most outputs fed from inputs.</summary>
    public string? OutputGroup
    {
        get
        {
            string? best = null;
            int most = 0;
            foreach (var g in OutputGroups)
            {
                int n = Outputs.TryGetValue(g, out var d) ? d.Count : 0;
                if (n > most)
                {
                    most = n;
                    best = g;
                }
            }
            return best;
        }
    }

    /// <summary>
    /// One REAPER track per SoundGrid output with a source; a stereo input (odd input in "ST" mode
    /// on two neighbouring outputs) makes one stereo track.
    /// </summary>
    public List<WingTrack> Tracks(string group)
    {
        var outs = Outputs.TryGetValue(group, out var d) ? d : new Dictionary<int, WingSource>();
        var result = new List<WingTrack>();
        var skip = new HashSet<int>();
        foreach (int k in outs.Keys.OrderBy(k => k))
        {
            if (skip.Contains(k)) continue;
            var src = outs[k];
            var info = Inputs.TryGetValue(src.Group, out var ins) && ins.TryGetValue(src.Index, out var i) ? i : new WingInput();
            bool pairNext = outs.TryGetValue(k + 1, out var next) && next == new WingSource(src.Group, src.Index + 1);
            bool stereo = info.Mode == "ST" && src.Index % 2 == 1 && pairNext;
            if (stereo) skip.Add(k + 1);
            string name = info.Name.Length == 0 ? src.Label : info.Name;
            result.Add(new WingTrack(k, stereo, name, info.Color, src));
        }
        return result;
    }
}

/// <summary>Reading the patch from the live console: questions to ask and how to file the answers.</summary>
public static class WingPatchQuery
{
    public static IEnumerable<string> OutputAddresses(string group) =>
        Enumerable.Range(1, WingPatch.OutputCount(group)).SelectMany(n => new[] { $"/io/out/{group}/{n}/grp", $"/io/out/{group}/{n}/in" });

    public static IEnumerable<string> ChannelAddresses() =>
        Enumerable.Range(1, WingPatch.ChannelCount).SelectMany(n => new[]
        {
            $"/ch/{n}/$name", $"/ch/{n}/in/conn/grp", $"/ch/{n}/in/conn/in", $"/ch/{n}/in/set/altsrc",
        });

    /// <summary>Name, mode and colour of each source; switching needs only the mode (mono or stereo).</summary>
    public static readonly string[] InputFields = { "name", "mode", "col" };

    public static IEnumerable<string> InputAddresses(IEnumerable<WingSource> sources, IReadOnlyList<string>? fields = null) =>
        sources.OrderBy(s => s.Group, StringComparer.Ordinal).ThenBy(s => s.Index)
            .SelectMany(s => (fields ?? InputFields).Select(f => $"/io/in/{s.Group}/{s.Index}/{f}"));

    /// <summary>Builds the patch from answers by address.</summary>
    public static WingPatch Patch(IReadOnlyDictionary<string, string> answers)
    {
        var p = new WingPatch();
        var conns = new Dictionary<(string Group, int N), (string? Grp, int? Input)>();
        foreach (var (address, value) in answers)
        {
            var parts = address.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 3 && parts[0] == "ch" && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int n))
            {
                var c = p.Channels.TryGetValue(n, out var old) ? old : new WingChannel();
                c = string.Join('/', parts.Skip(2)) switch
                {
                    "$name" => c with { Name = value },
                    "in/conn/grp" => c with { Group = value },
                    "in/conn/in" => c with { Input = SoundcheckValue.Int(value) ?? c.Input },
                    "in/set/altsrc" => c with { AltOn = SoundcheckValue.Normal(value) == "1" },
                    _ => c,
                };
                p.Channels[n] = c;
                continue;
            }
            if (parts.Length != 5 || parts[0] != "io" || !int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int k)) continue;
            string g = parts[2];
            switch (parts[1], parts[4])
            {
                case ("out", "grp"):
                    conns[(g, k)] = conns.GetValueOrDefault((g, k)) with { Grp = value };
                    break;
                case ("out", "in"):
                    conns[(g, k)] = conns.GetValueOrDefault((g, k)) with { Input = SoundcheckValue.Int(value) };
                    break;
                case ("in", "name"):
                    p.InputsOf(g)[k] = (p.InputsOf(g).GetValueOrDefault(k) ?? new WingInput()) with { Name = value };
                    break;
                case ("in", "mode"):
                    p.InputsOf(g)[k] = (p.InputsOf(g).GetValueOrDefault(k) ?? new WingInput()) with { Mode = value };
                    break;
                case ("in", "col"):
                    p.InputsOf(g)[k] = (p.InputsOf(g).GetValueOrDefault(k) ?? new WingInput()) with { Color = SoundcheckValue.Int(value) ?? 0 };
                    break;
            }
        }
        foreach (var ((group, k), c) in conns)
            if (c.Grp is { } grp && c.Input is int input)
                p.SetOutput(group, k, grp, input);
        return p;
    }

    /// <summary>
    /// Inputs whose names and modes are asked next: what the outputs of <paramref name="groups"/> take,
    /// and the inputs of those groups that channels listen to (one of them may be half of a stereo pair).
    /// </summary>
    public static HashSet<WingSource> Sources(IReadOnlyDictionary<string, string> answers, IReadOnlyCollection<string> groups)
    {
        var p = Patch(answers);
        var result = groups.Where(p.Outputs.ContainsKey).SelectMany(g => p.Outputs[g].Values).ToHashSet();
        result.UnionWith(p.Channels.Values.Select(c => c.Source).OfType<WingSource>().Where(s => groups.Contains(s.Group)));
        return result;
    }

    /// <summary>What a switching plan needs and the console has not answered; a channel's name is not needed.</summary>
    public static List<string> Missing(IReadOnlyDictionary<string, string> answers)
    {
        var groups = WingPatch.OutputGroups;
        return groups.SelectMany(OutputAddresses)
            .Concat(ChannelAddresses().Where(a => !a.EndsWith("/$name", StringComparison.Ordinal)))
            .Concat(InputAddresses(Sources(answers, groups), new[] { "mode" }))
            .Where(a => !answers.ContainsKey(a)).ToList();
    }
}
