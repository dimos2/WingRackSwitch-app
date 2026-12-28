using System.Globalization;
using WingRackSwitch.Config;
using WingRackSwitch.Osc;
using static WingRackSwitch.Core.Lang;

namespace WingRackSwitch.Core;

/// <summary>
/// SuperRack's tempo from WING: tap tempo (a button or an effect's own TAP) and a second Custom
/// Controls encoder that turns it, with the tempo on that encoder's label. Works on the UI thread.
/// </summary>
public sealed class TempoControl
{
    // Tap tempo: a pause longer than this starts a new count, and so does an interval this far off the
    // average (a new tempo tapped without a pause); the last few taps are averaged.
    const long TapResetMs = 2000;
    const double TapTempoChange = 0.2;
    const int TapsAveraged = 5;
    /// <summary>
    /// A tap sooner than this after the previous one (faster than 300 BPM) is a bounce or a double
    /// touch, not a beat: seen live, 63 ms after a tap, which sent 300 BPM.
    /// </summary>
    internal const long MinTapIntervalMs = 200;
    /// <summary>The tempo encoder counts from here until a tempo is sent: SuperRack does not report its own.</summary>
    const int StartTempo = 120;

    readonly AppController _app;
    double? _lastTempoValue;
    long _lastTempoTurnTicks;
    /// <summary>Label last written to the tempo encoder on WING.</summary>
    string? _sentTempoLabel;
    readonly List<long> _taps = new();

    internal TempoControl(AppController app) => _app = app;

    AppConfig Config => _app.Config;

    /// <summary>Tempo last sent to SuperRack; null until one is.</summary>
    public int? Tempo { get; private set; }

    /// <summary>A new WING link: the encoder position and its label are not known yet.</summary>
    internal void Reset()
    {
        _lastTempoValue = null;
        _sentTempoLabel = null;
    }

    // ---------------------------------------------------------------- tempo encoder

    internal void OnTempoEncoderMessage(OscMessage msg)
    {
        if (AppController.TryGetPosition(msg) is not double v) return;
        if (_app.SceneLoading)
        {
            _lastTempoValue = v;
            return;
        }
        double? last = _lastTempoValue;
        _lastTempoValue = v;
        bool custom = AppController.IsCustomEncoder(Config.TempoEncoder.Address);
        if (custom && AppController.OffCenter(v, last)) CenterTempoEncoder();
        TurnTempo(AppController.EncoderSteps(v, last, custom, Config.EncoderScale));
    }

    internal void CenterTempoEncoder()
    {
        if (_app.Center(Config.TempoEncoder.Address)) _lastTempoValue = AppController.EncoderCenter / 127.0;
    }

    /// <summary>The tempo encoder was learned from <paramref name="position"/>: centred and labelled anew.</summary>
    internal void EncoderLearned(double? position)
    {
        _lastTempoValue = position;
        CenterTempoEncoder();
        _sentTempoLabel = null;
        LabelTempoEncoder();
    }

    /// <summary>The tempo encoder's label from WING: a scene load brings back the label stored in the scene, so the tempo goes back.</summary>
    internal void OnLabel(string label)
    {
        if (_sentTempoLabel is { } sent && label != sent)
        {
            _sentTempoLabel = null;
            _app.Labels.ScheduleRelabel(WingLabels.RelabelAfterChangeMs);
        }
    }

    /// <summary>The console may show something else now: the label is written again when wanted.</summary>
    internal void ForgetLabel() => _sentTempoLabel = null;

    /// <summary>The tempo encoder: a click is 1 BPM, 2 BPM when turned fast.</summary>
    public void TurnTempo(int steps)
    {
        if (steps == 0) return;
        long now = Environment.TickCount64;
        long dt = now - _lastTempoTurnTicks;
        _lastTempoTurnTicks = now;
        int factor = Config.EncoderAcceleration ? TempoAcceleration(dt) : 1;
        SendTempo((Tempo ?? StartTempo) + steps * factor);
    }

    /// <summary>The tempo steps at most 2 BPM per click: ×4 overshoots it too easily.</summary>
    internal static int TempoAcceleration(long dt) => Math.Min(AppController.Acceleration(dt), 2);

    /// <summary>Shows the tempo on the tempo encoder's label ("…/enc/name").</summary>
    internal void LabelTempoEncoder()
    {
        if (AppController.EncoderNameAddress(Config.TempoEncoder.Address) is not { } nameAddress || !_app.Wing.IsRunning) return;
        if (_app.Labels.Owned(nameAddress) != true) return;
        int bpm = Tempo ?? StartTempo;
        // WING shows only Latin letters, so not "Темп" whatever the interface language.
        string text = $"BPM {bpm}";
        if (text == _sentTempoLabel) return;
        _app.Wing.Send(OscMessage.Encode(nameAddress, text));
        _sentTempoLabel = text;
        _app.File.Write("энкодер", $"{nameAddress} \"{text}\"");
    }

    // ---------------------------------------------------------------- tap

    /// <summary>The tap tempo button: a WING effect's delay time is one beat, any other press is a tap.</summary>
    internal void OnTapMessage(OscMessage msg)
    {
        if (DelayTimeMs(msg) is double ms) SendTempo((int)Math.Round(60000 / ms));
        else Tap();
    }

    /// <summary>Tap tempo: the average interval of the last taps becomes SuperRack's tempo.</summary>
    public void Tap()
    {
        long now = Environment.TickCount64;
        var taps = AddTap(_taps, now);
        if (taps[^1] != now) return;
        _taps.Clear();
        _taps.AddRange(taps);
        if (_taps.Count < 2)
        {
            _app.Report(L("Темп: нажмите ещё раз", "Tempo: tap again"), Tone.Info);
            return;
        }
        double interval = (double)(_taps[^1] - _taps[0]) / (_taps.Count - 1);
        SendTempo((int)Math.Round(60000 / interval));
    }

    /// <summary>The taps to average after one more at <paramref name="now"/>; unchanged when it is too soon to be a beat.</summary>
    internal static List<long> AddTap(IReadOnlyList<long> taps, long now)
    {
        if (taps.Count == 0 || now - taps[^1] > TapResetMs) return new List<long> { now };
        if (now - taps[^1] < MinTapIntervalMs) return taps.ToList();
        if (taps.Count >= 2)
        {
            double average = (double)(taps[^1] - taps[0]) / (taps.Count - 1);
            if (Math.Abs(now - taps[^1] - average) > average * TapTempoChange) return new List<long> { taps[^1], now };
        }
        return taps.Append(now).TakeLast(TapsAveraged).ToList();
    }

    /// <summary>The delay time of a WING effect (<c>/fx/N/time</c>, ms) after the console's own tap: one beat.</summary>
    internal static double? DelayTimeMs(OscMessage msg)
    {
        if (!msg.Address.StartsWith("/fx/", StringComparison.Ordinal) || !msg.Address.EndsWith("/time", StringComparison.Ordinal)) return null;
        foreach (var a in msg.Args)
            if (double.TryParse(OscMessage.FormatValue(a), NumberStyles.Float, CultureInfo.InvariantCulture, out double ms))
                return ms > 0 ? ms : null;
        return null;
    }

    void SendTempo(int value)
    {
        int bpm = Math.Clamp(value, 30, 300);
        if (!_app.ProLink.SetTempo(bpm))
        {
            _app.Report(L("SuperRack не подключён", "SuperRack not connected"), Tone.Warning);
            return;
        }
        Tempo = bpm;
        _app.RaiseSyncChanged();
        _app.Report(L($"Темп {bpm} BPM", $"Tempo {bpm} BPM"), Tone.Success);
        LabelTempoEncoder();
    }
}
