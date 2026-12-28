import Darwin
import Foundation

/// Thin helpers over BSD sockets. Network.framework cannot join a multicast group per interface
/// without the multicast entitlement, plain sockets can.
enum Net {
    struct Interface {
        let name: String
        let index: UInt32
    }

    /// Name prefixes of tunnels and Apple peer-to-peer links. SuperRack never comes through them, and a
    /// VPN's network extension is the last thing a multicast join should disturb.
    static let skippedInterfacePrefixes = ["utun", "ipsec", "ppp", "awdl", "llw"]

    static func isSkippedInterface(_ name: String) -> Bool {
        skippedInterfacePrefixes.contains { name.hasPrefix($0) }
    }

    /// Up, multicast-capable interfaces that have an IPv6 address (ProLink lives on link-local IPv6),
    /// without tunnels and peer-to-peer links.
    static func ipv6Interfaces() -> [Interface] {
        var result: [Interface] = []
        var seen = Set<UInt32>()
        forEachInterface { ifa in
            let flags = Int32(ifa.ifa_flags)
            guard let addr = ifa.ifa_addr, addr.pointee.sa_family == UInt8(AF_INET6),
                  flags & IFF_UP != 0, flags & IFF_MULTICAST != 0 else { return }
            let name = String(cString: ifa.ifa_name)
            guard !isSkippedInterface(name) else { return }
            let index = if_nametoindex(ifa.ifa_name)
            if index != 0, seen.insert(index).inserted {
                result.append(Interface(name: name, index: index))
            }
        }
        return result
    }

    /// Directed broadcast addresses of the IPv4 interfaces: the limited broadcast only leaves
    /// through the default interface on a machine with several networks.
    static func broadcastAddresses() -> [in_addr] {
        var result: [in_addr] = []
        forEachInterface { ifa in
            let flags = Int32(ifa.ifa_flags)
            guard let addr = ifa.ifa_addr, addr.pointee.sa_family == UInt8(AF_INET),
                  flags & IFF_UP != 0, flags & IFF_BROADCAST != 0, flags & IFF_LOOPBACK == 0,
                  let dst = ifa.ifa_dstaddr else { return }
            dst.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { result.append($0.pointee.sin_addr) }
        }
        return result
    }

    /// True when `addr` (IPv6, or IPv4-mapped IPv6) belongs to this machine: SuperRack runs here
    /// and its session folder is a local path.
    static func isLocal(_ addr: in6_addr) -> Bool {
        var a = addr
        let bytes = withUnsafeBytes(of: &a) { Array($0) }
        let mapped = bytes[0..<10].allSatisfy { $0 == 0 } && bytes[10] == 0xff && bytes[11] == 0xff
        var found = false
        forEachInterface { ifa in
            guard !found, let sa = ifa.ifa_addr else { return }
            if sa.pointee.sa_family == UInt8(AF_INET6) {
                var local = sa.withMemoryRebound(to: sockaddr_in6.self, capacity: 1) { $0.pointee.sin6_addr }
                found = withUnsafeBytes(of: &local) { Array($0) } == bytes
            } else if mapped && sa.pointee.sa_family == UInt8(AF_INET) {
                var local = sa.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee.sin_addr }
                found = withUnsafeBytes(of: &local) { Array($0) } == Array(bytes[12..<16])
            }
        }
        return found
    }

    /// Interface of a link-local IPv6 address: sin6_scope_id, or the index the kernel leaves embedded
    /// in bytes 2–3 of fe80:: addresses. 0 when unknown.
    static func scope(of a: sockaddr_in6) -> UInt32 {
        if a.sin6_scope_id != 0 { return a.sin6_scope_id }
        var addr = a.sin6_addr
        let b = withUnsafeBytes(of: &addr) { Array($0) }
        guard b[0] == 0xfe, b[1] & 0xc0 == 0x80 else { return 0 }
        return UInt32(b[2]) << 8 | UInt32(b[3])
    }

    static func forEachInterface(_ body: (ifaddrs) -> Void) {
        var list: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&list) == 0 else { return }
        defer { freeifaddrs(list) }
        var p = list
        while let ifa = p {
            body(ifa.pointee)
            p = ifa.pointee.ifa_next
        }
    }

    static func setOption(_ fd: Int32, _ level: Int32, _ name: Int32, _ value: Int32) {
        var v = value
        setsockopt(fd, level, name, &v, socklen_t(MemoryLayout<Int32>.size))
    }

    static func ipv4(_ s: String) -> in_addr? {
        var a = in_addr()
        return inet_pton(AF_INET, s, &a) == 1 ? a : nil
    }

    static func string(_ a: in_addr) -> String {
        var a = a
        var buf = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
        inet_ntop(AF_INET, &a, &buf, socklen_t(buf.count))
        return String(cString: buf)
    }

    static func sockaddr4(_ a: in_addr, port: UInt16) -> sockaddr_in {
        var s = sockaddr_in()
        s.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        s.sin_family = sa_family_t(AF_INET)
        s.sin_port = port.bigEndian
        s.sin_addr = a
        return s
    }

    static func errorText() -> String { String(cString: strerror(errno)) }
}

extension sockaddr_in {
    mutating func withSockaddr<T>(_ body: (UnsafePointer<sockaddr>, socklen_t) -> T) -> T {
        withUnsafePointer(to: &self) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { body($0, socklen_t(MemoryLayout<sockaddr_in>.size)) }
        }
    }
}

extension sockaddr_in6 {
    mutating func withSockaddr<T>(_ body: (UnsafePointer<sockaddr>, socklen_t) -> T) -> T {
        withUnsafePointer(to: &self) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { body($0, socklen_t(MemoryLayout<sockaddr_in6>.size)) }
        }
    }
}

/// Monotonic milliseconds, like Environment.TickCount64.
func nowMs() -> Int64 { Int64(DispatchTime.now().uptimeNanoseconds / 1_000_000) }
