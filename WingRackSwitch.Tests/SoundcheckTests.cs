using System.Buffers.Binary;
using System.IO;
using WingRackSwitch.Osc;
using WingRackSwitch.Reaper;
using WingRackSwitch.Soundcheck;

namespace WingRackSwitch.Tests;

/// <summary>Soundcheck and REAPER logic; the same checks as in mac/Tests.</summary>
public class SoundcheckTests
{
    const string SceneJson = """
        {"ae_data":{"io":{"out":{"MOD":{"1":{"grp":"A","in":17},"2":{"grp":"A","in":18},"4":{"grp":"A","in":19},"25":{"grp":"SEND","in":25}},
        "CRD":{"1":{"grp":"OFF","in":1}}},"in":{"A":{"17":{"name":"Oh","mode":"ST","col":7},"18":{"name":"Oh","mode":"ST","col":7},
        "19":{"name":"Kick","mode":"M","col":7}}}}}}
        """;

    const string PlanScene = """
        {"ae_data":{"io":{"out":{"MOD":{"1":{"grp":"A","in":17},"2":{"grp":"A","in":18},"4":{"grp":"A","in":19},"10":{"grp":"A","in":6}}},
        "in":{"A":{"17":{"name":"Oh","mode":"ST"},"18":{"name":"Oh","mode":"ST"},"19":{"name":"Kick","mode":"M"},"6":{"name":"Bass","mode":"M"}}}},
        "ch":{"15":{"name":"Bass","in":{"conn":{"grp":"A","in":6,"altgrp":"OFF","altin":1},"set":{"altsrc":false}}},
        "19":{"name":"Kick","in":{"conn":{"grp":"A","in":19,"altgrp":"OFF","altin":1},"set":{"altsrc":false}}},
        "25":{"name":"Kick W","in":{"conn":{"grp":"MOD","in":4,"altgrp":"OFF","altin":1},"set":{"altsrc":false}}},
        "30":{"name":"Oh W","in":{"conn":{"grp":"MOD","in":1,"altgrp":"OFF","altin":1},"set":{"altsrc":false}}}}}}
        """;

    [Fact]
    public void TracksFromScene()
    {
        var scene = WingPatch.Scene(SceneJson);
        Assert.Equal("MOD", scene.OutputGroup);
        var st = scene.Tracks("MOD");
        Assert.Equal(new[] { "Oh", "Kick" }, st.Select(t => t.Name));
        Assert.True(st[0].Stereo);
        Assert.False(st[1].Stereo);
        Assert.Equal(4, st[1].Output);
        Assert.Equal(new[] { 1024, 3 }, st.Select(t => ReaperBuild.Input(t.Output, t.Stereo)));
        Assert.Throws<SoundcheckException>(() => WingPatch.Scene("{}"));
        Assert.Throws<SoundcheckException>(() => WingPatch.Scene("not json"));
    }

    [Fact]
    public void LinkedChannelName()
    {
        // "Link Customization to Source" (clink): the channel shows its source's name, not its own.
        var linked = WingPatch.Scene(PlanScene.Replace("\"19\":{\"name\":\"Kick\",\"in\":", "\"19\":{\"name\":\"Own\",\"clink\":true,\"in\":"));
        Assert.Equal("Kick", linked.Channels[19].Name);
        Assert.Equal("Bass", linked.Channels[15].Name);
        var live = WingPatchQuery.Patch(new Dictionary<string, string> { ["/ch/3/$name"] = "Vox", ["/ch/3/name"] = "Own" });
        Assert.Equal("Vox", live.Channels[3].Name);
    }

    [Fact]
    public void PatchFromConsoleAnswers()
    {
        var live = WingPatchQuery.Patch(new Dictionary<string, string>
        {
            ["/io/out/MOD/4/grp"] = "A", ["/io/out/MOD/4/in"] = "19", ["/io/in/A/19/name"] = "Kick", ["/io/in/A/19/mode"] = "M",
        });
        Assert.Equal(new[] { "Kick" }, live.Tracks("MOD").Select(t => t.Name));
        Assert.Equal(96, WingPatchQuery.OutputAddresses("USB").Count());
        Assert.Equal("ExpCrd", WingPatch.GroupTitle("CRD"));
    }

    [Fact]
    public void SoundcheckCopy()
    {
        var st = WingPatch.Scene(SceneJson).Tracks("MOD");
        string mix = string.Join("\r\n", "<REAPER_PROJECT 0.1 \"7.0\" 0", "  MASTERHWOUT 0 0 1 0 0 0 0 -1",
            "  <TRACK {A}", "    NAME Kick", "    REC 1 3 1 0 0 0 0 0", "    MAINSEND 1 0", "    <ITEM", "    >", "  >",
            "  <TRACK {B}", "    NAME Verb", "    REC 0 0 1 0 0 0 0 0", "    MAINSEND 1 0", "  >", ">");
        var (copy, lines) = ReaperBuild.SoundcheckCopy(mix, st);
        Assert.Contains("  MASTERHWOUT\r\n", copy);
        Assert.Contains("    REC 0 3 0 0 0 0 0 0\r\n    MAINSEND 0 0\r\n    HWOUT 1027 0 1 0 0 0 0 -1:U -1", copy);
        Assert.Contains("    NAME Verb\r\n    REC 0 0 0 0 0 0 0 0\r\n    MAINSEND 0 0\r\n  >", copy);
        Assert.DoesNotContain("HWOUT 1024", copy);
        Assert.Equal(new[] { "4", "-" }, lines.Select(l => l.Output ?? "-"));
        Assert.False(lines[0].Warning);
        // Another name on the console: the track would play into someone else's channel.
        Assert.True(ReaperBuild.SoundcheckCopy(mix.Replace("NAME Kick", "NAME Snare"), st).Lines[0].Warning);
        var (usbCopy, usbLines) = ReaperBuild.SoundcheckCopy(mix, st, shift: 22, group: "USB");
        Assert.Contains("HWOUT 1049 0 1", usbCopy);
        Assert.Equal("26", usbLines[0].Output);
        // Past USB 48: no output; the missing source is named by the group.
        var (farCopy, farLines) = ReaperBuild.SoundcheckCopy(mix, new List<WingTrack>(), shift: 45, group: "USB");
        Assert.DoesNotContain("HWOUT 10", farCopy);
        Assert.Null(farLines[0].Output);
        Assert.True(farLines[0].Warning);
        Assert.Contains("49", farLines[0].Note);
        Assert.Contains("USB 4", farLines[0].Note);
        Assert.Equal(Path.Combine("x", "1.11 Soundcheck.rpp"), ReaperBuild.SoundcheckPath(Path.Combine("x", "1.11.rpp")));
    }

    [Fact]
    public void ReaperBundles()
    {
        var bundle = new List<byte>();
        bundle.AddRange("#bundle\0"u8.ToArray());
        bundle.AddRange(new byte[8]);
        foreach (var m in new[] { OscMessage.Encode("/play", 1f), OscMessage.Encode("/record", 0f) })
        {
            var size = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(size, m.Length);
            bundle.AddRange(size);
            bundle.AddRange(m);
        }
        Assert.Equal(new[] { "/play", "/record" }, OscMessage.DecodePacket(bundle.ToArray()).Select(m => m.Address));
        Assert.Equal(new[] { "/stop" }, OscMessage.DecodePacket(OscMessage.Encode("/stop", 1f)).Select(m => m.Address));
        var (markerAddress, markerArg) = ReaperCommands.Message(ReaperCommand.Marker);
        Assert.Equal("/action", markerAddress);
        Assert.Equal(40157, Assert.IsType<int>(markerArg));
        var (playAddress, playArg) = ReaperCommands.Message(ReaperCommand.Play);
        Assert.Equal("/play", playAddress);
        Assert.Equal(1f, Assert.IsType<float>(playArg));
    }

    [Fact]
    public void Plan()
    {
        var patch = WingPatch.Scene(PlanScene);
        var plan = SoundcheckPlan.Make(patch, "MOD", 33);
        Assert.Equal(new[] { SoundcheckMode.Rack, SoundcheckMode.Rack, SoundcheckMode.Channel }, plan.Rows.Select(r => r.Mode));
        // The dry Kick channel next to its rack return takes the same input, so it switches too.
        Assert.Equal(new[] { "30", "25,19", "15" }, plan.Rows.Select(r => string.Join(",", r.Channels)));
        Assert.Equal(new[] { "MOD 1/2", "MOD 4", "" }, plan.Rows.Select(r => r.Racks));
        Assert.Equal(new[]
        {
            "/io/out/MOD/1/grp=MOD", "/io/out/MOD/1/in=33", "/io/out/MOD/2/grp=MOD", "/io/out/MOD/2/in=34",
            "/io/out/MOD/4/grp=MOD", "/io/out/MOD/4/in=36", "/io/in/MOD/35/mode=M", "/ch/19/in/conn/grp=MOD", "/ch/19/in/conn/in=36",
            "/io/in/MOD/41/mode=M", "/ch/15/in/conn/grp=MOD", "/ch/15/in/conn/in=42",
        }, plan.Writes.Select(w => $"{w.Address}={w.Value}"));
        Assert.Empty(SoundcheckPlan.Differences(plan, SoundcheckPlan.Make(patch, "MOD", 33)));
        var moved = patch.Clone();
        moved.Channels[15] = moved.Channels[15] with { Input = 7 };
        Assert.False(moved.SameAs(patch));
        Assert.True(patch.Clone().SameAs(patch));
        Assert.Equal(new[] { "/io/in/MOD/41/mode", "/ch/15/in/conn/grp", "/ch/15/in/conn/in" },
            SoundcheckPlan.Differences(plan, SoundcheckPlan.Make(moved, "MOD", 33)));
        Assert.Equal(9, SoundcheckPlan.Differences(plan, SoundcheckPlan.Make(patch, "MOD", 35)).Count);
        Assert.Single(SoundcheckPlan.Make(patch, "MOD", 61).Problems);
        Assert.Equal(2, SoundcheckPlan.Make(patch, "MOD", -2).Problems.Count);
        Assert.Contains("CH30", SoundcheckPlan.Make(patch, "MOD", 1).Problems[0]);

        // Two outputs of one source (a copied patch): the console hears the first one.
        var dp = SoundcheckPlan.Make(WingPatch.Scene(PlanScene.Replace("\"10\":{\"grp\":\"A\",\"in\":6}", "\"10\":{\"grp\":\"A\",\"in\":6},\"12\":{\"grp\":\"A\",\"in\":6}")), "MOD", 33);
        Assert.True(dp.CanEnter);
        Assert.Equal(SoundcheckMode.Same, dp.Rows[^1].Mode);
        Assert.Equal("MOD 10", dp.Rows[^1].SameAs);
        Assert.Equal(plan.Writes, dp.Writes);
        Assert.Equal(3, dp.Rows.Count(r => r.Plays));

        // USB (SuperRack Performer): racks as on the module, 48 inputs.
        var usb = patch.Clone();
        usb.Outputs["USB"] = usb.Outputs["MOD"];
        usb.Outputs.Remove("MOD");
        usb.Channels[30] = usb.Channels[30] with { Group = "USB" };
        usb.Channels.Remove(25);
        var up = SoundcheckPlan.Make(usb, "USB", 25);
        Assert.Equal(new[] { SoundcheckMode.Rack, SoundcheckMode.Channel, SoundcheckMode.Channel }, up.Rows.Select(r => r.Mode));
        Assert.Equal(new[] { "30", "19", "15" }, up.Rows.Select(r => string.Join(",", r.Channels)));
        Assert.Equal("/io/out/USB/1/grp=USB", $"{up.Writes[0].Address}={up.Writes[0].Value}");
        Assert.Single(SoundcheckPlan.Make(usb, "USB", 41).Problems);
        Assert.Equal(new[] { "/io/in/USB/27/mode=M", "/io/in/USB/33/mode=M" },
            up.Writes.Where(w => w.Address.EndsWith("/mode")).Select(w => $"{w.Address}={w.Value}"));

        // A stereo track into a channel: the channel takes the playback pair's mode, which must be ST and start on an odd input.
        var st = usb.Clone();
        st.Channels.Remove(30);
        st.Channels[18] = st.Channels[19] with { Name = "", Group = "A", Input = 17 };
        var sp = SoundcheckPlan.Make(st, "USB", 25);
        Assert.Equal(SoundcheckMode.Channel, sp.Rows[0].Mode);
        int modeAt = sp.Writes.ToList().FindIndex(w => w is { Address: "/io/in/USB/25/mode", Value: "ST" });
        Assert.True(modeAt >= 0 && modeAt < sp.Writes.ToList().FindIndex(w => w.Address == "/ch/18/in/conn/in"));
        var even = SoundcheckPlan.Make(st, "USB", 24);
        Assert.False(even.CanEnter);
        Assert.Contains("24/25", even.Rows[0].Problem);
        // A channel on the even side of the pair keeps its side; one standing on ALT stops the enter.
        st.Channels[18] = st.Channels[18] with { Input = 18 };
        Assert.Contains(("/ch/18/in/conn/in", "26"), SoundcheckPlan.Make(st, "USB", 25).Writes);
        st.Channels[18] = st.Channels[18] with { AltOn = true };
        Assert.Contains("ALT", SoundcheckPlan.Make(st, "USB", 25).Rows[0].Problem);
        Assert.Equal("/io/in/USB/31/mode", SoundcheckPlan.ModeAddress("USB", 32));
    }

    [Fact]
    public void StereoReturnTakesBothInputs()
    {
        var p = WingPatch.Scene(PlanScene);
        p.Channels.Remove(25);
        p.Channels[30] = p.Channels[30] with { Input = 3 };
        Assert.Empty(SoundcheckPlan.Make(p, "MOD", 1).Problems);
        p.Inputs["MOD"] = new() { [3] = new WingInput(Mode: "ST") };
        Assert.Contains("CH30", SoundcheckPlan.Make(p, "MOD", 1).Rows.Single(r => r.Track.Name == "Kick").Problem);
    }

    [Fact]
    public void EveryAnswerIsNeededToEnter()
    {
        var answers = WingPatch.OutputGroups.SelectMany(WingPatchQuery.OutputAddresses).Concat(WingPatchQuery.ChannelAddresses())
            .Where(a => !a.EndsWith("/$name")).ToDictionary(a => a, a => a.EndsWith("/grp") ? "OFF" : "1");
        Assert.Empty(WingPatchQuery.Missing(answers));
        answers["/io/out/MOD/5/grp"] = "A";
        answers["/ch/7/in/conn/grp"] = "MOD";
        answers.Remove("/ch/7/in/conn/in");
        Assert.Equal(new[] { "/ch/7/in/conn/in", "/io/in/A/1/mode", "/io/in/MOD/1/mode" }, WingPatchQuery.Missing(answers).OrderBy(a => a, StringComparer.Ordinal));
    }

    /// <summary>Recording on USB, racks on MOD, playback back on the same USB numbers.</summary>
    [Fact]
    public void PlanWithRacksOnAnotherGroup()
    {
        var mix = WingPatch.Scene(PlanScene);
        mix.Outputs["USB"] = new()
        {
            [1] = new WingSource("A", 19), [3] = new WingSource("A", 17), [4] = new WingSource("A", 18),
            [5] = new WingSource("A", 6), [6] = new WingSource("MOD", 4),
        };
        mix.Outputs["MOD"].Remove(10);
        mix.Outputs["MOD"][12] = new WingSource("A", 30); // not recorded: stays live
        mix.Channels.Remove(19);
        var plan = SoundcheckPlan.Make(mix, "USB", 1);
        Assert.True(plan.CanEnter);
        Assert.Equal(new[] { SoundcheckMode.Rack, SoundcheckMode.Rack, SoundcheckMode.Channel, SoundcheckMode.None }, plan.Rows.Select(r => r.Mode));
        Assert.Equal(new[] { "25", "30", "15", "" }, plan.Rows.Select(r => string.Join(",", r.Channels)));
        Assert.Equal(new[]
        {
            "/io/out/MOD/4/grp=USB", "/io/out/MOD/4/in=1", "/io/out/MOD/1/grp=USB", "/io/out/MOD/1/in=3", "/io/out/MOD/2/grp=USB", "/io/out/MOD/2/in=4",
            "/io/in/USB/5/mode=M", "/ch/15/in/conn/grp=USB", "/ch/15/in/conn/in=5",
        }, plan.Writes.Select(w => $"{w.Address}={w.Value}"));
        var config = new Config.AppConfig();
        Assert.Equal(1, config.FirstPlayback("USB"));
        Assert.Equal(33, config.FirstPlayback("CRD"));
    }

    [Fact]
    public void EnterAndExit()
    {
        var plan = SoundcheckPlan.Make(WingPatch.Scene(PlanScene), "MOD", 33);
        var live = new Dictionary<string, string>
        {
            ["/io/out/MOD/1/grp"] = "A", ["/io/out/MOD/1/in"] = "17", ["/io/out/MOD/2/grp"] = "A", ["/io/out/MOD/2/in"] = "18",
            ["/io/out/MOD/4/grp"] = "A", ["/io/out/MOD/4/in"] = "19", ["/ch/15/in/conn/grp"] = "A", ["/ch/15/in/conn/in"] = "6",
            ["/ch/19/in/conn/grp"] = "A", ["/ch/19/in/conn/in"] = "19", ["/io/in/MOD/35/mode"] = "M", ["/io/in/MOD/41/mode"] = "M",
        };
        Assert.Null(SoundcheckState.Enter(plan, new Dictionary<string, string> { ["/io/out/MOD/1/grp"] = "A" }));
        var st = SoundcheckState.Enter(plan, live);
        Assert.NotNull(st);
        Assert.Equal(SoundcheckLook.Live, st!.Look(live));
        Assert.Equal(plan.Writes.Count - 2, st.Writes().Count);
        Assert.DoesNotContain(st.Writes(), w => w.Address.EndsWith("/mode"));
        var sc = new Dictionary<string, string>(live);
        foreach (var (a, v) in plan.Writes) sc[a] = v;
        Assert.Equal(SoundcheckLook.Soundcheck, st.Look(sc));
        Assert.Equal(SoundcheckLook.Unknown, st.Look(new Dictionary<string, string>()));
        sc["/ch/15/in/conn/grp"] = "A"; // the scene brought the channel back
        sc["/ch/15/in/conn/in"] = "6.0";
        sc["/io/out/MOD/4/in"] = "7"; // a hand on the console
        Assert.Equal(SoundcheckLook.Mixed, st.Look(sc));
        var (back, changed) = st.Exit(sc);
        Assert.Equal(new[] { "/io/out/MOD/4/in" }, changed);
        Assert.DoesNotContain(back, w => w.Address == "/io/out/MOD/4/in" || w.Address.StartsWith("/ch/15/"));
        Assert.Equal("/ch/19/in/conn/in", back[0].Address);
        Assert.Equal(7, back.Count);
        Assert.True(SoundcheckValue.Same("19.0", "19"));
        Assert.True(SoundcheckValue.Same("ON", "1"));
        Assert.False(SoundcheckValue.Same(null, "1"));

        // A soundcheck left on by an earlier version, through ALT, still goes back.
        var old = new SoundcheckState
        {
            Group = "USB", FirstPlayback = 1, Order = new() { "/ch/9/in/conn/altin", "/ch/9/in/set/srcauto", "/ch/9/in/set/altsrc" },
            Saved = new() { ["/ch/9/in/conn/altin"] = "1", ["/ch/9/in/set/srcauto"] = "1", ["/ch/9/in/set/altsrc"] = "0" },
            Applied = new() { ["/ch/9/in/conn/altin"] = "7", ["/ch/9/in/set/srcauto"] = "0", ["/ch/9/in/set/altsrc"] = "1" },
        };
        Assert.Equal(new[] { "/ch/9/in/set/altsrc=0", "/ch/9/in/set/srcauto=1", "/ch/9/in/conn/altin=1" },
            old.Exit(old.Applied).Writes.Select(w => $"{w.Address}={w.Value}"));

        // The state survives config.json.
        string json = System.Text.Json.JsonSerializer.Serialize(st);
        var again = System.Text.Json.JsonSerializer.Deserialize<SoundcheckState>(json)!;
        Assert.Equal(st.Order, again.Order);
        Assert.Equal(SoundcheckLook.Mixed, again.Look(sc));
    }
}
