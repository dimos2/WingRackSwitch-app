using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using WingRackSwitch.Config;
using WingRackSwitch.Core;
using WingRackSwitch.ProLink;
using WingRackSwitch.UI;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;
using static WingRackSwitch.Core.Lang;

namespace WingRackSwitch;

public partial class App : Application
{
    Mutex? _mutex;
    Forms.NotifyIcon? _tray;
    Forms.ToolStripMenuItem? _trayWing, _traySuperRack, _trayDetail;
    MainWindow? _window;
    AppController? _controller;
    bool _exiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _mutex = new Mutex(true, "WingRackSwitch.SingleInstance", out bool created);
        if (!created)
        {
            Lang.English = AppConfig.Load().Language == Language.En;
            MessageBox.Show(L("Утилита уже запущена — её значок в трее.", "The utility is already running — its icon is in the tray."), "WING → SuperRack");
            Shutdown();
            return;
        }

        var config = AppConfig.Load();
        Lang.English = config.Language == Language.En;
        Theme.Apply(config.Theme);
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        _controller = new AppController(config, new DispatcherSynchronizationContext(Dispatcher));
        _window = new MainWindow(_controller);
        // Closing the window must not stop the link during a show: it keeps running in the tray.
        _window.Closing += (_, args) =>
        {
            if (_exiting) return;
            args.Cancel = true;
            _window.Hide();
        };
        _window.StateChanged += (_, _) =>
        {
            if (_window.WindowState == WindowState.Minimized) _window.Hide();
        };
        CreateTray();
        _controller.WingStatusChanged += _ => UpdateTray();
        _controller.ProLinkStatusChanged += _ => UpdateTray();
        _controller.SuperRackStatusChanged += _ => UpdateTray();

        if (config.ShowWindowAtLaunch && !e.Args.Contains("--minimized"))
            _window.Show();
        _controller.Start();
    }

    // "Как в Windows" follows the system theme while running, not only at start.
    void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category != UserPreferenceCategory.General || _controller?.Config.Theme != ThemeMode.System) return;
        Dispatcher.BeginInvoke(() => Theme.Apply(ThemeMode.System));
    }

    void CreateTray()
    {
        var menu = new Forms.ContextMenuStrip();
        _trayWing = new Forms.ToolStripMenuItem { Enabled = false };
        _traySuperRack = new Forms.ToolStripMenuItem { Enabled = false };
        _trayDetail = new Forms.ToolStripMenuItem { Enabled = false, Visible = false };
        // Rebuilt on every opening, so the snapshot list is the current one.
        menu.Opening += (_, _) => FillTrayMenu(menu);
        FillTrayMenu(menu);
        _tray = new Forms.NotifyIcon
        {
            Text = "WING → SuperRack",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _tray.DoubleClick += (_, _) => ShowWindow();
        UpdateTray();
    }

    void FillTrayMenu(Forms.ContextMenuStrip menu)
    {
        menu.Items.Clear();
        menu.Items.Add(_trayWing!);
        menu.Items.Add(_traySuperRack!);
        menu.Items.Add(_trayDetail!);
        AddSnapshotItems(menu);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(L("Открыть", "Open"), null, (_, _) => ShowWindow());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(L("Выход", "Quit"), null, (_, _) => ExitApp());
    }

    /// <summary>
    /// Snapshot control from the tray: it goes over ProLink, so it works even when SuperRack locks
    /// its own snapshot buttons.
    /// </summary>
    void AddSnapshotItems(Forms.ContextMenuStrip menu)
    {
        var c = _controller;
        if (c == null || !c.SuperRackOnline) return;
        if (c.SnapshotSummary is { } summary)
            menu.Items.Add(new Forms.ToolStripMenuItem(L("Снапшот: ", "Snapshot: ") + summary) { Enabled = false });
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(L("Предыдущий снапшот", "Previous snapshot"), null, (_, _) => c.StepSnapshot(-1));
        menu.Items.Add(L("Следующий снапшот", "Next snapshot"), null, (_, _) => c.StepSnapshot(1));
        var status = c.SuperRackSystem;
        if (status.Snapshots is { Count: > 0 } list)
        {
            var recall = new Forms.ToolStripMenuItem(L("Вызвать снапшот", "Recall snapshot"));
            foreach (var s in list)
            {
                var item = new Forms.ToolStripMenuItem($"{s.Index + 1} «{s.Name}»") { Checked = s.Index == status.CurrentSnapshot };
                item.Click += (_, _) => c.RecallSnapshot(s.Index, L("из меню", "from the menu"));
                recall.DropDownItems.Add(item);
            }
            menu.Items.Add(recall);
        }
        menu.Items.Add(L("Сохранить в текущий снапшот", "Store to current snapshot"), null, (_, _) => c.StoreSnapshot());
    }

    /// <summary>
    /// The tray icon carries the link state in its dot, the menu the statuses, and the tooltip
    /// SuperRack's unsaved-session state (63 characters at most).
    /// </summary>
    void UpdateTray()
    {
        if (_tray == null || _controller == null) return;
        var c = _controller;
        var wing = c.WingRunning ? c.WingState : LinkState.Off;
        var superRack = c.SuperRackOnline ? LinkState.Online : c.ProLinkState;
        _trayWing!.Text = "WING: " + (c.WingRunning ? (c.WingOnline ? c.WingTitle : WingText(wing)) : L("не подключён", "not connected"));
        _traySuperRack!.Text = "SuperRack: " + c.SuperRackTitle;

        var s = c.SuperRackSystem;
        var detail = new List<string>();
        if (c.SuperRackOnline && s.SessionDirty == true) detail.Add(L("сессия не сохранена", "session not saved"));
        _trayDetail!.Text = string.Join(" · ", detail);
        _trayDetail.Visible = detail.Count > 0;
        string text = detail.Count > 0 ? "WING → SuperRack · " + string.Join(" · ", detail) : "WING → SuperRack";
        _tray.Text = text.Length > 63 ? text[..63] : text;

        var dot = wing == LinkState.Error || superRack == LinkState.Error ? Drawing.Color.FromArgb(0xF0, 0x60, 0x5A)
            : wing == LinkState.Online && superRack == LinkState.Online ? Drawing.Color.FromArgb(0x5C, 0xCB, 0x75)
            : Drawing.Color.FromArgb(0xE9, 0xA2, 0x3B);
        var old = _tray.Icon;
        _tray.Icon = TrayIcon(dot);
        old?.Dispose();
    }

    static string WingText(LinkState state) => state switch
    {
        LinkState.Online => L("на связи", "online"),
        LinkState.Error => L("ошибка", "error"),
        _ => L("нет ответа", "no reply"),
    };

    /// <summary>The SR monogram (Resources/TrayIcon.png) with the link state as a dot in the corner.</summary>
    static Drawing.Icon TrayIcon(Drawing.Color dot)
    {
        using var stream = GetResourceStream(new Uri("pack://application:,,,/Resources/TrayIcon.png")).Stream;
        using var source = new Drawing.Bitmap(stream);
        using var bmp = new Drawing.Bitmap(source);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var ring = new Drawing.SolidBrush(Drawing.Color.FromArgb(0x0C, 0x5A, 0x4F));
            using var fill = new Drawing.SolidBrush(dot);
            g.FillEllipse(ring, 19, 19, 13, 13);
            g.FillEllipse(fill, 21, 21, 9, 9);
        }
        IntPtr handle = bmp.GetHicon();
        try
        {
            using var temp = Drawing.Icon.FromHandle(handle);
            return (Drawing.Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr handle);

    void ShowWindow()
    {
        if (_window == null) return;
        _window.Show();
        _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    void ExitApp()
    {
        _exiting = true;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _controller?.Dispose();
        if (_tray != null)
        {
            _tray.Visible = false;
            _tray.Dispose();
        }
        _window?.Close();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
