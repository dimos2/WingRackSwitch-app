import Carbon
import Foundation

/// What a computer hotkey does; the raw value is the key in `AppConfig.hotkeys`.
public enum HotkeyAction: String, CaseIterable, Identifiable {
    case prevSnapshot, nextSnapshot, storeSnapshot, saveSession

    public var id: String { rawValue }

    public var title: String {
        switch self {
        case .prevSnapshot: return L("Предыдущий снапшот", "Previous snapshot")
        case .nextSnapshot: return L("Следующий снапшот", "Next snapshot")
        case .storeSnapshot: return L("Сохранить снапшот", "Store snapshot")
        case .saveSession: return L("Сохранить сессию", "Save session")
        }
    }

    /// Hotkey id for Carbon: 1-based position.
    var number: UInt32 { UInt32(Self.allCases.firstIndex(of: self)! + 1) }
}

/// A system-wide key combination: a virtual key code and Carbon modifiers, with its text for people.
public struct Hotkey: Codable, Equatable {
    public var keyCode: UInt32
    public var modifiers: UInt32
    public var text: String

    public init(keyCode: UInt32, modifiers: UInt32, text: String) {
        self.keyCode = keyCode
        self.modifiers = modifiers
        self.text = text
    }

    public func sameKeys(_ other: Hotkey) -> Bool { keyCode == other.keyCode && modifiers == other.modifiers }

    static let functionKeys: [UInt16: String] = [
        122: "F1", 120: "F2", 99: "F3", 118: "F4", 96: "F5", 97: "F6", 98: "F7", 100: "F8", 101: "F9", 109: "F10",
        103: "F11", 111: "F12", 105: "F13", 107: "F14", 113: "F15", 106: "F16", 64: "F17", 79: "F18", 80: "F19", 90: "F20",
    ]
    static let namedKeys: [UInt16: String] = [
        123: "←", 124: "→", 125: "↓", 126: "↑", 49: "Space", 36: "↩", 76: "⌤", 48: "⇥", 51: "⌫", 117: "⌦",
        115: "Home", 119: "End", 116: "PgUp", 121: "PgDn",
    ]
    /// Modifier keys pressed on their own do not make a combination.
    static let modifierKeys: Set<UInt16> = [54, 55, 56, 57, 58, 59, 60, 61, 62, 63]

    /// The combination pressed, or nil when it may not be a hotkey: a key that types (a letter, a
    /// digit, Space) needs ⌘, ⌃ or ⌥, so it keeps typing in every other program; F1–F20 may go alone.
    public static func make(keyCode: UInt16, command: Bool, option: Bool, control: Bool, shift: Bool, characters: String?) -> Hotkey? {
        guard !modifierKeys.contains(keyCode) else { return nil }
        let function = functionKeys[keyCode]
        guard function != nil || command || option || control else { return nil }
        guard let key = function ?? namedKeys[keyCode] ?? characters?.uppercased().trimmingCharacters(in: .whitespacesAndNewlines),
              !key.isEmpty else { return nil }
        var m: UInt32 = 0
        var text = ""
        if control { m |= UInt32(controlKey); text += "⌃" }
        if option { m |= UInt32(optionKey); text += "⌥" }
        if shift { m |= UInt32(shiftKey); text += "⇧" }
        if command { m |= UInt32(cmdKey); text += "⌘" }
        return Hotkey(keyCode: UInt32(keyCode), modifiers: m, text: text + key)
    }
}

/// Registers hotkeys with the system (Carbon `RegisterEventHotKey`: no accessibility permission
/// needed) and reports presses on the main thread.
final class HotkeyCenter {
    static let signature: OSType = 0x5752_5357 // "WRSW"

    var onPress: ((UInt32) -> Void)?
    private var refs: [EventHotKeyRef] = []
    private var handler: EventHandlerRef?

    /// Replaces the registered hotkeys; returns the ids the system refused (taken by another program).
    func register(_ keys: [(id: UInt32, key: Hotkey)]) -> [UInt32] {
        unregisterAll()
        installHandler()
        var refused: [UInt32] = []
        for (id, key) in keys {
            var ref: EventHotKeyRef?
            let status = RegisterEventHotKey(key.keyCode, key.modifiers, EventHotKeyID(signature: Self.signature, id: id),
                                             GetApplicationEventTarget(), 0, &ref)
            if status == noErr, let ref = ref { refs.append(ref) } else { refused.append(id) }
        }
        return refused
    }

    func unregisterAll() {
        for ref in refs { UnregisterEventHotKey(ref) }
        refs = []
    }

    private func installHandler() {
        guard handler == nil else { return }
        var spec = EventTypeSpec(eventClass: OSType(kEventClassKeyboard), eventKind: UInt32(kEventHotKeyPressed))
        InstallEventHandler(GetApplicationEventTarget(), { _, event, userData in
            var id = EventHotKeyID()
            let status = GetEventParameter(event, EventParamName(kEventParamDirectObject), EventParamType(typeEventHotKeyID),
                                           nil, MemoryLayout<EventHotKeyID>.size, nil, &id)
            guard status == noErr, id.signature == HotkeyCenter.signature, let userData = userData else { return OSStatus(eventNotHandledErr) }
            let center = Unmanaged<HotkeyCenter>.fromOpaque(userData).takeUnretainedValue()
            center.onPress?(id.id)
            return noErr
        }, 1, &spec, Unmanaged.passUnretained(self).toOpaque(), &handler)
    }
}
