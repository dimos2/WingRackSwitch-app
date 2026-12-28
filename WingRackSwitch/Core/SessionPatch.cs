using System.Text.RegularExpressions;
using WingRackSwitch.Config;
using WingRackSwitch.ProLink;

namespace WingRackSwitch.Core;

/// <summary>
/// The patch belongs to the SuperRack session: each .sprk has its own channel → rack list.
/// <see cref="AppConfig.Patch"/> is the list of the session in <see cref="AppConfig.PatchSession"/>;
/// the lists of the other sessions wait in <see cref="AppConfig.SessionPatches"/>. SuperRack writes
/// the new session's path when it starts loading and sends the racks 5–6 s later (live on mac,
/// 2026-12-26). Until both are in, the patch is worked out anew from what it was before, so racks of
/// one session cannot spoil the patch of another. Not thread-safe: the caller holds its lock.
/// </summary>
internal sealed class SessionPatch
{
    /// <summary>Key of the patch used with a SuperRack on another computer: its session is not known here.</summary>
    public const string Remote = "@remote";

    /// <summary>No change for this long means the racks and the session belong together.</summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromSeconds(4);

    /// <summary>How long to wait for the racks after the session changed. None come after "Save as".</summary>
    public static readonly TimeSpan RacksWait = TimeSpan.FromSeconds(30);

    /// <summary>The patch and the racks as they were before SuperRack started to change.</summary>
    internal sealed record Base(string? Session, List<PatchEntry> Patch, IReadOnlyList<RackInfo> Racks);

    readonly AppConfig _config;
    Base? _base;
    bool _awaitingRacks;
    DateTime _changedAt;

    public SessionPatch(AppConfig config) => _config = config;

    /// <summary>It is not settled yet which racks and which session belong together.</summary>
    public bool Unsettled => _base != null || _awaitingRacks;

    /// <summary>
    /// Brings the patch in line with the session ("" for one without a file, null when it cannot be
    /// read) and the racks SuperRack has now. <paramref name="sentNames"/>: renames this app has sent,
    /// by rack index. Returns true when something changed.
    /// </summary>
    public bool Fit(string? session, IReadOnlyList<RackInfo> racks, DateTime now, IReadOnlyDictionary<int, string>? sentNames = null)
    {
        bool newRacks = !racks.SequenceEqual(_config.KnownRacks);
        bool newSession = session != null && session != _config.PatchSession;
        if (racks.Count == 0 || (!newRacks && !newSession)) return false;

        _base ??= new Base(_config.PatchSession, Copy(_config.Patch), _awaitingRacks ? Array.Empty<RackInfo>() : _config.KnownRacks.ToList());
        if (sentNames != null) _base = ApplyRenames(_base, sentNames, racks);
        if (newSession && _config.PatchSession != null) _awaitingRacks = true;
        // The racks seen before the change may be sent once more while the session loads.
        if (newRacks) _awaitingRacks = false;
        _changedAt = now;

        var patch = PatchFor(_base, session, racks, _config.SessionPatches);
        if (_base.Session is { Length: > 0 } old) _config.SessionPatches[old] = Copy(_base.Patch);
        _config.Patch = patch;
        _config.PatchSession = session ?? _base.Session;
        _config.KnownRacks = racks.ToList();
        return true;
    }

    /// <summary>Returns true once, when the racks and the session have come to rest.</summary>
    public bool Settle(DateTime now)
    {
        if (!Unsettled || now - _changedAt < (_awaitingRacks ? RacksWait : Quiet)) return false;
        _base = null;
        _awaitingRacks = false;
        return true;
    }

    /// <summary>The user is about to change the patch: what is on the screen now is what they mean.</summary>
    public void BeginEdit() => _base = null;

    /// <summary>Undo: the patch goes back to the session it was taken from, even if another one is open now.</summary>
    public void Restore(List<PatchEntry> patch, string? session)
    {
        if (session == _config.PatchSession)
        {
            BeginEdit();
            _config.Patch = Copy(patch);
        }
        else if (session is { Length: > 0 })
        {
            _config.SessionPatches[session] = Copy(patch);
        }
    }

    internal static List<PatchEntry> PatchFor(Base from, string? session, IReadOnlyList<RackInfo> racks,
                                              IReadOnlyDictionary<string, List<PatchEntry>> stored)
    {
        // Same session; or the very first one, which takes the patch made before there were several.
        if (session == null || from.Session == null || session == from.Session) return Follow(from.Patch, from.Racks, racks);
        if (session.Length > 0 && stored.TryGetValue(session, out var known)) return Follow(known, Array.Empty<RackInfo>(), racks);
        // Saved under a new name: the racks are the same.
        if (from.Racks.Select(r => r.Name).SequenceEqual(racks.Select(r => r.Name))) return Copy(from.Patch);
        return from.Patch
            .Where(e => !IsDefaultName(e.RackName) && Unique(e.RackName, racks) != null)
            .Select(e => Entry(e.Channel, Unique(e.RackName, racks)!))
            .ToList();
    }

    /// <summary>
    /// Follows racks that were moved (same name) or renamed (same place and inputs). Anything else is
    /// left as it was: the rack may be back with the next list.
    /// </summary>
    internal static List<PatchEntry> Follow(IEnumerable<PatchEntry> patch, IReadOnlyList<RackInfo> old, IReadOnlyList<RackInfo> racks) =>
        patch.Select(e =>
        {
            if (Unique(e.RackName, racks) is { } moved) return Entry(e.Channel, moved);
            var was = old.FirstOrDefault(r => r.Index == e.RackIndex);
            var now = racks.FirstOrDefault(r => r.Index == e.RackIndex);
            return was != null && now != null && was.Name == e.RackName && now.FirstInput == was.FirstInput && now.Inputs == was.Inputs
                ? Entry(e.Channel, now)
                : Copy(e);
        }).ToList();

    /// <summary>
    /// Racks this utility has just renamed itself are the same racks, even when two of them have
    /// swapped names: without this the patch would follow the names to the other rack.
    /// </summary>
    internal static Base ApplyRenames(Base start, IReadOnlyDictionary<int, string> sent, IReadOnlyList<RackInfo> seen)
    {
        var patch = start.Patch;
        var racks = start.Racks.ToList();
        foreach (var (index, name) in sent)
        {
            int i = racks.FindIndex(r => r.Index == index);
            if (i < 0 || seen.FirstOrDefault(r => r.Index == index) is not { } now || now.Name != name
                || now.FirstInput != racks[i].FirstInput || now.Inputs != racks[i].Inputs) continue;
            string old = racks[i].Name;
            patch = patch.Select(e => e.RackIndex == index && e.RackName == old ? Entry(e.Channel, now) : e).ToList();
            racks[i] = now;
        }
        return start with { Patch = patch, Racks = racks };
    }

    static RackInfo? Unique(string name, IReadOnlyList<RackInfo> racks)
    {
        var found = racks.Where(r => r.Name == name).Take(2).ToList();
        return found.Count == 1 ? found[0] : null;
    }

    /// <summary>"Rack 7": every session has one, so the name says nothing.</summary>
    static bool IsDefaultName(string name) => Regex.IsMatch(name, @"^Rack \d+$");

    static PatchEntry Entry(int channel, RackInfo rack) => new() { Channel = channel, RackIndex = rack.Index, RackName = rack.Name };
    static PatchEntry Copy(PatchEntry e) => new() { Channel = e.Channel, RackIndex = e.RackIndex, RackName = e.RackName };
    internal static List<PatchEntry> Copy(IEnumerable<PatchEntry> patch) => patch.Select(Copy).ToList();
}
