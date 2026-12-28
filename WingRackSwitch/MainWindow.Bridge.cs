using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using WingRackSwitch.Bridge;
using WingRackSwitch.Core;
using WingRackSwitch.ProLink;
using WingRackSwitch.Soundcheck;
using WingRackSwitch.UI;
using static WingRackSwitch.Core.Lang;

namespace WingRackSwitch;

/// <summary>The REAPER ⇄ SuperRack tab: Waves plugins and their settings between a REAPER project and a SuperRack session, as files.</summary>
public partial class MainWindow
{
    BridgeModel _bridge = null!;
    readonly DispatcherTimer _bridgeTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    bool _bridgeRemembered;
    readonly HashSet<string> _presetSelection = new();
    string _presetIds = "";

    // Pair list columns, shared by its header and rows.
    const double CheckColumn = 28, ArrowColumn = 28;

    void InitBridge()
    {
        _bridge = new BridgeModel();
        // SuperRack and its session are looked at only while the tab is open; a transfer checks again before writing.
        _bridgeTimer.Tick += (_, _) =>
        {
            if (_bridge.UpdateSuperRackRunning()) RefreshBridge();
        };
        Tabs.SelectionChanged += (_, e) =>
        {
            if (e.OriginalSource != Tabs) return;
            if (Tabs.SelectedItem == BridgeTab)
            {
                OpenRememberedBridgeFiles();
                _bridge.UpdateSuperRackRunning();
                RefreshBridge();
                _bridgeTimer.Start();
            }
            else
                _bridgeTimer.Stop();
        };
    }

    static bool Expected(Exception e) =>
        e is IOException or UnauthorizedAccessException or BridgeException or ArgumentException or NotSupportedException
            or Microsoft.Data.Sqlite.SqliteException;

    /// <summary>The files open last time, if they are still there.</summary>
    void OpenRememberedBridgeFiles()
    {
        if (_bridgeRemembered) return;
        _bridgeRemembered = true;
        var c = _app.Config;
        if (!_bridge.HasProject && c.BridgeProject.Length > 0 && File.Exists(c.BridgeProject)) Try(c.BridgeProject, () => _bridge.OpenProject(c.BridgeProject));
        if (!_bridge.HasSession && c.BridgeSession.Length > 0 && File.Exists(c.BridgeSession)) Try(c.BridgeSession, () => _bridge.OpenSession(c.BridgeSession));

        void Try(string path, Action open)
        {
            try
            {
                open();
            }
            catch (Exception ex) when (Expected(ex))
            {
                OpenFailed(path, ex);
            }
        }
    }

    void OpenFailed(string path, Exception ex)
    {
        string name = Quoted(Path.GetFileName(path));
        SetNotice(L($"Не удалось открыть {name}: ", $"Could not open {name}: ") + ex.Message, Tone.Error);
    }

    void BridgeFailed(Exception ex) => SetNotice(ex.Message, Tone.Error);

    // ---------------------------------------------------------------- view

    bool PluginsPage => BridgePagePlugins.IsChecked == true;

    void RefreshBridge()
    {
        bool running = _bridge.SuperRackRunning;
        BridgeRunningPanel.Visibility = Shown(running);
        BridgeScroll.Visibility = Shown(!running);
        if (running) return;
        BridgePluginsPage.Visibility = Shown(PluginsPage);
        BridgePresetsPage.Visibility = Shown(!PluginsPage);
        ShowFileCards();
        if (PluginsPage) ShowPairs();
        else ShowPresets();
    }

    void BridgePage_Checked(object sender, RoutedEventArgs e)
    {
        if (_bridge != null) RefreshBridge();
    }

    // ---------------------------------------------------------------- files

    enum BridgeSide { Reaper, SuperRack }

    BridgeSide From => _bridge.Direction == BridgeDirection.ToSuperRack ? BridgeSide.Reaper : BridgeSide.SuperRack;
    BridgeSide To => From == BridgeSide.Reaper ? BridgeSide.SuperRack : BridgeSide.Reaper;

    static string SideTitle(BridgeSide s) => s == BridgeSide.Reaper ? "REAPER" : "SuperRack";

    /// <summary>What one row of this side is.</summary>
    static string SideItem(BridgeSide s) => s == BridgeSide.Reaper ? L("Дорожка REAPER", "REAPER track") : L("Rack SuperRack", "SuperRack rack");

    /// <summary>
    /// The two files side by side. On the plugin page they read as source → destination, with a
    /// button that swaps them; on the preset page they are just the two open files.
    /// </summary>
    void ShowFileCards()
    {
        bool directed = PluginsPage;
        var left = directed ? From : BridgeSide.Reaper;
        FillFileCard(BridgeLeftCard, left, directed ? L("Откуда", "From") : null, false);
        FillFileCard(BridgeRightCard, left == BridgeSide.Reaper ? BridgeSide.SuperRack : BridgeSide.Reaper, directed ? L("Куда", "To") : null, directed);
        BridgeSwapButton.Visibility = directed ? Visibility.Visible : Visibility.Hidden;
    }

    void FillFileCard(Border card, BridgeSide side, string? role, bool target)
    {
        string? path = side == BridgeSide.Reaper ? _bridge.ProjectPath : _bridge.SessionPath;
        var panel = new StackPanel();
        var head = new StackPanel { Orientation = Orientation.Horizontal };
        head.Children.Add(new TextBlock { Text = SideTitle(side), FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        if (role != null)
        {
            var r = new TextBlock { Text = role.ToUpperInvariant(), FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            r.SetResourceReference(TextBlock.ForegroundProperty, target ? "Accent" : "Muted");
            head.Children.Add(r);
        }
        panel.Children.Add(head);
        var file = new TextBlock
        {
            Text = path != null ? Path.GetFileName(path) : side == BridgeSide.Reaper ? L("Проект не открыт", "No project open") : L("Сессия не открыта", "No session open"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 6, 0, 0),
            ToolTip = path,
        };
        file.SetResourceReference(TextBlock.ForegroundProperty, path == null ? "Muted" : "Text");
        panel.Children.Add(file);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        var open = new Button { Content = L("Открыть…", "Open…") };
        open.Click += (_, _) =>
        {
            if (side == BridgeSide.Reaper) ChooseProject();
            else ChooseSession();
        };
        buttons.Children.Add(open);
        if (path != null)
        {
            var close = new Button { Content = L("Закрыть", "Close"), Margin = new Thickness(8, 0, 0, 0) };
            close.Click += (_, _) =>
            {
                if (side == BridgeSide.Reaper) _bridge.CloseProject();
                else _bridge.CloseSession();
                RefreshBridge();
            };
            buttons.Children.Add(close);
        }
        panel.Children.Add(buttons);
        card.Child = panel;
        card.SetResourceReference(Border.BorderBrushProperty, target ? "Accent" : "Line");
        card.BorderThickness = new Thickness(target ? 1.5 : 1);
    }

    void BridgeSwap_Click(object sender, RoutedEventArgs e)
    {
        _bridge.SwapDirection();
        RefreshBridge();
    }

    void Bridge_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    void Bridge_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        foreach (string f in files) OpenBridgeFile(f);
    }

    void OpenBridgeFile(string path)
    {
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".rpp":
                OpenProject(path);
                break;
            case ".sprk":
                OpenSession(path);
                break;
            case ".rfxchain":
                PresetFrom(new BridgePresetSource.FxChain(path));
                break;
            default:
                SetNotice(L($"Не тот файл: {Path.GetFileName(path)}", $"Wrong file: {Path.GetFileName(path)}"), Tone.Warning);
                break;
        }
    }

    /// <summary>The session folder SuperRack itself names: over ProLink, or from its last session.</summary>
    string? KnownSessionFolder()
    {
        var s = _app.SuperRackSystem;
        if (s.IsLocal && s.SessionDirectory is { Length: > 0 } dir) return dir;
        if (SuperRackPrefs.LastSession() is { } last && last.Path.Length > 0) return Path.GetDirectoryName(last.Path);
        return null;
    }

    void ChooseProject()
    {
        string? dir = InitialFolder(_bridge.ProjectPath ?? _app.Config.BridgeProject);
        var dialog = new OpenFileDialog
        {
            Title = L("Проект REAPER", "REAPER project"),
            Filter = L("Проект REAPER (*.rpp)|*.rpp", "REAPER project (*.rpp)|*.rpp"),
            InitialDirectory = dir ?? "",
        };
        if (dialog.ShowDialog(this) == true) OpenProject(dialog.FileName);
    }

    void ChooseSession()
    {
        string dir = InitialFolder(_bridge.SessionPath ?? "") ?? BridgeModel.SessionsFolder(KnownSessionFolder());
        var dialog = new OpenFileDialog
        {
            Title = L("Сессия SuperRack", "SuperRack session"),
            Filter = L("Сессия SuperRack (*.sprk)|*.sprk", "SuperRack session (*.sprk)|*.sprk"),
            InitialDirectory = Directory.Exists(dir) ? dir : "",
        };
        if (dialog.ShowDialog(this) == true) OpenSession(dialog.FileName);
    }

    void OpenProject(string path)
    {
        try
        {
            _bridge.OpenProject(path);
            _app.Config.BridgeProject = path;
            _app.Save();
            SetNotice(L($"Открыт проект {Quoted(Path.GetFileName(path))}", $"Opened project {Quoted(Path.GetFileName(path))}"), Tone.Success);
        }
        catch (Exception ex) when (Expected(ex))
        {
            OpenFailed(path, ex);
        }
        RefreshBridge();
    }

    void OpenSession(string path)
    {
        try
        {
            _bridge.OpenSession(path);
            _app.Config.BridgeSession = path;
            _app.Save();
            SetNotice(L($"Открыта сессия {Quoted(Path.GetFileName(path))}", $"Opened session {Quoted(Path.GetFileName(path))}"), Tone.Success);
        }
        catch (Exception ex) when (Expected(ex))
        {
            OpenFailed(path, ex);
        }
        RefreshBridge();
    }

    // ---------------------------------------------------------------- pairs

    void ShowPairs()
    {
        var rows = _bridge.Rows;
        var dir = _bridge.Direction;
        PairRows.Children.Clear();

        var all = new CheckBox
        {
            Style = (Style)FindResource("Check"),
            IsChecked = rows.Count > 0 && rows.All(r => r.Included),
            IsEnabled = rows.Count > 0,
        };
        all.Click += (_, _) =>
        {
            _bridge.SetAll(all.IsChecked == true);
            RefreshBridge();
        };
        var header = PairGrid(all, Caption(SideItem(From)), null, Caption(SideItem(To)), Caption(L("Что будет", "What happens")));
        PairRows.Children.Add(Row(header, first: true));

        if (rows.Count == 0)
        {
            string empty = dir == BridgeDirection.ToSuperRack
                ? _bridge.HasProject ? L("В проекте нет дорожек с Waves VST3", "No tracks with Waves VST3 in the project") : L("Проект REAPER не открыт", "No REAPER project open")
                : _bridge.HasSession ? L("В сессии нет Rack с плагинами", "No racks with plugins in the session") : L("Сессия SuperRack не открыта", "No SuperRack session open");
            PairRows.Children.Add(TextRow(empty, "Muted"));
        }
        foreach (var row in rows) PairRows.Children.Add(Row(PairRow(row), first: false));

        BridgeRemapButton.IsEnabled = rows.Count > 0;
        BridgeOrderButton.IsEnabled = _bridge.CanPairInOrder;
        BridgeReloadButton.IsEnabled = _bridge.HasProject || _bridge.HasSession;
        BridgeTransferButton.Content = L($"Перенести {_bridge.TransferCount} → {SideTitle(To)}", $"Transfer {_bridge.TransferCount} → {SideTitle(To)}");
        BridgeTransferButton.IsEnabled = _bridge.CanTransfer;
    }

    static Border Row(UIElement child, bool first)
    {
        var row = new Border { Style = (Style)Application.Current.FindResource("CardRow"), Child = child };
        if (first) row.BorderThickness = new Thickness(0);
        return row;
    }

    static TextBlock Caption(string text)
    {
        var t = new TextBlock { Text = text, FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        t.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        return t;
    }

    static TextBlock Small(string text, string brush)
    {
        var t = new TextBlock { Text = text, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = text.Length > 0 ? text : null };
        t.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return t;
    }

    /// <summary>check | source | arrow | target | what happens.</summary>
    static Grid PairGrid(UIElement check, UIElement source, UIElement? arrow, UIElement target, UIElement status)
    {
        var g = new Grid();
        var side = new GridLength(1, GridUnitType.Star);
        foreach (var w in new[] { new GridLength(CheckColumn), side, new GridLength(ArrowColumn), side, side })
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = w });
        var cells = new[] { check, source, arrow, target, status };
        for (int i = 0; i < cells.Length; i++)
        {
            if (cells[i] is not { } c) continue;
            if (c is FrameworkElement fe && i > 0) fe.Margin = new Thickness(i == 2 ? 0 : 8, 0, 0, 0);
            Grid.SetColumn(c, i);
            g.Children.Add(c);
        }
        return g;
    }

    UIElement PairRow(BridgeRow row)
    {
        var check = new CheckBox { Style = (Style)FindResource("Check"), IsChecked = row.Included };
        check.Click += (_, _) =>
        {
            _bridge.Toggle(row.Id);
            RefreshBridge();
        };

        var source = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        source.Children.Add(new TextBlock { Text = row.Source, TextTrimming = TextTrimming.CharacterEllipsis });
        source.Children.Add(Small(row.Plugins, "Muted"));

        var arrow = new TextBlock { Text = "→", HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        arrow.SetResourceReference(TextBlock.ForegroundProperty, "Muted");

        var target = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var pick = new Button
        {
            Content = new MenuLabel { Text = row.Target, Kind = IconKind.Right },
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        target.Children.Add(pick);
        if (row.TargetPlugins.Length > 0)
        {
            var tp = Small(row.TargetPlugins, "Muted");
            tp.Margin = new Thickness(0, 2, 0, 0);
            target.Children.Add(tp);
        }

        var status = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        status.Children.Add(StatusChip(row.Status, row.Warning && !row.Active ? "Amber" : row.Rebuild ? "Accent" : "Muted"));
        if (row.Note.Length > 0)
        {
            var note = new TextBlock
            {
                Text = row.Note, FontSize = 12, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis,
                MaxHeight = 34, Margin = new Thickness(0, 3, 0, 0), ToolTip = row.Note,
            };
            note.SetResourceReference(TextBlock.ForegroundProperty, row.Warning ? "Amber" : "Muted");
            status.Children.Add(note);
        }

        var grid = PairGrid(check, source, arrow, target, status);
        grid.Opacity = row.Included ? 1 : 0.5;
        pick.Click += (_, _) => ShowTargetPicker(pick, grid, row);
        return grid;
    }

    /// <summary>A word or two on a tinted pill: what happens to the row.</summary>
    static UIElement StatusChip(string text, string brush)
    {
        var tint = new Border { CornerRadius = new CornerRadius(9), Opacity = 0.14 };
        tint.SetResourceReference(Border.BackgroundProperty, brush);
        var label = new TextBlock { Text = text, FontSize = 12, FontWeight = FontWeights.Medium, Margin = new Thickness(8, 2, 8, 3) };
        label.SetResourceReference(TextBlock.ForegroundProperty, brush);
        var chip = new Grid { HorizontalAlignment = HorizontalAlignment.Left };
        chip.Children.Add(tint);
        chip.Children.Add(label);
        return chip;
    }

    /// <summary>A menu item: the title and, dimmer, what is there now.</summary>
    static MenuItem Choice(string title, string detail, bool selected, Action click)
    {
        var header = new StackPanel { Orientation = Orientation.Horizontal };
        header.Children.Add(new TextBlock { Text = title });
        if (detail.Length > 0)
        {
            var d = new TextBlock { Text = detail, Margin = new Thickness(16, 0, 0, 0), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            d.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            header.Children.Add(d);
        }
        var item = new MenuItem { Header = header, IsChecked = selected };
        item.Click += (_, _) => click();
        return item;
    }

    static ContextMenu MenuUnder(UIElement target) => new() { PlacementTarget = target, Placement = PlacementMode.Bottom };

    /// <summary>
    /// The racks (or tracks) a row can go to, as tiles up to eight to a row, to the right of its target.
    /// A click pairs and closes; a tile taken by another row swaps with it.
    /// </summary>
    void ShowTargetPicker(Button pick, Grid line, BridgeRow row)
    {
        const double tileWidth = 84, tileHeight = 46;
        var targets = _bridge.Targets(row.Id);
        var popup = new Popup { PlacementTarget = pick, Placement = PlacementMode.Right, HorizontalOffset = 8, StaysOpen = false, AllowsTransparency = true };
        void Pick(string id)
        {
            popup.IsOpen = false;
            _bridge.SetTarget(row.Id, id);
            RefreshBridge();
        }

        var none = new Button { Content = _bridge.Direction == BridgeDirection.ToSuperRack ? L("Без пары", "No pair") : L("Новая дорожка", "New track"), IsEnabled = targets.Any(t => t.Selected) };
        none.Click += (_, _) => Pick("");
        DockPanel.SetDock(none, Dock.Right);
        var title = Cell($"{row.Source} → {SideItem(To)}", "Text", 15, true);
        var head = new DockPanel { Margin = new Thickness(3, 0, 3, 10) };
        head.Children.Add(none);
        head.Children.Add(title);

        var screen = SystemParameters.WorkArea;
        int across = Math.Clamp((int)((screen.Width - 60) / (tileWidth + 6)), 4, 8);
        var tiles = new UniformGrid { Columns = across, Width = across * (tileWidth + 6), HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var t in targets)
        {
            string text = t.Selected ? "OnAccent" : t.Owner != null || t.Filled ? "Text" : "Muted";
            var top = new DockPanel();
            if (t.Stereo)
            {
                var st = Cell("st", text, 11);
                DockPanel.SetDock(st, Dock.Right);
                top.Children.Add(st);
            }
            top.Children.Add(Cell(t.Number, text, 12, true));
            var face = new StackPanel { Width = tileWidth - 14, VerticalAlignment = VerticalAlignment.Center };
            face.Children.Add(top);
            face.Children.Add(Cell(t.Owner != null ? "← " + t.Owner : t.Title, text, 12));
            var tile = new Button
            {
                Content = face, Width = tileWidth, Height = tileHeight, Padding = new Thickness(0), Margin = new Thickness(3),
                ToolTip = t.Title + "\n" + t.Detail + (t.Owner == null ? "" : "\n← " + t.Owner),
            };
            tile.SetResourceReference(BackgroundProperty, t.Selected ? "AccentSolid" : t.Owner != null ? "AccentTint" : t.Filled ? "BtnBorder" : "Panel2");
            tile.SetResourceReference(BorderBrushProperty, t.Selected || t.Owner != null ? "Accent" : "Line");
            string id = t.Id;
            tile.Click += (_, _) => Pick(id);
            tiles.Children.Add(tile);
        }

        var panel = new StackPanel();
        panel.Children.Add(head);
        panel.Children.Add(new ScrollViewer { Content = tiles, MaxHeight = Math.Min(480, screen.Height - 120), VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var card = new Border { CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), Padding = new Thickness(12), Child = panel };
        card.SetResourceReference(Border.BackgroundProperty, "Popover");
        card.SetResourceReference(Border.BorderBrushProperty, "BtnBorder");
        popup.Child = card;
        // The row being paired stays marked while the tiles are open.
        line.SetResourceReference(Panel.BackgroundProperty, "AccentTint");
        popup.Closed += (_, _) => line.ClearValue(Panel.BackgroundProperty);
        popup.IsOpen = true;
    }

    void BridgeRemap_Click(object sender, RoutedEventArgs e)
    {
        _bridge.Remap();
        RefreshBridge();
    }

    void BridgeOrder_Click(object sender, RoutedEventArgs e)
    {
        _bridge.PairInOrder();
        RefreshBridge();
    }

    void BridgeReload_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _bridge.Reload();
            SetNotice(L("Файлы перечитаны", "Files reread"), Tone.Success);
        }
        catch (Exception ex) when (Expected(ex))
        {
            SetNotice(L("Не удалось перечитать: ", "Could not reread: ") + ex.Message, Tone.Error);
        }
        RefreshBridge();
    }

    /// <summary>A finished write: the result with Undo, then the tab drawn again (Undo rereads the files too).</summary>
    void ShowBridgeResult(FileResult r)
    {
        var undo = r.Undo;
        ShowFileResult(undo == null ? r : r with
        {
            Undo = () =>
            {
                try
                {
                    undo();
                }
                finally
                {
                    RefreshBridge();
                }
            },
        });
    }

    void BridgeTransfer_Click(object sender, RoutedEventArgs e)
    {
        string? newProject = null;
        if (_bridge.Direction == BridgeDirection.ToReaper && !_bridge.HasProject)
        {
            string name = _bridge.SessionPath is { } s ? Path.GetFileNameWithoutExtension(s) : "SuperRack";
            var dialog = new SaveFileDialog
            {
                Title = L("Новый проект REAPER", "New REAPER project"),
                Filter = L("Проект REAPER (*.rpp)|*.rpp", "REAPER project (*.rpp)|*.rpp"),
                FileName = name + ".rpp",
                InitialDirectory = InitialFolder(_bridge.SessionPath ?? "") ?? "",
            };
            if (dialog.ShowDialog(this) != true) return;
            newProject = dialog.FileName;
        }
        try
        {
            ShowBridgeResult(_bridge.Transfer(newProject));
            if (newProject != null)
            {
                _app.Config.BridgeProject = newProject;
                _app.Save();
            }
        }
        catch (Exception ex) when (Expected(ex))
        {
            BridgeFailed(ex);
        }
        RefreshBridge();
    }

    // ---------------------------------------------------------------- presets

    static string GroupTitle(BridgePresetGroup g) => g switch
    {
        BridgePresetGroup.Folder => L("Папка пресетов Rack", "Rack preset folder"),
        BridgePresetGroup.Session => L("Пресеты Rack в сессии", "Rack presets in the session"),
        _ => L("Rack сессии", "Session racks"),
    };

    void ShowPresets()
    {
        _bridge.RefreshPresets();
        var presets = _bridge.Presets;
        // Ids are positions in the lists, so a reread starts the choice afresh.
        string ids = string.Join(",", presets.Select(p => p.Id)) + "#" + _bridge.Generation;
        if (ids != _presetIds)
        {
            _presetSelection.Clear();
            _presetIds = ids;
        }
        PresetRows.Children.Clear();
        if (presets.Count == 0) PresetRows.Children.Add(TextRow(L("Пресетов нет", "No presets"), "Muted"));
        foreach (var g in new[] { BridgePresetGroup.Folder, BridgePresetGroup.Session, BridgePresetGroup.Rack })
        {
            var items = presets.Where(p => p.Group == g).ToList();
            if (items.Count == 0) continue;
            PresetRows.Children.Add(Row(Caption(GroupTitle(g)), first: false));
            foreach (var p in items)
            {
                var check = new CheckBox { Style = (Style)FindResource("Check"), IsChecked = _presetSelection.Contains(p.Id) };
                check.Click += (_, _) =>
                {
                    if (check.IsChecked == true) _presetSelection.Add(p.Id);
                    else _presetSelection.Remove(p.Id);
                    UpdatePresetButtons();
                };
                var grid = new Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(CheckColumn) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(240) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var name = new TextBlock { Text = p.Name.Length == 0 ? L("Без имени", "Untitled") : p.Name, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
                var plugins = Small(p.Plugins, "Muted");
                plugins.FontSize = 13;
                plugins.VerticalAlignment = VerticalAlignment.Center;
                plugins.Margin = new Thickness(8, 0, 0, 0);
                Grid.SetColumn(name, 1);
                Grid.SetColumn(plugins, 2);
                grid.Children.Add(check);
                grid.Children.Add(name);
                grid.Children.Add(plugins);
                PresetRows.Children.Add(Row(grid, first: false));
            }
        }
        UpdatePresetButtons();
        BridgeFromTrackButton.IsEnabled = _bridge.HasProject;
    }

    List<string> ChosenPresets => _bridge.Presets.Where(p => _presetSelection.Contains(p.Id)).Select(p => p.Id).ToList();

    void UpdatePresetButtons()
    {
        var chosen = ChosenPresets;
        BridgeExportButton.IsEnabled = chosen.Count > 0;
        BridgeToTrackButton.IsEnabled = chosen.Count == 1 && _bridge.HasProject;
    }

    void BridgeExport_Click(object sender, RoutedEventArgs e)
    {
        var ids = ChosenPresets;
        var existing = _bridge.FxChainConflicts(ids);
        if (existing.Count > 0 && Ask(L("Перезаписать FX Chain?", "Overwrite FX Chains?"), string.Join("\n", existing), null,
                L("Перезаписать", "Overwrite"), L("Отмена", "Cancel")) is not (0, _))
            return;
        try
        {
            var (r, files) = _bridge.ExportFxChains(ids);
            ShowBridgeResult(r);
            if (files.Count > 0) System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{files[0]}\"");
        }
        catch (Exception ex) when (Expected(ex))
        {
            BridgeFailed(ex);
        }
    }

    void BridgeToTrack_Click(object sender, RoutedEventArgs e)
    {
        if (ChosenPresets.FirstOrDefault() is not { } id) return;
        var menu = MenuUnder(BridgeToTrackButton);
        menu.Items.Add(Choice(L("Новая дорожка", "New track"), "", false, () => PresetToTrack(id, null)));
        foreach (var t in _bridge.TrackChoices) menu.Items.Add(Choice(t.Title, t.Detail, false, () => PresetToTrack(id, t.Id)));
        menu.IsOpen = true;
    }

    void PresetToTrack(string presetId, string? trackId)
    {
        try
        {
            ShowBridgeResult(_bridge.PresetToTrack(presetId, trackId));
        }
        catch (Exception ex) when (Expected(ex))
        {
            BridgeFailed(ex);
        }
        RefreshBridge();
    }

    void BridgeFromTrack_Click(object sender, RoutedEventArgs e)
    {
        var menu = MenuUnder(BridgeFromTrackButton);
        foreach (var t in _bridge.TrackChoices.Where(t => t.Detail != L("без Waves", "no Waves")))
            menu.Items.Add(Choice(t.Title, t.Detail, false, () => PresetFrom(new BridgePresetSource.Track(t.Id))));
        if (menu.Items.Count == 0) menu.Items.Add(new MenuItem { Header = L("Нет дорожек с Waves VST3", "No tracks with Waves VST3"), IsEnabled = false });
        menu.IsOpen = true;
    }

    void BridgeFromFxChain_Click(object sender, RoutedEventArgs e)
    {
        string folder = _bridge.FxChainFolder;
        var dialog = new OpenFileDialog
        {
            Title = "FX Chain",
            Filter = "FX Chain (*.RfxChain)|*.RfxChain",
            InitialDirectory = Directory.Exists(folder) ? folder : "",
        };
        if (dialog.ShowDialog(this) == true) PresetFrom(new BridgePresetSource.FxChain(dialog.FileName));
    }

    /// <summary>Asks for the preset's name and where it goes, then saves it.</summary>
    void PresetFrom(BridgePresetSource source)
    {
        try
        {
            var (suggested, plugins) = _bridge.PresetPlugins(source);
            var buttons = new List<string> { L("В папку пресетов", "To the preset folder") };
            if (_bridge.SessionPath is { } session)
            {
                string file = Quoted(Path.GetFileName(session));
                buttons.Add(L($"В сессию {file}", $"Into session {file}"));
            }
            buttons.Add(L("Отмена", "Cancel"));
            if (Ask(L("Пресет Rack", "Rack preset"), plugins, suggested, buttons.ToArray()) is not (int choice, string name)
                || choice == buttons.Count - 1 || name.Length == 0)
                return;
            bool intoSession = choice == 1;
            if (!intoSession && _bridge.PresetFileExists(name)
                && Ask(L($"Пресет {Quoted(name)} уже есть", $"Preset {Quoted(name)} exists"), "", null, L("Перезаписать", "Overwrite"), L("Отмена", "Cancel")) is not (0, _))
                return;
            ShowBridgeResult(_bridge.SavePreset(source, name, intoSession));
        }
        catch (Exception ex) when (Expected(ex))
        {
            BridgeFailed(ex);
        }
        RefreshBridge();
    }

    static void Reveal(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            System.Diagnostics.Process.Start("explorer.exe", $"\"{folder}\"");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
        }
    }

    void BridgeFxChainFolder_Click(object sender, RoutedEventArgs e) => Reveal(_bridge.FxChainFolder);
    void BridgePresetFolder_Click(object sender, RoutedEventArgs e) => Reveal(_bridge.PresetFolder);

    // ---------------------------------------------------------------- dialog

    /// <summary>
    /// A small window with a button per choice, and a name field when <paramref name="value"/> is given.
    /// Returns the button pressed (0, 1, …) and the trimmed name; null when closed.
    /// </summary>
    (int Choice, string Name)? Ask(string title, string text, string? value, params string[] buttons)
    {
        var panel = new StackPanel { Margin = new Thickness(20, 16, 20, 16), MaxWidth = 460 };
        panel.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource("H2"), TextWrapping = TextWrapping.Wrap });
        if (text.Length > 0)
        {
            var t = new TextBlock { Text = text.Length > 4000 ? text[..4000] : text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
            t.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            panel.Children.Add(t);
        }
        TextBox? box = null;
        if (value != null)
        {
            box = new TextBox { Text = value, Margin = new Thickness(0, 14, 0, 0), MinWidth = 340 };
            panel.Children.Add(box);
        }
        int? chosen = null;
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        var window = new Window
        {
            Title = title,
            Owner = this,
            Content = panel,
            SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            FontFamily = FontFamily,
            FontSize = FontSize,
            UseLayoutRounding = true,
        };
        TextOptions.SetTextFormattingMode(window, TextFormattingMode.Display);
        window.SetResourceReference(BackgroundProperty, "Bg");
        window.SetResourceReference(ForegroundProperty, "Text");
        window.SourceInitialized += (_, _) => Theme.ApplyTitleBar(window);
        for (int i = 0; i < buttons.Length; i++)
        {
            int index = i;
            var b = new Button
            {
                Content = buttons[i],
                Margin = new Thickness(i == 0 ? 0 : 8, 0, 0, 0),
                IsDefault = i == 0,
                IsCancel = i == buttons.Length - 1,
            };
            if (i == 0) b.Style = (Style)FindResource("Primary");
            b.Click += (_, _) =>
            {
                chosen = index;
                window.Close();
            };
            row.Children.Add(b);
        }
        panel.Children.Add(row);
        window.Loaded += (_, _) =>
        {
            if (box == null) return;
            box.Focus();
            box.SelectAll();
        };
        window.ShowDialog();
        return chosen is int c ? (c, box?.Text.Trim() ?? "") : null;
    }
}
