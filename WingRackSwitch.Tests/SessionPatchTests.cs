using WingRackSwitch.Config;
using WingRackSwitch.Core;
using WingRackSwitch.ProLink;

namespace WingRackSwitch.Tests;

/// <summary>Each SuperRack session has its own patch; the same checks as mac/Tests.</summary>
public class SessionPatchTests
{
    static List<RackInfo> Racks(params string[] names) => names.Select((n, i) => new RackInfo(i, n, i)).ToList();
    static PatchEntry E(int ch, int rack, string name) => new() { Channel = ch, RackIndex = rack, RackName = name };
    static string Show(IEnumerable<PatchEntry> p) => string.Join(" ", p.Select(e => $"{e.Channel}:{e.RackIndex}:{e.RackName}"));

    static readonly List<RackInfo> Mine = Racks("Kick", "Vox", "Rack 3");
    static readonly List<RackInfo> His = Racks("Mix", "FX", "Rack 3");
    static readonly SessionPatch.Base From = new(@"C:\a.sprk", new() { E(1, 0, "Kick"), E(2, 1, "Vox"), E(3, 2, "Rack 3") }, Mine);

    static string Fit(string? session, List<RackInfo> racks, Dictionary<string, List<PatchEntry>>? stored = null) =>
        Show(SessionPatch.PatchFor(From, session, racks, stored ?? new()));

    [Fact]
    public void PatchForSession()
    {
        string all = Show(From.Patch);
        Assert.Equal("", Fit(@"C:\b.sprk", His));
        Assert.Equal("65:0:Mix", Fit(@"C:\b.sprk", His, new() { [@"C:\b.sprk"] = new() { E(65, 0, "Mix") } }));
        Assert.Equal(all, Fit(@"C:\b.sprk", Mine));
        Assert.Equal("2:0:Vox", Fit(@"C:\b.sprk", Racks("Vox", "Bass")));
        Assert.Equal("", Fit("", Racks("Rack 1"), new() { [""] = From.Patch }));
        Assert.Equal("1:1:Kick 2:0:Vox 3:2:Rack 3", Fit(@"C:\a.sprk", Racks("Vox", "Kick", "Rack 3")));
        Assert.StartsWith("1:0:Kick In ", Fit(@"C:\a.sprk", Racks("Kick In", "Vox", "Rack 3")));
        // Another rack at the same place does not take over.
        Assert.StartsWith("1:0:Kick ", Fit(@"C:\a.sprk", new() { new RackInfo(0, "Mix", 30), Mine[1], Mine[2] }));
        Assert.Equal(all, Fit(null, Mine));
    }

    [Fact]
    public void SessionsKeepTheirPatchWhileSuperRackLoads()
    {
        var c = new AppConfig { KnownRacks = Mine.ToList(), Patch = SessionPatch.Copy(From.Patch) };
        var p = new SessionPatch(c);
        var now = new DateTime(2026, 12, 26);
        string own = Show(c.Patch);
        const string a = @"C:\a.sprk", b = @"C:\b.sprk";

        // The patch made before there were several goes to the first session.
        Assert.True(p.Fit(a, Mine, now));
        Assert.True(p.Settle(now += TimeSpan.FromSeconds(5)));
        Assert.Equal((a, own), (c.PatchSession, Show(c.Patch)));

        // The path at once, the racks 6 s later.
        void Open(string session, List<RackInfo> racks)
        {
            Assert.True(p.Fit(session, c.KnownRacks.ToList(), now));
            Assert.False(p.Settle(now += TimeSpan.FromSeconds(6)));
            Assert.True(p.Unsettled);
            Assert.True(p.Fit(session, racks, now));
            Assert.True(p.Settle(now += TimeSpan.FromSeconds(5)));
            Assert.False(p.Unsettled);
        }
        Open(b, His);
        Assert.Empty(c.Patch);
        p.BeginEdit();
        c.Patch.Add(E(65, 0, "Mix"));
        for (int i = 0; i < 3; i++)
        {
            Open(a, Mine);
            Assert.Equal(own, Show(c.Patch));
            Open(b, His);
            Assert.Equal("65:0:Mix", Show(c.Patch));
        }

        // The racks first, the path a moment later.
        Assert.True(p.Fit(b, Mine, now));
        Assert.True(p.Fit(a, Mine, now += TimeSpan.FromSeconds(1)));
        Assert.True(p.Settle(now += TimeSpan.FromSeconds(31)));
        Assert.Equal((own, "65:0:Mix"), (Show(c.Patch), Show(c.SessionPatches[b])));

        // "Save as": no racks come.
        Assert.True(p.Fit(@"C:\c.sprk", Mine, now));
        Assert.True(p.Settle(now += TimeSpan.FromSeconds(31)));
        Assert.Equal((own, own), (Show(c.Patch), Show(c.SessionPatches[a])));

        // Undo after another session was opened.
        p.Restore(new() { E(9, 1, "Vox") }, a);
        Assert.Equal((own, "9:1:Vox"), (Show(c.Patch), Show(c.SessionPatches[a])));
    }

    /// <summary>Two channels swap names on WING: the racks are renamed one by one, the patch stays with the racks.</summary>
    [Fact]
    public void SwappedNamesKeepTheRacks()
    {
        const string a = @"C:\a.sprk";
        AppConfig Fresh() => new() { PatchSession = a, KnownRacks = Mine.ToList(), Patch = new() { E(1, 0, "Kick"), E(2, 1, "Vox") } };
        var half = Racks("Vox", "Vox", "Rack 3");
        var swapped = Racks("Vox", "Kick", "Rack 3");
        var now = new DateTime(2026, 12, 28);
        foreach (int pause in new[] { 1, 10 })
        {
            var c = Fresh();
            var p = new SessionPatch(c);
            Assert.True(p.Fit(a, half, now, new Dictionary<int, string> { [0] = "Vox", [1] = "Kick" }));
            // Settled in between or not.
            p.Settle(now + TimeSpan.FromSeconds(pause));
            Assert.True(p.Fit(a, swapped, now + TimeSpan.FromSeconds(pause), new Dictionary<int, string> { [1] = "Kick" }));
            Assert.Equal("1:0:Vox 2:1:Kick", Show(c.Patch));
        }
        // Moved in SuperRack's window: the patch follows the names.
        var moved = Fresh();
        Assert.True(new SessionPatch(moved).Fit(a, swapped, now, new Dictionary<int, string>()));
        Assert.Equal("1:1:Kick 2:0:Vox", Show(moved.Patch));
    }

    [Fact]
    public void SessionPatchesAreSaved()
    {
        var c = new AppConfig { PatchSession = @"C:\a.sprk", SessionPatches = new() { [@"C:\b.sprk"] = new() { E(65, 0, "Mix") } } };
        var back = System.Text.Json.JsonSerializer.Deserialize<AppConfig>(System.Text.Json.JsonSerializer.Serialize(c))!;
        Assert.Equal((@"C:\a.sprk", "65:0:Mix"), (back.PatchSession, Show(back.SessionPatches[@"C:\b.sprk"])));
    }

    [Fact]
    public void PreferencesFileByEdition()
    {
        Assert.Equal("SoundGrid", SuperRackPrefs.Edition("SPRK.Mixer SoundGrid.preferences"));
        Assert.Equal("Performer", SuperRackPrefs.Edition("SPRKP.Mixer.preferences"));
        Assert.Null(SuperRackPrefs.Edition("SoundGrid.Driver.preferences"));
    }
}
