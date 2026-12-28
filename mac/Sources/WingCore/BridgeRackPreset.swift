import Foundation

/// Пресет Rack SuperRack ("Super-Rack Chainer"): плагины по слотам.
struct RackPreset: Identifiable {
    enum Source: Equatable { case folder(URL), session(URL), rack(URL) }
    struct Slot { var index: Int; var cc: String; var name: String; var bypass: Bool; var xml: String }

    let id = UUID()
    var name: String
    var slots: [Slot]
    var source: Source

    var pluginNames: [String] { slots.map { $0.name.isEmpty ? $0.cc : $0.name } }

    func states(catalog: WavesCatalog, missing: inout [String]) -> [WavesState] {
        var out: [WavesState] = []
        for s in slots {
            if catalog.vst3[s.cc] != nil && !s.xml.isEmpty {
                out.append(WavesState(cc: s.cc, xml: s.xml, bypass: s.bypass))
            } else {
                missing.append("\(name): \(s.name.isEmpty ? s.cc : s.name) (\(s.cc))")
            }
        }
        return out
    }

    static var folder: URL { URL(fileURLWithPath: "/Users/Shared/Waves/Plug-In Settings/Super-Rack Chainer User Presets") }

    static func loadFolder() -> [RackPreset] {
        let fm = FileManager.default
        var out: [RackPreset] = []
        let files = ((try? fm.contentsOfDirectory(at: folder, includingPropertiesForKeys: nil)) ?? [])
            .filter { $0.pathExtension.lowercased() == "xps" }
            .sorted { $0.lastPathComponent.localizedCaseInsensitiveCompare($1.lastPathComponent) == .orderedAscending }
        for f in files {
            guard let text = try? String(contentsOf: f, encoding: .utf8) else { continue }
            for var p in ChainerXML.parse(text) {
                if p.name.isEmpty { p.name = f.deletingPathExtension().lastPathComponent }
                p.source = .folder(f)
                out.append(p)
            }
        }
        return out
    }
}

enum ChainerXML {
    static let params = """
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
    """

    static func esc(_ s: String) -> String {
        s.replacingOccurrences(of: "&", with: "&amp;").replacingOccurrences(of: "<", with: "&lt;")
            .replacingOccurrences(of: ">", with: "&gt;").replacingOccurrences(of: "\"", with: "&quot;")
    }

    /// forSession: формат, в котором SuperRack хранит пресет внутри сессии (имя в отдельной колонке).
    static func build(name: String, states: [WavesState], catalog: WavesCatalog, forSession: Bool) -> String {
        var slots = "<PluginSpecificXMLData>\n    <selected_slot index=\"0\" />\n"
        for (i, st) in states.enumerated() {
            let inputs = catalog.width(st.cc) == .mono ? 1 : 2
            let ai = String(repeating: "      <ArtistInput>-1 -1</ArtistInput>\n", count: inputs)
            let cdata = st.xml.replacingOccurrences(of: "]]>", with: "]]]]><![CDATA[>")
            slots += """
                <slot index="\(i)">
                 <SlotArtistInputs>
            \(ai)     </SlotArtistInputs>
                 <slot_data>
                  <plugin_preset Name=""><![CDATA[\(cdata)
            ]]></plugin_preset>
                  <plugin_current_setup Name="">set\(st.activeSetup)</plugin_current_setup>
                  <plugin_name>\(esc(catalog.shortName(st.cc)))</plugin_name>
                  <plugin_id>\(st.cc)</plugin_id>
                  <plugin_vendor>Waves</plugin_vendor>
                  <plugin_bypass>\(st.bypass ? "true" : "false")</plugin_bypass>
                  <plugin_disabled>false</plugin_disabled>
                  <plugin_side_chain>false</plugin_side_chain>
                  <plugin_ignore_latency>false</plugin_ignore_latency>
                 </slot_data>
                 <slot_floating_window>
                  <Docked>true</Docked>
                  <IsShowing>false</IsShowing>
                  <PosX>-9999</PosX>
                  <PosY>-9999</PosY>
                  <ScalePrecentage>100</ScalePrecentage>
                  <AlwaysOnTop>false</AlwaysOnTop>
                 </slot_floating_window>
                 <slot_recall_safe>false</slot_recall_safe>
                </slot>

            """
        }
        slots += "   </PluginSpecificXMLData>"
        return """
        <PresetChunkXMLTree version="3">
         <Preset Name="\(esc(name))" GenericType="MCAT">
          <PresetHeader>
           <Group />
           <PluginName>Super-Rack Chainer</PluginName>
           <PluginSubComp>MCMR</PluginSubComp>
           <PluginVersion>15.12.127.475</PluginVersion>
           <ActiveSetup>SETUP_A</ActiveSetup>
           <LoadMenuCategory>\(forSession ? "Factory" : "User")</LoadMenuCategory>
           <ReadOnly>\(forSession ? "true" : "false")</ReadOnly>
          </PresetHeader>
          <PresetData Setup="SETUP_A">
           <Parameters Type="RealWorld">\(params)</Parameters>
           \(slots)
          </PresetData>
          <PresetData Setup="SETUP_B">
           <Parameters Type="RealWorld">\(params)</Parameters>
           <PluginSpecificXMLData />
          </PresetData>
         </Preset>
        </PresetChunkXMLTree>

        """
    }

    static func parse(_ text: String) -> [RackPreset] {
        guard let data = text.data(using: .utf8) else { return [] }
        let p = Parser()
        let xp = XMLParser(data: data)
        xp.delegate = p
        xp.parse()
        return p.result()
    }

    private final class Parser: NSObject, XMLParserDelegate {
        struct PData { var setup: String; var slots: [RackPreset.Slot] }
        struct P { var name: String; var generic: String; var header: [String: String] = [:]; var datas: [PData] = [] }
        var presets: [P] = []
        var stack: [String] = []
        var slot: [String: String]? = nil
        var slotIndex = 0
        var field: String? = nil
        var fieldIsHeader = false
        var buf = ""

        func parser(_ parser: XMLParser, didStartElement name: String, namespaceURI: String?,
                    qualifiedName: String?, attributes a: [String: String] = [:]) {
            stack.append(name)
            let d = stack.count
            let parent = d >= 2 ? stack[d - 2] : ""
            if name == "Preset" && d == 2 {
                presets.append(P(name: a["Name"] ?? "", generic: a["GenericType"] ?? ""))
            } else if name == "PresetData" && d == 3 && !presets.isEmpty {
                presets[presets.count - 1].datas.append(PData(setup: a["Setup"] ?? "", slots: []))
            } else if name == "slot" && d == 5 {
                slot = [:]
                slotIndex = Int(a["index"] ?? "0") ?? 0
            } else if d == 7 && parent == "slot_data" && slot != nil {
                field = name; fieldIsHeader = false; buf = ""
            } else if d == 4 && parent == "PresetHeader" && !presets.isEmpty {
                field = name; fieldIsHeader = true; buf = ""
            }
        }

        func parser(_ parser: XMLParser, foundCharacters s: String) { if field != nil { buf += s } }
        func parser(_ parser: XMLParser, foundCDATA d: Data) { if field != nil { buf += String(decoding: d, as: UTF8.self) } }

        func parser(_ parser: XMLParser, didEndElement name: String, namespaceURI: String?, qualifiedName: String?) {
            let d = stack.count
            if let f = field, f == name, (fieldIsHeader ? d == 4 : d == 7) {
                if fieldIsHeader { presets[presets.count - 1].header[f] = buf } else { slot?[f] = buf }
                field = nil
            } else if name == "slot" && d == 5, let s = slot {
                if let cc = s["plugin_id"], !cc.isEmpty, !presets.isEmpty, !presets[presets.count - 1].datas.isEmpty {
                    let sl = RackPreset.Slot(index: slotIndex, cc: cc, name: s["plugin_name"] ?? "",
                                             bypass: s["plugin_bypass"] == "true", xml: cleanXML(s["plugin_preset"] ?? ""))
                    let pi = presets.count - 1
                    presets[pi].datas[presets[pi].datas.count - 1].slots.append(sl)
                }
                slot = nil
            }
            stack.removeLast()
        }

        func result() -> [RackPreset] {
            var out: [RackPreset] = []
            for p in presets where p.generic == "MCAT" {
                let active = p.header["ActiveSetup"] ?? "SETUP_A"
                let best = p.datas.last(where: { ($0.setup == "CURRENT" || $0.setup == active) && !$0.slots.isEmpty })
                    ?? p.datas.first(where: { !$0.slots.isEmpty })
                guard let b = best else { continue }
                out.append(RackPreset(name: p.name, slots: b.slots.sorted { $0.index < $1.index },
                                      source: .folder(URL(fileURLWithPath: "/"))))
            }
            return out
        }
    }
}
