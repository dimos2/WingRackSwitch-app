import Foundation

/// One OSC 1.0 argument. `arrayOpen`/`arrayClose` are the '[' and ']' type tags.
public enum OscArg: Equatable {
    case int(Int32)
    case float(Float)
    case string(String)
    case blob(Data)
    case bool(Bool)
    case int64(Int64)
    case double(Double)
    case arrayOpen
    case arrayClose

    /// Textual form used for display and learning.
    public var text: String {
        switch self {
        case .int(let i): return String(i)
        case .float(let f): return Self.format(Double(f))
        case .double(let d): return Self.format(d)
        case .int64(let i): return String(i)
        case .string(let s): return s
        case .bool(let b): return b ? "T" : "F"
        case .blob(let d): return d.map { String(format: "%02X", $0) }.joined()
        case .arrayOpen: return "["
        case .arrayClose: return "]"
        }
    }

    static func format(_ v: Double) -> String {
        // Up to four decimals, no trailing zeros, "." as separator regardless of locale.
        var s = String(format: "%.4f", locale: Locale(identifier: "en_US_POSIX"), v)
        while s.contains(".") && (s.hasSuffix("0") || s.hasSuffix(".")) { s.removeLast() }
        return s == "-0" ? "0" : s
    }
}

/// Minimal OSC 1.0 message codec. Neither WING nor ProLink uses bundles; REAPER does, and
/// `decodePacket` unpacks them.
public struct OscMessage: Equatable {
    public let address: String
    public let args: [OscArg]

    public init(_ address: String, _ args: [OscArg] = []) {
        self.address = address
        self.args = args
    }

    /// WING replies with ",s", ",sff" or ",sfi", so the first argument is the value as text.
    public var primaryValue: String? { args.first?.text }

    public var formattedArgs: String {
        args.map { a -> String in
            switch a {
            case .string(let s): return "\"\(s)\""
            case .blob(let d): return "<blob \(d.count) B>"
            default: return a.text
            }
        }.joined(separator: "  ")
    }

    public var description: String { "\(address)  \(formattedArgs)" }

    // ---------------------------------------------------------------- encoding

    public func encode() -> Data {
        var d = Data()
        Self.writeString(&d, address)
        var tags = ","
        for a in args {
            switch a {
            case .int: tags += "i"
            case .float: tags += "f"
            case .string: tags += "s"
            case .blob: tags += "b"
            case .bool(let b): tags += b ? "T" : "F"
            case .int64: tags += "h"
            case .double: tags += "d"
            case .arrayOpen: tags += "["
            case .arrayClose: tags += "]"
            }
        }
        Self.writeString(&d, tags)
        for a in args {
            switch a {
            case .int(let i): d.appendBE(UInt32(bitPattern: i))
            case .float(let f): d.appendBE(f.bitPattern)
            case .string(let s): Self.writeString(&d, s)
            case .blob(let b):
                d.appendBE(UInt32(b.count))
                d.append(b)
                Self.pad(&d)
            case .int64(let i): d.appendBE(UInt64(bitPattern: i))
            case .double(let v): d.appendBE(v.bitPattern)
            case .bool, .arrayOpen, .arrayClose: break // no data bytes
            }
        }
        return d
    }

    /// Address only, no type tag string — the form WING documents for "/?" and "/*s".
    public static func encodeBare(_ address: String) -> Data {
        var d = Data()
        writeString(&d, address)
        return d
    }

    static func writeString(_ d: inout Data, _ s: String) {
        d.append(contentsOf: Array(s.utf8))
        d.append(0)
        pad(&d)
    }

    static func pad(_ d: inout Data) {
        while d.count % 4 != 0 { d.append(0) }
    }

    // ---------------------------------------------------------------- decoding

    /// A message, or every message of a bundle ("#bundle", time tag, then size-prefixed elements, nested too).
    public static func decodePacket(_ data: Data) -> [OscMessage] {
        let b = [UInt8](data)
        guard b.starts(with: Array("#bundle\0".utf8)) else { return decode(data).map { [$0] } ?? [] }
        var out: [OscMessage] = []
        var pos = 16
        while pos + 4 <= b.count {
            let size = Int(readU32(b, pos))
            pos += 4
            guard size > 0, pos + size <= b.count else { break }
            out += decodePacket(Data(b[pos..<(pos + size)]))
            pos += size
        }
        return out
    }

    public static func decode(_ data: Data) -> OscMessage? {
        let b = [UInt8](data)
        var pos = 0
        // SuperRack sends "waves.com/remote/GiveOperationMode" without the leading slash, so any
        // non-empty address is accepted.
        guard let address = readString(b, &pos), !address.isEmpty else { return nil }
        guard pos < b.count, b[pos] == UInt8(ascii: ",") else { return OscMessage(address) }
        guard let tags = readString(b, &pos) else { return nil }

        var args: [OscArg] = []
        for t in tags.utf8.dropFirst() {
            switch t {
            case UInt8(ascii: "i"):
                guard pos + 4 <= b.count else { return nil }
                args.append(.int(Int32(bitPattern: readU32(b, pos))))
                pos += 4
            case UInt8(ascii: "f"):
                guard pos + 4 <= b.count else { return nil }
                args.append(.float(Float(bitPattern: readU32(b, pos))))
                pos += 4
            case UInt8(ascii: "h"):
                guard pos + 8 <= b.count else { return nil }
                args.append(.int64(Int64(bitPattern: readU64(b, pos))))
                pos += 8
            case UInt8(ascii: "d"):
                guard pos + 8 <= b.count else { return nil }
                args.append(.double(Double(bitPattern: readU64(b, pos))))
                pos += 8
            case UInt8(ascii: "s"):
                guard let s = readString(b, &pos) else { return nil }
                args.append(.string(s))
            case UInt8(ascii: "b"):
                guard pos + 4 <= b.count else { return nil }
                let len = Int(readU32(b, pos))
                guard pos + 4 + len <= b.count else { return nil }
                args.append(.blob(Data(b[(pos + 4)..<(pos + 4 + len)])))
                pos += 4 + align(len)
            case UInt8(ascii: "T"): args.append(.bool(true))
            case UInt8(ascii: "F"): args.append(.bool(false))
            case UInt8(ascii: "["): args.append(.arrayOpen)
            case UInt8(ascii: "]"): args.append(.arrayClose)
            default:
                // Unknown tag: its size is unknown, keep what was parsed so far.
                return OscMessage(address, args)
            }
        }
        return OscMessage(address, args)
    }

    static func readString(_ b: [UInt8], _ pos: inout Int) -> String? {
        guard pos < b.count, let end = b[pos...].firstIndex(of: 0) else { return nil }
        let s = String(decoding: b[pos..<end], as: UTF8.self)
        pos += align(end - pos + 1)
        return s
    }

    static func align(_ n: Int) -> Int { (n + 3) & ~3 }
}

// ---------------------------------------------------------------- big-endian helpers

func readU32(_ b: [UInt8], _ pos: Int) -> UInt32 {
    UInt32(b[pos]) << 24 | UInt32(b[pos + 1]) << 16 | UInt32(b[pos + 2]) << 8 | UInt32(b[pos + 3])
}

func readU64(_ b: [UInt8], _ pos: Int) -> UInt64 {
    UInt64(readU32(b, pos)) << 32 | UInt64(readU32(b, pos + 4))
}

extension Data {
    mutating func appendBE(_ v: UInt16) { append(contentsOf: [UInt8(v >> 8), UInt8(v & 0xFF)]) }

    mutating func appendBE(_ v: UInt32) {
        append(contentsOf: [UInt8(v >> 24), UInt8((v >> 16) & 0xFF), UInt8((v >> 8) & 0xFF), UInt8(v & 0xFF)])
    }

    mutating func appendBE(_ v: UInt64) {
        appendBE(UInt32(v >> 32))
        appendBE(UInt32(v & 0xFFFF_FFFF))
    }
}
