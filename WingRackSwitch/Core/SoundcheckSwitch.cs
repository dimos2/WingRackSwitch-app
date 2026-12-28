using WingRackSwitch.Config;
using WingRackSwitch.Osc;
using WingRackSwitch.Soundcheck;
using static WingRackSwitch.Core.Lang;

namespace WingRackSwitch.Core;

/// <summary>
/// The virtual soundcheck on WING: reads the live patch, writes the playback over it and puts it
/// back. The state that must survive a restart lives in <see cref="AppConfig.Soundcheck"/>.
/// Works on the UI thread: its waits continue there.
/// </summary>
public sealed class SoundcheckSwitch
{
    /// <summary>Times an unanswered address is asked again: a lossy network drops some questions or answers.</summary>
    const int QueryRetries = 2;

    readonly AppController _app;
    /// <summary>Every WING message before the repeat filter goes to these, one per query in flight.</summary>
    readonly List<Action<OscMessage>> _taps = new();
    /// <summary>The last plan shown, with what it was made from: the window redraws far more often than these change.</summary>
    (WingPatch Patch, string Group, int First, SoundcheckPlan Plan)? _cachedPlan;

    internal SoundcheckSwitch(AppController app) => _app = app;

    AppConfig Config => _app.Config;
    FileLog File => _app.File;

    /// <summary>The console's answers for the addresses the soundcheck changed.</summary>
    public Dictionary<string, string> Values { get; private set; } = new();

    public bool Busy { get; private set; }

    /// <summary>Where the switch goes while busy: true into the soundcheck, false back to live.</summary>
    public bool? Target { get; private set; }

    public bool Active => Config.Soundcheck != null;

    /// <summary>Busy, the state or the console's answers changed.</summary>
    public event Action? Changed;

    void RaiseChanged() => Changed?.Invoke();

    /// <summary>What the console shows by its answers: live, soundcheck, or a mix (a scene or a hand brought part of the patch back).</summary>
    public SoundcheckLook Look => Config.Soundcheck is { } st ? st.Look(Values) : SoundcheckLook.Live;

    public string LookTitle => Look switch
    {
        SoundcheckLook.Live => L("Живой звук", "Live"),
        SoundcheckLook.Soundcheck => "Soundcheck",
        SoundcheckLook.Mixed => L("Смешанное", "Mixed"),
        _ => L("Soundcheck, пульт не ответил", "Soundcheck, no answer from the console"),
    };

    /// <summary>The switch's title: a scene may already have brought the whole live patch back, then it only finishes the soundcheck.</summary>
    public string ActionTitle
    {
        get
        {
            if (Busy) return L("Переключаю…", "Switching…");
            if (!Active) return L("Включить Soundcheck", "Start soundcheck");
            return Look == SoundcheckLook.Live ? L("Завершить Soundcheck", "Finish soundcheck") : L("Вернуть живой звук", "Back to live");
        }
    }

    internal void Tap(OscMessage m)
    {
        foreach (var tap in _taps.ToList()) tap(m);
    }

    /// <summary>A WING message for an address the soundcheck changed: kept, the button label follows.</summary>
    internal bool OnValue(OscMessage msg)
    {
        if (Config.Soundcheck is not { } st || !st.Applied.ContainsKey(msg.Address) || msg.PrimaryValue is not { } v) return false;
        Values[msg.Address] = v;
        _app.Labels.LabelSnapshotButtons();
        RaiseChanged();
        return true;
    }

    public void Toggle()
    {
        if (Busy)
        {
            File.Write("Soundcheck", "нажатие во время переключения пропущено");
            return;
        }
        if (Active) _ = ExitAsync();
        else _ = EnterAsync();
    }

    /// <summary>The output group the soundcheck uses for this patch.</summary>
    public string PlanGroup(WingPatch? patch) =>
        Config.SoundcheckGroup.Length == 0 ? patch?.OutputGroup ?? "MOD" : Config.SoundcheckGroup;

    /// <summary>Checks the plan on the patch at hand, without writing anything.</summary>
    public SoundcheckPlan Plan(WingPatch patch)
    {
        string group = PlanGroup(patch);
        int first = Config.FirstPlayback(group);
        if (_cachedPlan is { } c && c.Group == group && c.First == first && c.Patch.SameAs(patch)) return c.Plan;
        var plan = SoundcheckPlan.Make(patch, group, first);
        _cachedPlan = (patch.Clone(), group, first, plan);
        return plan;
    }

    /// <summary>
    /// Reads the live patch, plans, keeps what the console has in config.json, writes the
    /// soundcheck values and reads them back. With <paramref name="expecting"/> (the plan shown in
    /// the window), nothing is written when the console's plan differs: <paramref name="onMismatch"/>
    /// gets the console's patch.
    /// </summary>
    public async Task EnterAsync(SoundcheckPlan? expecting = null, Action<WingPatch>? onMismatch = null)
    {
        if (Busy || Config.Soundcheck != null) return;
        if (!_app.WingRunning)
        {
            _app.Report(L("Soundcheck: WING не подключён", "Soundcheck: WING is not connected"), Tone.Warning);
            return;
        }
        Start(true);
        try
        {
            // All three output groups: the racks may sit on another one than the recording.
            var read = await ReadWingPatchAsync(inputFields: new[] { "mode" });
            if (read is not var (patch, values))
            {
                _app.Report(L("Soundcheck: WING не ответил", "Soundcheck: WING did not answer"), Tone.Error);
                return;
            }
            // A lost answer would silently leave an instrument on the stage input.
            var unanswered = WingPatchQuery.Missing(values);
            if (unanswered.Count > 0)
            {
                File.Write("Soundcheck", $"не включён: без ответа {unanswered.Count}: {string.Join(", ", unanswered.Take(5))}");
                _app.Report(L("Soundcheck не включён: пульт ответил не на все запросы", "Soundcheck not entered: the console did not answer every query"), Tone.Error);
                return;
            }
            string group = PlanGroup(patch);
            var plan = SoundcheckPlan.Make(patch, group, Config.FirstPlayback(group));
            if (expecting != null)
            {
                var diff = SoundcheckPlan.Differences(expecting, plan);
                if (diff.Count > 0)
                {
                    File.Write("Soundcheck", $"не включён: патч на пульте отличается ({Places(diff)})");
                    SetBusy(false);
                    _app.Announce(L($"Soundcheck не включён: патч на пульте отличается от показанного ({Places(diff)}). План обновлён с пульта",
                                    $"Soundcheck not entered: the console's patch differs from the one shown ({Places(diff)}). The plan is updated from the console"), Tone.Warning);
                    // The window shows names and colours, which switching does not read.
                    if (onMismatch != null && await ReadWingPatchAsync() is var (full, _)) onMismatch(full);
                    return;
                }
            }
            if (!plan.CanEnter)
            {
                _app.Report(plan.Problems.Count == 0 ? L("Soundcheck: нечего переключать", "Soundcheck: nothing to switch")
                                : L("Soundcheck не включён: ", "Soundcheck not entered: ") + string.Join("; ", plan.Problems), Tone.Error);
                return;
            }
            // The playback inputs' modes are not part of the patch read: asked now.
            var missing = plan.Writes.Select(w => w.Address).Where(a => !values.ContainsKey(a)).Distinct().OrderBy(a => a, StringComparer.Ordinal).ToList();
            if (missing.Count > 0)
                foreach (var kv in await QueryValuesAsync(missing)) values.TryAdd(kv.Key, kv.Value);
            if (SoundcheckState.Enter(plan, values) is not { } state)
            {
                _app.Report(L("Soundcheck: пульт ответил не на все запросы", "Soundcheck: the console did not answer every query"), Tone.Error);
                return;
            }
            // Kept before the first write, so even a crash halfway can go back.
            Config.Soundcheck = state;
            _app.Save();
            Values = values.Where(kv => state.Applied.ContainsKey(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
            File.Write("Soundcheck", $"вход: {state.Order.Count} значений, {group}, воспроизведение с {plan.FirstPlayback}");
            if (Config.ReaperUnarmOnSoundcheck) _app.Reaper.UnarmAll();
            await WriteValuesAsync(state.Writes());
            var now = await QueryValuesAsync(state.Order);
            Values = now;
            SetBusy(false);
            var failed = state.Order.Where(a => !SoundcheckValue.Same(now.GetValueOrDefault(a), state.Applied[a])).ToList();
            int played = plan.Rows.Count(r => r.Plays);
            if (failed.Count == 0)
                _app.Announce(L($"Soundcheck: {played} инструментов с воспроизведения", $"Soundcheck: {played} instruments from playback"), Tone.Success);
            else
                _app.Announce(L("Soundcheck включён не полностью, не записалось: ", "Soundcheck only partly on, not written: ") + Places(failed), Tone.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>Puts back what the soundcheck replaced; what was changed by hand meanwhile stays.</summary>
    public async Task ExitAsync()
    {
        if (Busy || Config.Soundcheck is not { } state) return;
        if (!_app.WingRunning)
        {
            _app.Report(L("Soundcheck: WING не подключён", "Soundcheck: WING is not connected"), Tone.Warning);
            return;
        }
        Start(false);
        try
        {
            var now = await QueryValuesAsync(state.Order);
            if (now.Count != state.Order.Count)
            {
                _app.Report(L("Soundcheck: пульт ответил не на все запросы, патч не возвращён", "Soundcheck: the console did not answer every query, patch not restored"), Tone.Error);
                return;
            }
            var (writes, changed) = state.Exit(now);
            File.Write("Soundcheck", $"выход: вернуть {writes.Count}, изменено вручную {changed.Count}");
            await WriteValuesAsync(writes);
            var after = await QueryValuesAsync(state.Order);
            var failed = writes.Select(w => w.Address).Where(a => !SoundcheckValue.Same(after.GetValueOrDefault(a), state.Saved[a])).ToList();
            if (failed.Count > 0)
            {
                Values = after;
                SetBusy(false);
                _app.Announce(L("Живой звук возвращён не полностью, не записалось: ", "Live patch only partly restored, not written: ") + Places(failed), Tone.Error);
                return;
            }
            // Left before busy ends, so the button does not show the soundcheck again for a moment.
            Config.Soundcheck = null;
            _app.Save();
            Values = new();
            SetBusy(false);
            if (changed.Count == 0)
                _app.Announce(L("Живой звук", "Live"), Tone.Success);
            else
            {
                changed.Reverse();
                _app.Announce(L("Живой звук. Изменено вручную, оставлено как есть: ", "Live. Changed by hand, left as it is: ") + PlacesWithParts(changed), Tone.Warning);
            }
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>Asks the console again what the soundcheck addresses hold (after connecting or a scene).</summary>
    public async Task RefreshAsync()
    {
        if (Config.Soundcheck is not { } st || !_app.WingRunning || Busy) return;
        var now = await QueryValuesAsync(st.Order);
        foreach (var (a, v) in now) Values[a] = v;
        _app.Labels.LabelSnapshotButtons();
        RaiseChanged();
        if (Look is SoundcheckLook.Mixed or SoundcheckLook.Live)
        {
            var back = st.Order.Where(a => !SoundcheckValue.Same(now.GetValueOrDefault(a), st.Applied[a])).ToList();
            _app.Report(L("Soundcheck: на пульте изменены ", "Soundcheck: changed on the console: ") + Places(back), Tone.Warning);
        }
    }

    /// <summary>Busy switching to <paramref name="to"/>; the soundcheck button shows it at once.</summary>
    void Start(bool to)
    {
        Target = to;
        SetBusy(true);
    }

    /// <summary>Done or failed: the soundcheck button shows the state again, the previous one after a failure.</summary>
    void SetBusy(bool busy)
    {
        if (Busy == busy) return;
        Busy = busy;
        if (!busy) Target = null;
        _app.Labels.LabelSnapshotButtons();
        RaiseChanged();
    }

    // ---------------------------------------------------------------- talking to WING

    /// <summary>Writes values one by one with a short pause, so the console keeps up.</summary>
    async Task WriteValuesAsync(IEnumerable<(string Address, string Value)> writes)
    {
        foreach (var (address, value) in writes)
        {
            _app.Wing.Send(OscMessage.Encode(address, SoundcheckValue.Arg(value)));
            File.Write("Soundcheck", $"→ {address} {value}");
            await Task.Delay(20);
        }
    }

    /// <summary>
    /// Reads the SoundGrid outputs, the channels' sources and the names of the inputs in use from
    /// the console; also every answer by address. Switching asks less: one output group and only
    /// the inputs' mode. Null when the console did not answer.
    /// </summary>
    public async Task<(WingPatch Patch, Dictionary<string, string> Values)?> ReadWingPatchAsync(IReadOnlyList<string>? groups = null, IReadOnlyList<string>? inputFields = null)
    {
        if (!_app.WingRunning) return null;
        groups ??= WingPatch.OutputGroups;
        var first = groups.SelectMany(WingPatchQuery.OutputAddresses).Concat(WingPatchQuery.ChannelAddresses()).ToList();
        File.Write("WING", $"чтение патча: {first.Count} запросов, {string.Join("+", groups)}");
        var answers = await QueryValuesAsync(first);
        var sources = WingPatchQuery.Sources(answers, groups);
        var more = await QueryValuesAsync(WingPatchQuery.InputAddresses(sources, inputFields).ToList());
        foreach (var (a, v) in more) answers.TryAdd(a, v);
        File.Write("WING", $"чтение патча: ответов {answers.Count}");
        return answers.Count == 0 ? null : (WingPatchQuery.Patch(answers), answers);
    }

    /// <summary>
    /// Asks the console for these addresses and collects the answers until it goes quiet; the ones
    /// left unanswered are asked again, up to <see cref="QueryRetries"/> times.
    /// </summary>
    async Task<Dictionary<string, string>> QueryValuesAsync(IReadOnlyList<string> addresses)
    {
        var wanted = addresses.ToHashSet();
        var answers = new Dictionary<string, string>();
        long last = Environment.TickCount64;
        Action<OscMessage> tap = m =>
        {
            if (!wanted.Contains(m.Address)) return;
            answers[m.Address] = m.PrimaryValue ?? "";
            last = Environment.TickCount64;
        };
        _taps.Add(tap);
        try
        {
            var list = addresses;
            for (int retriesLeft = QueryRetries; ; retriesLeft--)
            {
                // The quiet wait counts from this round's questions, not the last answer of the previous one.
                last = Environment.TickCount64;
                await SendQueriesAsync(list);
                long started = Environment.TickCount64;
                // Done once no answer has come for half a second, or after four seconds.
                do await Task.Delay(200);
                while (Environment.TickCount64 - last <= 500 && Environment.TickCount64 - started <= 4000);
                var missing = list.Where(a => !answers.ContainsKey(a)).ToList();
                if (missing.Count == 0 || retriesLeft == 0 || !_app.WingRunning) break;
                File.Write("WING", $"без ответа {missing.Count} из {addresses.Count}, спрашиваю снова");
                list = missing;
            }
        }
        finally
        {
            _taps.Remove(tap);
        }
        return answers;
    }

    /// <summary>Sends questions in small batches, so the console's input buffer keeps up.</summary>
    async Task SendQueriesAsync(IReadOnlyList<string> addresses)
    {
        for (int i = 0; i < addresses.Count; i += 16)
        {
            foreach (string a in addresses.Skip(i).Take(16)) _app.Wing.Send(OscMessage.EncodeBare(a));
            if (i + 16 < addresses.Count) await Task.Delay(30);
        }
    }

    // ---------------------------------------------------------------- messages

    /// <summary>"/io/out/MOD/4/in" → "MOD 4", "/ch/15/in/conn/in" → "CH15".</summary>
    internal static string PlaceOf(string address)
    {
        var p = address.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (p.Length >= 4 && p[0] == "io" && p[1] == "out") return $"{p[2]} {p[3]}";
        if (p.Length >= 4 && p[0] == "io" && p[1] == "in") return L($"вход {p[2]} {p[3]}", $"input {p[2]} {p[3]}");
        if (p.Length >= 2 && p[0] == "ch") return $"CH{p[1]}";
        return address;
    }

    /// <summary>What one soundcheck address sets, for the list of what was left as changed by hand.</summary>
    static string PartOf(string address) =>
        // The ALT addresses are of a soundcheck left on by an earlier version.
        address.EndsWith("/altgrp", StringComparison.Ordinal) ? L("группа ALT", "ALT group")
        : address.EndsWith("/altin", StringComparison.Ordinal) ? L("вход ALT", "ALT input")
        : address.EndsWith("/altsrc", StringComparison.Ordinal) ? L("ALT вкл.", "ALT on")
        : address.EndsWith("/srcauto", StringComparison.Ordinal) ? "ALT AUTO"
        : address.EndsWith("/mode", StringComparison.Ordinal) ? L("моно/стерео", "mono/stereo")
        : L("источник", "source");

    /// <summary>"CH19 (источник), вход USB 31 (моно/стерео)": the place and which of its settings.</summary>
    internal static string PlacesWithParts(IEnumerable<string> addresses)
    {
        var order = new List<string>();
        var parts = new Dictionary<string, List<string>>();
        foreach (string a in addresses)
        {
            string place = PlaceOf(a), part = PartOf(a);
            if (!parts.TryGetValue(place, out var list))
            {
                order.Add(place);
                parts[place] = list = new List<string>();
            }
            if (!list.Contains(part)) list.Add(part);
        }
        return string.Join(", ", order.Select(p => $"{p} ({string.Join(", ", parts[p])})"));
    }

    internal static string Places(IEnumerable<string> addresses) => string.Join(", ", addresses.Select(PlaceOf).Distinct());
}
