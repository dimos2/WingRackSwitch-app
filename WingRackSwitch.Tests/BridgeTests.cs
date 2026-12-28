using System.IO;
using System.Security.Cryptography;
using System.Text;
using WingRackSwitch.Bridge;

namespace WingRackSwitch.Tests;

/// <summary>
/// REAPER ⇄ SuperRack: the checks of mac/Tests ("Перенос…"), plus outputs compared byte for byte with
/// what the mac code (mac/Sources/WingCore/Bridge*.swift) writes for the same input: the expected
/// values are SHA-256 of the Swift output.
/// </summary>
public class BridgeTests
{
    // ---------------------------------------------------------------- helpers

    static string Sha256(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    /// <summary>A catalog that reads no files: plugins and names are added by hand.</summary>
    static WavesCatalog EmptyCatalog() =>
        new(Path.Combine(Path.GetTempPath(), "wrs-no-such-dir", "reaper-vstplugins64.ini"), Array.Empty<string>(), Array.Empty<string>());

    /// <summary>The catalog the Swift output was made with, as far as these inputs reach.</summary>
    static WavesCatalog GoldenCatalog()
    {
        var c = EmptyCatalog();
        c.AddVst3("SCHM", new Vst3Info(1919131552, "5653545343484D73736C6368616E6E65", "SSLChannel Mono (Waves)", "WaveShell1-VST3 16.0.vst3", 16000));
        c.ShortNames["SCHM"] = "SSL & CH";
        return c;
    }

    static readonly WavesState Golden = new("SCHM",
        "<PresetChunkXMLTree><Preset Name=\"Bright\"><ActiveSetup>SETUP_B</ActiveSetup><PluginSubComp>SCHM</PluginSubComp>Ж</Preset></PresetChunkXMLTree>\n\0\0", true);

    static Vst3Blob GoldenBlob() => new(1397572658, new ulong[] { 1 }, new ulong[] { 3, 2 }, WavesComponent.Build(Golden), "Mix Ж");

    static string GoldenRpp()
    {
        var lines = new List<string> { "<REAPER_PROJECT 0.1 \"7.0\" 0", "  <TRACK {A}", "    NAME \"Kick In\"", "    <FXCHAIN", "      BYPASS 0 0 0",
            "      <VST \"VST3: SSLChannel Mono (Waves)\" \"WaveShell1-VST3 16.0.vst3\" 0 \"\" 1234{0} \"\"" };
        lines.AddRange(GoldenBlob().Lines().Select(l => "        " + l));
        lines.AddRange(new[] { "      >", "      PRESETNAME \"x\"", "      BYPASS 1 0 0", "      <JS foo \"\"", "      >", "    >", "    <ITEM", "    >", "  >",
            "  <TRACK {B}", "    NAME Bass", "  >", ">" });
        return string.Join("\r\n", lines);
    }

    // ---------------------------------------------------------------- pairing

    [Fact]
    public void PairKey()
    {
        Assert.Equal("elgtr1", BridgeEngine.PairKey("El.Gtr 1 W"));
        Assert.Equal("vox1", BridgeEngine.PairKey("Vox 1 WSG"));
        Assert.Equal("w", BridgeEngine.PairKey("W"));
        Assert.Equal("elgtr1|vox1|w|барабан2|caféü|ab|",
            string.Join("|", new[] { "El.Gtr 1 W", "Vox 1 WSG", "W", "Барабан-2 w", "Café Ü", "a_b", "  " }.Select(BridgeEngine.PairKey)));
    }

    [Fact]
    public void PairsByName()
    {
        var pairs = BridgeEngine.AutoPairs(new[] { "MASTER", "Kick", "Snare", "SnareB", "Elgtr1", "Vox1", "Bass" },
            new[] { "Kick W", "Snare W", "Snare Bot W", "El.Gtr 1 W", "Vox 1 WSG", "> WSG" });
        Assert.Equal("1-0,2-1,3-2,4-3,5-4", string.Join(",", pairs.Select(p => $"{p.Track}-{p.Rack}")));
        // An ambiguous start pairs nothing.
        Assert.Empty(BridgeEngine.AutoPairs(new[] { "Tom" }, new[] { "Tom 1 W", "Tom 2 W" }));
        Assert.Equal("1-0,2-1,3-2,4-3,5-4", string.Join(",", BridgeEngine.AutoPairs(
            new[] { "MASTER", "Kick", "Snare", "SnareB", "Elgtr1", "Vox1", "Bass", "Tom", "Tom" },
            new[] { "Kick W", "Snare W", "Snare Bot W", "El.Gtr 1 W", "Vox 1 WSG", "> WSG", "Toms W" }).Select(p => $"{p.Track}-{p.Rack}")));
    }

    // ---------------------------------------------------------------- bytes

    [Fact]
    public void Sha3Hash()
    {
        Assert.Equal("a7ffc6f8bf1ed76651c14756a061d662f580ff4de43b49fa82d80a4b80f8434a", Sha3.Hex256(""));
        Assert.Equal("3a985da74fe225b2045c172d6bd390bd855f086e3e9d525b46bfe24511431532", Sha3.Hex256("abc"));
        // Longer than one 136-byte block, with Cyrillic and an emoji.
        Assert.Equal("4ea4144cca17151f0c4658ed55a4c8f57ceda2d121b526d60cabd998186cdc93",
            Sha3.Hex256(string.Concat(Enumerable.Repeat("Kick Снейр 🎸 ", 20))));
    }

    [Fact]
    public void WavesStateRoundTrip()
    {
        var st = new WavesState("SCHM", "<PresetChunkXMLTree><ActiveSetup>SETUP_B</ActiveSetup></PresetChunkXMLTree>", false);
        var back = WavesComponent.Parse(WavesComponent.Build(st));
        Assert.NotNull(back);
        Assert.Equal(("SCHM", st.Xml, false), back!.Value);
        Assert.Equal("Bright", Golden.PresetName);
        Assert.Equal("B", Golden.ActiveSetup);
        Assert.EndsWith("</PresetChunkXMLTree>", Golden.Xml);
    }

    [Fact]
    public void Vst3BlobRoundTrip()
    {
        var st = new WavesState("SCHM", "<PresetChunkXMLTree><ActiveSetup>SETUP_B</ActiveSetup></PresetChunkXMLTree>", false);
        var blob = new Vst3Blob(1234, new ulong[] { 1 }, new ulong[] { 3, 2 }, WavesComponent.Build(st), "Mix");
        var back = Vst3Blob.Parse(blob.Lines());
        Assert.NotNull(back);
        Assert.Equal(1234u, back!.Uid);
        Assert.Equal(new ulong[] { 1 }, back.Ins);
        Assert.Equal(new ulong[] { 3, 2 }, back.Outs);
        Assert.Equal("Mix", back.PresetName);
        Assert.Equal(WavesComponent.Build(st), back.Component);
    }

    [Fact]
    public void SameBytesAsMac()
    {
        var cat = GoldenCatalog();
        Assert.Equal("3d08dc23e33f279c9019a7a3c69c9ed316be43f7207389d0e7858a66d4d2a6a7", Sha256(Convert.ToBase64String(WavesComponent.Build(Golden))));
        Assert.Equal("19b08fc8cbdfd04ebfbabe9c8bd4a5642b0083e84da34dda5777e1e2a17e56f2", Sha256(string.Join("\n", GoldenBlob().Lines())));
        var cl76 = new WavesState("CL76", "<PresetChunkXMLTree><X>]]></X></PresetChunkXMLTree>", false);
        Assert.Equal("f872eae2e8abf20ed405b7d07fb34eb3e00601002e9ea601be493e75f97fbfc5", Sha256(ChainerXml.Build("Vox <1>", new[] { Golden, cl76 }, cat, false)));
        Assert.Equal("cc0bb0c02a13f5d0b8d6e0504656ee7b8c354bec42a8e9235b66f205e1b82339", Sha256(ChainerXml.Build("", new[] { Golden }, cat, true)));
        var parsed = ChainerXml.Parse(ChainerXml.Build("Vox", new[] { Golden, cl76 }, cat, false));
        Assert.Equal("45455cbfa5af5b910fb4cd41c116582599ed0ab98128b07c9cca3c0e48c504c5", Sha256(string.Join("#", parsed.Select(p =>
            p.Name + "|" + string.Join(";", p.Slots.Select(s => $"{s.Index}:{s.Cc}:{s.Name}:{(s.Bypass ? "true" : "false")}:{s.Xml}"))))));
        Assert.Equal("a_b_c_d__e_f_g_h_", Bytes.SafeFileName(" a/b:c*d?\"e<f>g|h\\ "));
    }

    // ---------------------------------------------------------------- REAPER project

    [Fact]
    public void ProjectTrackWithWaves()
    {
        var blob = new Vst3Blob(1234, new ulong[] { 1 }, new ulong[] { 3, 2 },
            WavesComponent.Build(new WavesState("SCHM", "<PresetChunkXMLTree><ActiveSetup>SETUP_B</ActiveSetup></PresetChunkXMLTree>", false)), "Mix");
        var lines = new List<string> { "<REAPER_PROJECT 0.1 \"7.0\" 0", "  <TRACK {A}", "    NAME Kick", "    <FXCHAIN", "      BYPASS 0 0 0",
            "      <VST \"VST3: SSLChannel Mono (Waves)\" \"WaveShell1-VST3 16.0.vst3\" 0 \"\" 1234{0} \"\"" };
        lines.AddRange(blob.Lines().Select(l => "        " + l));
        lines.AddRange(new[] { "      >", "    >", "  >", ">" });
        var rpp = new RppProject(null, string.Join("\n", lines));
        var kick = Assert.Single(rpp.NormalTracks);
        Assert.Equal("Kick", kick.Name);
        Assert.Equal("SCHM", kick.WavesStates[0].Cc);

        // The same plugins: only the settings and bypass change.
        var changed = kick.WavesStates[0] with { Xml = "<PresetChunkXMLTree><ActiveSetup>SETUP_A</ActiveSetup></PresetChunkXMLTree>", Bypass = true };
        var (edits, onlySettings) = rpp.Edits(kick, new[] { changed }, EmptyCatalog());
        var after = new RppProject(null, rpp.Render(edits, new List<List<string>>()));
        Assert.True(onlySettings);
        Assert.Equal(changed.Xml, after.NormalTracks.First().WavesStates[0].Xml);
        Assert.True(after.NormalTracks.First().WavesStates[0].Bypass);
    }

    [Fact]
    public void ProjectEditsAsMac()
    {
        var cat = GoldenCatalog();
        var rpp = new RppProject(null, GoldenRpp());
        Assert.Equal("a03db160413075f462dbb08331e3c9245305b535cd10aec2d49910d8fd7343cf", Sha256(string.Join(";", rpp.Tracks.Select(t =>
            $"{t.Name}:{t.Start}:{t.End}:{t.WavesStates.Count}:" + (t.Chain == null ? "-" : string.Join(",", t.Chain.Fx.Select(f => $"{f.Start}-{f.End}")))))));
        var kick = rpp.Tracks[1];
        var ns = Golden with { Xml = "<PresetChunkXMLTree><ActiveSetup>SETUP_A</ActiveSetup></PresetChunkXMLTree>", Bypass = false };
        var (e1, only1) = rpp.Edits(kick, new[] { ns }, cat);
        Assert.Equal("63b5cfdfb0196fc03e46a17bfe7aabb197fffbab1b4bf6b97ab78597a70778c7",
            Sha256((only1 ? "true" : "false") + "\n" + rpp.Render(e1, new List<List<string>>())));
        var (e2, only2) = rpp.Edits(rpp.Tracks[2], Array.Empty<WavesState>(), cat);
        Assert.Equal("fbf8a9f4cc5df05a816f350ff67e11c700d0e40d54a57f5959b2e1b68088b762",
            Sha256((only2 ? "true" : "false") + "\n" + rpp.Render(e2, new List<List<string>> { new() { "<TRACK {N}", ">" } })));
        var (e3, _) = rpp.Edits(rpp.Master, Array.Empty<WavesState>(), cat);
        Assert.Equal("0af5c19f3f91ec7f4786d4e1ec2d1ad5ad69072c9c59a9a5fec763c7cf9f910b", Sha256(rpp.Render(e3, new List<List<string>>())));
    }

    [Fact]
    public void FxChainFile()
    {
        var warnings = new List<string>();
        string text = "BYPASS 0 0 0\n<VST \"VST3: SSLChannel Mono (Waves)\" \"x.vst3\" 0 \"\" 1{0} \"\"\n" + string.Join("\n", GoldenBlob().Lines())
                      + "\n>\nBYPASS 0 0 0\n<VST \"VST: C1 (Waves)\" x\n>\n";
        var states = RfxChain.Parse(text, "chain", warnings);
        Assert.Equal("SCHM:Mix Ж:false", string.Join(",", states.Select(s => $"{s.Cc}:{s.PresetName}:{(s.Bypass ? "true" : "false")}")));
        Assert.Equal("chain: VST: C1 (Waves) — нужна VST3-версия Waves, пропущено", Assert.Single(warnings));
    }

    // ---------------------------------------------------------------- catalog

    [Fact]
    public void CatalogFromReaperIni()
    {
        string dir = Path.Combine(Path.GetTempPath(), "wrs-cat-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string ini = Path.Combine(dir, "reaper-vstplugins64.ini");
            // Lines as REAPER on mac writes them; the 15.x shell loses to 16.0.
            File.WriteAllText(ini, string.Join("\r\n",
                "[vstcache]",
                "WaveShell1_VST3_16.0.vst3=8043D83BF6B2DC01,0,<SHELL>",
                "WaveShell1_VST3_15.0.vst3<111=8043D83BF6B2DC01,111{5653545343484D73736C6368616E6E65,SSLChannel Mono (Waves)",
                "WaveShell1_VST3_16.0.vst3<1919131552=8043D83BF6B2DC01,1919131552{5653545343484D73736C6368616E6E65,SSLChannel Mono (Waves)",
                "WaveShell1_VST3_16.0.vst3<1147844006=8043D83BF6B2DC01,1147844006{5653545343485373736C6368616E6E65,SSLChannel Stereo (Waves)"));
            var cat = new WavesCatalog(ini, Array.Empty<string>(), Array.Empty<string>());
            Assert.True(cat.ReaperIniFound);
            Assert.Equal(1919131552u, cat.Vst3["SCHM"].Uid);
            Assert.Equal("WaveShell1-VST3 16.0.vst3", cat.Vst3["SCHM"].Shell);
            Assert.Equal(WavesCatalog.Width.Mono, cat.WidthOf("SCHM"));
            Assert.Equal("SSLChan", cat.ShortName("SCHM"));
            // Mono and stereo versions come from AlgXML.
            cat.AddAlgorithms("<cALGORITHM SubComp=\"SCHM, SCHS\"><Name>SSL CH</Name></cALGORITHM>");
            Assert.Equal("SCHM", cat.Variant("SCHS", WavesCatalog.Width.Mono));
            Assert.Equal("SSL CH", cat.ShortName("SCHS"));
            var rack = new SrRack(1, 0, 0, "Kick", 1);
            var (fit, unfit) = BridgeEngine.Fit(new[] { new WavesState("SCHS", "<PresetChunkXMLTree><PluginSubComp>SCHS</PluginSubComp></PresetChunkXMLTree>", false) }, rack, cat);
            Assert.Equal("SCHM", fit[0].Cc);
            Assert.Contains("<PluginSubComp>SCHM</PluginSubComp>", fit[0].Xml);
            Assert.Empty(unfit);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---------------------------------------------------------------- SuperRack session

    const string OldXml = "<PresetChunkXMLTree><PluginSubComp>SCHM</PluginSubComp><Old/></PresetChunkXMLTree>";

    /// <summary>A small session: "Kick W" (mono, one SSL) and an empty "Rack 2", snapshot "Verse" besides the current state.</summary>
    static void MakeSession(string path)
    {
        File.WriteAllBytes(path, Array.Empty<byte>());
        using var db = new SqliteDb(path);
        foreach (string sql in new[]
        {
            "create table object(id integer primary key, obj_type integer, obj_index integer)",
            "create table chainer(obj_id integer, num_inputs integer, num_outputs integer)",
            "create table snapshot(id integer primary key, number integer, name text)",
            "create table snapshot_chainer(id integer primary key, chainer_id integer, snapshot_id integer, name text, selected_slot integer default -1)",
            "create table config_info(track_type integer primary key, num_tracks integer)",
            "create table plug(id integer primary key, chainer_id integer, slot integer, plugin_name text, plugin_4cc text, additional_info text, disabled boolean, recall_safe boolean, side_chain boolean, hot_plugin integer, vendor_name text, plug_role integer, ignore_latency boolean)",
            "create table snapshot_plugin(id integer primary key, plug_id integer, preset_id integer, snapshot_id integer, setup_type_id integer, bypass boolean, mute boolean)",
            "create table plugin_preset(id integer primary key, hash varchar(64) unique, ref_count integer, preset text)",
            "create table plug_sidechain(id integer primary key, plug_id integer)",
            "create table hot_plug(number integer primary key, plug_id integer)",
            "create table user_presets(id integer primary key, name text unique, preset text)",
            "insert into snapshot values (-1, 0, ''), (1, 1, 'Verse')",
            "insert into object values (10, 0, 0), (11, 0, 1), (12, 0, 2)",
            "insert into chainer values (10, 1, 1), (11, 2, 2), (12, 2, 2)",
            "insert into snapshot_chainer(chainer_id, snapshot_id, name) values (10, -1, 'Kick W'), (10, 1, 'Kick W'), (11, -1, 'Rack 2'), (11, 1, 'Rack 2'), (12, -1, ''), (12, 1, '')",
            // Two input channels set up: the third rack is hidden in SuperRack.
            "insert into config_info values (0, 2)",
            $"insert into plugin_preset values (1, 'h1', 0, '{OldXml}')",
            "insert into plug values (100, 10, 0, 'SSL CH', 'SCHM', '', 0, 0, 0, -1, 'Waves', 0, 0)",
            "insert into snapshot_plugin(plug_id, preset_id, snapshot_id, setup_type_id, bypass, mute) values (100, 1, -1, -1, 0, 0), (100, 1, 1, -1, 0, 0)",
        })
            db.Exec(sql);
    }

    static List<string> TrackLines(string name, WavesState st)
    {
        var b = new Vst3Blob(1, new ulong[] { 1 }, new ulong[] { 3, 2 }, WavesComponent.Build(st), "");
        var l = new List<string> { $"  <TRACK {{{name}}}", $"    NAME {name}", "    <FXCHAIN", $"      BYPASS {(st.Bypass ? 1 : 0)} 0 0",
            "      <VST \"VST3: X (Waves)\" \"WaveShell1-VST3 16.0.vst3\" 0 \"\" 1{0} \"\"" };
        l.AddRange(b.Lines().Select(x => "        " + x));
        l.AddRange(new[] { "      >", "    >", "  >" });
        return l;
    }

    static readonly WavesState NewKick = new("SCHM", "<PresetChunkXMLTree><PluginSubComp>SCHM</PluginSubComp><New/></PresetChunkXMLTree>", true);
    static readonly WavesState Vox = new("CL76", "<PresetChunkXMLTree><PluginSubComp>CL76</PluginSubComp></PresetChunkXMLTree>", false);

    static string ProjectText()
    {
        var l = new List<string> { "<REAPER_PROJECT 0.1 \"7.0\" 0" };
        l.AddRange(TrackLines("Kick", NewKick));
        l.AddRange(TrackLines("Vox", Vox));
        l.Add(">");
        return string.Join("\n", l);
    }

    static string TempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "wrs-bridge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void TransferToSession()
    {
        string dir = TempDir();
        try
        {
            string sprk = Path.Combine(dir, "test.sprk");
            MakeSession(sprk);
            var project = new RppProject(null, ProjectText());
            var catalog = EmptyCatalog();
            var session = SrSession.Load(sprk, catalog);
            Assert.Equal(new[] { "Kick W", "Rack 2" }, session.Racks.Select(r => r.Label));
            Assert.True(session.Racks[0].IsMono);
            Assert.Equal(new[] { 0 }, BridgeEngine.AutoPairs(project.Tracks.Select(t => t.Name).ToList(), session.Racks.Select(r => r.Label).ToList()).Select(p => p.Rack));

            var rep = BridgeEngine.PushToSuperRack(new[] { new BridgePair(project.Tracks[1], session.Racks[0]), new BridgePair(project.Tracks[2], session.Racks[1]) },
                session, catalog, sprk);
            Assert.Equal(2, rep.Lines.Count);
            Assert.Empty(rep.Warnings);

            var after = SrSession.Load(sprk, catalog);
            Assert.Equal(NewKick.Xml, after.Racks[0].Plugs[0].State.Xml);
            Assert.True(after.Racks[0].Plugs[0].State.Bypass);
            Assert.Equal("Vox", after.Racks[1].Label);
            Assert.Equal(new[] { "CL76" }, after.Racks[1].Plugs.Select(p => p.Cc));

            // Snapshots keep their settings; the new chain is in every snapshot.
            using (var db = new SqliteDb(sprk))
            {
                Assert.Equal(OldXml, db.Query("select pp.preset from snapshot_plugin sp join plugin_preset pp on pp.id = sp.preset_id where sp.plug_id = 100 and sp.snapshot_id = 1")[0][0]);
                Assert.Equal("2", db.Query("select count(*) from snapshot_plugin sp join plug p on p.id = sp.plug_id where p.chainer_id = 11")[0][0]);
                Assert.Equal(Sha3.Hex256(NewKick.Xml), db.Query("select hash from plugin_preset where preset = ?", NewKick.Xml)[0][0]);
            }
            Assert.True(File.Exists(sprk + ".bak"));

            BridgeEngine.RestoreBackup(sprk);
            var undone = SrSession.Load(sprk, catalog);
            Assert.Equal(OldXml, undone.Racks[0].Plugs[0].State.Xml);
            Assert.Empty(undone.Racks[1].Plugs);
            Assert.Equal("Rack 2", undone.Racks[1].Label);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void ModelTransfersBothWays()
    {
        string dir = TempDir();
        try
        {
            string sprk = Path.Combine(dir, "show.sprk");
            string rpp = Path.Combine(dir, "mix.rpp");
            MakeSession(sprk);
            File.WriteAllText(rpp, ProjectText());
            bool running = false;
            var cat = EmptyCatalog();
            cat.AddVst3("SCHM", new Vst3Info(1919131552, "5653545343484D73736C6368616E6E65", "SSLChannel Mono (Waves)", "WaveShell1-VST3 16.0.vst3", 16000));
            var m = new BridgeModel(() => running, () => cat, Path.Combine(dir, "presets"), Path.Combine(dir, "fx"));
            m.OpenProject(rpp);
            m.OpenSession(sprk);

            // Towards SuperRack: Kick pairs with "Kick W", Vox has no pair until chosen.
            var rows = m.Rows;
            Assert.Equal(new[] { "Kick", "Vox" }, rows.Select(r => r.Source));
            Assert.Equal("настройки", rows[0].Status);
            Assert.Equal("нет пары", rows[1].Status);
            Assert.Equal(1, m.TransferCount);
            m.SetTarget(rows[1].Id, m.Targets(rows[1].Id).Single(t => t.Title == "Rack 2").Id);
            Assert.Equal("новая цепочка", m.Rows[1].Status);
            Assert.Contains("Rack станет «Vox»", m.Rows[1].Note);

            // A running SuperRack stops the write.
            running = true;
            Assert.True(m.UpdateSuperRackRunning());
            Assert.False(m.CanTransfer);
            Assert.Throws<BridgeException>(() => m.Transfer());
            running = false;
            m.UpdateSuperRackRunning();
            Assert.True(m.CanTransfer);

            var result = m.Transfer();
            Assert.StartsWith("Перенесено в «show.sprk»: 2", result.Summary);
            Assert.Equal("Vox", SrSession.Load(sprk, cat).Racks[1].Label);
            result.Undo!();
            Assert.Equal("Rack 2", SrSession.Load(sprk, cat).Racks[1].Label);

            // Towards REAPER: "Kick W" onto Kick (only settings), CL76 is not in REAPER.
            m.SwapDirection();
            var back = m.Rows.Single();
            Assert.Equal("Kick W", back.Source);
            Assert.Equal("Kick", back.Target);
            var r2 = m.Transfer();
            Assert.True(File.Exists(rpp + ".bak"));
            var written = RppProject.Load(rpp);
            Assert.Equal(OldXml, written.Tracks[1].WavesStates[0].Xml);
            Assert.Equal(Vox.Xml, written.Tracks[2].WavesStates[0].Xml);
            r2.Undo!();
            Assert.Equal(NewKick.Xml, RppProject.Load(rpp).Tracks[1].WavesStates[0].Xml);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    /// <summary>A working session fills only on request, a new one by itself; a taken rack swaps.</summary>
    [Fact]
    public void ModelPairsInOrder()
    {
        Assert.Equal(new[] { (0, 0), (1, 2), (2, 1), (3, 3) }, BridgeEngine.OrderPairs(new[] { false, true, false, true }, new[] { false, false, true, false }));
        string dir = TempDir();
        try
        {
            string sprk = Path.Combine(dir, "show.sprk");
            string rpp = Path.Combine(dir, "mix.rpp");
            MakeSession(sprk);
            // Input 0 is what REAPER gives to tracks that never record, so it says nothing of the width.
            File.WriteAllText(rpp, ProjectText().Replace("    NAME Kick", "    NAME Kick\n    REC 0 0 0 0 0 0 0 0").Replace("    NAME Vox", "    NAME Vox\n    REC 0 1027 1 0 0 0 0 0"));
            Assert.Equal(new bool?[] { null, null, true }, RppProject.Load(rpp).Tracks.Select(t => t.StereoInput));
            var cat = EmptyCatalog();
            var m = new BridgeModel(() => false, () => cat, Path.Combine(dir, "presets"), Path.Combine(dir, "fx"));
            m.OpenProject(rpp);
            m.OpenSession(sprk);
            Assert.Equal(new[] { "Kick W", "—" }, m.Rows.Select(r => r.Target));
            Assert.True(m.CanPairInOrder);
            m.PairInOrder();
            Assert.Equal(new[] { "Kick W", "Rack 2" }, m.Rows.Select(r => r.Target));
            Assert.False(m.CanPairInOrder);

            var tiles = m.Targets("t1");
            Assert.Equal(new[] { "1", "2" }, tiles.Select(t => t.Number));
            Assert.True(tiles[0] is { Selected: true, Filled: true, Owner: null, Stereo: false });
            Assert.True(tiles[1] is { Selected: false, Filled: false, Owner: "Vox", Stereo: true });
            m.SetTarget("t1", "11");
            Assert.Equal(new[] { "Rack 2", "Kick W" }, m.Rows.Select(r => r.Target));
            m.SetTarget("t1", "");
            Assert.Equal(new[] { "—", "Kick W" }, m.Rows.Select(r => r.Target));

            using (var db = new SqliteDb(sprk))
                foreach (string sql in new[] { "delete from snapshot_plugin", "delete from plug", "update snapshot_chainer set name = ''" }) db.Exec(sql);
            m.OpenSession(sprk);
            Assert.Equal(new[] { "Rack 1", "Rack 2" }, m.Rows.Select(r => r.Target));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    /// <summary>Saved in REAPER after it was opened here: not overwritten.</summary>
    [Fact]
    public void ProjectChangedSinceItWasReadIsNotOverwritten()
    {
        string dir = TempDir();
        try
        {
            string sprk = Path.Combine(dir, "show.sprk"), rpp = Path.Combine(dir, "mix.rpp");
            MakeSession(sprk);
            File.WriteAllText(rpp, ProjectText());
            var cat = EmptyCatalog();
            cat.AddVst3("SCHM", new Vst3Info(1919131552, "5653545343484D73736C6368616E6E65", "SSLChannel Mono (Waves)", "WaveShell1-VST3 16.0.vst3", 16000));
            var pairs = new[] { new BridgePair(null, SrSession.Load(sprk, cat).Racks[0]) };
            var opened = RppProject.Load(rpp);
            string edited = ProjectText().Replace("NAME Vox", "NAME Lead");
            File.WriteAllText(rpp, edited);
            Assert.Contains("Перечитать", Assert.Throws<BridgeException>(() => BridgeEngine.PullToReaper(pairs, opened, cat, rpp)).Message);
            Assert.Equal(edited, File.ReadAllText(rpp));
            BridgeEngine.PullToReaper(pairs, RppProject.Load(rpp), cat, rpp);
            Assert.Equal(new[] { "Kick", "Lead", "Kick W" }, RppProject.Load(rpp).NormalTracks.Select(t => t.Name));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void RereadKeepsPairsWithTheirTracks()
    {
        string dir = TempDir();
        try
        {
            string sprk = Path.Combine(dir, "show.sprk"), rpp = Path.Combine(dir, "mix.rpp");
            MakeSession(sprk);
            File.WriteAllText(rpp, ProjectText());
            bool running = false;
            var cat = EmptyCatalog();
            var m = new BridgeModel(() => running, () => cat, Path.Combine(dir, "presets"), Path.Combine(dir, "fx"));
            m.OpenProject(rpp);
            m.OpenSession(sprk);
            m.PairInOrder();
            m.SetTarget("t1", "11");
            Assert.Equal(new[] { "Rack 2", "Kick W" }, m.Rows.Select(r => r.Target));
            m.Toggle("t2");
            static string Show(BridgeModel m) => string.Join(" ", m.Rows.Select(r => $"{r.Source}-{r.Target}-{r.Included}"));

            // A track inserted on top in REAPER, one renamed.
            var lines = ProjectText().Replace("    NAME Vox", "    NAME Lead").Split('\n').ToList();
            lines.InsertRange(1, TrackLines("New", Vox));
            File.WriteAllText(rpp, string.Join("\n", lines));
            Assert.Contains("Перечитать", Assert.Throws<BridgeException>(() => m.Transfer()).Message);
            m.Reload();
            Assert.Equal("New-—-True Kick-Rack 2-True Lead-Kick W-False", Show(m));

            // SuperRack changed the session and quit: read again by itself; its file is not put back while it runs.
            var undo = m.UndoWrite(sprk, existed: true);
            running = true;
            Assert.True(m.UpdateSuperRackRunning());
            Assert.Equal("SuperRack запущен", Assert.Throws<BridgeException>(undo).Message);
            void Rename(string name, int later)
            {
                using (var db = new SqliteDb(sprk)) db.Exec("update snapshot_chainer set name = ? where chainer_id = 11", name);
                File.SetLastWriteTimeUtc(sprk, DateTime.UtcNow.AddSeconds(later));
            }
            Rename("Lead W", 5);
            Assert.False(m.UpdateSuperRackRunning());
            running = false;
            Assert.True(m.UpdateSuperRackRunning());
            Assert.Equal(new[] { "—", "Lead W", "Kick W" }, m.Rows.Select(r => r.Target));

            // Started, saved and quit between two looks: a transfer refuses, the next look reads the session.
            Rename("Vox W", 10);
            Assert.Contains("Перечитать", Assert.Throws<BridgeException>(() => m.Transfer()).Message);
            Assert.True(m.UpdateSuperRackRunning());
            Assert.False(m.UpdateSuperRackRunning());
            Assert.Equal("New-—-True Kick-Vox W-True Lead-Kick W-False", Show(m));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    /// <summary>What a crashed SuperRack left in the -wal is in the .bak too.</summary>
    [Fact]
    public void BackupIncludesWal()
    {
        string dir = TempDir();
        try
        {
            string live = Path.Combine(dir, "live.sprk"), crashed = Path.Combine(dir, "crashed.sprk"), kept = Path.Combine(dir, "kept.sprk");
            MakeSession(live);
            using (var db = new SqliteDb(live))
            {
                db.Query("pragma journal_mode=wal");
                db.Exec("update snapshot_chainer set name = 'In wal' where chainer_id = 11");
                foreach (string suffix in new[] { "", "-wal" })
                {
                    // SQLite still has the file open.
                    using var from = new FileStream(live + suffix, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var to = File.Create(crashed + suffix);
                    from.CopyTo(to);
                }
            }
            SrWriter.BackUp(crashed);
            File.Copy(crashed + ".bak", kept);
            Assert.Equal("In wal", SrSession.Load(kept, EmptyCatalog()).Racks[1].Label);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void ModelNewProjectAndPresets()
    {
        string dir = TempDir();
        try
        {
            string sprk = Path.Combine(dir, "show.sprk");
            MakeSession(sprk);
            var cat = EmptyCatalog();
            cat.AddVst3("SCHM", new Vst3Info(1919131552, "5653545343484D73736C6368616E6E65", "SSLChannel Mono (Waves)", "WaveShell1-VST3 16.0.vst3", 16000));
            var m = new BridgeModel(() => false, () => cat, Path.Combine(dir, "presets"), Path.Combine(dir, "fx"));
            m.OpenSession(sprk);
            m.Direction = BridgeDirection.ToReaper;
            Assert.Equal("новый проект", m.Rows.Single().Status);

            // Without an open project the transfer creates one; Undo removes it.
            string fresh = Path.Combine(dir, "new.rpp");
            var r = m.Transfer(fresh);
            Assert.True(m.HasProject);
            var created = RppProject.Load(fresh);
            Assert.Equal("Kick W", created.NormalTracks.Single().Name);
            Assert.Equal(OldXml, created.NormalTracks.Single().WavesStates.Single().Xml);
            r.Undo!();
            Assert.False(File.Exists(fresh));
            Assert.False(m.HasProject);

            // A session rack as an FX Chain, then a preset file and a preset inside the session.
            var rackPreset = m.Presets.Single(p => p.Group == BridgePresetGroup.Rack);
            var (fx, files) = m.ExportFxChains(new[] { rackPreset.Id });
            Assert.Equal(Path.Combine(dir, "fx", "Kick W.RfxChain"), Assert.Single(files));
            Assert.Equal(new[] { "Kick W.RfxChain" }, m.FxChainConflicts(new[] { rackPreset.Id }));
            var source = new BridgePresetSource.FxChain(files[0]);
            Assert.Equal(("Kick W", "SSLChannel Mono"), m.PresetPlugins(source));
            m.SavePreset(source, "Kick", intoSession: false);
            Assert.True(m.PresetFileExists("Kick"));
            Assert.Equal("Kick", m.Presets.Single(p => p.Group == BridgePresetGroup.Folder).Name);
            var saved = m.SavePreset(source, "Kick", intoSession: true);
            Assert.Equal("Kick", m.Presets.Single(p => p.Group == BridgePresetGroup.Session).Name);
            Assert.Equal("SSL CH", m.Presets.Single(p => p.Group == BridgePresetGroup.Session).Plugins);
            saved.Undo!();
            Assert.DoesNotContain(m.Presets, p => p.Group == BridgePresetGroup.Session);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
