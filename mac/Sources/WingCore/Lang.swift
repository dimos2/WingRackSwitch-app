import Foundation

/// Interface language, chosen by hand in the settings.
public enum Language: String, Codable, CaseIterable {
    case ru
    case en
}

/// The language the interface speaks, fixed at launch: a new setting applies after a restart.
public enum Lang {
    public static var english = false
}

/// The text in the interface language: both versions sit side by side at the call site.
public func L(_ ru: String, _ en: String) -> String { Lang.english ? en : ru }

/// A name in the quotes of the interface language: «Kick» or “Kick”.
public func quoted(_ name: String) -> String { L("«\(name)»", "“\(name)”") }
