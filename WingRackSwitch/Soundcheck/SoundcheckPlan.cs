using System.Globalization;
using static WingRackSwitch.Core.Lang;

namespace WingRackSwitch.Soundcheck;

/// <summary>OSC values as WING sends them back: compared loosely, written in the right type.</summary>
public static class SoundcheckValue
{
    /// <summary>"19", "19.0" → "19"; "ON"/"true" → "1", "OFF"/"false" → "0"; text in capitals.</summary>
    public static string Normal(string v)
    {
        string t = v.Trim();
        if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && Math.Round(d) == d)
            return ((long)d).ToString(CultureInfo.InvariantCulture);
        return t.ToUpperInvariant() switch
        {
            "ON" or "TRUE" or "T" => "1",
            "OFF" or "FALSE" or "F" => "0",
            var u => u,
        };
    }

    public static bool Same(string? a, string? b) => a != null && b != null && Normal(a) == Normal(b);

    public static int? Int(string v)
    {
        if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i)) return i;
        return double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? (int)d : null;
    }

    /// <summary>The argument to write: a number as int, anything else as text.</summary>
    public static object Arg(string v) => Int(v.Trim()) is int i ? i : v;
}

public enum SoundcheckMode
{
    /// <summary>An output that feeds a rack takes the playback instead of the stage source.</summary>
    Rack,

    /// <summary>No rack: the channel's own source is the playback instead of the stage input.</summary>
    Channel,

    /// <summary>Another track records the same source; the console hears that one.</summary>
    Same,

    /// <summary>Nothing on the console takes this source.</summary>
    None,
}

/// <summary>How one track plays back in the soundcheck.</summary>
/// <param name="SameAs">With <see cref="SoundcheckMode.Same"/>: the track that plays, "USB 7".</param>
/// <param name="Racks">Outputs into the racks that switch to the playback: "MOD 7/8".</param>
/// <param name="Channels">Channels that will hear the playback: the rack returns, then the channels switched themselves.</param>
/// <param name="Playback">First playback input in the recording's group (X+k−1).</param>
public sealed record SoundcheckRow(WingTrack Track, SoundcheckMode Mode, string SameAs, string Racks, IReadOnlyList<int> Channels,
    string ChannelNames, int Playback, string? Problem)
{
    public string PlaybackLabel => Track.Stereo ? $"{Playback}/{Playback + 1}" : $"{Playback}";

    /// <summary>Heard on the console: counted in "N instruments from playback".</summary>
    public bool Plays => Mode is SoundcheckMode.Rack or SoundcheckMode.Channel;
}

/// <summary>What entering the soundcheck writes (addresses and values in write order), and what can go wrong.</summary>
public sealed record SoundcheckPlan(string Group, int FirstPlayback, IReadOnlyList<SoundcheckRow> Rows,
    IReadOnlyList<(string Address, string Value)> Writes, IReadOnlyList<string> Problems)
{
    public bool CanEnter => Problems.Count == 0 && Writes.Count > 0;

    /// <summary>Addresses one plan writes and the other does not, or writes with another value; in write order.</summary>
    public static List<string> Differences(SoundcheckPlan a, SoundcheckPlan b)
    {
        static string Key((string Address, string Value) w) => $"{w.Address}={SoundcheckValue.Normal(w.Value)}";
        var pa = a.Writes.Select(Key).ToHashSet();
        var pb = b.Writes.Select(Key).ToHashSet();
        var result = new List<string>();
        foreach (var w in a.Writes.Concat(b.Writes))
        {
            string key = Key(w);
            if (pa.Contains(key) != pb.Contains(key) && !result.Contains(w.Address)) result.Add(w.Address);
        }
        return result;
    }

    /// <summary>
    /// One rule: whatever takes a recorded stage input takes its recording instead. <paramref name="group"/>
    /// carries the recording; the racks may sit on the same group or on another one (recording on USB,
    /// SuperRack on MOD). Switched are the outputs into the racks and the channels' main sources.
    /// Inputs that are not recorded, buses and ALT stay as they are.
    /// </summary>
    public static SoundcheckPlan Make(WingPatch patch, string group, int firstPlayback)
    {
        var rows = new List<SoundcheckRow>();
        var writes = new List<(string, string)>();
        var problems = new List<string>();
        var channels = patch.Channels.Keys.OrderBy(n => n).ToList();
        // Inputs of the group already taken by rack returns (any channel's main source).
        var taken = new Dictionary<int, int>();
        foreach (int n in channels)
        {
            var c = patch.Channels[n];
            if (c.Group != group) continue;
            taken[c.Input] = n;
            // A channel on a stereo pair (1/2, 3/4…) hears both inputs.
            if (patch.Inputs.TryGetValue(group, out var ins) && ins.TryGetValue(c.Input, out var input) && input.Mode == "ST")
                taken.TryAdd(c.Input % 2 == 1 ? c.Input + 1 : c.Input - 1, n);
        }
        // Other output groups with racks behind them: some channel listens to what comes back.
        var rackGroups = WingPatch.OutputGroups.Where(g => g != group && patch.Channels.Values.Any(c => c.Group == g)).ToList();

        string Names(IEnumerable<int> chs) => string.Join(", ", chs.Select(n =>
        {
            string name = patch.Channels.TryGetValue(n, out var c) ? c.Name : "";
            return name.Length == 0 ? $"CH{n}" : $"CH{n} {name}";
        }));
        List<int> Returns(IEnumerable<WingSource> outs) =>
            channels.Where(n => patch.Channels[n].Source is { } s && outs.Contains(s)).ToList();

        int count = WingPatch.OutputCount(group);
        // Which track already plays a source: a second recording of it changes nothing.
        var playedBy = new Dictionary<WingSource, WingTrack>();
        foreach (var t in patch.Tracks(group))
        {
            int p = firstPlayback + t.Output - 1;
            // The two sides of a stereo track, each with its own recording output and playback input.
            var sides = Enumerable.Range(0, t.Stereo ? 2 : 1)
                .Select(i => (Source: new WingSource(t.Source.Group, t.Source.Index + i), Out: new WingSource(group, t.Output + i), Slot: p + i)).ToList();
            // Outputs to switch, each with the playback input it takes.
            var outs = new List<(WingSource Out, int Slot)>();
            // Racks fed by the recording outputs themselves (SuperRack Performer on USB, or all on MOD).
            var hearing = Returns(sides.Select(s => s.Out));
            if (hearing.Count > 0) outs.AddRange(sides.Select(s => (s.Out, s.Slot)));
            // A rack return or the playback itself is not a stage input: only its own outputs above.
            bool stage = t.Source.Group != group && !rackGroups.Contains(t.Source.Group);
            var earlier = stage ? sides.Select(s => playedBy.GetValueOrDefault(s.Source)).FirstOrDefault(x => x != null) : null;
            var direct = new List<(int Channel, int Slot)>();
            if (stage && earlier == null)
            {
                foreach (string g in rackGroups)
                {
                    if (!patch.Outputs.TryGetValue(g, out var fed)) continue;
                    foreach (var (o, src) in fed.OrderBy(kv => kv.Key))
                        foreach (var side in sides.Where(s => s.Source == src)) outs.Add((new WingSource(g, o), side.Slot));
                }
                hearing = Returns(outs.Select(o => o.Out));
                foreach (int n in channels)
                    foreach (var side in sides.Where(s => s.Source == patch.Channels[n].Source)) direct.Add((n, side.Slot));
                foreach (var side in sides) playedBy[side.Source] = t;
            }
            var mode = outs.Count > 0 ? SoundcheckMode.Rack : direct.Count > 0 ? SoundcheckMode.Channel
                : earlier != null ? SoundcheckMode.Same : SoundcheckMode.None;
            string sameAs = mode == SoundcheckMode.Same ? $"{group} {earlier!.OutputLabel}" : "";
            var chs = hearing.Concat(direct.Select(d => d.Channel)).ToList();

            string? problem = null;
            if (mode is SoundcheckMode.Rack or SoundcheckMode.Channel)
            {
                string place = string.Join("/", sides.Select(s => s.Slot));
                if (sides.Any(s => s.Slot > count || s.Slot < 1))
                    problem = L($"вход воспроизведения {group} {place} за пределами 1…{count}", $"playback input {group} {place} is outside 1…{count}");
                else if (sides.Select(s => s.Slot).FirstOrDefault(taken.ContainsKey) is int busy and > 0)
                    problem = L($"вход {group} {busy} уже занят: {Names(new[] { taken[busy] })}", $"input {group} {busy} is already used: {Names(new[] { taken[busy] })}");
                else if (direct.Count > 0 && t.Stereo && p % 2 == 0)
                    // The channel takes the playback input's mode, and WING pairs inputs 1/2, 3/4…
                    problem = L($"стерео {group} {place} — не пара на пульте, пары начинаются с нечётного входа",
                                $"stereo {group} {place} is not a pair on the console, pairs start on an odd input");
                else if (chs.FirstOrDefault(n => patch.Channels[n].AltOn) is int alt and > 0)
                    // On ALT the channel would not hear its main source.
                    problem = L($"канал на ALT: {Names(new[] { alt })}", $"the channel is on ALT: {Names(new[] { alt })}");
            }
            rows.Add(new SoundcheckRow(t, mode, sameAs, Labels(outs.Select(o => o.Out)), chs, Names(chs), p, problem));
            if (problem != null)
            {
                problems.Add($"{t.Name}: {problem}");
                continue;
            }
            foreach (var (o, slot) in outs)
            {
                writes.Add(($"/io/out/{o.Group}/{o.Index}/grp", group));
                writes.Add(($"/io/out/{o.Group}/{o.Index}/in", slot.ToString(CultureInfo.InvariantCulture)));
            }
            if (direct.Count > 0)
            {
                // The mode belongs to the pair and is set on its odd input: a stereo track in ST, a mono one in M.
                writes.Add((ModeAddress(group, p), t.Stereo ? "ST" : "M"));
                foreach (var (n, slot) in direct)
                {
                    writes.Add(($"/ch/{n}/in/conn/grp", group));
                    writes.Add(($"/ch/{n}/in/conn/in", slot.ToString(CultureInfo.InvariantCulture)));
                }
            }
        }
        return new SoundcheckPlan(group, firstPlayback, rows, writes, problems);
    }

    /// <summary>"MOD 7/8, MOD 20": neighbouring outputs of one group together.</summary>
    static string Labels(IEnumerable<WingSource> outs)
    {
        var runs = new List<(string Group, List<int> Numbers)>();
        foreach (var o in outs)
        {
            if (runs.Count > 0 && runs[^1].Group == o.Group && runs[^1].Numbers[^1] == o.Index - 1) runs[^1].Numbers.Add(o.Index);
            else runs.Add((o.Group, new List<int> { o.Index }));
        }
        return string.Join(", ", runs.Select(r => $"{r.Group} {string.Join("/", r.Numbers)}"));
    }

    /// <summary>The mode of input <paramref name="n"/>'s pair: "/io/in/USB/31/mode" for 31 and 32.</summary>
    public static string ModeAddress(string group, int n) => $"/io/in/{group}/{(n % 2 == 1 ? n : n - 1)}/mode";
}

public enum SoundcheckLook
{
    Live,
    Soundcheck,
    Mixed,
    Unknown,
}

/// <summary>
/// The soundcheck in progress, kept in config.json so a restart can still go back to the live patch.
/// <see cref="Order"/>: addresses in the order they were written; <see cref="Saved"/>: what they held
/// before (the live patch); <see cref="Applied"/>: what the soundcheck wrote.
/// </summary>
public sealed class SoundcheckState
{
    public string Group { get; set; } = "";
    public int FirstPlayback { get; set; }
    public List<string> Order { get; set; } = new();
    public Dictionary<string, string> Saved { get; set; } = new();
    public Dictionary<string, string> Applied { get; set; } = new();

    /// <summary>Entering: the values the plan writes over what the console has now. Null when an address is unknown.</summary>
    public static SoundcheckState? Enter(SoundcheckPlan plan, IReadOnlyDictionary<string, string> current)
    {
        var st = new SoundcheckState { Group = plan.Group, FirstPlayback = plan.FirstPlayback };
        foreach (var (address, value) in plan.Writes)
        {
            if (st.Applied.ContainsKey(address)) continue;
            if (!current.TryGetValue(address, out var now)) return null;
            st.Saved[address] = now;
            st.Applied[address] = value;
            st.Order.Add(address);
        }
        return st;
    }

    /// <summary>What entering writes: each address once, with the value kept in Applied; what the console
    /// already holds is not written again.</summary>
    public List<(string Address, string Value)> Writes() =>
        Order.Where(a => Applied.ContainsKey(a) && !SoundcheckValue.Same(Saved.GetValueOrDefault(a), Applied[a]))
             .Select(a => (a, Applied[a])).ToList();

    /// <summary>Leaving: what to write back (reverse order), and the addresses changed by hand meanwhile, which are left alone.
    /// A value the soundcheck did not change is not written again.</summary>
    public (List<(string Address, string Value)> Writes, List<string> Changed) Exit(IReadOnlyDictionary<string, string> current)
    {
        var writes = new List<(string, string)>();
        var changed = new List<string>();
        for (int i = Order.Count - 1; i >= 0; i--)
        {
            string a = Order[i];
            if (!Saved.TryGetValue(a, out var was)) continue;
            string? now = current.GetValueOrDefault(a);
            if (SoundcheckValue.Same(now, Applied.GetValueOrDefault(a)))
            {
                if (!SoundcheckValue.Same(was, Applied.GetValueOrDefault(a))) writes.Add((a, was));
            }
            else if (!SoundcheckValue.Same(now, was))
                changed.Add(a);
        }
        return (writes, changed);
    }

    /// <summary>What the console shows now, by its answers.</summary>
    public SoundcheckLook Look(IReadOnlyDictionary<string, string> current)
    {
        bool allApplied = true, allSaved = true;
        foreach (string a in Order)
        {
            if (!current.TryGetValue(a, out var now)) return SoundcheckLook.Unknown;
            if (!SoundcheckValue.Same(now, Applied.GetValueOrDefault(a))) allApplied = false;
            if (!SoundcheckValue.Same(now, Saved.GetValueOrDefault(a))) allSaved = false;
        }
        return allApplied ? SoundcheckLook.Soundcheck : allSaved ? SoundcheckLook.Live : SoundcheckLook.Mixed;
    }
}
