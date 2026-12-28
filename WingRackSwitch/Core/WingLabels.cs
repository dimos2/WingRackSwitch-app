using System.Globalization;
using System.Text;
using WingRackSwitch.Config;
using WingRackSwitch.Osc;
using WingRackSwitch.ProLink;
using WingRackSwitch.Reaper;
using WingRackSwitch.Soundcheck;
using static WingRackSwitch.Core.Lang;

namespace WingRackSwitch.Core;

/// <summary>
/// Labels this app writes on WING: the open rack's name on the Custom Controls encoder, where
/// the previous and next snapshot buttons go, LIVE/SNDCHK on the soundcheck button, and the lit
/// buttons. Each label the control had before is kept in the settings and given back when the
/// feature is turned off. Nothing is written to an element until WING says it is the one learned
/// (see <see cref="Owned"/>): a scene may hold something else, or nothing, in the same place.
/// Works on the UI thread.
/// </summary>
public sealed class WingLabels : IDisposable
{
    readonly AppController _app;
    readonly Timer _labelQueryTimer;
    readonly Timer _buttonLabelTimer;
    readonly Timer _relabelTimer;
    /// <summary>Label last written to the encoder on WING, so a repeated select does not resend it.</summary>
    string? _sentEncoderLabel;
    /// <summary>Name address asked of WING for the encoder's own label, before the rack name goes over it.</summary>
    string? _labelQuery;
    /// <summary>Snapshot button labels written to WING, by name address, so an unchanged one is not resent.</summary>
    readonly Dictionary<string, string> _sentButtonLabels = new();
    /// <summary>Button name addresses asked of WING for their own label, before the snapshot names go over it.</summary>
    readonly HashSet<string> _buttonLabelQueries = new();
    /// <summary>
    /// Name addresses whose own label was read since the last connect or scene load. The label kept
    /// in the settings from before stays until then: the console may still show the utility's one.
    /// </summary>
    readonly HashSet<string> _readLabels = new();
    /// <summary>The last label written to each name address, to know it again after a dropout.</summary>
    readonly Dictionary<string, string> _lastWritten = new();
    /// <summary>Whether each lit button should be on, by its "…/val" address.</summary>
    readonly Dictionary<string, bool> _buttonLights = new();
    /// <summary>What the console's button shows as far as known: written by the utility or sent by a press.</summary>
    readonly Dictionary<string, bool> _sentButtonLights = new();
    /// <summary>When the utility last wrote each button's value (<see cref="SceneTraffic.Now"/>), so its own write coming back is not a press.</summary>
    readonly Dictionary<string, double> _buttonLightWrittenAt = new();
    /// <summary>
    /// "…/mode" and "…/$fname" of the Custom Controls elements asked about, by element
    /// ("/$ctl/user/U/N/bu"), as WING last reported them.
    /// </summary>
    readonly Dictionary<string, string> _consoleModes = new();
    readonly Dictionary<string, string> _consoleFnames = new();
    /// <summary>Elements asked about since the last connect or scene load.</summary>
    readonly HashSet<string> _askedElements = new();
    /// <summary>What each element was last found to be, so a change is logged once.</summary>
    readonly Dictionary<string, bool> _elementOurs = new();
    /// <summary>
    /// A label changed on the console may be the start of a scene load: wait for the rest of it
    /// before writing over it, so the scene's own elements are known first.
    /// </summary>
    internal const int RelabelAfterChangeMs = 300;
    /// <summary>Lit buttons the console last sent 127 for, so its 0 after that is a release.</summary>
    readonly HashSet<string> _heldByConsole = new();

    internal WingLabels(AppController app)
    {
        _app = app;
        // No answer: what was kept before stays.
        _labelQueryTimer = new Timer(_ => _app.Post(() =>
        {
            if (_labelQuery is { } address) KeepEncoderLabel(address, null);
        }));
        // No answer: what was kept before stays.
        _buttonLabelTimer = new Timer(_ => _app.Post(() =>
        {
            foreach (string address in _buttonLabelQueries.ToList()) KeepButtonLabel(address, null);
            LabelSnapshotButtons();
        }));
        _relabelTimer = new Timer(_ => _app.Post(_app.RelabelControls));
    }

    AppConfig Config => _app.Config;
    FileLog File => _app.File;

    /// <summary>A new WING link: nothing written on it yet.</summary>
    internal void Reset()
    {
        _readLabels.Clear();
        _sentEncoderLabel = null;
        _sentButtonLabels.Clear();
        _buttonLabelQueries.Clear();
        _sentButtonLights.Clear();
        _heldByConsole.Clear();
    }

    // ---------------------------------------------------------------- whose element

    /// <summary>
    /// "/$ctl/user/3/4/bd" for any address under that Custom Controls element ("…/val", "…/name",
    /// "…/mode", "…/$fname"); null for any other address.
    /// </summary>
    internal static string? Element(string address)
    {
        var p = address.Split('/');
        if (p.Length < 7 || p[1] != "$ctl" || p[2] != "user" || p[5] is not ("bu" or "bd" or "enc")) return null;
        return string.Join("/", p, 0, 6);
    }

    /// <summary>Modes in which WING sends the element's value over OSC: the only ones the utility can learn.</summary>
    static readonly HashSet<string> LearnableModes = new() { "MIDINT", "MIDINP", "MIDICCP", "MIDICCT", "MIDICC" };

    /// <summary>
    /// An element is the utility's when it sends MIDI (as it did when learned) and the same MIDI
    /// message it was learned with; <paramref name="learned"/> is null for one learned before the
    /// message was kept.
    /// </summary>
    internal static bool IsOurs(string mode, string fname, string? learned) =>
        LearnableModes.Contains(mode) && (learned == null || learned == fname);

    /// <summary>
    /// Whether the element <paramref name="address"/> belongs to is the learned one: null while WING
    /// has not said (it is asked), true for an address outside Custom Controls.
    /// </summary>
    internal bool? Owned(string address)
    {
        if (Element(address) is not { } e) return true;
        if (Decided(e) is { } ours) return ours;
        if (_askedElements.Add(e))
        {
            _app.Wing.Send(OscMessage.EncodeBare(e + "/mode"));
            _app.Wing.Send(OscMessage.EncodeBare(e + "/$fname"));
        }
        return null;
    }

    /// <summary>What WING last said about the element, without asking it; null when not known.</summary>
    bool? Decided(string e) =>
        _consoleModes.TryGetValue(e, out var mode) && _consoleFnames.TryGetValue(e, out var fname)
            ? IsOurs(mode, fname, Config.ControlFnames.GetValueOrDefault(e))
            : null;

    /// <summary>A press of an element WING said is someone else's.</summary>
    internal bool IsForeign(string address) => Element(address) is { } e && Decided(e) == false;

    /// <summary>
    /// "…/mode" or "…/$fname" of an element asked about: the answer, or an edit on the console.
    /// True when the message was one of these.
    /// </summary>
    internal bool OnElementSetup(OscMessage msg)
    {
        string a = msg.Address;
        bool isMode = a.EndsWith("/mode", StringComparison.Ordinal);
        if (!isMode && !a.EndsWith("/$fname", StringComparison.Ordinal)) return false;
        if (Element(a) is not { } e || !_askedElements.Contains(e)) return false;
        string v = msg.PrimaryValue ?? "";
        if (isMode) _consoleModes[e] = v; else _consoleFnames[e] = v;
        if (!_consoleModes.TryGetValue(e, out var mode) || !_consoleFnames.TryGetValue(e, out var fname)) return true;
        bool ours = IsOurs(mode, fname, Config.ControlFnames.GetValueOrDefault(e));
        // One learned before its message was kept takes the message it has now.
        if (ours && !Config.ControlFnames.ContainsKey(e))
        {
            Config.ControlFnames[e] = fname;
            _app.Save();
        }
        if (_elementOurs.TryGetValue(e, out bool was) && was == ours) return true;
        _elementOurs[e] = ours;
        File.Write("контрол", $"{e}: {mode} \"{fname}\" — {(ours ? "свой" : "чужой, не трогаю")}");
        if (!ours && was) DropElement(e);
        // A scene load sends the mode and the message apart: wait for the rest of it.
        ScheduleRelabel(RelabelAfterChangeMs);
        return true;
    }

    /// <summary>The element now holds something else: what the utility wrote there and kept from it is gone.</summary>
    void DropElement(string e)
    {
        string prefix = e + "/";
        bool Under(string a) => a.StartsWith(prefix, StringComparison.Ordinal);
        _readLabels.RemoveWhere(Under);
        foreach (var k in _sentButtonLabels.Keys.Where(Under).ToList()) _sentButtonLabels.Remove(k);
        foreach (var k in _sentButtonLights.Keys.Where(Under).ToList()) _sentButtonLights.Remove(k);
        _heldByConsole.RemoveWhere(Under);
        if (AppController.EncoderNameAddress(Config.Encoder.Address) is { } enc && Under(enc)) _sentEncoderLabel = null;
        if (AppController.EncoderNameAddress(Config.TempoEncoder.Address) is { } tempo && Under(tempo)) _app.TempoControl.ForgetLabel();
        Config.SnapshotLabelBackup.RemoveAll(b => Under(b.Address));
        if (Config.EncoderLabelBackup is { } eb && Under(eb.Address)) Config.EncoderLabelBackup = null;
        _app.Save();
    }

    /// <summary>An element just learned: ask WING again and keep the message it sends now.</summary>
    internal void Relearned(string address)
    {
        if (Element(address) is not { } e) return;
        _consoleModes.Remove(e);
        _consoleFnames.Remove(e);
        _askedElements.Remove(e);
        _elementOurs.Remove(e);
        if (Config.ControlFnames.Remove(e)) _app.Save();
    }

    /// <summary>
    /// After a connect or a scene load the console may hold other elements: ask again, read the
    /// labels to give back again, and write only to the learned ones.
    /// </summary>
    internal void ForgetConsoleControls()
    {
        _consoleModes.Clear();
        _consoleFnames.Clear();
        _askedElements.Clear();
        _elementOurs.Clear();
        _labelQuery = null;
        _labelQueryTimer.Change(Timeout.Infinite, Timeout.Infinite);
        _buttonLabelTimer.Change(Timeout.Infinite, Timeout.Infinite);
        Reset();
        _app.TempoControl.ForgetLabel();
    }

    /// <summary>Everything the utility shows on WING, once for a burst of messages.</summary>
    internal void ScheduleRelabel(int delayMs) => _relabelTimer.Change(delayMs, Timeout.Infinite);

    /// <summary>
    /// A label the utility itself writes: found on the console, it was left there (a scene saved
    /// with it, the utility quit), so it is not the element's own label to give back.
    /// </summary>
    internal bool IsOwnLabel(string text)
    {
        if (text.Length == 0) return false;
        if (text is "LIVE" or "SNDCHK" or TapTempoLabel
            || Enum.GetValues<ReaperCommand>().Any(c => ReaperCommands.ButtonLabel(c) == text)
            || text.StartsWith("< ", StringComparison.Ordinal) || text.EndsWith(" >", StringComparison.Ordinal)) return true;
        if (text.StartsWith("BPM ", StringComparison.Ordinal) && int.TryParse(text[4..], NumberStyles.None, CultureInfo.InvariantCulture, out _)) return true;
        return _app.ProLink.Racks.Concat(Config.KnownRacks).Any(r => ConsoleText(r.Name) == text);
    }

    /// <summary>
    /// The label to give back later, from what WING answered (null: nothing): the utility's own label
    /// says nothing of the control's, so what was <paramref name="kept"/> before stays.
    /// </summary>
    string OwnerLabel(string address, string? answer, string? kept) =>
        OwnerLabel(answer, own: answer != null && IsOwnLabel(answer), _lastWritten.GetValueOrDefault(address), kept);

    internal static string OwnerLabel(string? answer, bool own, string? lastWritten, string? kept) =>
        answer != null && !own && (answer.Length == 0 || lastWritten != answer) ? answer : kept ?? "";

    // ---------------------------------------------------------------- encoder

    /// <summary>Shows the open rack's name on the Custom Controls encoder ("…/enc/name", per Remote Protocols p. 22).</summary>
    internal void LabelEncoder()
    {
        if (!Config.EncoderRackLabel || AppController.EncoderNameAddress(Config.Encoder.Address) is not { } nameAddress || !_app.Wing.IsRunning) return;
        if (_app.ProLink.Racks.FirstOrDefault(r => r.Index == _app.ActiveRackIndex) is not { } rack) return;
        if (Owned(nameAddress) != true) return;
        string text = ConsoleText(rack.Name);
        if (text == _sentEncoderLabel) return;
        // First keep the label the encoder has, to give it back when the rack label is turned off.
        if (Config.EncoderLabelBackup?.Address != nameAddress || !_readLabels.Contains(nameAddress))
        {
            if (_labelQuery != null) return;
            // An encoder learned before this one.
            if (Config.EncoderLabelBackup?.Address != nameAddress) RestoreEncoderLabel();
            AskEncoderLabel(nameAddress);
            return;
        }
        _lastWritten[nameAddress] = text;
        _app.Wing.Send(OscMessage.Encode(nameAddress, text));
        _sentEncoderLabel = text;
        File.Write("энкодер", $"{nameAddress} \"{text}\"");
    }

    void AskEncoderLabel(string address)
    {
        _app.Wing.Send(OscMessage.EncodeBare(address));
        _labelQuery = address;
        _labelQueryTimer.Change(1000, Timeout.Infinite);
    }

    /// <summary>The encoder was learned anew: its label is written again.</summary>
    internal void RelabelEncoder()
    {
        _sentEncoderLabel = null;
        LabelEncoder();
    }

    internal void OnEncoderLabel(string address, string label)
    {
        if (_labelQuery == address)
            KeepEncoderLabel(address, label);
        else if (_sentEncoderLabel is { } sent && label != sent)
        {
            // A scene load brings back the label stored in the scene: put the rack name back.
            _sentEncoderLabel = null;
            ScheduleRelabel(RelabelAfterChangeMs);
        }
    }

    void KeepEncoderLabel(string address, string? answer)
    {
        string label = OwnerLabel(address, answer, Config.EncoderLabelBackup is { } kept && kept.Address == address ? kept.Value : null);
        _readLabels.Add(address);
        _labelQuery = null;
        _labelQueryTimer.Change(Timeout.Infinite, Timeout.Infinite);
        Config.EncoderLabelBackup = new ControlBinding { Address = address, Value = label };
        _app.Save();
        File.Write("энкодер", $"исходная подпись {address} \"{label}\"");
        if (Config.EncoderRackLabel) LabelEncoder(); else RestoreEncoderLabel();
    }

    /// <summary>Gives the encoder back the label it had before the rack names; kept for later while WING is away.</summary>
    internal void RestoreEncoderLabel()
    {
        _labelQuery = null;
        _labelQueryTimer.Change(Timeout.Infinite, Timeout.Infinite);
        if (Config.EncoderLabelBackup is not { } b || !_app.Wing.IsRunning) return;
        // Turned off while WING was away: first see whose element it is and what it shows now.
        if (!_readLabels.Contains(b.Address) && b.Address == AppController.EncoderNameAddress(Config.Encoder.Address))
        {
            if (Owned(b.Address) is not { } ours) return;
            if (ours)
            {
                AskEncoderLabel(b.Address);
                return;
            }
        }
        // An element that holds something else now keeps its own label.
        if (Element(b.Address) is not { } e || Decided(e) != true)
        {
            Config.EncoderLabelBackup = null;
            _app.Save();
            return;
        }
        _app.Wing.Send(OscMessage.Encode(b.Address, b.Value));
        File.Write("энкодер", $"подпись возвращена: {b.Address} \"{b.Value}\"");
        Config.EncoderLabelBackup = null;
        _app.Save();
    }

    public void SetEncoderRackLabel(bool on)
    {
        Config.EncoderRackLabel = on;
        _app.Save();
        _sentEncoderLabel = null;
        if (on) LabelEncoder();
        else RestoreEncoderLabel();
    }

    // ---------------------------------------------------------------- snapshot buttons

    /// <summary>"&lt; Verse" on the previous snapshot button, "Chorus &gt;" on the next one: where a press goes.</summary>
    internal static string SnapshotButtonText(IReadOnlyList<SuperRackSnapshot>? list, int? current, int step)
    {
        string name;
        if (list == null)
            name = "Snapshot";
        else if (AppController.SnapshotTarget(list.Count, current, step) is int target)
            name = list.FirstOrDefault(s => s.Index == target)?.Name is { Length: > 0 } n ? n : (target + 1).ToString(CultureInfo.InvariantCulture);
        else
            name = "—";
        return ConsoleText(step < 0 ? "< " + name : name + " >");
    }

    /// <summary>
    /// WING shows only Latin letters: Cyrillic in a label for the console is transliterated
    /// ("Куплет" → "Kuplet"), dashes and quotes become ASCII ones.
    /// </summary>
    internal static string ConsoleText(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char ch in text)
        {
            char lower = char.ToLowerInvariant(ch);
            if (CyrillicToLatin.TryGetValue(lower, out var latin))
                sb.Append(ch == lower || latin.Length == 0 ? latin : char.ToUpperInvariant(latin[0]) + latin[1..]);
            else if (ch is '—' or '–')
                sb.Append('-');
            else if (ch is '«' or '»' or '“' or '”' or '„')
                sb.Append('"');
            else
                sb.Append(ch);
        }
        return sb.ToString();
    }

    static readonly Dictionary<char, string> CyrillicToLatin = new()
    {
        ['а'] = "a", ['б'] = "b", ['в'] = "v", ['г'] = "g", ['д'] = "d", ['е'] = "e", ['ё'] = "e", ['ж'] = "zh", ['з'] = "z", ['и'] = "i",
        ['й'] = "y", ['к'] = "k", ['л'] = "l", ['м'] = "m", ['н'] = "n", ['о'] = "o", ['п'] = "p", ['р'] = "r", ['с'] = "s", ['т'] = "t",
        ['у'] = "u", ['ф'] = "f", ['х'] = "kh", ['ц'] = "ts", ['ч'] = "ch", ['ш'] = "sh", ['щ'] = "shch", ['ъ'] = "", ['ы'] = "y", ['ь'] = "",
        ['э'] = "e", ['ю'] = "yu", ['я'] = "ya", ['і'] = "i", ['ї'] = "yi", ['є'] = "ye", ['ґ'] = "g",
    };

    /// <summary>The label on the WING button learned for tap tempo.</summary>
    internal const string TapTempoLabel = "TAP";

    /// <summary>
    /// LIVE or SNDCHK and the light of the soundcheck button; while switching (<paramref name="target"/>
    /// set), the state it switches to.
    /// </summary>
    internal static (string Label, bool Lit) SoundcheckButton(bool active, SoundcheckLook look, bool? target) =>
        target is { } t ? (t ? "SNDCHK" : "LIVE", t) : (active && look != SoundcheckLook.Live ? "SNDCHK" : "LIVE", active);

    /// <summary>"/$ctl/user/1/3/bu/name" for a Custom Controls button; null for any other address (GPIO has no label).</summary>
    internal static string? ButtonNameAddress(string address) =>
        address.StartsWith("/$ctl/user/", StringComparison.Ordinal)
        && (address.EndsWith("/bu/val", StringComparison.Ordinal) || address.EndsWith("/bd/val", StringComparison.Ordinal))
            ? address[..^"val".Length] + "name"
            : null;

    /// <summary>
    /// Writes where the previous and next snapshot buttons go to their labels on WING, and where the
    /// console is (LIVE or SNDCHK) to the soundcheck button.
    /// </summary>
    public void LabelSnapshotButtons()
    {
        var wing = _app.Wing;
        if (!wing.IsRunning) return;
        var wanted = new Dictionary<string, string>();
        if (Config.SnapshotButtonLabels)
        {
            var proLink = _app.ProLink;
            var status = proLink.IsConnected ? proLink.SystemStatus : SuperRackStatus.Unknown;
            if (ButtonNameAddress(Config.PrevSnapshot.Address) is { } prev) wanted[prev] = SnapshotButtonText(status.Snapshots, status.CurrentSnapshot, -1);
            if (ButtonNameAddress(Config.NextSnapshot.Address) is { } next) wanted[next] = SnapshotButtonText(status.Snapshots, status.CurrentSnapshot, 1);
        }
        // The soundcheck button always says where the console is, or where it is going while switching.
        var sc = _app.Soundcheck;
        var (scLabel, scLit) = SoundcheckButton(sc.Active, sc.Look, sc.Target);
        if (ButtonNameAddress(Config.SoundcheckButton.Address) is { } scName) wanted[scName] = scLabel;
        LightButton(Config.SoundcheckButton, scLit);
        // REAPER buttons always say what they do.
        foreach (var r in ReaperLink.Bindings)
            if (ButtonNameAddress(r.Get(Config).Address) is { } rName) wanted[rName] = ReaperCommands.ButtonLabel(r.Command);
        // So does the tap tempo button (a delay TAP on WING is not a Custom Controls button and gets none).
        if (ButtonNameAddress(Config.TapTempo.Address) is { } tapName) wanted[tapName] = TapTempoLabel;
        // A button no longer labelled by the utility gets its own label back.
        foreach (var b in Config.SnapshotLabelBackup.Where(b => !wanted.ContainsKey(b.Address)).ToList())
        {
            // Just learned for something else, or not seen since the last connect or scene: first see
            // whose element it is and what it shows. The answer brings here again.
            if (Owned(b.Address) is not { } ours) continue;
            if (ours && !_readLabels.Contains(b.Address)) AskButtonLabel(b.Address);
            else RestoreButtonLabel(b);
        }
        foreach (var (address, text) in wanted)
        {
            if (Owned(address) != true) continue;
            // First keep the label the button has, to give it back later.
            if (!_readLabels.Contains(address) || !Config.SnapshotLabelBackup.Any(b => b.Address == address))
            {
                AskButtonLabel(address);
                continue;
            }
            if (_sentButtonLabels.TryGetValue(address, out var sent) && sent == text) continue;
            _lastWritten[address] = text;
            wing.Send(OscMessage.Encode(address, text));
            _sentButtonLabels[address] = text;
            File.Write("кнопка", $"{address} \"{text}\"");
        }
    }

    void AskButtonLabel(string address)
    {
        if (!_buttonLabelQueries.Add(address)) return;
        _app.Wing.Send(OscMessage.EncodeBare(address));
        _buttonLabelTimer.Change(1000, Timeout.Infinite);
    }

    /// <summary>A button label from WING: the answer to a query, or a scene load writing over a snapshot name.</summary>
    internal bool OnButtonLabel(string address, string label)
    {
        if (_buttonLabelQueries.Contains(address))
        {
            KeepButtonLabel(address, label);
            LabelSnapshotButtons();
            return true;
        }
        if (!_sentButtonLabels.TryGetValue(address, out var sent)) return false;
        if (label != sent)
        {
            _sentButtonLabels.Remove(address);
            ScheduleRelabel(RelabelAfterChangeMs);
        }
        return true;
    }

    void KeepButtonLabel(string address, string? answer)
    {
        string label = OwnerLabel(address, answer, Config.SnapshotLabelBackup.FirstOrDefault(b => b.Address == address)?.Value);
        _readLabels.Add(address);
        _buttonLabelQueries.Remove(address);
        if (_buttonLabelQueries.Count == 0) _buttonLabelTimer.Change(Timeout.Infinite, Timeout.Infinite);
        Config.SnapshotLabelBackup.RemoveAll(b => b.Address == address);
        Config.SnapshotLabelBackup.Add(new ControlBinding { Address = address, Value = label });
        _app.Save();
        File.Write("кнопка", $"исходная подпись {address} \"{label}\"");
    }

    void RestoreButtonLabel(ControlBinding b)
    {
        if (!_app.Wing.IsRunning) return;
        // An element that holds something else now keeps its own label.
        if (Element(b.Address) is not { } e || Decided(e) != true)
        {
            _sentButtonLabels.Remove(b.Address);
            Config.SnapshotLabelBackup.Remove(b);
            _app.Save();
            return;
        }
        _app.Wing.Send(OscMessage.Encode(b.Address, b.Value));
        _sentButtonLabels.Remove(b.Address);
        Config.SnapshotLabelBackup.Remove(b);
        _app.Save();
        File.Write("кнопка", $"подпись возвращена: {b.Address} \"{b.Value}\"");
    }

    public void SetSnapshotButtonLabels(bool on)
    {
        Config.SnapshotButtonLabels = on;
        _app.Save();
        _sentButtonLabels.Clear();
        LabelSnapshotButtons();
    }

    // ---------------------------------------------------------------- lit buttons

    /// <summary>
    /// Lights a Custom Controls button through its own value (127 on, 0 off): WING has no separate
    /// light for a button, "…/led" does not exist and "/$ctl/user/U/N/led" lights the whole element.
    /// </summary>
    internal void LightButton(ControlBinding b, bool on)
    {
        string a = b.Address;
        if (!_app.Wing.IsRunning || !a.StartsWith("/$ctl/user/", StringComparison.Ordinal) || !a.EndsWith("/val", StringComparison.Ordinal)) return;
        _buttonLights[a] = on;
        if (_sentButtonLights.TryGetValue(a, out bool shown) && shown == on) return;
        WriteButtonLight(a, on);
    }

    /// <summary>Lights that could not be written while WING had not said the button is the learned one.</summary>
    internal void RelightButtons()
    {
        foreach (var (a, on) in _buttonLights.ToList())
            if (!_sentButtonLights.TryGetValue(a, out bool shown) || shown != on) WriteButtonLight(a, on);
    }

    void WriteButtonLight(string a, bool on)
    {
        if (Owned(a) != true) return;
        // Before the write: its echo must not look older than it.
        _buttonLightWrittenAt[a] = SceneTraffic.Now;
        _app.Wing.Send(OscMessage.Encode(a, on ? 127 : 0));
        _sentButtonLights[a] = on;
        File.Write("кнопка", $"{a} {(on ? 127 : 0)}");
    }

    /// <summary>The button no longer belongs to an action: switched off and no longer watched.</summary>
    internal void ForgetButtonLight(ControlBinding b)
    {
        if (!_buttonLights.ContainsKey(b.Address)) return;
        LightButton(b, false);
        _buttonLights.Remove(b.Address);
        _heldByConsole.Remove(b.Address);
    }

    internal static bool IsToggleMode(string? mode) => mode is "MIDICCT" or "MIDINT";

    /// <summary>What a lit button's message is to the actions.</summary>
    internal enum ButtonEvent
    {
        /// <summary>The utility's own write coming back.</summary>
        Echo,
        /// <summary>A press: a push button going down or a toggle button changing either way.</summary>
        Press,
        /// <summary>A push button's release after the console sent its 127.</summary>
        Release,
        /// <summary>
        /// A push button pressed while the utility keeps it lit: the console does not change a value
        /// of 127 and sends only the 0 of the release.
        /// </summary>
        PressWhileLit,
    }

    internal static ButtonEvent ButtonEventOf(bool on, bool toggle, bool echo, bool lit, bool held) =>
        echo ? ButtonEvent.Echo
        : on || toggle ? ButtonEvent.Press
        : lit && !held ? ButtonEvent.PressWhileLit
        : ButtonEvent.Release;

    /// <summary>
    /// A message of a button the utility lights, as the actions should see it: null when it is not a
    /// press (the utility's own write coming back, a push button's release), a press for a toggle
    /// button turned off and for a push button pressed while lit. A push button's light is put back
    /// when it should still be on. <paramref name="at"/>: when it arrived; it may have been held since,
    /// behind a scene.
    /// </summary>
    internal OscMessage? LitButtonMessage(OscMessage msg, double at)
    {
        string a = msg.Address;
        if (!a.StartsWith("/$ctl/user/", StringComparison.Ordinal) || !a.EndsWith("/val", StringComparison.Ordinal) || msg.Args.Count == 0) return msg;
        bool on = AppController.IsPressed(msg);
        bool lit = _sentButtonLights.TryGetValue(a, out bool sent) && sent;
        bool recent = _buttonLightWrittenAt.TryGetValue(a, out double written) && at - written is >= 0 and < 0.3;
        bool echo = recent && _sentButtonLights.ContainsKey(a) && sent == on;
        bool held = _heldByConsole.Contains(a);
        // Any 0 ends a hold, even one that looks like the utility's own write coming back; a 127
        // starts one, even on a button not watched yet (REAPER may light it before the release).
        if (!on) _heldByConsole.Remove(a); else if (!echo) _heldByConsole.Add(a);
        if (!_buttonLights.TryGetValue(a, out bool wanted)) return msg;
        var e = ButtonEventOf(on, IsToggleMode(Element(a) is { } el ? _consoleModes.GetValueOrDefault(el) : null), echo, lit, held);
        if (e == ButtonEvent.Echo) return null;
        _sentButtonLights[a] = on;
        switch (e)
        {
            case ButtonEvent.Press:
                return on ? msg : new OscMessage(a, new object[] { 127 });
            case ButtonEvent.Release:
                if (wanted) WriteButtonLight(a, true);
                return null;
            default:
                // After the action: lit again unless the press turned it off.
                _app.Post(() =>
                {
                    if (_buttonLights.GetValueOrDefault(a) && !_sentButtonLights.GetValueOrDefault(a)) WriteButtonLight(a, true);
                });
                return new OscMessage(a, new object[] { 127 });
        }
    }

    public void Dispose()
    {
        _labelQueryTimer.Dispose();
        _buttonLabelTimer.Dispose();
        _relabelTimer.Dispose();
    }
}
