using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;
using Microsoft.Win32;
using WingRackSwitch.Config;
using WingRackSwitch.Core;
using WingRackSwitch.Reaper;
using WingRackSwitch.Soundcheck;
using WingRackSwitch.UI;
using static WingRackSwitch.Core.Lang;

namespace WingRackSwitch;

/// <summary>The Soundcheck tab, the REAPER transport buttons and the REAPER link settings.</summary>
public partial class MainWindow
{
    readonly SoundcheckModel _sc = new();
    bool _readingPatch;

    /// <summary>Learn buttons made in code (REAPER transport, soundcheck button), by what they learn.</summary>
    readonly Dictionary<LearnTarget, Button> _codeLearnButtons = new();

    void InitSoundcheck()
    {
        _app.Soundcheck.Changed += () => Ui(RefreshSoundcheck);
        _app.Reaper.Changed += () => Ui(RefreshReaper);
        _app.WingStatusChanged += _ => Ui(RefreshSoundcheck);
        var c = _app.Config;
        if (c.SoundcheckScene.Length > 0 && File.Exists(c.SoundcheckScene))
        {
            try
            {
                _sc.OpenScene(c.SoundcheckScene);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SoundcheckException)
            {
                SetNotice(L($"Не удалось открыть {Quoted(System.IO.Path.GetFileName(c.SoundcheckScene))}: ", $"Could not open {Quoted(System.IO.Path.GetFileName(c.SoundcheckScene))}: ") + ex.Message, Tone.Error);
            }
        }
        if (c.SoundcheckGroup.Length > 0) _sc.ChosenGroup = c.SoundcheckGroup;
        RefreshSoundcheck();
        RefreshReaper();
    }

    /// <summary>The settings on the Soundcheck tab and in the REAPER section, from the config.</summary>
    void LoadSoundcheckSettings()
    {
        var c = _app.Config;
        UnarmSwitch.IsChecked = c.ReaperUnarmOnSoundcheck;
        ArmSwitch.IsChecked = c.SoundcheckArm;
        ReaperSwitch.IsChecked = c.ReaperEnabled;
        ReaperIpBox.Text = c.ReaperIp;
        ReaperSendPortBox.Text = Int(c.ReaperSendPort);
        ReaperListenPortBox.Text = Int(c.ReaperListenPort);
        ShowCodeLearnRows();
        RefreshSoundcheck();
        RefreshReaper();
    }

    // ---------------------------------------------------------------- learned buttons made in code

    /// <summary>A row "title — Assigned — Learn — Reset — extra", as the other console buttons.</summary>
    Border LearnRow(string title, LearnTarget target, ControlBinding binding, bool first, string? info = null, UIElement? extra = null)
    {
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(buttons, Dock.Right);
        bool assigned = binding.Address.Length > 0;
        var state = new TextBlock { Style = (Style)FindResource("StateDot") };
        ShowState(state, assigned);
        bool waiting = _app.Learning == target;
        var learn = new Button
        {
            Content = waiting ? L("Жду… (отмена)", "Waiting… (cancel)") : L("Обучить", "Learn"),
            Style = (Style)(waiting ? FindResource("Waiting") : FindResource(typeof(Button))),
        };
        learn.Click += (_, _) => ToggleLearning(target);
        _codeLearnButtons[target] = learn;
        buttons.Children.Add(learn);
        if (assigned)
        {
            var reset = new Button { Style = (Style)FindResource("IconDanger"), Content = new Icon { Kind = IconKind.Cross }, ToolTip = L("Сбросить", "Reset") };
            reset.Click += (_, _) =>
            {
                _app.ResetBinding(binding);
                ShowCodeLearnRows();
            };
            buttons.Children.Add(reset);
        }
        if (extra != null) buttons.Children.Add(extra);
        var dock = new DockPanel();
        dock.Children.Add(buttons);
        var label = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
        label.Children.Add(state);
        label.Children.Add(new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        if (info != null)
            label.Children.Add(new InfoButton { Text = info, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        dock.Children.Add(label);
        var row = new Border { Style = (Style)FindResource("CardRow"), Child = dock };
        if (first) row.BorderThickness = new Thickness(0);
        return row;
    }

    /// <summary>The icon of a REAPER command on its Test button.</summary>
    static IconKind IconOf(ReaperCommand command) => command switch
    {
        ReaperCommand.Play => IconKind.Play,
        ReaperCommand.Stop => IconKind.Stop,
        ReaperCommand.Record => IconKind.Record,
        ReaperCommand.PrevMarker => IconKind.PrevMarker,
        ReaperCommand.NextMarker => IconKind.NextMarker,
        _ => IconKind.Flag,
    };

    void ShowCodeLearnRows()
    {
        _codeLearnButtons.Clear();
        ReaperTransportRows.Children.Clear();
        var c = _app.Config;
        foreach (var (command, target, get, _) in ReaperLink.Bindings)
        {
            var test = new Button { Style = (Style)FindResource("Icon"), Content = new Icon { Kind = IconOf(command) }, ToolTip = L("Проверить", "Test"), IsEnabled = c.ReaperEnabled };
            test.Click += (_, _) => _app.Reaper.Command(command);
            ReaperTransportRows.Children.Add(LearnRow(ReaperCommands.Title(command), target, get(c), ReaperTransportRows.Children.Count == 0, extra: test));
        }
        SoundcheckButtonRow.Children.Clear();
        SoundcheckButtonRow.Children.Add(LearnRow(L("Кнопка на WING", "Button on WING"), LearnTarget.Soundcheck, c.SoundcheckButton, false,
            L("Кнопка Custom Controls переключает живой звук и Soundcheck. Утилита пишет на неё LIVE или SNDCHK и зажигает её в Soundcheck; прежняя подпись возвращается, когда кнопку сбрасывают.",
              "A Custom Controls button switches between live and soundcheck. The utility labels it LIVE or SNDCHK and lights it during the soundcheck; its previous label comes back when the button is reset.")));
    }

    // ---------------------------------------------------------------- Soundcheck tab

    void RefreshSoundcheck()
    {
        var c = _app.Config;
        var sw = _app.Soundcheck;
        bool wing = _app.WingRunning;
        _soundcheckFit = (PatchAcross, PlanSlots);

        // Patch
        PatchSourceText.Text = _sc.Source ?? L("не выбран", "none");
        PatchSourceText.SetResourceReference(TextBlock.ForegroundProperty, _sc.Source == null ? "Muted" : "Text");
        ReadConsoleButton.Content = _readingPatch ? L("Читаю…", "Reading…") : L("С пульта", "From console");
        ReadConsoleButton.IsEnabled = wing && !_readingPatch;
        PatchResetButton.Visibility = _sc.Patch != null || c.SoundcheckScene.Length > 0 || c.SoundcheckGroup.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        string shownGroup = _sc.Group ?? "MOD";
        _loadingGroup = true;
        (shownGroup switch { "CRD" => GroupCrd, "USB" => GroupUsb, _ => GroupMod }).IsChecked = true;
        _loadingGroup = false;
        TrackRows.Children.Clear();
        if (_sc.Patch != null && _sc.Tracks.Count == 0)
            TrackRows.Children.Add(TextRow(L($"Выходов {_sc.Group} с источником нет", $"No {_sc.Group} outputs with a source"), "Muted"));
        if (_sc.Tracks.Count > 0) TrackRows.Children.Add(PatchList(_sc.Tracks, _sc.Group ?? "", PatchAcross));
        NewProjectButton.IsEnabled = _sc.Tracks.Count > 0;

        // Switch
        string group = sw.PlanGroup(_sc.Patch);
        SoundcheckDot.SetResourceReference(Shape.FillProperty, sw.Look switch
        {
            SoundcheckLook.Live => "Green",
            SoundcheckLook.Soundcheck => "Amber",
            _ => "Red",
        });
        SoundcheckLookText.Text = sw.LookTitle;
        SoundcheckActionButton.Content = sw.ActionTitle;
        SoundcheckActionButton.IsEnabled = !sw.Busy && wing;
        FirstPlaybackText.Text = $"{group} {c.FirstPlayback(group)}";
        FirstPlaybackDown.IsEnabled = FirstPlaybackUp.IsEnabled = !sw.Active;
        FirstPlaybackInfo.Text = group == "USB"
            ? L("Дорожка k играет из копии REAPER на выход USB X+k−1 и приходит на вход USB X+k−1. Возвраты Rack вместе с воспроизведением должны уложиться в 48 входов.",
                "Track k plays from the REAPER copy to USB output X+k−1 and arrives at USB input X+k−1. Rack returns and playback together must fit into 48 inputs.")
            : L($"Дорожка k приходит с выхода драйвера k на вход {group} X+k−1. Так настраивается SoundGrid Studio. Возвраты Rack вместе с воспроизведением должны уложиться в 64 входа.",
                $"Track k comes from driver output k to input {group} X+k−1, as set up in SoundGrid Studio. Rack returns and playback together must fit into 64 inputs.");
        UnarmSwitch.IsEnabled = c.ReaperEnabled;
        PlanRows.Children.Clear();
        if (_sc.Patch is { } patch)
        {
            var plan = sw.Plan(patch);
            if (plan.Rows.Count > 0) PlanRows.Children.Add(PlanColumns(plan, PlanSlots));
        }
        else
            PlanRows.Children.Add(TextRow(L("Патч не загружен: сцена или «С пульта» выше", "No patch loaded: a scene or “From console” above"), "Muted"));

        // Copy
        CopyRows.Children.Clear();
        // Only what needs a look; the whole report is in the message's tooltip.
        if (_sc.CopyLines.Any(l => l.Warning)) CopyRows.Children.Add(CopyProblems(_sc.CopyLines.Where(l => l.Warning)));
    }

    bool _loadingGroup;

    static TextBlock Cell(string text, string brush, double size = 13, bool bold = false)
    {
        var t = new TextBlock
        {
            Text = text, FontSize = size, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
        };
        t.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return t;
    }

    static void Put(Grid grid, UIElement child, int row, int column, int span = 1)
    {
        Grid.SetRow(child, row);
        Grid.SetColumn(child, column);
        Grid.SetColumnSpan(child, span);
        grid.Children.Add(child);
    }

    static Border CardRowOf(UIElement child) => new() { Style = (Style)Application.Current.FindResource("CardRow"), Child = child };

    /// <summary>Room for a card's content on the Soundcheck tab: the page without its margins, the card's padding and the scroll bar.</summary>
    double SoundcheckWidth => Math.Min(1000, Math.Max(SoundcheckScroll.ActualWidth, MinWidth - 16) - 48 - 18) - 34;

    int PatchAcross => Math.Clamp((int)(SoundcheckWidth / 290), 1, 3);
    int PlanSlots => Math.Clamp((int)((SoundcheckWidth - 78) / 88), 4, 8);
    (int, int) _soundcheckFit;

    void SoundcheckScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_soundcheckFit != (PatchAcross, PlanSlots)) RefreshSoundcheck();
    }

    /// <summary>The WING patch as a plain list, up to three tracks across: name, console input, SoundGrid output. For reading only.</summary>
    static Border PatchList(IReadOnlyList<WingTrack> tracks, string group, int across)
    {
        int perColumn = (tracks.Count + across - 1) / across;
        var grid = new Grid { Margin = new Thickness(0, 4, 0, 4) };
        for (int i = 0; i <= perColumn; i++) grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(22) });
        for (int c = 0; c < across; c++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            foreach (double w in new double[] { 80, 22, 90 }) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w) });
            if (c * perColumn >= tracks.Count) continue;
            Put(grid, Cell(L("Имя", "Name"), "Muted", 12, true), 0, c * 4);
            Put(grid, Cell(L("Вход WING", "WING input"), "Muted", 12, true), 0, c * 4 + 1);
            Put(grid, Cell(L("Выход", "Output"), "Muted", 12, true), 0, c * 4 + 3);
            for (int i = 0; i < perColumn && c * perColumn + i < tracks.Count; i++)
            {
                var t = tracks[c * perColumn + i];
                var name = Cell(t.Name, "Text");
                name.ToolTip = t.Name;
                name.Margin = new Thickness(0, 0, 8, 0);
                Put(grid, name, i + 1, c * 4);
                Put(grid, Cell(t.SourceLabel, "Muted"), i + 1, c * 4 + 1);
                Put(grid, Cell("→", "Muted"), i + 1, c * 4 + 2);
                Put(grid, Cell($"{group} {t.OutputLabel}", "Text"), i + 1, c * 4 + 3);
            }
        }
        return CardRowOf(grid);
    }

    /// <summary>
    /// What each track does in the soundcheck, one column per track read top to bottom: the track, the
    /// playback input it comes back on, and what hears it. Up to eight slots to a row, a stereo track takes two.
    /// </summary>
    static Border PlanColumns(SoundcheckPlan plan, int slots)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 4, 0, 4) };
        Grid? grid = null;
        int used = slots;
        foreach (var r in plan.Rows)
        {
            int span = r.Track.Stereo ? 2 : 1;
            if (used + span > slots)
            {
                grid = new Grid { Margin = new Thickness(0, panel.Children.Count == 0 ? 0 : 12, 0, 0) };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(78) });
                for (int i = 0; i < slots; i++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                foreach (double h in new double[] { 48, 22, 48 }) grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(h) });
                Put(grid, Cell(L("Дорожка", "Track"), "Muted", 12, true), 0, 0);
                Put(grid, Cell(L("На пульте", "On console"), "Muted", 12, true), 2, 0);
                panel.Children.Add(grid);
                used = 0;
            }
            string about = r.Mode switch
            {
                SoundcheckMode.Rack => L($"через Rack {r.Racks}", $"through rack {r.Racks}") + (r.ChannelNames.Length == 0 ? "" : ": " + r.ChannelNames),
                SoundcheckMode.Channel => L("источник канала: ", "channel source: ") + r.ChannelNames,
                SoundcheckMode.Same => L($"тот же источник, что {r.SameAs}", $"same source as {r.SameAs}"),
                _ => L("нет канала", "no channel"),
            };
            string kind = r.Mode switch
            {
                SoundcheckMode.Rack => "Rack",
                SoundcheckMode.Channel => L("Канал", "Channel"),
                SoundcheckMode.Same => L($"как {r.SameAs}", $"as {r.SameAs}"),
                _ => L("нет канала", "no channel"),
            };
            string tip = $"{r.Track.Name} ← {r.Track.SourceLabel}\n{about}" + (r.Problem == null ? "" : "\n" + r.Problem);
            var track = PlanTile($"{plan.Group} {r.Track.OutputLabel}", r.Track.Name, "Text", "Panel2", "Line", tip);
            var playback = Cell("↓ " + (r.Problem ?? $"{plan.Group} {r.PlaybackLabel}"), r.Problem == null ? "Muted" : "Red", 12);
            playback.HorizontalAlignment = HorizontalAlignment.Center;
            playback.ToolTip = tip;
            var heard = PlanTile(kind, r.ChannelNames.Length > 0 ? r.ChannelNames : r.Racks, r.Mode == SoundcheckMode.None ? "Amber" : "Text",
                r.Mode == SoundcheckMode.Rack ? "AccentTint" : "Surface",
                r.Problem != null ? "Red" : r.Mode == SoundcheckMode.Rack ? "Accent" : r.Mode == SoundcheckMode.None ? "Amber" : "BtnBorder", tip);
            Put(grid!, track, 0, used + 1, span);
            Put(grid!, playback, 1, used + 1, span);
            Put(grid!, heard, 2, used + 1, span);
            used += span;
        }
        // A column is too narrow for the whole text of a problem.
        foreach (var r in plan.Rows.Where(r => r.Problem != null))
        {
            var t = Cell($"{r.Track.Name}: {r.Problem}", "Red");
            t.TextWrapping = TextWrapping.Wrap;
            t.Margin = new Thickness(0, 8, 0, 0);
            panel.Children.Add(t);
        }
        return CardRowOf(panel);
    }

    static Border PlanTile(string top, string bottom, string text, string fill, string line, string tip)
    {
        var lines = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        lines.Children.Add(Cell(top, text, 12, true));
        lines.Children.Add(Cell(bottom, text, 12));
        var tile = new Border
        {
            CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Padding = new Thickness(6, 2, 6, 2),
            Margin = new Thickness(2, 0, 2, 0), Child = lines, ToolTip = tip,
        };
        tile.SetResourceReference(Border.BackgroundProperty, fill);
        tile.SetResourceReference(Border.BorderBrushProperty, line);
        return tile;
    }

    /// <summary>Tracks of the soundcheck copy that need a look: track, output, what is wrong.</summary>
    static Border CopyProblems(IEnumerable<CopyLine> lines)
    {
        var grid = new Grid { Margin = new Thickness(0, 4, 0, 4) };
        foreach (double w in new double[] { 200, 80 }) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        foreach (var l in lines)
        {
            int row = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(20) });
            Put(grid, Cell(l.Track, "Text", 12), row, 0);
            Put(grid, Cell("→ " + (l.Output ?? "—"), "Text", 12), row, 1);
            var note = Cell(l.Note, "Amber", 12);
            note.ToolTip = l.Note;
            Put(grid, note, row, 2);
        }
        return CardRowOf(grid);
    }

    static Border TextRow(string text, string brush)
    {
        var t = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        t.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return new Border { Style = (Style)Application.Current.FindResource("CardRow"), Child = t };
    }

    string? InitialFolder(string path)
    {
        if (path.Length == 0) return null;
        string? dir = System.IO.Path.GetDirectoryName(path);
        return dir != null && Directory.Exists(dir) ? dir : null;
    }

    void SoundcheckScene_Click(object sender, RoutedEventArgs e)
    {
        var c = _app.Config;
        string library = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "WingEdit", "Library");
        var dialog = new OpenFileDialog
        {
            Title = L("Сцена WING", "WING scene"),
            Filter = L("Сцена WING (*.snap)|*.snap", "WING scene (*.snap)|*.snap"),
            InitialDirectory = InitialFolder(c.SoundcheckScene) ?? (Directory.Exists(library) ? library : ""),
        };
        if (dialog.ShowDialog(this) != true) return;
        string path = dialog.FileName;
        string name = System.IO.Path.GetFileName(path);
        try
        {
            _sc.OpenScene(path);
            c.SoundcheckScene = path;
            _app.Save();
            SetNotice(L($"Сцена {Quoted(name)}: дорожек {_sc.Tracks.Count}", $"Scene {Quoted(name)}: {_sc.Tracks.Count} tracks"), Tone.Success);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SoundcheckException)
        {
            SetNotice(L($"Не удалось прочитать {Quoted(name)}: ", $"Could not read {Quoted(name)}: ") + ex.Message, Tone.Error);
        }
        RefreshSoundcheck();
    }

    async void SoundcheckReadConsole_Click(object sender, RoutedEventArgs e)
    {
        _readingPatch = true;
        RefreshSoundcheck();
        try
        {
            if (await _app.Soundcheck.ReadWingPatchAsync() is var (patch, _))
            {
                _sc.SetFromConsole(patch);
                SetNotice(L($"Патч с пульта: дорожек {_sc.Tracks.Count}", $"Patch from the console: {_sc.Tracks.Count} tracks"), Tone.Success);
            }
            else
                SetNotice(L("Патч с пульта не прочитан: WING не ответил", "Could not read the patch from the console: WING did not answer"), Tone.Error);
        }
        finally
        {
            _readingPatch = false;
            RefreshSoundcheck();
        }
    }

    /// <summary>Forgets the patch and the remembered scene, so nothing is loaded at the next launch.</summary>
    void SoundcheckReset_Click(object sender, RoutedEventArgs e)
    {
        _sc.Reset();
        _app.Config.SoundcheckScene = "";
        _app.Config.SoundcheckGroup = "";
        _app.Save();
        SetNotice(L("Патч сброшен", "Patch cleared"), Tone.Info);
        RefreshSoundcheck();
    }

    void OutputGroup_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || _loadingGroup || sender is not RadioButton { Tag: string g }) return;
        _sc.ChosenGroup = g;
        _app.Config.SoundcheckGroup = g;
        _app.Save();
        RefreshSoundcheck();
    }

    void SoundcheckAction_Click(object sender, RoutedEventArgs e)
    {
        var sw = _app.Soundcheck;
        if (sw.Active)
            _ = sw.ExitAsync();
        else
            // The plan shown here is what gets written; a different console patch stops it.
            _ = sw.EnterAsync(_sc.Patch is { } p ? sw.Plan(p) : null, patch =>
            {
                _sc.SetFromConsole(patch);
                RefreshSoundcheck();
            });
    }

    void StepFirstPlayback(int step)
    {
        var c = _app.Config;
        string group = _app.Soundcheck.PlanGroup(_sc.Patch);
        c.SetFirstPlayback(group, c.FirstPlayback(group) + step);
        _app.Save();
        RefreshSoundcheck();
    }

    void FirstPlaybackDown_Click(object sender, RoutedEventArgs e) => StepFirstPlayback(-1);
    void FirstPlaybackUp_Click(object sender, RoutedEventArgs e) => StepFirstPlayback(1);

    void Unarm_Click(object sender, RoutedEventArgs e)
    {
        _app.Config.ReaperUnarmOnSoundcheck = UnarmSwitch.IsChecked == true;
        _app.Save();
    }

    void Arm_Click(object sender, RoutedEventArgs e)
    {
        _app.Config.SoundcheckArm = ArmSwitch.IsChecked == true;
        _app.Save();
    }

    /// <summary>A file written: the summary and details in a toast, with Undo.</summary>
    void ShowFileResult(FileResult r)
    {
        string text = r.Details.Length == 0 ? r.Summary : r.Summary + "\n" + r.Details;
        Action? undo = r.Undo == null ? null : () =>
        {
            try
            {
                r.Undo();
                SetNotice(L("Возвращено как было", "Restored"), Tone.Success);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SoundcheckException or Bridge.BridgeException)
            {
                SetNotice(L("Не удалось вернуть: ", "Could not restore: ") + ex.Message, Tone.Error);
            }
        };
        ShowToast(text, r.Warning ? Tone.Warning : Tone.Success, undo == null ? null : L("Вернуть", "Undo"), undo);
    }

    void NewProject_Click(object sender, RoutedEventArgs e)
    {
        var c = _app.Config;
        string name = _sc.Source is { } s && s != L("пульт", "console") ? System.IO.Path.GetFileNameWithoutExtension(s) : "WING";
        var dialog = new SaveFileDialog
        {
            Title = L("Новый проект REAPER", "New REAPER project"),
            Filter = L("Проект REAPER (*.rpp)|*.rpp", "REAPER project (*.rpp)|*.rpp"),
            FileName = name + ".rpp",
            InitialDirectory = InitialFolder(c.SoundcheckProject) ?? "",
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            ShowFileResult(_sc.NewProject(dialog.FileName, c.SoundcheckArm));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SoundcheckException)
        {
            SetNotice(ex.Message, Tone.Error);
        }
    }

    void SoundcheckCopy_Click(object sender, RoutedEventArgs e)
    {
        var c = _app.Config;
        var dialog = new OpenFileDialog
        {
            Title = L("Проект сведения REAPER", "REAPER mix project"),
            Filter = L("Проект REAPER (*.rpp)|*.rpp", "REAPER project (*.rpp)|*.rpp"),
            InitialDirectory = InitialFolder(c.SoundcheckProject) ?? "",
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            c.SoundcheckProject = dialog.FileName;
            _app.Save();
            // MOD and CRD: SuperRack moves driver 1–32 to the playback inputs; USB goes straight to the console.
            string group = _app.Soundcheck.PlanGroup(_sc.Patch);
            var (result, file) = _sc.SoundcheckCopy(dialog.FileName, group == "USB" ? c.FirstPlayback(group) - 1 : 0, group);
            ShowFileResult(result);
            System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{file}\"");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SoundcheckException)
        {
            SetNotice(ex.Message, Tone.Error);
        }
        RefreshSoundcheck();
    }

    // ---------------------------------------------------------------- REAPER

    void RefreshReaper()
    {
        var r = _app.Reaper;
        bool on = _app.Config.ReaperEnabled;
        ReaperStatusText.Text = L("Состояние: ", "Status: ") + r.Status;
        ReaperDot.SetResourceReference(Shape.FillProperty, StateBrush(on ? r.State : LinkState.Off));
        ReaperApplyButton.IsEnabled = on;
        ReaperTransportText.Text = "REAPER: " + (r.Recording ? L("запись", "recording") : r.Playing ? L("воспроизведение", "playing") : L("стоит", "stopped"));
        UnarmSwitch.IsEnabled = on;
    }

    void Reaper_Click(object sender, RoutedEventArgs e)
    {
        CommitReaperFields();
        _app.Reaper.SetEnabled(ReaperSwitch.IsChecked == true);
        ShowCodeLearnRows();
        RefreshReaper();
    }

    /// <summary>Saves the REAPER fields; returns whether anything changed.</summary>
    bool CommitReaperFields()
    {
        if (_loading) return false;
        var c = _app.Config;
        string ip = ReaperIpBox.Text.Trim();
        int send = ReadInt(ReaperSendPortBox, 1, 65535, c.ReaperSendPort);
        int listen = ReadInt(ReaperListenPortBox, 1, 65535, c.ReaperListenPort);
        if (ip == c.ReaperIp && send == c.ReaperSendPort && listen == c.ReaperListenPort) return false;
        c.ReaperIp = ip;
        c.ReaperSendPort = send;
        c.ReaperListenPort = listen;
        _app.Save();
        return true;
    }

    void ReaperField_LostFocus(object sender, RoutedEventArgs e) => CommitReaperFields();

    void ReaperApply_Click(object sender, RoutedEventArgs e)
    {
        CommitReaperFields();
        _app.Reaper.Restart();
    }
}
