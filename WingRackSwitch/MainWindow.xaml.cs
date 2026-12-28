using System.Collections.Concurrent;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Shapes;
using System.Windows.Threading;
using WingRackSwitch.Config;
using WingRackSwitch.Core;
using WingRackSwitch.ProLink;
using WingRackSwitch.UI;
using WingRackSwitch.Wing;
using static WingRackSwitch.Core.Lang;

namespace WingRackSwitch;

public partial class MainWindow : Window
{
    const int MaxLogEntries = 5000;

    readonly AppController _app;
    readonly NewestFirstLog<LogEntry> _log = new(MaxLogEntries);
    readonly ConcurrentQueue<LogEntry> _pendingLog = new();
    readonly DispatcherTimer _logTimer;
    readonly ICollectionView _logView;
    string _filter = "";
    bool _filterExcludes;
    int _skipped;
    /// <summary>Messages the full queue dropped while the window was hidden (counted as skipped when paused).</summary>
    int _droppedLog;
    bool _loading;

    public MainWindow(AppController app)
    {
        _app = app;
        InitializeComponent();
        // A small screen, or a large scale in Windows, has less room than the default size.
        var screen = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, screen.Width);
        MinHeight = Math.Min(MinHeight, screen.Height);
        Width = Math.Min(Width, screen.Width);
        Height = Math.Min(Height, screen.Height);

        LogList.ItemsSource = _log;
        _logView = CollectionViewSource.GetDefaultView(_log);
        _logView.Filter = o => o is LogEntry e && PassesFilter(e);
        Patch.RowState = _app.RowState;
        Patch.ChannelName = _app.ChannelName;
        Patch.CellClicked += (ch, rack) => Patched(ch, rack, _app.ToggleCell(ch, rack));
        Patch.ChannelClicked += ch => _app.SelectChannel(ch);

        _app.WingStatusChanged += s => Ui(() => SetWingStatus(s));
        _app.ProLinkStatusChanged += s => Ui(() =>
        {
            SetProLinkStatus(s);
            RefreshSync();
        });
        _app.SuperRackStatusChanged += s => Ui(() => SetSuperRackSystem(s));
        _app.RacksChanged += () => Ui(RefreshPatch);
        _app.ChannelNamesChanged += () => Ui(Patch.Refresh);
        _app.ChannelSelected += () => Ui(OnChannelSelected);
        _app.SceneChanged += () => Ui(() =>
        {
            SceneText.Text = _app.ShowSync.SceneSummary;
            RefreshSync();
        });
        _app.SyncChanged += () => Ui(RefreshSync);
        _app.LearningChanged += t => Ui(() => OnLearningChanged(t));
        _app.Notice += (text, tone) => Ui(() => SetNotice(text, tone));
        _app.Toast += (text, tone) => Ui(() => ShowToast(text, tone));
        _app.UndoToast += (text, tone, undo) => Ui(() => ShowToast(text, tone, L("Вернуть", "Undo"), () =>
        {
            undo();
            LoadSettings();
        }));
        _app.Logged += e =>
        {
            // While the window is hidden the queue keeps only the latest messages.
            _pendingLog.Enqueue(e);
            if (_pendingLog.Count > MaxLogEntries && _pendingLog.TryDequeue(out _)) Interlocked.Increment(ref _droppedLog);
        };
        PreviewKeyDown += Hotkey_PreviewKeyDown;

        // The OSC stream can be dense (faders); the list is updated in batches, and only while the
        // window is on screen: hidden in the tray, messages wait in the queue.
        _logTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(150), DispatcherPriority.Background, (_, _) => FlushLog(), Dispatcher);
        _logTimer.Stop();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                FlushLog();
                _logTimer.Start();
            }
            else
                _logTimer.Stop();
        };

        SourceInitialized += (_, _) => Theme.ApplyTitleBar(this);
        Theme.Changed += () =>
        {
            Theme.ApplyTitleBar(this);
            Patch.Refresh();
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && _app.Learning != LearnTarget.None) _app.CancelLearning();
        };

        LoadSettings();
        // First run: nothing works until WING's address is set.
        if (string.IsNullOrWhiteSpace(_app.Config.WingIp)) Tabs.SelectedItem = ConnectionTab;
        SetWingStatus(L("не подключён", "not connected"));
        SetProLinkStatus(_app.ProLinkStatus);
        RefreshPatch();
        InitSoundcheck();
        InitBridge();
    }

    void Ui(Action action) => Dispatcher.BeginInvoke(action);

    // ---------------------------------------------------------------- status

    /// <summary>On a narrow window the statuses are shortened, and the app's name (also in the title bar) gives way to them.</summary>
    void TopBar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double width = TopBar.ActualWidth;
        // The dots with their gaps and the two error badges take up to 275 (in Russian).
        WingStatusText.MaxWidth = ProLinkStatusText.MaxWidth = Math.Clamp((width - 275) / 2, 100, 320);
        SceneText.MaxWidth = Math.Clamp(width * 0.45, 100, 460);
        TopTitle.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double title = TopTitle.Visibility == Visibility.Visible ? TopTitle.DesiredSize.Width : _topTitleWidth;
        _topTitleWidth = title;
        TopTitle.Visibility = TopStatus.ActualWidth + title + 24 <= width ? Visibility.Visible : Visibility.Hidden;
    }

    double _topTitleWidth;

    void SetWingStatus(string status)
    {
        WingStatusText.Text = "WING: " + (_app.WingOnline ? _app.WingTitle : status);
        WingDot.SetResourceReference(Shape.FillProperty, StateBrush(_app.WingRunning ? _app.WingState : LinkState.Off));
        ConnectButton.Content = _app.WingRunning ? L("Отключить", "Disconnect") : L("Подключить", "Connect");
    }

    void SetProLinkStatus(string status)
    {
        ProLinkStatusText.Text = "SuperRack: " + (_app.SuperRackOnline ? _app.SuperRackTitle : status);
        ProLinkDot.SetResourceReference(Shape.FillProperty, StateBrush(_app.ProLinkState));
        ProLinkStatusDetail.Text = L("Состояние: ", "Status: ") + status;
    }

    static string StateBrush(LinkState state) => state switch
    {
        LinkState.Online => "Green",
        LinkState.Waiting => "Amber",
        LinkState.Error => "Red",
        _ => "Muted2",
    };

    void SetSuperRackSystem(SuperRackStatus s)
    {
        SceneText.Text = _app.ShowSync.SceneSummary;
        DirtyText.Visibility = s.SessionDirty == true ? Visibility.Visible : Visibility.Collapsed;
        RefreshSync();
    }

    static Visibility Shown(bool on) => on ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Show sync state: the Синхронизация tab and the SuperRack badges in the top bar.</summary>
    void RefreshSync()
    {
        bool online = _app.SuperRackOnline;
        var s = _app.SuperRackSystem;
        AssignText.Visibility = Shown(_app.NeedsAssign);
        AssignText.ToolTip = L($"В SuperRack: Setup → Pro Link Console Remote → шестерёнка → снимите привязку «{_app.Config.ProLinkName}», выберите её снова → Assign", $"In SuperRack: Setup → Pro Link Console Remote → gear → unassign “{_app.Config.ProLinkName}”, select it again → Assign");
        WaitingText.Visibility = Shown(_app.ShowSync.SessionWaiting != null);
        WaitingText.Text = L($"● Ожидает загрузки: {_app.ShowSync.SessionWaiting}", $"● Waiting to load: {_app.ShowSync.SessionWaiting}");
        IoErrorBadge.Visibility = Shown(online && s.IoBoxOk == false);
        ServerErrorBadge.Visibility = Shown(online && s.ServerOk == false);

        SnapshotNowText.Text = L("Сейчас: ", "Now: ") + (_app.SnapshotSummary ?? L("SuperRack не подключён", "SuperRack not connected")) + (s.SnapshotDirty == true ? L(", изменён", ", modified") : "");
        var session = new List<string> { L("Шоу WING: ", "WING show: ") + (_app.ShowSync.CurrentShow is { } show ? Quoted(show) : L("не открыто", "not open")) };
        if (_app.ShowSync.LoadedSession is { } loaded) session.Add(L($"сессия SuperRack: «{loaded}»", $"SuperRack session: “{loaded}”"));
        if (_app.ShowSync.SessionSyncPending) session.Add(L("загрузка ждёт сохранения SuperRack", "loading waits for SuperRack to be saved"));
        SessionStateText.Text = string.Join(" · ", session);
        TempoText.Text = _app.TempoControl.Tempo is int bpm ? $"{bpm} BPM" : L("темп не задан", "no tempo");
    }

    void SetNotice(string text, Tone tone)
    {
        NoticeText.Text = $"{DateTime.Now:HH:mm:ss}   {FirstLine(text)}";
        NoticeText.ToolTip = text;
        NoticeText.SetResourceReference(TextBlock.ForegroundProperty, ToneBrush(tone));
    }

    /// <summary>A long report shows its first line; the rest is in the tooltip.</summary>
    static string FirstLine(string text) => text.Split('\n')[0].TrimEnd();

    static string ToneBrush(Tone tone) => tone switch
    {
        Tone.Success => "Green",
        Tone.Warning => "Amber",
        Tone.Error => "Red",
        _ => "Muted",
    };

    void ShowToast(string text, Tone tone, string? actionText = null, Action? action = null)
    {
        // The status line keeps the text after the toast is gone, as on mac.
        SetNotice(text, tone);
        var message = new TextBlock { Text = FirstLine(text), ToolTip = text.Contains('\n') ? text : null, TextWrapping = TextWrapping.Wrap, MaxWidth = 380, VerticalAlignment = VerticalAlignment.Center };
        message.SetResourceReference(TextBlock.ForegroundProperty, tone == Tone.Info ? "Text" : ToneBrush(tone));
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(message);

        var toast = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(0, 8, 0, 0),
            Child = content,
        };
        toast.SetResourceReference(Border.BackgroundProperty, "Popover");
        toast.SetResourceReference(Border.BorderBrushProperty, tone switch
        {
            Tone.Error => "RedTint",
            Tone.Success => "GreenTint",
            _ => "Line",
        });

        if (action != null)
        {
            var button = new Button { Content = actionText, Style = (Style)FindResource("Sm"), Margin = new Thickness(14, 0, 0, 0) };
            button.Click += (_, _) =>
            {
                action();
                ToastHost.Children.Remove(toast);
            };
            content.Children.Add(button);
        }

        ToastHost.Children.Add(toast);
        // Errors and undoable actions stay longer: there is something to read or to do.
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(tone == Tone.Error || action != null ? 7 : 3.5) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            ToastHost.Children.Remove(toast);
        };
        timer.Start();
    }

    // ---------------------------------------------------------------- patch

    void RefreshPatch()
    {
        var racks = _app.Racks;
        Patch.Racks = racks;
        Patch.Rows = _app.PatchRows;
        Patch.Offline = !_app.SuperRackOnline;
        Patch.SelectedChannel = _app.SelectedChannel;
        Patch.ActiveRack = _app.ActiveRackIndex;
        Patch.Refresh();

        bool empty = racks.Count == 0;
        // As wide as the grid, so a few racks do not leave an empty field to the window edge.
        PatchFrame.HorizontalAlignment = empty ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        PatchFrame.MaxWidth = empty ? double.PositiveInfinity
            : PatchView.RowHeaderW + racks.Count * PatchView.CellW + SystemParameters.VerticalScrollBarWidth + 2;
        Patch.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        PatchEmpty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        PatchEmptyInfo.Text = L($"Список Rack придёт из SuperRack сам, как только он подключится. В SuperRack: Setup → Pro Link Console Remote → шестерёнка → выберите «{_app.Config.ProLinkName}» → Assign.",
                                $"Racks arrive from SuperRack as soon as it connects. In SuperRack: Setup → Pro Link Console Remote → gear → select “{_app.Config.ProLinkName}” → Assign.");
        PatchSummary.Text = L($"Назначено: {_app.AssignedCount} из {_app.PatchRows.Count}", $"Assigned: {_app.AssignedCount} of {_app.PatchRows.Count}");
        ClearPatchButton.IsEnabled = _app.Config.Patch.Count > 0;
        PatchSessionText.Text = _app.PatchSessionName switch
        {
            null => "",
            "" => L("Новая сессия", "New session"),
            var name => L($"Сессия «{name}»", $"Session “{name}”"),
        };
        PatchSessionText.ToolTip = PatchSessionText.Text.Length > 0 && _app.Config.PatchSession is { Length: > 0 } path ? path : null;
    }

    void Patched(int ch, RackInfo rack, RackMove? move)
    {
        if (move != null)
        {
            // Reversible, so an undo toast instead of a confirmation dialog.
            string from = string.Join(", ", move.FromChannels.Select(Strips.Label));
            ShowToast(L($"«{move.RackName}» перенесён с {from} на {Strips.Label(ch)}", $"“{move.RackName}” moved from {from} to {Strips.Label(ch)}"), Tone.Info, L("Вернуть", "Undo"), () =>
            {
                _app.RestorePatch(move.Before, move.Session);
                RefreshPatch();
            });
        }

        if (!rack.HasInput && _app.RowState(ch) == rack.Index)
            SetNotice(L($"{Strips.Label(ch)} → {rack.Name}, у Rack нет входа", $"{Strips.Label(ch)} → {rack.Name}, the rack has no input"), Tone.Warning);
        RefreshPatch();
    }

    void OnChannelSelected()
    {
        Patch.SelectedChannel = _app.SelectedChannel;
        Patch.ActiveRack = _app.ActiveRackIndex;
        Patch.Refresh();
        Patch.BringChannelIntoView(_app.SelectedChannel);
    }

    void ClearPatch_Click(object sender, RoutedEventArgs e)
    {
        // Reversible, so an undo toast instead of a confirmation dialog.
        string? session = _app.Config.PatchSession;
        var removed = _app.ClearPatch();
        RefreshPatch();
        ShowToast(L($"Сняты все назначения ({removed.Count})", $"All assignments cleared ({removed.Count})"), Tone.Info, L("Вернуть", "Undo"), () =>
        {
            _app.RestorePatch(removed, session);
            RefreshPatch();
        });
    }

    // ---------------------------------------------------------------- settings

    void LoadSettings()
    {
        _loading = true;
        var c = _app.Config;
        IpBox.Text = c.WingIp;
        PortBox.Text = Int(c.WingPort);
        ChannelCountButton.Content = new MenuLabel { Text = $"{c.ChannelCount}" };
        ProLinkNameBox.Text = c.ProLinkName;
        ShowControlStates();
        ShowHotkeys();
        FollowScenesSwitch.IsChecked = c.FollowScenes;
        CreateSnapshotsSwitch.IsChecked = c.CreateMissingSnapshots;
        CreateSnapshotsSwitch.IsEnabled = c.FollowScenes;
        FollowShowsSwitch.IsChecked = c.FollowShows;
        (c.MissingSession switch
        {
            MissingSession.SaveCurrent => MissingSaveCurrent,
            MissingSession.LoadEmpty => MissingLoadEmpty,
            _ => MissingKeep,
        }).IsChecked = true;
        MissingSessionPanel.IsEnabled = c.FollowShows;
        SyncRackNamesSwitch.IsChecked = c.SyncRackNames;
        EncoderStepBox.Text = Int(c.EncoderStep);
        AccelSwitch.IsChecked = c.EncoderAcceleration;
        EncoderRackLabelSwitch.IsChecked = c.EncoderRackLabel;
        SnapshotButtonLabelsSwitch.IsChecked = c.SnapshotButtonLabels;
        AutoConnectSwitch.IsChecked = c.AutoConnect;
        ShowWindowSwitch.IsChecked = c.ShowWindowAtLaunch;
        AutostartSwitch.IsChecked = Autostart.IsEnabled;
        LogToFileSwitch.IsChecked = c.LogToFile;
        VerboseLogSwitch.IsChecked = c.VerboseLog;
        VerboseLogSwitch.IsEnabled = c.LogToFile;
        LoadSoundcheckSettings();
        RefreshSync();
        (c.Language == Core.Language.En ? LanguageEn : LanguageRu).IsChecked = true;
        (c.Theme switch
        {
            ThemeMode.Dark => ThemeDark,
            ThemeMode.Light => ThemeLight,
            _ => ThemeSystem,
        }).IsChecked = true;
        _loading = false;
    }

    static string Int(int v) => v.ToString(CultureInfo.InvariantCulture);

    // Console controls show whether they are learned; the OSC addresses stay out of sight (the Monitor shows them).
    (TextBlock State, Button Reset, ControlBinding Binding)[] Controls()
    {
        var c = _app.Config;
        return new[]
        {
            (PrevPluginState, PrevPluginReset, c.PrevPlugin),
            (NextPluginState, NextPluginReset, c.NextPlugin),
            (EncoderState, EncoderReset, c.Encoder),
            (PrevSnapshotState, PrevSnapshotReset, c.PrevSnapshot),
            (NextSnapshotState, NextSnapshotReset, c.NextSnapshot),
            (StoreSnapshotState, StoreSnapshotReset, c.StoreSnapshot),
            (SaveSessionState, SaveSessionReset, c.SaveSession),
            (TapTempoState, TapTempoReset, c.TapTempo),
            (TempoEncoderState, TempoEncoderReset, c.TempoEncoder),
        };
    }

    void ShowControlStates()
    {
        foreach (var (state, reset, binding) in Controls())
        {
            bool assigned = binding.Address.Length > 0;
            ShowState(state, assigned);
            reset.Visibility = assigned ? Visibility.Visible : Visibility.Collapsed;
        }
        var c = _app.Config;
        bool standard = c.SelectAddress == AppConfig.WingSelectAddress && c.SelectBaseValue == 0;
        SelectState.Text = standard ? L("Стандартный", "Default") : L("Свой", "Custom");
        SelectReset.Visibility = standard ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>● when a console control is learned, ○ when not: the shape tells it, the colour only adds to it.</summary>
    static void ShowState(TextBlock state, bool assigned)
    {
        state.Text = assigned ? "●" : "○";
        state.ToolTip = assigned ? L("Назначено", "Assigned") : L("Не назначено", "Not assigned");
        state.SetResourceReference(TextBlock.ForegroundProperty, assigned ? "Green" : "Muted");
    }

    void ResetControl_Click(object sender, RoutedEventArgs e)
    {
        foreach (var (_, reset, binding) in Controls())
            if (reset == sender) _app.ResetBinding(binding);
        ShowControlStates();
    }

    void SelectReset_Click(object sender, RoutedEventArgs e)
    {
        _app.Config.SelectAddress = AppConfig.WingSelectAddress;
        _app.Config.SelectBaseValue = 0;
        _app.Save();
        ShowControlStates();
    }

    void Field_LostFocus(object sender, RoutedEventArgs e)
    {
        if (CommitFields())
            SetNotice(L($"WING: подключаюсь к {_app.Config.WingIp}", $"WING: connecting to {_app.Config.WingIp}"), Tone.Info);
    }

    /// <summary>Saves the fields; a running WING link moves to a changed address. Returns whether it moved.</summary>
    bool CommitFields()
    {
        if (_loading) return false;
        var c = _app.Config;
        c.WingIp = IpBox.Text.Trim();
        c.WingPort = ReadInt(PortBox, 1, 65535, c.WingPort);
        c.EncoderStep = ReadInt(EncoderStepBox, 1, 100, c.EncoderStep);
        _app.Save();
        if (!_app.ReconnectWingIfMoved()) return false;
        SetWingStatus(L("подключение…", "connecting…"));
        return true;
    }

    /// <summary>Takes a console found on the network; a running link moves to it at once.</summary>
    void UseWing(WingInfo w)
    {
        IpBox.Text = w.Ip;
        bool moved = CommitFields();
        ShowToast(moved ? L($"Найден {w.Ip} — {w.Name}, подключаюсь", $"Found {w.Ip} — {w.Name}, connecting")
                        : L($"Найден {w.Ip} — {w.Name}", $"Found {w.Ip} — {w.Name}"), Tone.Success);
    }

    /// <summary>How many input channels the patch shows: a menu, so only a valid number can be chosen.</summary>
    void ChannelCount_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = ChannelCountButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (int n in Strips.InputChoices(_app.Config.ChannelCount))
        {
            var item = new MenuItem { Header = Int(n), IsChecked = n == _app.Config.ChannelCount };
            item.Click += (_, _) =>
            {
                if (n == _app.Config.ChannelCount) return;
                _app.Config.ChannelCount = n;
                _app.Save();
                ChannelCountButton.Content = new MenuLabel { Text = $"{n}" };
                RefreshPatch();
            };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    int ReadInt(TextBox box, int min, int max, int fallback)
    {
        if (int.TryParse(box.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) && v >= min && v <= max)
            return v;
        box.Text = Int(fallback);
        ShowToast(L($"Нужно целое число от {min} до {max}, оставил {fallback}", $"A whole number from {min} to {max} is needed; kept {fallback}"), Tone.Error);
        return fallback;
    }

    void Startup_Click(object sender, RoutedEventArgs e)
    {
        _app.Config.AutoConnect = AutoConnectSwitch.IsChecked == true;
        _app.Config.ShowWindowAtLaunch = ShowWindowSwitch.IsChecked == true;
        _app.Save();
    }

    void Autostart_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Autostart.Set(AutostartSwitch.IsChecked == true);
        }
        catch (Exception ex)
        {
            AutostartSwitch.IsChecked = Autostart.IsEnabled;
            ShowToast(L("Не удалось изменить автозапуск: ", "Could not change launch with Windows: ") + ex.Message, Tone.Error);
        }
    }

    void Language_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _app.Config.Language = sender == LanguageEn ? Core.Language.En : Core.Language.Ru;
        _app.Save();
    }

    void Theme_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _app.Config.Theme = sender == ThemeDark ? ThemeMode.Dark : sender == ThemeLight ? ThemeMode.Light : ThemeMode.System;
        Theme.Apply(_app.Config.Theme);
        _app.Save();
    }

    void FollowScenes_Click(object sender, RoutedEventArgs e)
    {
        _app.Config.FollowScenes = FollowScenesSwitch.IsChecked == true;
        _app.Save();
        CreateSnapshotsSwitch.IsEnabled = _app.Config.FollowScenes;
        SetNotice(_app.Config.FollowScenes ? L("Сцены WING будут вызывать снапшоты SuperRack", "WING scenes will recall SuperRack snapshots") : L("Сцены WING больше не вызывают снапшоты", "WING scenes no longer recall snapshots"), Tone.Info);
    }

    void CreateSnapshots_Click(object sender, RoutedEventArgs e)
    {
        _app.Config.CreateMissingSnapshots = CreateSnapshotsSwitch.IsChecked == true;
        _app.Save();
    }

    void FollowShows_Click(object sender, RoutedEventArgs e)
    {
        bool on = FollowShowsSwitch.IsChecked == true;
        if (on && _app.ShowSync.FollowShowsPreview is { } preview
            && MessageBox.Show(this, preview, L("Загружать сессию по шоу?", "Load sessions by show?"), MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
        {
            FollowShowsSwitch.IsChecked = false;
            return;
        }
        MissingSessionPanel.IsEnabled = on;
        _app.ShowSync.SetFollowShows(on);
    }

    void MissingSession_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _app.Config.MissingSession = sender == MissingSaveCurrent ? MissingSession.SaveCurrent
            : sender == MissingLoadEmpty ? MissingSession.LoadEmpty
            : MissingSession.Keep;
        _app.Save();
    }

    void SyncRackNames_Click(object sender, RoutedEventArgs e)
    {
        bool on = SyncRackNamesSwitch.IsChecked == true;
        if (on && _app.ShowSync.RackRenames() is { Count: > 0 } preview
            && MessageBox.Show(this, L($"Будут переименованы Rack ({preview.Count}): {ShowSync.RenameSummary(preview)}.", $"Racks to be renamed ({preview.Count}): {ShowSync.RenameSummary(preview)}."),
                L("Называть Rack по каналам?", "Name racks after channels?"), MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
        {
            SyncRackNamesSwitch.IsChecked = false;
            return;
        }
        var renames = _app.ShowSync.SetSyncRackNames(on);
        if (renames.Count == 0) return;
        ShowToast(L($"Переименовано Rack: {renames.Count}", $"Racks renamed: {renames.Count}"), Tone.Success, L("Вернуть", "Undo"), () =>
        {
            _app.ShowSync.UndoRackNames(renames);
            SyncRackNamesSwitch.IsChecked = false;
        });
    }


    void EncoderRackLabel_Click(object sender, RoutedEventArgs e) => _app.Labels.SetEncoderRackLabel(EncoderRackLabelSwitch.IsChecked == true);
    void SnapshotButtonLabels_Click(object sender, RoutedEventArgs e) => _app.Labels.SetSnapshotButtonLabels(SnapshotButtonLabelsSwitch.IsChecked == true);

    void AccelSwitch_Click(object sender, RoutedEventArgs e)
    {
        _app.Config.EncoderAcceleration = AccelSwitch.IsChecked == true;
        _app.Save();
    }

    void ApplyProLinkName_Click(object sender, RoutedEventArgs e)
    {
        string name = ProLinkNameBox.Text.Trim();
        if (name.Length == 0)
        {
            ProLinkNameBox.Text = _app.Config.ProLinkName;
            ShowToast(L("Имя не может быть пустым", "The name cannot be empty"), Tone.Error);
            return;
        }
        _app.Config.ProLinkName = name;
        _app.Save();
        _app.RestartProLink();
        ShowToast(L($"ProLink перезапущен под именем «{name}»", $"ProLink restarted as “{name}”"), Tone.Success);
        RefreshPatch();
    }

    // ---------------------------------------------------------------- WING connection

    void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (_app.WingRunning)
        {
            _app.DisconnectWing();
        }
        else
        {
            CommitFields();
            _app.ConnectWing();
        }
        SetWingStatus(_app.WingRunning ? L("подключение…", "connecting…") : L("не подключён", "not connected"));
    }

    async void Find_Click(object sender, RoutedEventArgs e)
    {
        FindButton.IsEnabled = false;
        FindButton.Content = L("Поиск…", "Searching…");
        try
        {
            var found = await _app.DiscoverWingAsync();
            FoundPanel.Children.Clear();
            foreach (var w in found)
            {
                var chip = new Button
                {
                    Content = $"{w.Ip} — {w.Name}",
                    Style = (Style)FindResource("Chip"),
                    Margin = new Thickness(0, 10, 8, 0),
                    ToolTip = $"{w.Model}, FW {w.Firmware}",
                };
                chip.Click += (_, _) => UseWing(w);
                FoundPanel.Children.Add(chip);
            }
            if (found.Count == 0)
                ShowToast(L("WING в сети не найден", "No WING found on the network"), Tone.Warning);
            else if (found.Count == 1)
                UseWing(found[0]);
            else
                ShowToast(L($"Найдено пультов: {found.Count}", $"Consoles found: {found.Count}"), Tone.Success);
        }
        catch (Exception ex)
        {
            ShowToast(L("Ошибка поиска: ", "Search error: ") + ex.Message, Tone.Error);
        }
        finally
        {
            FindButton.IsEnabled = true;
            FindButton.Content = L("Найти в сети", "Find on network");
        }
    }

    // ---------------------------------------------------------------- learning

    void LearnSelect_Click(object sender, RoutedEventArgs e) => ToggleLearning(LearnTarget.Select);
    void LearnPrev_Click(object sender, RoutedEventArgs e) => ToggleLearning(LearnTarget.PrevPlugin);
    void LearnNext_Click(object sender, RoutedEventArgs e) => ToggleLearning(LearnTarget.NextPlugin);
    void LearnEncoder_Click(object sender, RoutedEventArgs e) => ToggleLearning(LearnTarget.Encoder);
    void LearnPrevSnapshot_Click(object sender, RoutedEventArgs e) => ToggleLearning(LearnTarget.PrevSnapshot);
    void LearnNextSnapshot_Click(object sender, RoutedEventArgs e) => ToggleLearning(LearnTarget.NextSnapshot);
    void LearnStoreSnapshot_Click(object sender, RoutedEventArgs e) => ToggleLearning(LearnTarget.StoreSnapshot);
    void LearnSaveSession_Click(object sender, RoutedEventArgs e) => ToggleLearning(LearnTarget.SaveSession);
    void LearnTapTempo_Click(object sender, RoutedEventArgs e) => ToggleLearning(LearnTarget.TapTempo);
    void LearnTempoEncoder_Click(object sender, RoutedEventArgs e) => ToggleLearning(LearnTarget.TempoEncoder);
    void TempoDown_Click(object sender, RoutedEventArgs e) => _app.TempoControl.TurnTempo(-1);
    void TempoUp_Click(object sender, RoutedEventArgs e) => _app.TempoControl.TurnTempo(1);

    /// <summary>The session, snapshot and REAPER buttons sit in a second column when both columns fit.</summary>
    /// <summary>From here on the Console tab has two columns: each still has room for "Waiting for the console… (cancel)".</summary>
    const double ConsoleTwoColumns = 1040;

    void ConsoleScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool wide = e.NewSize.Width >= ConsoleTwoColumns;
        ConsolePage.MaxWidth = wide ? 1240 : 820;
        ConsoleGap.Width = new GridLength(wide ? 48 : 0);
        ConsoleSecond.Width = wide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Grid.SetRow(ConsoleRight, wide ? 0 : 1);
        Grid.SetColumn(ConsoleRight, wide ? 2 : 0);
        ConsoleRightHeading.Margin = new Thickness(0, wide ? 0 : 32, 0, 8);
    }

    void CancelLearning_Click(object sender, RoutedEventArgs e) => _app.CancelLearning();

    void Status_Click(object sender, MouseButtonEventArgs e) => Tabs.SelectedItem = ConnectionTab;

    void ToggleLearning(LearnTarget target)
    {
        if (_app.Learning == target)
        {
            _app.CancelLearning();
            return;
        }
        if (!_app.WingOnline)
        {
            ShowToast(L("WING не на связи", "WING is offline"), Tone.Warning);
            return;
        }
        CommitFields();
        _app.SetLearning(target);
    }

    void OnLearningChanged(LearnTarget target)
    {
        var buttons = new (Button Button, LearnTarget Target)[]
        {
            (LearnSelectButton, LearnTarget.Select),
            (LearnPrevButton, LearnTarget.PrevPlugin),
            (LearnNextButton, LearnTarget.NextPlugin),
            (LearnEncoderButton, LearnTarget.Encoder),
            (LearnPrevSnapshotButton, LearnTarget.PrevSnapshot),
            (LearnNextSnapshotButton, LearnTarget.NextSnapshot),
            (LearnStoreSnapshotButton, LearnTarget.StoreSnapshot),
            (LearnSaveSessionButton, LearnTarget.SaveSession),
            (LearnTapTempoButton, LearnTarget.TapTempo),
            (LearnTempoEncoderButton, LearnTarget.TempoEncoder),
        };
        foreach (var (button, t) in buttons.Concat(_codeLearnButtons.Select(kv => (kv.Value, kv.Key))))
        {
            bool waiting = t == target;
            button.Content = waiting ? L("Жду… (отмена)", "Waiting… (cancel)") : L("Обучить", "Learn");
            button.Style = (Style)(waiting ? FindResource("Waiting") : FindResource(typeof(Button)));
        }
        // The waiting button is long: without the tempo the row keeps its name.
        TempoText.Visibility = target == LearnTarget.TapTempo ? Visibility.Collapsed : Visibility.Visible;
        LearnBanner.Visibility = target == LearnTarget.None ? Visibility.Collapsed : Visibility.Visible;
        LearnBannerText.Text = L("Обучение: ", "Learning: ") + AppController.LearnTitle(target);
        if (target == LearnTarget.None) LoadSettings();
    }

    // ---------------------------------------------------------------- console button tests

    void PrevTest_Click(object sender, RoutedEventArgs e) => _app.NavigatePlugin(next: false);
    void NextTest_Click(object sender, RoutedEventArgs e) => _app.NavigatePlugin(next: true);
    void PrevSnapshotTest_Click(object sender, RoutedEventArgs e) => _app.StepSnapshot(-1);
    void NextSnapshotTest_Click(object sender, RoutedEventArgs e) => _app.StepSnapshot(1);
    void StoreSnapshotTest_Click(object sender, RoutedEventArgs e) => _app.StoreSnapshot();
    void SaveSessionTest_Click(object sender, RoutedEventArgs e) => _app.ShowSync.SaveSession();
    void TapTest_Click(object sender, RoutedEventArgs e) => _app.TempoControl.Tap();

    // ---------------------------------------------------------------- monitor

    // Newest first, so fresh messages are visible without scrolling.
    void FlushLog()
    {
        int dropped = Interlocked.Exchange(ref _droppedLog, 0);
        if (_pendingLog.IsEmpty && dropped == 0) return;
        var fresh = new List<LogEntry>();
        while (_pendingLog.TryDequeue(out var entry)) fresh.Add(entry);
        if (PauseSwitch.IsChecked == true)
            _skipped += fresh.Count + dropped;
        else
            _log.AddBatch(fresh);
        SkippedText.Text = _skipped > 0 ? L($"пропущено: {_skipped}", $"skipped: {_skipped}") : "";
    }

    bool PassesFilter(LogEntry e) =>
        _filter.Length == 0 || e.Address.Contains(_filter, StringComparison.OrdinalIgnoreCase) != _filterExcludes;

    void Filter_TextChanged(object sender, TextChangedEventArgs e)
    {
        string f = FilterBox.Text.Trim();
        _filterExcludes = f.StartsWith('!');
        _filter = _filterExcludes ? f[1..] : f;
        _logView.Refresh();
    }

    void Pause_Click(object sender, RoutedEventArgs e)
    {
        if (PauseSwitch.IsChecked == true) return;
        _skipped = 0;
        SkippedText.Text = "";
    }

    void ClearLog_Click(object sender, RoutedEventArgs e)
    {
        _log.Clear();
        _skipped = 0;
        SkippedText.Text = "";
    }

    /// <summary>The selected rows, in the order shown, one per line.</summary>
    string Copied(Func<LogEntry, string> text) => string.Join(Environment.NewLine,
        _logView.Cast<LogEntry>().Where(e => LogList.SelectedItems.Contains(e)).Select(text));

    void CopyToClipboard(string text)
    {
        if (text.Length == 0) return;
        try
        {
            Clipboard.SetText(text);
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // Another program holds the clipboard; the next copy will work.
        }
    }

    void CopyLog_Executed(object sender, ExecutedRoutedEventArgs e) => CopyToClipboard(Copied(LineText));
    void CopyLine_Click(object sender, RoutedEventArgs e) => CopyToClipboard(Copied(LineText));
    void CopyAddress_Click(object sender, RoutedEventArgs e) => CopyToClipboard(Copied(entry => entry.Address));

    static string LineText(LogEntry e) => $"{e.TimeText}  {e.Source}  {e.Address}  {e.Value}";

    void LogToFile_Click(object sender, RoutedEventArgs e)
    {
        _app.LogToFile = LogToFileSwitch.IsChecked == true;
        VerboseLogSwitch.IsEnabled = _app.LogToFile;
        SetNotice(_app.LogToFile ? L("Журнал пишется в файл", "Logging to file") : L("Запись журнала в файл выключена", "Logging to file is off"), Tone.Info);
    }

    void VerboseLog_Click(object sender, RoutedEventArgs e)
    {
        _app.VerboseLog = VerboseLogSwitch.IsChecked == true;
        SetNotice(_app.VerboseLog ? L("В файл пишутся все сообщения", "All messages go to the file") : L("В файл пишется только нужное", "Only what matters goes to the file"), Tone.Info);
    }

    void OpenLogFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(FileLog.Folder);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(FileLog.Folder) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowToast(L("Не удалось открыть папку журналов: ", "Could not open the log folder: ") + ex.Message, Tone.Error);
        }
    }

    // ---------------------------------------------------------------- computer hotkeys

    /// <summary>The action whose combination is being recorded; null when none is.</summary>
    HotkeyAction? _recordingHotkey;

    void ShowHotkeys()
    {
        HotkeyRows.Children.Clear();
        foreach (var action in Enum.GetValues<HotkeyAction>())
        {
            var key = _app.Config.Hotkeys.GetValueOrDefault(action.ToString());
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(buttons, Dock.Right);
            var state = new TextBlock { Text = key?.Text ?? L("Не назначено", "Not assigned"), Width = 140, VerticalAlignment = VerticalAlignment.Center };
            if (key == null) state.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            buttons.Children.Add(state);
            bool recording = _recordingHotkey == action;
            var assign = new Button { Content = recording ? L("Нажмите сочетание… (отмена)", "Press the keys… (cancel)") : L("Назначить", "Assign") };
            if (recording) assign.Style = (Style)FindResource("Primary");
            assign.Click += (_, _) =>
            {
                if (_recordingHotkey == action) StopRecordingHotkey();
                else StartRecordingHotkey(action);
            };
            buttons.Children.Add(assign);
            if (key != null)
            {
                var reset = new Button { Style = (Style)FindResource("IconDanger"), Content = new Icon { Kind = IconKind.Cross }, ToolTip = L("Сбросить", "Reset") };
                reset.Click += (_, _) =>
                {
                    _app.SetHotkey(action, null);
                    ShowHotkeys();
                };
                buttons.Children.Add(reset);
            }
            var dock = new DockPanel();
            dock.Children.Add(buttons);
            dock.Children.Add(new TextBlock { Text = Hotkey.Title(action), Style = (Style)FindResource("RowLabel") });
            var row = new Border { Style = (Style)FindResource("CardRow"), Child = dock };
            if (HotkeyRows.Children.Count == 0) row.BorderThickness = new Thickness(0);
            HotkeyRows.Children.Add(row);
        }
    }

    void StartRecordingHotkey(HotkeyAction action)
    {
        // Registered hotkeys are off meanwhile, so pressing one records it instead of acting.
        if (_recordingHotkey == null) _app.SuspendHotkeys();
        _recordingHotkey = action;
        ShowHotkeys();
    }

    void StopRecordingHotkey()
    {
        if (_recordingHotkey == null) return;
        _recordingHotkey = null;
        _app.ResumeHotkeys();
        ShowHotkeys();
    }

    void Hotkey_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_recordingHotkey is not HotkeyAction action) return;
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
            return;
        var mods = Keyboard.Modifiers;
        if (key == Key.Escape && mods == ModifierKeys.None)
        {
            StopRecordingHotkey();
            return;
        }
        var hotkey = Hotkey.Make(KeyInterop.VirtualKeyFromKey(key), KeyName(key), mods.HasFlag(ModifierKeys.Control),
            mods.HasFlag(ModifierKeys.Alt), mods.HasFlag(ModifierKeys.Shift), mods.HasFlag(ModifierKeys.Windows));
        if (hotkey == null)
        {
            SetNotice(L("Нужен Ctrl, Alt или Win — или клавиша F1–F24", "Needs Ctrl, Alt or Win — or a key F1–F24"), Tone.Warning);
            return;
        }
        // SetHotkey registers all hotkeys again, this one included.
        _recordingHotkey = null;
        _app.SetHotkey(action, hotkey);
        ShowHotkeys();
    }

    static string KeyName(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => ((int)(key - Key.D0)).ToString(CultureInfo.InvariantCulture),
        >= Key.NumPad0 and <= Key.NumPad9 => "Num " + ((int)(key - Key.NumPad0)).ToString(CultureInfo.InvariantCulture),
        Key.Left => "←",
        Key.Right => "→",
        Key.Up => "↑",
        Key.Down => "↓",
        Key.PageUp => "PgUp",
        Key.PageDown => "PgDn",
        Key.Enter => "Enter",
        _ => key.ToString(),
    };

    void CreateReport_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string zip = _app.CreateReport();
            System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{zip}\"");
            SetNotice(L("Отчёт на рабочем столе: ", "Report on the desktop: ") + System.IO.Path.GetFileName(zip), Tone.Success);
        }
        catch (Exception ex)
        {
            ShowToast(L("Не удалось собрать отчёт: ", "Could not create the report: ") + ex.Message, Tone.Error);
        }
    }
}
