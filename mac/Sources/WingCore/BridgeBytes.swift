import Foundation

// MARK: - Упаковка чисел

extension Array where Element == UInt8 {
    mutating func appendLE32(_ v: UInt32) {
        for i in 0..<4 { append(UInt8((v >> (8 * UInt32(i))) & 0xFF)) }
    }
    mutating func appendBE32(_ v: UInt32) {
        for i in (0..<4).reversed() { append(UInt8((v >> (8 * UInt32(i))) & 0xFF)) }
    }
    mutating func appendLE64(_ v: UInt64) {
        for i in 0..<8 { append(UInt8((v >> (8 * UInt64(i))) & 0xFF)) }
    }
    func le32(at o: Int) -> UInt32? {
        guard o >= 0, o + 4 <= count else { return nil }
        return UInt32(self[o]) | UInt32(self[o + 1]) << 8 | UInt32(self[o + 2]) << 16 | UInt32(self[o + 3]) << 24
    }
    func be32(at o: Int) -> UInt32? {
        guard o >= 0, o + 4 <= count else { return nil }
        return UInt32(self[o]) << 24 | UInt32(self[o + 1]) << 16 | UInt32(self[o + 2]) << 8 | UInt32(self[o + 3])
    }
    func le64(at o: Int) -> UInt64? {
        guard o >= 0, o + 8 <= count else { return nil }
        var v: UInt64 = 0
        for i in 0..<8 { v |= UInt64(self[o + i]) << (8 * UInt64(i)) }
        return v
    }
    func sub(_ from: Int, _ to: Int) -> [UInt8] {
        let a = Swift.max(0, Swift.min(from, count)), b = Swift.max(a, Swift.min(to, count))
        return Array(self[a..<b])
    }
}

func latin1(_ b: [UInt8]) -> String { String(bytes: b, encoding: .isoLatin1) ?? "" }
func latin1Bytes(_ s: String) -> [UInt8] { Array(s.data(using: .isoLatin1) ?? Data()) }
func utf8(_ b: [UInt8]) -> String { String(decoding: b, as: UTF8.self) }

func b64encode(_ b: [UInt8]) -> String { Data(b).base64EncodedString() }
func b64decode(_ s: String) -> [UInt8] {
    [UInt8](Data(base64Encoded: s, options: .ignoreUnknownCharacters) ?? Data())
}

func hexBytes(_ s: String) -> [UInt8] {
    var out: [UInt8] = []
    var it = s.makeIterator()
    while let a = it.next(), let b = it.next() {
        if let v = UInt8(String([a, b]), radix: 16) { out.append(v) }
    }
    return out
}

// MARK: - Регулярки

func reFirst(_ pattern: String, _ s: String, group: Int = 1, options: NSRegularExpression.Options = []) -> String? {
    guard let re = try? NSRegularExpression(pattern: pattern, options: options) else { return nil }
    let ns = s as NSString
    guard let m = re.firstMatch(in: s, range: NSRange(location: 0, length: ns.length)),
          m.numberOfRanges > group, m.range(at: group).location != NSNotFound else { return nil }
    return ns.substring(with: m.range(at: group))
}

func reAll(_ pattern: String, _ s: String, options: NSRegularExpression.Options = []) -> [[String]] {
    guard let re = try? NSRegularExpression(pattern: pattern, options: options) else { return [] }
    let ns = s as NSString
    return re.matches(in: s, range: NSRange(location: 0, length: ns.length)).map { m in
        (0..<m.numberOfRanges).map { i in
            m.range(at: i).location == NSNotFound ? "" : ns.substring(with: m.range(at: i))
        }
    }
}

func reReplaceFirst(_ pattern: String, in s: String, with template: String) -> String {
    guard let re = try? NSRegularExpression(pattern: pattern) else { return s }
    let ns = s as NSString
    guard let m = re.firstMatch(in: s, range: NSRange(location: 0, length: ns.length)) else { return s }
    return ns.replacingCharacters(in: m.range, with: template)
}

extension String {
    var trimmed: String { trimmingCharacters(in: .whitespacesAndNewlines) }
    /// Ключ для сопоставления имён: без регистра и лишних пробелов
    var matchKey: String {
        trimmed.lowercased().components(separatedBy: .whitespaces).filter { !$0.isEmpty }.joined(separator: " ")
    }
    var leadingWhitespace: String { String(prefix(while: { $0 == " " || $0 == "\t" })) }
}

func safeFileName(_ s: String) -> String {
    let bad = CharacterSet(charactersIn: "/:\\*?\"<>|")
    let r = s.trimmed.unicodeScalars.map { bad.contains($0) ? "_" : String($0) }.joined()
    return r.isEmpty ? L("Без имени", "Untitled") : r
}

// MARK: - SHA3-256 (так SuperRack считает хэш пресета)

enum SHA3 {
    private static let rc: [UInt64] = [
        0x0000000000000001, 0x0000000000008082, 0x800000000000808A, 0x8000000080008000,
        0x000000000000808B, 0x0000000080000001, 0x8000000080008081, 0x8000000000008009,
        0x000000000000008A, 0x0000000000000088, 0x0000000080008009, 0x000000008000000A,
        0x000000008000808B, 0x800000000000008B, 0x8000000000008089, 0x8000000000008003,
        0x8000000000008002, 0x8000000000000080, 0x000000000000800A, 0x800000008000000A,
        0x8000000080008081, 0x8000000000008080, 0x0000000080000001, 0x8000000080008008,
    ]
    private static let rotc: [UInt64] = [1, 3, 6, 10, 15, 21, 28, 36, 45, 55, 2, 14, 27, 41, 56, 8, 25, 43, 62, 18, 39, 61, 20, 44]
    private static let piln: [Int] = [10, 7, 11, 17, 18, 3, 5, 16, 8, 21, 24, 4, 15, 23, 19, 13, 12, 2, 20, 14, 22, 9, 6, 1]

    @inline(__always) private static func rotl(_ x: UInt64, _ n: UInt64) -> UInt64 { (x << n) | (x >> (64 - n)) }

    private static func keccakF(_ st: inout [UInt64]) {
        var bc = [UInt64](repeating: 0, count: 5)
        for round in 0..<24 {
            for i in 0..<5 { bc[i] = st[i] ^ st[i + 5] ^ st[i + 10] ^ st[i + 15] ^ st[i + 20] }
            for i in 0..<5 {
                let t = bc[(i + 4) % 5] ^ rotl(bc[(i + 1) % 5], 1)
                for j in stride(from: 0, to: 25, by: 5) { st[j + i] ^= t }
            }
            var t = st[1]
            for i in 0..<24 {
                let j = piln[i]
                let tmp = st[j]
                st[j] = rotl(t, rotc[i])
                t = tmp
            }
            for j in stride(from: 0, to: 25, by: 5) {
                for i in 0..<5 { bc[i] = st[j + i] }
                for i in 0..<5 { st[j + i] ^= (~bc[(i + 1) % 5]) & bc[(i + 2) % 5] }
            }
            st[0] ^= rc[round]
        }
    }

    static func hex256(_ data: [UInt8]) -> String {
        let rate = 136
        var msg = data
        msg.append(0x06)
        while msg.count % rate != 0 { msg.append(0) }
        msg[msg.count - 1] |= 0x80
        var st = [UInt64](repeating: 0, count: 25)
        for blk in stride(from: 0, to: msg.count, by: rate) {
            for i in 0..<(rate / 8) { st[i] ^= msg.le64(at: blk + i * 8)! }
            keccakF(&st)
        }
        var out: [UInt8] = []
        for i in 0..<4 { out.appendLE64(st[i]) }
        return out.map { String(format: "%02x", $0) }.joined()
    }

    static func hex256(_ s: String) -> String { hex256(Array(s.utf8)) }
}
