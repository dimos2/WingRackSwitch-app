import Foundation
import WingCore

// Console check of the ProLink core against a live SuperRack. Reads commands from stdin, one
// per line, so it can be scripted:
//
//   wait-connect            wait until SuperRack connects (up to 30 s)
//   racks                   print the rack list
//   show <firstInput>       ShowRack (0-based input)
//   open <firstInput>       ShowRack as the app sends it on Select (drops rack openings still queued)
//   next | prev             NavigatePlugin
//   turn <delta>            ChangeControllerValue (Touch & Turn)
//   raw <Name> [i:1 f:0.5 s:text T F]   any command; the request id is added automatically
//   sleep <ms>
//   quit
//
// Usage: prolink-check [--name "WING Rack Switch"] [--id <32 hex digits>] [--no-poll] [--no-claim] [--all] [--vendor 0-3] < script.txt

func log(_ s: String) {
    let f = DateFormatter()
    f.dateFormat = "HH:mm:ss.SSS"
    print("\(f.string(from: Date()))  \(s)")
    fflush(stdout)
}

var name = "WING Rack Switch"
var poll = true
var claim = true
var showAll = false
var vendor = ProLinkServer.wavesVendor
var id = (0..<16).map { _ in UInt8.random(in: 0...255) }
var argv = CommandLine.arguments.dropFirst()
while let a = argv.popFirst() {
    switch a {
    case "--name": name = argv.popFirst() ?? name
    case "--no-poll": poll = false
    case "--no-claim": claim = false
    case "--all": showAll = true
    case "--vendor": vendor = UInt32(argv.popFirst() ?? "") ?? vendor
    case "--id":
        guard let h = argv.popFirst(), let b = [UInt8](hex: h), b.count == 16 else {
            print("--id: нужно 32 шестнадцатеричные цифры")
            exit(2)
        }
        id = b
    default:
        print("неизвестный параметр \(a)")
        exit(2)
    }
}

let server = ProLinkServer(name: name, deviceId: id)
server.pollStatus = poll
server.claimTouchAndTurn = claim
server.trafficIncludesPolls = showAll
server.vendorId = vendor
server.onStatus = { s, _ in log("состояние: \(s)") }
server.onRacks = { racks in
    log("Rack: \(racks.count)")
    for r in racks { log("  \(r.index): «\(r.name)» входы \(r.firstInput)…\(r.lastInput) (\(r.inputs)), выходы с \(r.firstOutput) (\(r.outputs))") }
}
server.onTraffic = { m, out in
    if m.address.hasSuffix("NotifyProgress") { return }
    log("\(out ? "→" : "←") \(m.description)")
}
server.onCommandFailed = { log("ОТКАЗ: \($0.message)") }
log("устройство «\(name)», ID \(id.hex)")
server.start()

func parseArg(_ s: String) -> OscArg? {
    if s == "T" { return .bool(true) }
    if s == "F" { return .bool(false) }
    if s.hasPrefix("i:"), let v = Int32(s.dropFirst(2)) { return .int(v) }
    if s.hasPrefix("f:"), let v = Float(s.dropFirst(2)) { return .float(v) }
    if s.hasPrefix("s:") { return .string(String(s.dropFirst(2))) }
    return nil
}

func expectConnected() -> Bool {
    if server.isConnected { return true }
    log("SuperRack не подключён")
    return false
}

DispatchQueue.global().async {
    while let line = readLine() {
        let parts = line.split(separator: " ").map(String.init)
        guard let cmd = parts.first, !cmd.hasPrefix("#") else { continue }
        let n = parts.count > 1 ? Int(parts[1]) : nil
        switch cmd {
        case "wait-connect":
            let deadline = Date().addingTimeInterval(30)
            while !server.isConnected && Date() < deadline { usleep(100_000) }
            log(server.isConnected ? "подключено" : "не дождался SuperRack за 30 с")
            // Let the initial notifications arrive.
            usleep(1_000_000)
        case "racks":
            server.send("GetNumRacks")
        case "show":
            if expectConnected(), let n = n { server.showRack(n) }
        case "open":
            if expectConnected(), let n = n { server.openRack(n) }
        case "next":
            if expectConnected() { server.navigatePlugin(next: true) }
        case "prev":
            if expectConnected() { server.navigatePlugin(next: false) }
        case "turn":
            if expectConnected(), let n = n { server.changeControllerValue(n) }
        case "raw":
            guard expectConnected(), parts.count > 1 else { break }
            let args = parts.dropFirst(2).compactMap(parseArg)
            guard args.count == parts.count - 2 else {
                log("не разобрал аргументы: \(parts.dropFirst(2).joined(separator: " "))")
                break
            }
            server.send(parts[1], args)
        case "sleep":
            usleep(UInt32((n ?? 0) * 1000))
        case "quit":
            server.stop()
            exit(0)
        default:
            log("неизвестная команда: \(cmd)")
        }
    }
    // stdin closed: keep the session alive a moment so the last replies are printed.
    usleep(1_000_000)
    server.stop()
    exit(0)
}

dispatchMain()
