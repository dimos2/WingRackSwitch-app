import Combine
import Foundation

/// SuperRack's tempo from WING: tap tempo (a button or an effect's own tap), the tempo encoder and
/// its label. SuperRack does not report its tempo, so the last one sent is the one shown.
public final class TempoControl: ObservableObject {
    /// Set by AppController right after it creates this; lives as long as the app.
    weak var app: AppController!

    var config: AppConfig { app.config }
    var wing: WingClient { app.wing }
    var file: FileLog { app.file }

    // Tap tempo: a pause longer than this starts a new count, and so does an interval this far off the
    // average (a new tempo tapped without a pause); the last few taps are averaged.
    static let tapResetMs: Int64 = 2000
    static let tapTempoChange = 0.2
    static let tapsAveraged = 5
    /// A tap sooner than this after the previous one (faster than 300 BPM) is a bounce or a double
    /// touch, not a beat: seen live, 63 ms after a tap, which sent 300 BPM.
    static let minTapIntervalMs: Int64 = 200
    /// The tempo encoder counts from here until a tempo is sent: SuperRack does not report its own.
    static let startTempo = 120

    @Published public private(set) var tempo: Int?

    var lastTempoValue: Double?
    var lastTempoTurnMs: Int64 = 0
    /// Label last written to the tempo encoder on WING.
    var sentTempoLabel: String?

    var taps: [Int64] = []

    func onTempoEncoderMessage(_ msg: OscMessage) {
        guard let v = AppController.position(msg) else { return }
        if app.sceneLoad != nil {
            lastTempoValue = v
            return
        }
        let last = lastTempoValue
        lastTempoValue = v
        let custom = AppController.isCustomEncoder(config.tempoEncoder.address)
        if custom && AppController.offCenter(v, last) { centerTempoEncoder() }
        turnTempo(AppController.encoderSteps(v, from: last, custom: custom, scale: config.encoderScale))
    }

    /// The tempo steps at most 2 BPM per click: ×4 overshoots it too easily.
    static func tempoAcceleration(_ dt: Int64) -> Int { min(AppController.acceleration(dt), 2) }

    func centerTempoEncoder() {
        if app.center(config.tempoEncoder.address) { lastTempoValue = Double(AppController.encoderCenter) / 127 }
    }

    /// Tap tempo: the average interval of the last taps becomes SuperRack's tempo.
    public func tap() {
        let now = nowMs()
        let next = Self.addTap(taps, now)
        guard next.last == now else { return }
        taps = next
        guard taps.count >= 2, let first = taps.first, let last = taps.last else {
            app.report(L("Темп: нажмите ещё раз", "Tempo: tap again"), .info)
            return
        }
        let interval = Double(last - first) / Double(taps.count - 1)
        sendTempo(Int((60000 / interval).rounded()))
    }

    /// The taps to average after one more at `now`; unchanged when it is too soon to be a beat.
    static func addTap(_ taps: [Int64], _ now: Int64) -> [Int64] {
        guard let first = taps.first, let last = taps.last, now - last <= tapResetMs else { return [now] }
        if now - last < minTapIntervalMs { return taps }
        if taps.count >= 2 {
            let average = Double(last - first) / Double(taps.count - 1)
            if abs(Double(now - last) - average) > average * tapTempoChange { return [last, now] }
        }
        return Array((taps + [now]).suffix(tapsAveraged))
    }

    /// The delay time of a WING effect ("/fx/N/time", ms) after the console's own tap: one beat.
    static func delayTimeMs(_ msg: OscMessage) -> Double? {
        guard msg.address.hasPrefix("/fx/"), msg.address.hasSuffix("/time"),
              let ms = msg.args.lazy.compactMap({ Double($0.text) }).first, ms > 0 else { return nil }
        return ms
    }

    func sendTempo(_ value: Int) {
        let bpm = min(max(value, 30), 300)
        guard app.proLink.setTempo(bpm) else {
            app.report(L("SuperRack не подключён", "SuperRack not connected"), .warning)
            return
        }
        tempo = bpm
        app.report(L("Темп \(bpm) BPM", "Tempo \(bpm) BPM"), .success)
        labelTempoEncoder()
    }

    /// The tempo encoder: a click is 1 BPM, 2 BPM when turned fast.
    public func turnTempo(_ steps: Int) {
        guard steps != 0 else { return }
        let now = nowMs()
        let dt = now - lastTempoTurnMs
        lastTempoTurnMs = now
        let factor = config.encoderAcceleration ? Self.tempoAcceleration(dt) : 1
        sendTempo((tempo ?? Self.startTempo) + steps * factor)
    }

    /// Shows the tempo on the tempo encoder's label ("…/enc/name").
    func labelTempoEncoder() {
        guard let nameAddress = AppController.encoderNameAddress(config.tempoEncoder.address), wing.isRunning,
              app.labels.owned(nameAddress) == true else { return }
        // WING shows only Latin letters, so not "Темп" whatever the interface language.
        let text = "BPM \(tempo ?? Self.startTempo)"
        guard text != sentTempoLabel else { return }
        wing.send(OscMessage(nameAddress, [.string(text)]).encode())
        sentTempoLabel = text
        file.write("энкодер", "\(nameAddress) \"\(text)\"")
    }
}
