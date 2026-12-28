using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace WingRackSwitch.Bridge;

/// <summary>A SuperRack rack preset ("Super-Rack Chainer"): plugins by slot.</summary>
sealed class RackPreset
{
    public sealed record Slot(int Index, string Cc, string Name, bool Bypass, string Xml);

    public string Name { get; set; }
    public List<Slot> Slots { get; }

    public RackPreset(string name, List<Slot> slots)
    {
        Name = name;
        Slots = slots;
    }

    public IEnumerable<string> PluginNames => Slots.Select(s => s.Name.Length == 0 ? s.Cc : s.Name);

    /// <summary>The slots REAPER can take; the others are added to <paramref name="missing"/>.</summary>
    public List<WavesState> States(WavesCatalog catalog, List<string> missing)
    {
        var out_ = new List<WavesState>();
        foreach (var s in Slots)
        {
            if (catalog.Vst3.ContainsKey(s.Cc) && s.Xml.Length > 0)
                out_.Add(new WavesState(s.Cc, s.Xml, s.Bypass));
            else
                missing.Add($"{Name}: {(s.Name.Length == 0 ? s.Cc : s.Name)} ({s.Cc})");
        }
        return out_;
    }

    /// <summary>The .xps files of the preset folder, by name.</summary>
    public static List<RackPreset> LoadFolder(string folder)
    {
        var out_ = new List<RackPreset>();
        IEnumerable<string> files;
        try
        {
            files = Directory.Exists(folder)
                ? Directory.EnumerateFiles(folder).Where(f => Path.GetExtension(f).Equals(".xps", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(f => Path.GetFileName(f), StringComparer.CurrentCultureIgnoreCase).ToList()
                : Enumerable.Empty<string>();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return out_;
        }
        foreach (string f in files)
        {
            string text;
            try
            {
                text = File.ReadAllText(f, Encoding.UTF8);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var p in ChainerXml.Parse(text))
            {
                if (p.Name.Length == 0) p.Name = Path.GetFileNameWithoutExtension(f);
                out_.Add(p);
            }
        }
        return out_;
    }
}

/// <summary>The XML of a rack preset, as SuperRack writes it into a .xps file or a session.</summary>
static class ChainerXml
{
    const string Params = """
        0 * * 0 * * 0 0 0 0
        0 0 0 0 0 * 0 0 0 *
        * * * * * * * * * *
        * * * * * * 0 0 0 0
        * * * 0 * * * * * *
        0 * * * * * * * * 0
        * * * * * * * * * *
        * * * * * 0 0 * * *
        * * * * * * * * * *
        * * * * * * * * 0 *
        * * * * * 1 0 * * 0
        * * * * * * * * * *
        * * * * * * * * * 0
        * * * * * * * * * *
        * * * * * * * 16 * *
        * * * * * * * * * *
        * * * * * * * * * *
        * * * * * * * * * *
        * * * * * * * * * *
        * * * * * * * * * *
        * * * * * * * *
        """;

    static string Esc(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    /// <summary>
    /// <paramref name="forSession"/>: the form SuperRack keeps inside a session, the name in a column of its own.
    /// Line breaks are "\n" as on mac, whatever the platform.
    /// </summary>
    public static string Build(string name, IReadOnlyList<WavesState> states, WavesCatalog catalog, bool forSession)
    {
        var slots = new StringBuilder("<PluginSpecificXMLData>\n    <selected_slot index=\"0\" />\n");
        for (int i = 0; i < states.Count; i++)
        {
            var st = states[i];
            int inputs = catalog.WidthOf(st.Cc) == WavesCatalog.Width.Mono ? 1 : 2;
            string ai = string.Concat(Enumerable.Repeat("      <ArtistInput>-1 -1</ArtistInput>\n", inputs));
            string cdata = st.Xml.Replace("]]>", "]]]]><![CDATA[>");
            slots.Append(Lines(
                $"    <slot index=\"{i}\">",
                "     <SlotArtistInputs>",
                ai + "     </SlotArtistInputs>",
                "     <slot_data>",
                $"      <plugin_preset Name=\"\"><![CDATA[{cdata}",
                "]]></plugin_preset>",
                $"      <plugin_current_setup Name=\"\">set{st.ActiveSetup}</plugin_current_setup>",
                $"      <plugin_name>{Esc(catalog.ShortName(st.Cc))}</plugin_name>",
                $"      <plugin_id>{st.Cc}</plugin_id>",
                "      <plugin_vendor>Waves</plugin_vendor>",
                $"      <plugin_bypass>{(st.Bypass ? "true" : "false")}</plugin_bypass>",
                "      <plugin_disabled>false</plugin_disabled>",
                "      <plugin_side_chain>false</plugin_side_chain>",
                "      <plugin_ignore_latency>false</plugin_ignore_latency>",
                "     </slot_data>",
                "     <slot_floating_window>",
                "      <Docked>true</Docked>",
                "      <IsShowing>false</IsShowing>",
                "      <PosX>-9999</PosX>",
                "      <PosY>-9999</PosY>",
                "      <ScalePrecentage>100</ScalePrecentage>",
                "      <AlwaysOnTop>false</AlwaysOnTop>",
                "     </slot_floating_window>",
                "     <slot_recall_safe>false</slot_recall_safe>",
                "    </slot>",
                ""));
        }
        slots.Append("   </PluginSpecificXMLData>");
        string p = Params.Replace("\r\n", "\n");
        return Lines(
            "<PresetChunkXMLTree version=\"3\">",
            $" <Preset Name=\"{Esc(name)}\" GenericType=\"MCAT\">",
            "  <PresetHeader>",
            "   <Group />",
            "   <PluginName>Super-Rack Chainer</PluginName>",
            "   <PluginSubComp>MCMR</PluginSubComp>",
            "   <PluginVersion>15.12.127.475</PluginVersion>",
            "   <ActiveSetup>SETUP_A</ActiveSetup>",
            $"   <LoadMenuCategory>{(forSession ? "Factory" : "User")}</LoadMenuCategory>",
            $"   <ReadOnly>{(forSession ? "true" : "false")}</ReadOnly>",
            "  </PresetHeader>",
            "  <PresetData Setup=\"SETUP_A\">",
            $"   <Parameters Type=\"RealWorld\">{p}</Parameters>",
            "   " + slots,
            "  </PresetData>",
            "  <PresetData Setup=\"SETUP_B\">",
            $"   <Parameters Type=\"RealWorld\">{p}</Parameters>",
            "   <PluginSpecificXMLData />",
            "  </PresetData>",
            " </Preset>",
            "</PresetChunkXMLTree>",
            "");
    }

    static string Lines(params string[] lines) => string.Join("\n", lines);

    /// <summary>The MCAT presets of a .xps file or a session's user_presets row; slots of the active setup.</summary>
    public static List<RackPreset> Parse(string text)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Parse(text, LoadOptions.PreserveWhitespace);
        }
        catch (XmlException)
        {
            return new List<RackPreset>();
        }
        var out_ = new List<RackPreset>();
        if (doc.Root is not { } root) return out_;
        foreach (var p in root.Elements("Preset"))
        {
            if ((string?)p.Attribute("GenericType") != "MCAT") continue;
            var header = new Dictionary<string, string>();
            foreach (var h in p.Elements("PresetHeader").Elements()) header[h.Name.LocalName] = h.Value;
            var datas = new List<(string Setup, List<RackPreset.Slot> Slots)>();
            foreach (var d in p.Elements("PresetData"))
            {
                var slots = new List<RackPreset.Slot>();
                foreach (var s in d.Elements().Elements("slot"))
                {
                    var fields = new Dictionary<string, string>();
                    foreach (var f in s.Elements("slot_data").Elements()) fields[f.Name.LocalName] = f.Value;
                    if (!fields.TryGetValue("plugin_id", out var cc) || cc.Length == 0) continue;
                    int.TryParse((string?)s.Attribute("index") ?? "0", out int index);
                    slots.Add(new RackPreset.Slot(index, cc, fields.GetValueOrDefault("plugin_name") ?? "",
                        fields.GetValueOrDefault("plugin_bypass") == "true", WavesState.CleanXml(fields.GetValueOrDefault("plugin_preset") ?? "")));
                }
                datas.Add(((string?)d.Attribute("Setup") ?? "", slots));
            }
            string active = header.GetValueOrDefault("ActiveSetup") ?? "SETUP_A";
            var best = datas.LastOrDefault(x => (x.Setup == "CURRENT" || x.Setup == active) && x.Slots.Count > 0);
            if (best.Slots == null) best = datas.FirstOrDefault(x => x.Slots.Count > 0);
            if (best.Slots == null) continue;
            out_.Add(new RackPreset((string?)p.Attribute("Name") ?? "", best.Slots.OrderBy(s => s.Index).ToList()));
        }
        return out_;
    }
}
