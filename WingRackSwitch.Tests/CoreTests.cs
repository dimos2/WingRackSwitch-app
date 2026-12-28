using WingRackSwitch.Config;
using WingRackSwitch.Core;
using WingRackSwitch.Osc;
using WingRackSwitch.ProLink;
using WingRackSwitch.Reaper;
using WingRackSwitch.Soundcheck;
using WingRackSwitch.Wing;

namespace WingRackSwitch.Tests;

/// <summary>Logic that needs neither a console nor SuperRack; the same checks as mac/Tests.</summary>
public class CoreTests
{
    [Fact]
    public void OscRoundTrip()
    {
        var bytes = OscMessage.Encode("/waves.com/remote/ShowRack", 7, 0.5f, "Куплет", true);
        var msg = OscMessage.TryDecode(bytes);
        Assert.NotNull(msg);
        Assert.Equal("/waves.com/remote/ShowRack", msg!.Address);
        Assert.Equal(new object[] { 7, 0.5f, "Куплет", true }, msg.Args);
    }

    [Fact]
    public void RackList()
    {
        var racks = ProLinkServer.ParseRacks(new object[]
        {
            // [index name inputs outputs inFormat outFormat firstIn firstOut mute in sgGroup];
            // "Oh W" and "Kick W" as SuperRack 15.12 sent them on 2026-11-16: the eighth field is the first output.
            3,
            OscArrayMarker.Open, 0, "Oh W", 2, 2, 101, 101, 29, 0, false, true, 0, OscArrayMarker.Close,
            OscArrayMarker.Open, 1, "Kick W", 1, 1, 100, 100, 23, 3, false, true, 0, OscArrayMarker.Close,
            OscArrayMarker.Open, 2, "Drums", 1, 1, 100, 100, -1, -1, false, false, 0, OscArrayMarker.Close,
        });
        Assert.Equal(new[] { new RackInfo(0, "Oh W", 29, 2, 2, 0), new RackInfo(1, "Kick W", 23, 1, 1, 3), new RackInfo(2, "Drums", -1, 1, 1, -1) }, racks);
        Assert.Equal(30, racks[0].LastInput);
        Assert.Equal(23, racks[1].LastInput);
        Assert.False(racks[2].HasInput);
        // A rack saved in the config before inputs/outputs were read: LastInput is ignored, one input assumed.
        var old = System.Text.Json.JsonSerializer.Deserialize<RackInfo>("""{"Index":0,"Name":"Vox","FirstInput":4,"LastInput":9}""");
        Assert.Equal(new RackInfo(0, "Vox", 4), old);
        Assert.Equal(4, old!.LastInput);
        Assert.Equal(new[] { 8, 16, 24, 32, 40 }, Strips.InputChoices(40));
        Assert.Equal(new[] { 8, 12, 16, 24, 32, 40 }, Strips.InputChoices(12));
        // GiveRackInfo: the request id first, then the same list.
        Assert.Equal(new[] { new RackInfo(0, "Vox", 4, 2, 2, 0) }, ProLinkServer.ParseRacks(new object[]
        {
            7, 1, OscArrayMarker.Open, 0, "Vox", 2, 2, 101, 101, 4, 0, false, true, 0, OscArrayMarker.Close,
        }));
    }

    [Fact]
    public void OlderRackOpeningsAreStale()
    {
        var old = new ProLinkServer.Command("NavigatePlugin", new object[] { 1 }, RackGeneration: 3);
        var plain = new ProLinkServer.Command("ChangeControllerValue", new object[] { 2 });
        Assert.True(ProLinkServer.IsStale(old, 4));
        Assert.False(ProLinkServer.IsStale(old, 3));
        Assert.False(ProLinkServer.IsStale(plain, 4));
    }

    [Fact]
    public void PluginStepPastTheEdgeIsNotAFailure()
    {
        Assert.Null(ProLinkServer.Failure(1, "Request /waves.com/remote/NavigatePlugin ID = 99 failed, got timeout."));
        Assert.Equal(new CommandFailure("RecallSnapshot", 1, "RecallSnapshot: общая ошибка (код 1)"),
            ProLinkServer.Failure(1, "Request /waves.com/remote/RecallSnapshot ID = 7 failed, got timeout."));
        Assert.Equal(new CommandFailure("ShowRack", 2, "ShowRack: нет Rack с таким входом (код 2)"), ProLinkServer.Failure(2, "/waves.com/remote/ShowRack failed"));
        Assert.Equal(new CommandFailure(null, 39, "команда: файл сессии не найден (код 39)"), ProLinkServer.Failure(39, null));
        Assert.Null(ProLinkServer.Failure(0, "/waves.com/remote/ShowRack succeeded"));
    }

    [Fact]
    public void FramesArriveInPieces()
    {
        var osc = OscMessage.Encode("/waves.com/remote/GiveCPUUsage", 1, 12);
        var stream = new ProLinkServer("SuperRack", Guid.NewGuid()).Hello()
            .Concat(ProLinkServer.Frame(ProLinkServer.FrameType.KeepAlive))
            .Concat(ProLinkServer.Frame(ProLinkServer.FrameType.Osc, osc))
            .ToArray();

        // TCP may cut a frame anywhere; what is cut short waits for the next read.
        var frames = new List<ProLinkServer.ProLinkFrame>();
        var pending = new List<byte>();
        foreach (var chunk in stream.Chunk(5))
        {
            pending.AddRange(chunk);
            pending.RemoveRange(0, ProLinkServer.ReadFrames(pending.ToArray(), frames));
        }
        Assert.Empty(pending);
        Assert.Equal(new[] { ProLinkServer.FrameType.Hello, ProLinkServer.FrameType.KeepAlive, ProLinkServer.FrameType.Osc },
            frames.Select(f => f.Type));
        Assert.Equal("SuperRack", System.Text.Encoding.UTF8.GetString(frames[0].Body));
        Assert.Equal(osc, frames[2].Body);
        Assert.Throws<System.IO.InvalidDataException>(() => ProLinkServer.ReadFrames(new byte[16], frames));
    }

    [Fact]
    public void InsertedSnapshotShiftsTheRest()
    {
        var list = ProLinkServer.WithInserted(new[] { new SuperRackSnapshot(0, "A"), new SuperRackSnapshot(1, "B") }, "Новый", 1);
        Assert.Equal(new[] { "A", "Новый", "B" }, list.Select(s => s.Name));
        Assert.Equal(new[] { 0, 1, 2 }, list.Select(s => s.Index));
    }

    [Fact]
    public void SceneAndShowNamesFromFile()
    {
        Assert.Equal("Куплет", ShowSync.FileStem(new OscMessage("/$ctl/lib/$active", new object[] { "I:/DIMOS/Куплет.snap" }), ".snap"));
        Assert.Null(ShowSync.FileStem(new OscMessage("/$ctl/lib/$active", new object[] { "" }), ".snap"));
        Assert.Equal("Тур", ShowSync.FileStem(new OscMessage("/$ctl/lib/$actshow", new object[] { "I:/Тур.show" }), ".show"));
    }

    /// <summary>"$active" at 10 s; messages as (address, value, time).</summary>
    static SceneTraffic.Verdict? Scene(IEnumerable<(string Address, string Value, double At)> messages, bool final = true)
    {
        var t = new SceneTraffic();
        foreach (var (address, value, at) in messages) t.Add(new OscMessage(address, new object[] { value }), at);
        return t.Decide(10, final);
    }

    [Fact]
    public void SceneSaveIsToldFromLoad()
    {
        const SceneTraffic.Verdict loaded = SceneTraffic.Verdict.Loaded, saved = SceneTraffic.Verdict.Saved, unclear = SceneTraffic.Verdict.Unclear;
        (string, string, double)[] One(string address, string value, double at) => new[] { (address, value, at) };
        var burst = Enumerable.Range(1, 6).Select(i => ($"/ch/{i}/fdr", "0", 9.95)).ToList();
        var fader = Enumerable.Range(0, 40).Select(i => ("/ch/1/fdr", $"{i}", 9.0 + i * 0.04)).ToList();
        // "$active" alone is a save, but not known at once.
        Assert.Equal(saved, Scene(One("/ch/1/fdr", "0", 5)));
        Assert.Null(Scene(One("/ch/1/fdr", "0", 5), final: false));
        // A burst before or after it is a load, known at once.
        Assert.Equal(loaded, Scene(burst, final: false));
        Assert.Equal(loaded, Scene(burst.Select(m => (m.Item1, m.Item2, 10.05)), final: false));
        // A fader moving meanwhile changes neither.
        Assert.Equal(saved, Scene(fader));
        Assert.Equal(loaded, Scene(fader.Concat(burst)));
        Assert.Equal(loaded, Scene(One("/ch/3/mute", "1", 9.95)));
        Assert.Equal(unclear, Scene(One("/ch/1/fdr", "1", 9.0).Concat(One("/ch/1/fdr", "2", 9.95))));
        // Added to a show; recalled from a show; GO.
        Assert.Equal(saved, Scene(One("/$ctl/lib/$scenes", "1", 10.01).Concat(One("/$ctl/lib/$actidx", "4", 10.02))));
        Assert.Equal(loaded, Scene(One("/$ctl/lib/$actidx", "2", 9.99)));
        Assert.Equal(loaded, Scene(One("/$ctl/lib/$action", "GO", 9.98)));
        // Messages too early or too late say nothing.
        Assert.Equal(saved, Scene(One("/ch/3/mute", "1", 5).Concat(One("/ch/4/mute", "1", 11))));
    }

    /// <summary>The old snapshot is deleted right after the insert, before commands that were already waiting.</summary>
    [Theory]
    [InlineData(true, "InsertSnapshot 2 Verse, DeleteSnapshot 1 3, GetListOfSnapshots, GetCurrentSnapshotNumber, RecallSnapshot 4, StoreSnapshot 4")]
    [InlineData(false, "InsertSnapshot 2 Verse, GetListOfSnapshots, GetCurrentSnapshotNumber, RecallSnapshot 4, StoreSnapshot 4")]
    [InlineData(null, "InsertSnapshot 2 Verse, GetListOfSnapshots, GetCurrentSnapshotNumber, RecallSnapshot 4, StoreSnapshot 4")]
    public async Task ReplacedSnapshotIsDeletedBeforeWaitingCommands(bool? inserted, string expected)
    {
        var queue = System.Threading.Channels.Channel.CreateUnbounded<ProLinkServer.Command>();
        queue.Writer.TryWrite(ProLinkServer.ReplaceCommand(2, "Verse"));
        queue.Writer.TryWrite(new ProLinkServer.Command("RecallSnapshot", new object[] { 4 }));
        var sent = new List<string>();
        await ProLinkServer.RunQueueAsync(queue.Reader, async c =>
        {
            sent.Add(string.Join(" ", c.Args.Prepend(c.Name)));
            // One more arrives while the insert waits for its answer.
            if (c.Name == "InsertSnapshot")
            {
                queue.Writer.TryWrite(new ProLinkServer.Command("StoreSnapshot", new object[] { 4 }));
                queue.Writer.Complete();
            }
            await Task.Yield();
            return c.Name == "InsertSnapshot" ? inserted : true;
        }, _ => false, CancellationToken.None);
        Assert.Equal(expected, string.Join(", ", sent));
    }

    [Fact]
    public async Task QueueMergesTurnsAndTempo()
    {
        var queue = System.Threading.Channels.Channel.CreateUnbounded<ProLinkServer.Command>();
        foreach (var (name, value) in new[] { ("ChangeControllerValue", 2), ("ChangeControllerValue", 3), ("ShowRack", 1), ("SetTempo", 100), ("SetTempo", 101) })
            queue.Writer.TryWrite(new ProLinkServer.Command(name, new object[] { value }));
        queue.Writer.Complete();
        var sent = new List<string>();
        await ProLinkServer.RunQueueAsync(queue.Reader, c =>
        {
            sent.Add($"{c.Name} {c.Args[0]}");
            return Task.FromResult<bool?>(true);
        }, _ => false, CancellationToken.None);
        Assert.Equal(new[] { "ChangeControllerValue 5", "ShowRack 1", "SetTempo 101" }, sent);
    }

    /// <summary>The label to give back survives a dropout.</summary>
    [Fact]
    public void OwnLabelDoesNotReplaceTheOneKept()
    {
        Assert.Equal("FX MUTE", WingLabels.OwnerLabel("FX MUTE", own: false, lastWritten: null, kept: null));
        Assert.Equal("FX MUTE", WingLabels.OwnerLabel("TAP", own: true, lastWritten: null, kept: "FX MUTE"));
        // A rack renamed since: the label is known by what was written last.
        Assert.Equal("FX MUTE", WingLabels.OwnerLabel("Old Vox", own: false, lastWritten: "Old Vox", kept: "FX MUTE"));
        Assert.Equal("FX MUTE", WingLabels.OwnerLabel(null, own: false, lastWritten: null, kept: "FX MUTE"));
        Assert.Equal("SOLO", WingLabels.OwnerLabel("SOLO", own: false, lastWritten: "TAP", kept: "FX MUTE"));
        Assert.Equal("", WingLabels.OwnerLabel("", own: false, lastWritten: "", kept: "FX MUTE"));
        Assert.Equal("", WingLabels.OwnerLabel("TAP", own: true, lastWritten: null, kept: null));
    }

    [Fact]
    public void EveryLearnedPlaceIsAskedAbout()
    {
        var c = new AppConfig
        {
            StoreSnapshot = new ControlBinding { Address = "/$ctl/user/1/3/bu/val" },
            PrevPlugin = new ControlBinding { Address = "/$ctl/user/1/4/bu/val" },
            Encoder = new ControlBinding { Address = "/$ctl/user/3/1/enc/val" },
        };
        Assert.Equal(new[] { "/$ctl/user/1/3/bu/val", "/$ctl/user/1/4/bu/val", "/$ctl/user/3/1/enc/val" }, AppController.LearnedAddresses(c).OrderBy(a => a, StringComparer.Ordinal));
    }

    [Fact]
    public void TempoFromWingDelayTime()
    {
        // As WING sends it: text, normalized position, value.
        Assert.Equal(473d, TempoControl.DelayTimeMs(new OscMessage("/fx/4/time", new object[] { "473", 0.1574f, 473f })));
        Assert.Null(TempoControl.DelayTimeMs(new OscMessage("/$ctl/user/3/1/bu/val", new object[] { "127", 1f, 127f })));
    }

    [Fact]
    public void TapTempoCount()
    {
        Assert.Equal(new long[] { 0, 600, 1200, 1800 }, TempoControl.AddTap(new long[] { 0, 600, 1200 }, 1800));
        Assert.Equal(new long[] { 600, 1200, 1800, 2400, 3000 }, TempoControl.AddTap(new long[] { 0, 600, 1200, 1800, 2400 }, 3000));
        // A new tempo tapped without a pause starts a new count.
        Assert.Equal(new long[] { 1200, 1620 }, TempoControl.AddTap(new long[] { 0, 600, 1200 }, 1620));
        Assert.Equal(new long[] { 3000 }, TempoControl.AddTap(new long[] { 0, 600 }, 3000));
        // Right after a recall SuperRack still reports the snapshot it is leaving.
        Assert.False(ProLinkServer.TakeCurrentSnapshot(2, 1, 300));
        Assert.True(ProLinkServer.TakeCurrentSnapshot(1, 1, 300));
        Assert.True(ProLinkServer.TakeCurrentSnapshot(2, 1, 1500));
        Assert.True(ProLinkServer.TakeCurrentSnapshot(2, null, long.MaxValue));
        // A bounce 63 ms after a tap is not a beat.
        Assert.Equal(new long[] { 0, 450 }, TempoControl.AddTap(new long[] { 0, 450 }, 513));
        Assert.Equal(new long[] { 0 }, TempoControl.AddTap(new long[] { 0 }, 150));
    }

    [Fact]
    public void SuperRackKeepsTheAssignedVendor()
    {
        // SuperRack's preferences keep the Assign (and the vendor) in a hex-encoded preset.
        const string preset = "<ExternalServiceSurfacePreset><Console><ConsoleUUID>00:11:22:33:44:55:66:77:88:99:aa:bb:cc:dd:ee:ff:</ConsoleUUID>"
                              + "<ConsoleVendorId>1</ConsoleVendorId></Console></ExternalServiceSurfacePreset>";
        string prefs = "<Surface><Preset>" + string.Concat(System.Text.Encoding.UTF8.GetBytes(preset).Select(b => b.ToString("x2") + " ")) + "</Preset></Surface>";
        Assert.Equal(1, SuperRackPrefs.AssignedVendor(Convert.FromHexString("00112233445566778899aabbccddeeff"), prefs));
        Assert.Null(SuperRackPrefs.AssignedVendor(Enumerable.Repeat((byte)1, 16).ToArray(), prefs));
    }

    [Fact]
    public void SuperRackRecordsItsOpenSession()
    {
        const string dir = @"C:\Users\Public\Waves\SuperRack Performer\Integrated Sessions";
        Assert.Equal(dir + @"\Tom & Jerry.sprk", SuperRackPrefs.ParseLastSession($"<Mixer><LastSessionName>{dir}\\Tom &amp; Jerry.sprk</LastSessionName></Mixer>"));
        Assert.Equal("", SuperRackPrefs.ParseLastSession("<LastSessionName></LastSessionName>"));
        Assert.Equal("Шоу", SuperRackPrefs.SessionName(dir + @"\Шоу.sprk", dir + @"\"));
        Assert.Null(SuperRackPrefs.SessionName(@"C:\Users\Public\Waves\SuperRack Performer\Templates\Empty Session.sprk", dir));
        Assert.Null(SuperRackPrefs.SessionName("", dir));
    }

    [Fact]
    public void OlderConfigKeysAreIgnored()
    {
        // "EncoderPress" and plugin numbers in the patch were dropped; the rest still loads.
        var json = @"{ ""Encoder"": { ""Address"": ""/$ctl/user/3/1/enc/val"", ""Value"": """" },
            ""EncoderPress"": { ""Address"": ""/$ctl/user/3/1/bu/val"", ""Value"": """" },
            ""SelectPluginSlot"": true,
            ""Patch"": [ { ""Channel"": 3, ""RackIndex"": 1, ""RackName"": ""Gtr"", ""Slot"": 2 } ] }";
        var c = System.Text.Json.JsonSerializer.Deserialize<AppConfig>(json)!;
        Assert.Equal("/$ctl/user/3/1/enc/val", c.Encoder.Address);
        Assert.Equal((3, 1, "Gtr"), (c.Patch[0].Channel, c.Patch[0].RackIndex, c.Patch[0].RackName));
    }

    [Fact]
    public void PatchFollowsRackByNameThenIndex()
    {
        var racks = new[] { new RackInfo(0, "Vox", 0), new RackInfo(1, "Gtr", 1) };
        Assert.Equal(1, AppController.Resolve(new PatchEntry { Channel = 1, RackIndex = 5, RackName = "Gtr" }, racks)?.Index);
        Assert.Equal(0, AppController.Resolve(new PatchEntry { Channel = 1, RackIndex = 0, RackName = "Old" }, racks)?.Index);
    }

    [Fact]
    public void LearnedControlIsNamedByItsPlace()
    {
        Assert.Equal("Custom Controls, слой 1, верхняя кнопка 3", AppController.ControlPlace("/$ctl/user/1/3/bu/val"));
        Assert.Equal("GPIO 2", AppController.ControlPlace("/$ctl/gpio/2/gpstate"));
        Assert.Null(AppController.ControlPlace("/ch/1/fdr"));
    }

    [Fact]
    public void RenameSummaryShowsFiveAndCountsTheRest()
    {
        var renames = Enumerable.Range(1, 7).Select(i => (new RackInfo(i, $"Rack {i}", i), $"Ch {i}")).ToList();
        Assert.Equal("Rack 1 → Ch 1, Rack 2 → Ch 2", ShowSync.RenameSummary(renames.Take(2).ToList()));
        Assert.EndsWith("Rack 5 → Ch 5 и ещё 2", ShowSync.RenameSummary(renames));
    }

    [Fact]
    public void DeviceIdSurvivesBrokenConfig()
    {
        const string broken = "{ \"WingIp\": \"10.0.0.2\", \"ProLinkDeviceId\": \"cfed464c-7439-4de8-8704-f9b113a0c76c\", \"Patch\": [ {";
        Assert.Equal(Guid.Parse("cfed464c-7439-4de8-8704-f9b113a0c76c"), AppConfig.SalvageDeviceId(broken));
        Assert.Null(AppConfig.SalvageDeviceId("{}"));
    }

    [Fact]
    public void DiscoveryReply()
    {
        Assert.Equal("3.1.0", WingInfo.Parse("WING,192.168.1.62,Stage,wing-fullsize,S123,3.1.0")?.Firmware);
        Assert.True(AppController.IsCustomEncoder("/$ctl/user/U1/1/enc/val"));
    }

    [Fact]
    public void EncoderStepsAndAcceleration()
    {
        // Absolute position → steps; a jump is a recall, not a turn.
        Assert.Equal(1, AppController.EncoderSteps(65 / 127.0, 64 / 127.0, true, 100));
        Assert.Equal(-1, AppController.EncoderSteps(63 / 127.0, 64 / 127.0, true, 100));
        Assert.Equal(0, AppController.EncoderSteps(10 / 127.0, 64 / 127.0, true, 100));
        Assert.Equal(0, AppController.EncoderSteps(0.5, null, true, 100));
        Assert.Equal(new[] { 4, 2, 1 }, new[] { 20L, 50L, 200L }.Select(AppController.Acceleration));
        Assert.Equal(new[] { 2, 2, 1 }, new[] { 20L, 50L, 200L }.Select(TempoControl.TempoAcceleration));
    }

    [Fact]
    public void StripsFollowSelidxOrder()
    {
        Assert.Equal(76, Strips.Count);
        Assert.Equal(new[] { "AUX 1", "BUS 1", "MAIN 1", "MTX 8" }, new[] { 41, 49, 65, 76 }.Select(Strips.Label));
        Assert.Equal("/main/2/$name", Strips.NameAddress(66));
        Assert.Equal(71, Strips.FromNameAddress("/mtx/3/$name"));
        Assert.Null(Strips.FromNameAddress("/ch/41/$name"));
        Assert.Equal(40, Strips.FromNameAddress("/ch/40/$name"));
        Assert.Null(Strips.FromNameAddress("/ch/3/name"));
        var rows = Strips.Rows(24);
        Assert.Equal(24 + 36, rows.Count);
        Assert.Equal(41, rows[24]);
        Assert.False(Strips.InPatch(30, 24));
        Assert.True(Strips.InPatch(50, 24));
    }

    [Fact]
    public void RepeatedWingMessageIsSkipped()
    {
        var f = new RepeatFilter();
        Assert.False(f.IsRepeat("/$ctl/$stat/selidx", "5", 1000));
        Assert.True(f.IsRepeat("/$ctl/$stat/selidx", "5", 1000));
        Assert.False(f.IsRepeat("/$ctl/$stat/selidx", "5", 1000 + RepeatFilter.WindowMs + 1));
        // A button's press and release, and a new press, are not copies.
        Assert.False(f.IsRepeat("/$ctl/user/1/1/bu/val", "127", 2000));
        Assert.False(f.IsRepeat("/$ctl/user/1/1/bu/val", "0", 2001));
        Assert.False(f.IsRepeat("/$ctl/user/1/1/bu/val", "127", 2002));
    }

    [Fact]
    public void BurstOfRepeatedAddressesIsReported()
    {
        var m = new BurstMeter();
        Assert.Null(m.Add("/ch/1/fdr", 0));
        for (int i = 1; i < 12; i++) Assert.Null(m.Add(i % 2 == 0 ? "/ch/1/fdr" : "/ch/1/$fdr", 3000 + i * 0.1));
        string? note = m.Add("/ch/1/fdr", 3100);
        Assert.NotNull(note);
        Assert.Contains("11 сообщений", note!);
        Assert.Contains("тишина 3000 мс", note!);
        // Different addresses close together, as a scene load sends them, are not a burst.
        for (int i = 0; i < 20; i++) m.Add($"/ch/{i}/mute", 5000 + i * 0.1);
        Assert.Null(m.Add("/ch/1/fdr", 6000));
    }

    [Fact]
    public void FileLogKeepsWhatTheAppActsOn()
    {
        Assert.True(AppController.IsControlAddress("/$ctl/user/1/3/bu/val"));
        Assert.True(AppController.IsControlAddress("/$ctl/gpio/2/gpstate"));
        Assert.True(AppController.IsControlAddress("/fx/4/time"));
        Assert.False(AppController.IsControlAddress("/ch/1/fdr"));
        Assert.False(AppController.IsControlAddress("/fx/4/fb"));
        Assert.True(AppController.IsSuccess(new OscMessage("/waves.com/remote/ResultCommand", new object[] { 12, 0, "succeeded" })));
        Assert.False(AppController.IsSuccess(new OscMessage("waves.com/remote/ResultCommand", new object[] { 12, 1, "failed" })));
        Assert.False(AppController.IsSuccess(new OscMessage("/waves.com/remote/GiveCPUUsage", new object[] { 12, 0 })));
    }

    [Fact]
    public void SnapshotButtonLabels()
    {
        var list = new[] { new SuperRackSnapshot(0, "Intro"), new SuperRackSnapshot(1, "Verse"), new SuperRackSnapshot(2, "") };
        Assert.Equal("< Intro", WingLabels.SnapshotButtonText(list, 1, -1));
        Assert.Equal("3 >", WingLabels.SnapshotButtonText(list, 1, 1));
        Assert.Equal("< -", WingLabels.SnapshotButtonText(list, 0, -1));
        // Nothing recalled: "next" goes to the first, "previous" to the last.
        Assert.Equal("Intro >", WingLabels.SnapshotButtonText(list, null, 1));
        Assert.Equal("< 3", WingLabels.SnapshotButtonText(list, -1, -1));
        Assert.Equal("Snapshot >", WingLabels.SnapshotButtonText(null, null, 1));
        Assert.Equal("< -", WingLabels.SnapshotButtonText(Array.Empty<SuperRackSnapshot>(), null, -1));
        // WING shows only Latin letters: labels for the console do not depend on the interface language.
        Assert.Equal("Kuplet \"Shchuka\" - Ezh >", WingLabels.SnapshotButtonText(new[] { new SuperRackSnapshot(0, "Куплет «Щука» — Ёж") }, null, 1));
        Assert.Equal("Vox 1 WSG", WingLabels.ConsoleText("Vox 1 WSG"));
        Assert.Equal("  Yula", WingLabels.ConsoleText("Ъ ь Юла"));
        Assert.Equal("/$ctl/user/1/3/bu/name", WingLabels.ButtonNameAddress("/$ctl/user/1/3/bu/val"));
        Assert.Equal("/$ctl/user/user/2/bd/name", WingLabels.ButtonNameAddress("/$ctl/user/user/2/bd/val"));
        Assert.Null(WingLabels.ButtonNameAddress("/$ctl/gpio/1/gpstate"));
        Assert.Null(WingLabels.ButtonNameAddress("/$ctl/user/3/1/enc/val"));
    }

    [Fact]
    public void PushButtonPressedWhileLitSendsOnlyRelease()
    {
        Assert.Equal(WingLabels.ButtonEvent.Press, WingLabels.ButtonEventOf(on: true, toggle: false, echo: false, lit: false, held: false));
        Assert.Equal(WingLabels.ButtonEvent.Release, WingLabels.ButtonEventOf(on: false, toggle: false, echo: false, lit: true, held: true));
        Assert.Equal(WingLabels.ButtonEvent.PressWhileLit, WingLabels.ButtonEventOf(on: false, toggle: false, echo: false, lit: true, held: false));
        Assert.Equal(WingLabels.ButtonEvent.Release, WingLabels.ButtonEventOf(on: false, toggle: false, echo: false, lit: false, held: false));
        Assert.Equal(WingLabels.ButtonEvent.Press, WingLabels.ButtonEventOf(on: false, toggle: true, echo: false, lit: true, held: false));
        Assert.Equal(WingLabels.ButtonEvent.Press, WingLabels.ButtonEventOf(on: true, toggle: true, echo: false, lit: false, held: false));
        Assert.Equal(WingLabels.ButtonEvent.Echo, WingLabels.ButtonEventOf(on: true, toggle: false, echo: true, lit: true, held: false));
    }

    [Fact]
    public void CustomControlElementAndOwner()
    {
        Assert.Equal("/$ctl/user/3/4/bd", WingLabels.Element("/$ctl/user/3/4/bd/val"));
        Assert.Equal("/$ctl/user/3/1/enc", WingLabels.Element("/$ctl/user/3/1/enc/$fname"));
        Assert.Null(WingLabels.Element("/$ctl/user/3/1/led"));
        Assert.Null(WingLabels.Element("/$ctl/gpio/1/gpstate"));
        Assert.True(WingLabels.IsOurs("MIDICCP", "CC 5:0", "CC 5:0"));
        Assert.True(WingLabels.IsOurs("MIDICC", "CC 1:0", null));
        Assert.False(WingLabels.IsOurs("OFF", "", null));
        Assert.False(WingLabels.IsOurs("OTHER", "TALK A", null));
        Assert.False(WingLabels.IsOurs("MIDICCP", "CC 7:0", "CC 5:0"));
    }

    [Fact]
    public void SoundcheckButtonShowsWhereItIsGoing()
    {
        Assert.Equal(("LIVE", false), WingLabels.SoundcheckButton(true, SoundcheckLook.Soundcheck, false));
        Assert.Equal(("SNDCHK", true), WingLabels.SoundcheckButton(false, SoundcheckLook.Live, true));
        Assert.Equal(("SNDCHK", true), WingLabels.SoundcheckButton(true, SoundcheckLook.Soundcheck, null));
        Assert.Equal(("LIVE", true), WingLabels.SoundcheckButton(true, SoundcheckLook.Live, null));
        Assert.Equal(("LIVE", false), WingLabels.SoundcheckButton(false, SoundcheckLook.Live, null));
    }

    [Fact]
    public void ReaperButtonLabels() =>
        Assert.Equal(new[] { "PLAY", "STOP", "REC", "+", "<", ">" }, Enum.GetValues<ReaperCommand>().Select(ReaperCommands.ButtonLabel));

    [Fact]
    public void HotkeyNeedsModifierUnlessFunctionKey()
    {
        Assert.Null(Hotkey.Make(0x41, "A", control: false, alt: false, shift: true, win: false));
        Assert.Equal("Ctrl+Alt+A", Hotkey.Make(0x41, "A", control: true, alt: true, shift: false, win: false)!.Text);
        var f6 = Hotkey.Make(0x75, "F6", control: false, alt: false, shift: false, win: false);
        Assert.Equal("F6", f6!.Text);
        Assert.Equal(0, f6.Modifiers);
        var a = Hotkey.Make(0x27, "→", control: true, alt: false, shift: true, win: false)!;
        Assert.Equal(Hotkey.ModControl | Hotkey.ModShift, a.Modifiers);
        Assert.True(a.SameKeys(new Hotkey { Key = 0x27, Modifiers = Hotkey.ModControl | Hotkey.ModShift, Text = "x" }));
    }

    [Fact]
    public void MonitorBatch()
    {
        var log = new WingRackSwitch.UI.NewestFirstLog<int>(3);
        int resets = 0;
        log.CollectionChanged += (_, e) => { if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) resets++; };
        log.AddBatch(new[] { 1 });
        Assert.Equal(new[] { 1 }, log);
        log.AddBatch(new[] { 2, 3 });
        Assert.Equal(new[] { 3, 2, 1 }, log);
        Assert.Equal(1, resets);
        log.AddBatch(new[] { 4 });
        Assert.Equal(new[] { 4, 3, 2 }, log);
        log.AddBatch(new[] { 5, 6, 7, 8, 9 });
        Assert.Equal(new[] { 9, 8, 7 }, log);
        log.AddBatch(Array.Empty<int>());
        Assert.Equal(2, resets);
    }

    [Fact]
    public void SoundcheckMessagesAndConfig()
    {
        Assert.Equal("MOD 4, CH15", SoundcheckSwitch.Places(new[] { "/io/out/MOD/4/in", "/io/out/MOD/4/grp", "/ch/15/in/set/altsrc" }));
        Assert.Equal("CH19 (вход ALT, ALT вкл.), MOD 4 (источник)",
            SoundcheckSwitch.PlacesWithParts(new[] { "/ch/19/in/conn/altin", "/ch/19/in/set/altsrc", "/io/out/MOD/4/in" }));
        var c = new AppConfig();
        Assert.Equal(1, c.FirstPlayback("USB"));
        Assert.Equal(33, c.FirstPlayback("CRD"));
        c.SetFirstPlayback("USB", 99);
        Assert.Equal(48, c.FirstPlayback("USB"));
        Assert.True(WingLabels.IsToggleMode("MIDICCT"));
        Assert.False(WingLabels.IsToggleMode("MIDICCP"));
    }
}
