import Foundation

/// One dot in the patch grid: WING channel → SuperRack rack.
public struct PatchEntry: Codable, Equatable {
    public var channel: Int
    // A rack is matched by name first and by index second, so the patch survives racks being
    // reordered or renamed in SuperRack.
    public var rackIndex: Int
    public var rackName: String

    public init(channel: Int, rackIndex: Int, rackName: String) {
        self.channel = channel
        self.rackIndex = rackIndex
        self.rackName = rackName
    }
}

/// A WING control learned from the OSC stream.
public struct ControlBinding: Codable, Equatable {
    public var address = ""
    /// Value that triggers the action; empty means "any press" (non-zero / ON).
    public var value = ""

    public init(address: String = "", value: String = "") {
        self.address = address
        self.value = value
    }
}

/// What to do when a WING show is opened and SuperRack has no session with its name.
public enum MissingSession: String, Codable, CaseIterable {
    /// Leave SuperRack as it is.
    case keep
    /// Save SuperRack's current state under the show's name.
    case saveCurrent
    /// Load anyway: SuperRack starts an empty session, as with a DiGiCo console.
    case loadEmpty
}

public struct AppConfig: Codable, Equatable {
    public var wingIp = ""
    public var wingPort = 2223
    public var renewIntervalMs = 8000
    public var autoConnect = true
    public var showWindowAtLaunch = true
    /// Interface language; takes effect at the next launch.
    public var language = Language.ru

    /// OSC address WING updates when a channel is selected, and the value it sends for CH 1.
    /// Defaults verified on WING FW 3.1: ",sfi" with the 0-based strip index as the integer.
    public var selectAddress = Self.wingSelectAddress
    public var selectBaseValue = 0
    public static let wingSelectAddress = "/$ctl/$stat/selidx"
    public static let wingSceneAddress = "/$ctl/lib/$active"
    /// The open show file ("I:/Tour.show"; "" when closed), FW 3.1.
    public static let wingShowAddress = "/$ctl/lib/$actshow"
    /// Input channels shown in the patch; aux, buses, mains and matrices follow them.
    public var channelCount = Strips.inputs

    public var proLinkName = "WING Rack Switch"
    /// Kept stable: SuperRack remembers the Assign by this id (32 hex digits).
    public var proLinkDeviceId = Self.newDeviceId()
    /// Vendor this device id was announced with. SuperRack keeps the vendor from the Assign, so a
    /// config from before the switch to WAVES gets a fresh id (see `load`).
    public var proLinkVendorId = Int(ProLinkServer.wavesVendor)
    /// Set by `load` when the device id was replaced; the app asks for a new Assign once.
    public var deviceIdReplaced = false

    public var prevPlugin = ControlBinding()
    public var nextPlugin = ControlBinding()
    public var encoder = ControlBinding()
    public var prevSnapshot = ControlBinding()
    public var nextSnapshot = ControlBinding()
    /// OSC address where WING reports the file of the recalled scene ("I:/Verse.snap", FW 3.1).
    /// "$actidx" next to it is the library cursor, not the recalled scene, so scenes go by name.
    public var sceneAddress = Self.wingSceneAddress
    /// Recall the SuperRack snapshot with the same name when a WING scene is recalled.
    public var followScenes = false
    /// Create that snapshot from SuperRack's current state when there is none (e.g. a scene just added on WING).
    public var createMissingSnapshots = false
    public var storeSnapshot = ControlBinding()
    /// Load the SuperRack session with the same name when a show is opened on WING.
    public var followShows = false
    public var missingSession = MissingSession.keep
    public var saveSession = ControlBinding()
    /// Name each patched rack after its WING channel.
    public var syncRackNames = false
    public var tapTempo = ControlBinding()
    /// A second Custom Controls encoder that turns SuperRack's tempo.
    public var tempoEncoder = ControlBinding()
    public var encoderStep = 1
    public var encoderAcceleration = true
    /// Steps per full 0..1 travel when a WING encoder reports an absolute position.
    public var encoderScale = 100.0
    /// Write the open rack's name to the Custom Controls encoder label on WING (not verified live).
    public var encoderRackLabel = false
    /// The encoder label WING had before the rack name was written over it ("…/enc/name" and the text),
    /// given back when the rack label is turned off; nil when nothing was written.
    public var encoderLabelBackup: ControlBinding?
    /// Write the neighbouring snapshot names to the labels of the previous/next snapshot buttons on WING.
    public var snapshotButtonLabels = false
    /// The labels those buttons had before the snapshot names went over them ("…/bu/name" and the
    /// text), given back when the names are turned off.
    public var snapshotLabelBackup: [ControlBinding] = []
    /// The MIDI message ("…/$fname", e.g. "CC 5:0") each learned Custom Controls element sent when
    /// it was learned, by "/$ctl/user/U/N/bu|bd|enc": the same place in another scene with another
    /// message is someone else's and is left alone.
    public var controlFnames: [String: String] = [:]

    /// Computer hotkeys by `HotkeyAction` raw value; they work while another program is in front.
    public var hotkeys: [String: Hotkey] = [:]

    /// Daily debug log in ~/Library/Logs/WingRackSwitch.
    public var logToFile = true
    /// Every message from WING and every SuperRack reply goes to the file, not only what the app acts on.
    public var verboseLog = false
    public var logRetentionDays = 14

    /// The patch of `patchSession`; those of other SuperRack sessions are in `sessionPatches`.
    public var patch: [PatchEntry] = []
    /// Path of the session's .sprk, "" for one not saved yet; nil until a session has been seen.
    public var patchSession: String?
    public var sessionPatches: [String: [PatchEntry]] = [:]
    /// Last rack list from SuperRack, so the grid can be edited while it is offline.
    public var knownRacks: [RackInfo] = []

    /// REAPER project and SuperRack session last open on the REAPER ⇄ SuperRack tab.
    public var bridgeProject = ""
    public var bridgeSession = ""
    /// Soundcheck tab: the scene file last read, the SoundGrid group ("" = found by itself) and
    /// whether new projects come with their tracks armed.
    public var soundcheckScene = ""
    public var soundcheckGroup = ""
    public var soundcheckArm = true
    /// First playback input X: track k plays back on X+k−1. Module and ExpCrd share one value
    /// (64 inputs, returns of SuperRack SoundGrid first); USB has its own: 1, every track back on the
    /// number it was recorded from, unless Performer returns take those inputs.
    public var soundcheckFirstPlayback = 33
    public var soundcheckFirstPlaybackUSB = 1

    public static func firstPlaybackKey(_ group: String) -> WritableKeyPath<AppConfig, Int> {
        group == "USB" ? \.soundcheckFirstPlaybackUSB : \.soundcheckFirstPlayback
    }

    public func firstPlayback(_ group: String) -> Int {
        min(max(self[keyPath: Self.firstPlaybackKey(group)], 1), WingPatch.outputCount(group))
    }
    /// The soundcheck in progress (nil: live), with the live patch it replaced.
    public var soundcheck: SoundcheckState?
    public var soundcheckButton = ControlBinding()
    /// Take record arm off all REAPER tracks on entering the soundcheck.
    public var reaperUnarmOnSoundcheck = true

    /// REAPER's OSC control surface: on/off, its address, the port it listens on and ours.
    public var reaperEnabled = false
    public var reaperIp = "127.0.0.1"
    public var reaperSendPort = 8000
    public var reaperListenPort = 9000
    public var reaperPlay = ControlBinding()
    public var reaperStop = ControlBinding()
    public var reaperRecord = ControlBinding()
    public var reaperMarker = ControlBinding()
    public var reaperPrevMarker = ControlBinding()
    public var reaperNextMarker = ControlBinding()

    public init() {}

    public static func newDeviceId() -> String {
        (0..<16).map { _ in UInt8.random(in: 0...255) }.hex
    }

    public var deviceIdBytes: [UInt8] {
        if let b = [UInt8](hex: proLinkDeviceId), b.count == 16 { return b }
        return [UInt8](repeating: 0, count: 16)
    }

    // Missing keys keep their defaults, so a config from an older version still loads.
    enum CodingKeys: String, CodingKey {
        case wingIp, wingPort, renewIntervalMs, autoConnect, showWindowAtLaunch, language
        case selectAddress, selectBaseValue, channelCount, proLinkName, proLinkDeviceId, proLinkVendorId
        case prevPlugin, nextPlugin, encoder, encoderStep, encoderAcceleration, encoderScale, encoderRackLabel, encoderLabelBackup
        case snapshotButtonLabels, snapshotLabelBackup, controlFnames
        case prevSnapshot, nextSnapshot, sceneAddress, followScenes, createMissingSnapshots, storeSnapshot
        case followShows, missingSession, saveSession, syncRackNames, tapTempo, tempoEncoder
        case hotkeys, logToFile, verboseLog, logRetentionDays, patch, patchSession, sessionPatches, knownRacks
        case bridgeProject, bridgeSession, soundcheckScene, soundcheckGroup, soundcheckArm
        case reaperEnabled, reaperIp, reaperSendPort, reaperListenPort
        case soundcheckFirstPlayback, soundcheckFirstPlaybackUSB, soundcheck, soundcheckButton, reaperUnarmOnSoundcheck
        case reaperPlay, reaperStop, reaperRecord, reaperMarker, reaperPrevMarker, reaperNextMarker
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        func get<T: Decodable>(_ key: CodingKeys, _ fallback: T) -> T {
            (try? c.decodeIfPresent(T.self, forKey: key)) ?? fallback
        }
        let d = AppConfig()
        wingIp = get(.wingIp, d.wingIp)
        wingPort = get(.wingPort, d.wingPort)
        renewIntervalMs = get(.renewIntervalMs, d.renewIntervalMs)
        autoConnect = get(.autoConnect, d.autoConnect)
        showWindowAtLaunch = get(.showWindowAtLaunch, d.showWindowAtLaunch)
        language = get(.language, d.language)
        selectAddress = get(.selectAddress, d.selectAddress)
        selectBaseValue = get(.selectBaseValue, d.selectBaseValue)
        // Up to 64 "channels" used to be allowed; past CH 40 they were aux and bus strips, now rows of their own.
        channelCount = min(max(get(.channelCount, d.channelCount), 1), Strips.inputs)
        proLinkName = get(.proLinkName, d.proLinkName)
        proLinkDeviceId = get(.proLinkDeviceId, d.proLinkDeviceId)
        // Versions before 0.2 announced DiGiCo and did not store the vendor.
        proLinkVendorId = get(.proLinkVendorId, 1)
        prevPlugin = get(.prevPlugin, d.prevPlugin)
        nextPlugin = get(.nextPlugin, d.nextPlugin)
        encoder = get(.encoder, d.encoder)
        prevSnapshot = get(.prevSnapshot, d.prevSnapshot)
        nextSnapshot = get(.nextSnapshot, d.nextSnapshot)
        sceneAddress = get(.sceneAddress, d.sceneAddress)
        followScenes = get(.followScenes, d.followScenes)
        createMissingSnapshots = get(.createMissingSnapshots, d.createMissingSnapshots)
        storeSnapshot = get(.storeSnapshot, d.storeSnapshot)
        followShows = get(.followShows, d.followShows)
        missingSession = get(.missingSession, d.missingSession)
        saveSession = get(.saveSession, d.saveSession)
        syncRackNames = get(.syncRackNames, d.syncRackNames)
        tapTempo = get(.tapTempo, d.tapTempo)
        tempoEncoder = get(.tempoEncoder, d.tempoEncoder)
        encoderStep = get(.encoderStep, d.encoderStep)
        encoderAcceleration = get(.encoderAcceleration, d.encoderAcceleration)
        encoderScale = get(.encoderScale, d.encoderScale)
        encoderRackLabel = get(.encoderRackLabel, d.encoderRackLabel)
        encoderLabelBackup = get(.encoderLabelBackup, d.encoderLabelBackup)
        snapshotButtonLabels = get(.snapshotButtonLabels, d.snapshotButtonLabels)
        snapshotLabelBackup = get(.snapshotLabelBackup, d.snapshotLabelBackup)
        controlFnames = get(.controlFnames, d.controlFnames)
        hotkeys = get(.hotkeys, d.hotkeys)
        logToFile = get(.logToFile, d.logToFile)
        verboseLog = get(.verboseLog, d.verboseLog)
        logRetentionDays = get(.logRetentionDays, d.logRetentionDays)
        patch = get(.patch, d.patch)
        patchSession = get(.patchSession, d.patchSession)
        sessionPatches = get(.sessionPatches, d.sessionPatches)
        knownRacks = get(.knownRacks, d.knownRacks)
        bridgeProject = get(.bridgeProject, d.bridgeProject)
        bridgeSession = get(.bridgeSession, d.bridgeSession)
        soundcheckScene = get(.soundcheckScene, d.soundcheckScene)
        soundcheckGroup = get(.soundcheckGroup, d.soundcheckGroup)
        soundcheckArm = get(.soundcheckArm, d.soundcheckArm)
        reaperEnabled = get(.reaperEnabled, d.reaperEnabled)
        soundcheckFirstPlayback = min(max(get(.soundcheckFirstPlayback, d.soundcheckFirstPlayback), 1), WingPatch.outputsPerGroup)
        soundcheckFirstPlaybackUSB = min(max(get(.soundcheckFirstPlaybackUSB, d.soundcheckFirstPlaybackUSB), 1), WingPatch.outputCount("USB"))
        soundcheck = get(.soundcheck, d.soundcheck)
        soundcheckButton = get(.soundcheckButton, d.soundcheckButton)
        reaperUnarmOnSoundcheck = get(.reaperUnarmOnSoundcheck, d.reaperUnarmOnSoundcheck)
        reaperIp = get(.reaperIp, d.reaperIp)
        reaperSendPort = get(.reaperSendPort, d.reaperSendPort)
        reaperListenPort = get(.reaperListenPort, d.reaperListenPort)
        reaperPlay = get(.reaperPlay, d.reaperPlay)
        reaperStop = get(.reaperStop, d.reaperStop)
        reaperRecord = get(.reaperRecord, d.reaperRecord)
        reaperMarker = get(.reaperMarker, d.reaperMarker)
        reaperPrevMarker = get(.reaperPrevMarker, d.reaperPrevMarker)
        reaperNextMarker = get(.reaperNextMarker, d.reaperNextMarker)

        // Before FW 3.x was known the select address had to be learned; fill in the verified one.
        if selectAddress.isEmpty {
            selectAddress = Self.wingSelectAddress
            selectBaseValue = 0
        }
        // Scenes went by "$actidx" number before they went by name.
        if sceneAddress.isEmpty || sceneAddress == "/$ctl/lib/$actidx" {
            sceneAddress = Self.wingSceneAddress
        }
        // Older versions could learn WING's "/*" liveness reply as a button; it is never a control.
        for kp in [\AppConfig.prevPlugin, \.nextPlugin, \.encoder, \.prevSnapshot, \.nextSnapshot,
                   \.storeSnapshot, \.saveSession, \.tapTempo, \.tempoEncoder] where self[keyPath: kp].address == "/*" {
            self[keyPath: kp] = ControlBinding()
        }
    }

    /// WINGRACKSWITCH_CONFIG points checks and probes at a config of their own.
    public static var fileURL: URL {
        if let path = ProcessInfo.processInfo.environment["WINGRACKSWITCH_CONFIG"], !path.isEmpty {
            return URL(fileURLWithPath: path)
        }
        return FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("WingRackSwitch", isDirectory: true)
            .appendingPathComponent("config.json")
    }

    public static func load() -> AppConfig {
        let url = fileURL
        guard let data = try? Data(contentsOf: url) else {
            // Save right away so the generated ProLink device id survives a crash before exit.
            let fresh = AppConfig()
            try? fresh.save()
            return fresh
        }
        if var c = try? JSONDecoder().decode(AppConfig.self, from: data) {
            if c.proLinkVendorId != Int(ProLinkServer.wavesVendor) {
                c.proLinkDeviceId = newDeviceId()
                c.proLinkVendorId = Int(ProLinkServer.wavesVendor)
                c.deviceIdReplaced = true
                try? c.save()
            }
            return c
        }
        // Keep the broken file for inspection. SuperRack knows the utility by its device id, so
        // keep that too if the broken file still shows it; otherwise the Assign would be lost.
        let bad = url.appendingPathExtension("bad")
        try? FileManager.default.removeItem(at: bad)
        try? FileManager.default.copyItem(at: url, to: bad)
        var fresh = AppConfig()
        if let id = salvageDeviceId(String(decoding: data, as: UTF8.self)) { fresh.proLinkDeviceId = id }
        try? fresh.save()
        return fresh
    }

    /// The ProLink device id from a config file that no longer parses as a whole.
    static func salvageDeviceId(_ text: String) -> String? {
        guard let re = try? NSRegularExpression(pattern: #""proLinkDeviceId"\s*:\s*"([0-9a-fA-F]{32})""#),
              let m = re.firstMatch(in: text, range: NSRange(text.startIndex..., in: text)),
              let r = Range(m.range(at: 1), in: text) else { return nil }
        return text[r].lowercased()
    }

    public func save() throws {
        let url = Self.fileURL
        try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        let e = JSONEncoder()
        e.outputFormatting = [.prettyPrinted, .sortedKeys]
        try e.encode(self).write(to: url, options: .atomic)
    }
}
