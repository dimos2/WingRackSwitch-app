using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using WingRackSwitch.Config;
using WingRackSwitch.ProLink;
using static WingRackSwitch.Core.Lang;

namespace WingRackSwitch.UI;

/// <summary>
/// Strip × rack routing matrix. Headers stay in place while the cells scroll; everything is
/// drawn directly, so a 76 × 64 grid stays cheap to repaint on hover.
/// Rows are WING strip numbers (see <see cref="Strips"/>); events carry the strip number.
/// </summary>
public sealed class PatchView : Grid
{
    public const double CellW = 76, CellH = 34, RowHeaderW = 220, ColHeaderH = 62;

    static FontFamily Font => Application.Current.TryFindResource("Sans") as FontFamily ?? new FontFamily("Segoe UI");
    static readonly Typeface Regular = new(Font, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    static readonly Typeface Bold = new(Font, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    readonly ScrollViewer _cellSv;
    readonly Canvas _colPane, _rowPane;
    readonly Layer _cells, _cols, _rows;
    int _hoverRow = -1, _hoverCol = -1;

    public PatchView()
    {
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(RowHeaderW) });
        ColumnDefinitions.Add(new ColumnDefinition());
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(ColHeaderH) });
        RowDefinitions.Add(new RowDefinition());

        _cells = new Layer(this, LayerKind.Cells);
        _cols = new Layer(this, LayerKind.Columns);
        _rows = new Layer(this, LayerKind.Rows);
        _cellSv = new ScrollViewer
        {
            Content = _cells,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Focusable = false,
        };
        // The headers do not scroll on their own: they are shifted by exactly the cells' offset, so
        // they cannot drift from the cells at the ends, where the cells' scroll bars shrink their viewport.
        _colPane = new Canvas { ClipToBounds = true, Background = Brushes.Transparent };
        _colPane.Children.Add(_cols);
        _rowPane = new Canvas { ClipToBounds = true, Background = Brushes.Transparent };
        _rowPane.Children.Add(_rows);

        var corner = new TextBlock
        {
            Text = L("Канал  ╲  Rack", "Channel  ╲  Rack"),
            FontSize = 12,
            Margin = new Thickness(12, 0, 0, 10),
            VerticalAlignment = VerticalAlignment.Bottom,
        };
        corner.SetResourceReference(TextBlock.ForegroundProperty, "Muted2");

        Place(corner, 0, 0);
        Place(_colPane, 0, 1);
        Place(_rowPane, 1, 0);
        Place(_cellSv, 1, 1);

        _cellSv.ScrollChanged += (_, e) =>
        {
            // The headers end where the cells do: next to the scroll bars, not under them.
            _colPane.Margin = new Thickness(0, 0, Math.Max(0, _cellSv.ActualWidth - e.ViewportWidth), 0);
            _rowPane.Margin = new Thickness(0, 0, 0, Math.Max(0, _cellSv.ActualHeight - e.ViewportHeight));
            Canvas.SetLeft(_cols, -e.HorizontalOffset);
            Canvas.SetTop(_rows, -e.VerticalOffset);
        };
        _rowPane.PreviewMouseWheel += (_, e) =>
        {
            _cellSv.ScrollToVerticalOffset(_cellSv.VerticalOffset - e.Delta / 3.0);
            e.Handled = true;
        };
        _colPane.PreviewMouseWheel += (_, e) =>
        {
            _cellSv.ScrollToHorizontalOffset(_cellSv.HorizontalOffset - e.Delta / 3.0);
            e.Handled = true;
        };
        _cellSv.PreviewMouseWheel += (_, e) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.Shift) return;
            _cellSv.ScrollToHorizontalOffset(_cellSv.HorizontalOffset - e.Delta / 3.0);
            e.Handled = true;
        };
    }

    public IReadOnlyList<int> Rows { get; set; } = Array.Empty<int>();
    int RowCount => Rows.Count;
    public IReadOnlyList<RackInfo> Racks { get; set; } = Array.Empty<RackInfo>();

    /// <summary>True when the racks come from the saved list because SuperRack is offline.</summary>
    public bool Offline { get; set; }

    public int SelectedChannel { get; set; }
    public int ActiveRack { get; set; } = -1;
    public Func<int, string?>? ChannelName { get; set; }
    public Func<int, int?>? RowState { get; set; }

    public event Action<int, RackInfo>? CellClicked;
    public event Action<int>? ChannelClicked;

    public void Refresh()
    {
        foreach (var layer in new[] { _cells, _cols, _rows })
        {
            layer.InvalidateMeasure();
            layer.InvalidateVisual();
        }
    }

    public void BringChannelIntoView(int ch)
    {
        int row = Rows.ToList().IndexOf(ch);
        if (row < 0) return;
        double top = row * CellH;
        if (top < _cellSv.VerticalOffset || top + CellH > _cellSv.VerticalOffset + _cellSv.ViewportHeight)
            _cellSv.ScrollToVerticalOffset(top - _cellSv.ViewportHeight / 2);
    }

    void Place(UIElement e, int row, int col)
    {
        SetRow(e, row);
        SetColumn(e, col);
        Children.Add(e);
    }

    void SetHover(int row, int col)
    {
        if (row == _hoverRow && col == _hoverCol) return;
        bool colChanged = col != _hoverCol;
        _hoverRow = row;
        _hoverCol = col;
        _cells.InvalidateVisual();
        _cols.InvalidateVisual();
        _rows.InvalidateVisual();
        if (colChanged)
            _cols.ToolTip = col >= 0 && col < Racks.Count ? ColumnTip(Racks[col]) : null;
    }

    static string ColumnTip(RackInfo r) => r.HasInput
        ? $"{r.Name}\n{InputLabel(r)}"
        : $"{r.Name}\n" + L("Вход не назначен — SuperRack не сможет открыть этот Rack", "No input assigned — SuperRack cannot open this rack");

    static string InputLabel(RackInfo r) => r.LastInput > r.FirstInput
        ? L($"входы {r.FirstInput + 1}–{r.LastInput + 1}", $"inputs {r.FirstInput + 1}–{r.LastInput + 1}")
        : L($"вход {r.FirstInput + 1}", $"input {r.FirstInput + 1}");

    static Brush Res(string key) => Application.Current.TryFindResource(key) as Brush ?? Brushes.Gray;

    FormattedText Text(string s, double size, Brush brush, bool bold = false, double maxWidth = 0, int maxLines = 1)
    {
        var ft = new FormattedText(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            bold ? Bold : Regular, size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        if (maxWidth > 0)
        {
            ft.MaxTextWidth = maxWidth;
            ft.MaxLineCount = maxLines;
            ft.Trimming = TextTrimming.CharacterEllipsis;
        }
        return ft;
    }

    // ---------------------------------------------------------------- rendering

    void RenderCells(DrawingContext dc, Size size)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(size));
        var soft = Res("LineSoft");
        var line = new Pen(Res("Line"), 1);

        for (int c = 0; c < Racks.Count; c++)
        {
            var col = new Rect(c * CellW, 0, CellW, size.Height);
            if (c == _hoverCol) dc.DrawRectangle(soft, null, col);
        }
        for (int r = 0; r < RowCount; r++)
        {
            var row = new Rect(0, r * CellH, size.Width, CellH);
            if (Rows[r] == SelectedChannel) dc.DrawRectangle(Res("AccentTint"), null, row);
            else if (r == _hoverRow) dc.DrawRectangle(soft, null, row);
        }
        for (int r = 1; r <= RowCount; r++)
            dc.DrawLine(line, new Point(0, r * CellH - 0.5), new Point(size.Width, r * CellH - 0.5));
        DrawGroupLines(dc, size.Width);
        for (int c = 1; c <= Racks.Count; c++)
            dc.DrawLine(line, new Point(c * CellW - 0.5, 0), new Point(c * CellW - 0.5, size.Height));

        var accent = Res("Accent");
        var amber = new Pen(Res("Amber"), 2);
        for (int r = 0; r < RowCount; r++)
        {
            if (RowState?.Invoke(Rows[r]) is not { } rackIndex) continue;
            for (int c = 0; c < Racks.Count; c++)
            {
                if (Racks[c].Index != rackIndex) continue;
                var center = new Point(c * CellW + CellW / 2, r * CellH + CellH / 2);
                if (!Racks[c].HasInput)
                {
                    // Patched, but SuperRack cannot open it: hollow amber ring.
                    dc.DrawEllipse(null, amber, center, 7, 7);
                }
                else
                {
                    dc.DrawEllipse(accent, null, center, 7, 7);
                }
                break;
            }
        }
    }

    void RenderRows(DrawingContext dc, Size size)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(size));
        var line = new Pen(Res("Line"), 1);
        for (int r = 0; r < RowCount; r++)
        {
            double y = r * CellH;
            int ch = Rows[r];
            bool selected = ch == SelectedChannel;
            if (selected)
            {
                dc.DrawRectangle(Res("AccentTint"), null, new Rect(0, y, size.Width, CellH));
                dc.DrawRectangle(Res("Accent"), null, new Rect(0, y, 3, CellH));
            }
            else if (r == _hoverRow)
            {
                dc.DrawRectangle(Res("LineSoft"), null, new Rect(0, y, size.Width, CellH));
            }

            var number = Text(Strips.Label(ch), 12, Res("Muted2"));
            dc.DrawText(number, new Point(14, y + (CellH - number.Height) / 2));
            string label = ChannelName?.Invoke(ch) is { Length: > 0 } n ? n : "—";
            var name = Text(label, 14, Res("Text"), bold: selected, maxWidth: size.Width - 86);
            dc.DrawText(name, new Point(74, y + (CellH - name.Height) / 2));
            dc.DrawLine(line, new Point(0, y + CellH - 0.5), new Point(size.Width, y + CellH - 0.5));
        }
        DrawGroupLines(dc, size.Width);
        dc.DrawLine(line, new Point(size.Width - 0.5, 0), new Point(size.Width - 0.5, size.Height));
    }

    /// <summary>A stronger line above AUX 1, BUS 1, MAIN 1 and MTX 1.</summary>
    void DrawGroupLines(DrawingContext dc, double width)
    {
        var pen = new Pen(Res("Muted2"), 1);
        for (int r = 1; r < RowCount; r++)
            if (Strips.StartsGroup(Rows[r]))
                dc.DrawLine(pen, new Point(0, r * CellH - 0.5), new Point(width, r * CellH - 0.5));
    }

    void RenderColumns(DrawingContext dc, Size size)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(size));
        var line = new Pen(Res("Line"), 1);
        for (int c = 0; c < Racks.Count; c++)
        {
            var rack = Racks[c];
            double x = c * CellW;
            if (c == _hoverCol) dc.DrawRectangle(Res("LineSoft"), null, new Rect(x, 0, CellW, size.Height));

            var name = Text(rack.Name, 12, Res(Offline ? "Muted" : "Text"), bold: true, maxWidth: CellW - 8, maxLines: 2);
            dc.DrawText(name, new Point(x + 4, 6));
            var sub = rack.HasInput
                ? Text(InputLabel(rack), 12, Res("Muted2"), maxWidth: CellW - 6)
                : Text(L("нет входа", "no input"), 12, Res("Amber"), maxWidth: CellW - 6);
            dc.DrawText(sub, new Point(x + 4, size.Height - sub.Height - 7));

            if (rack.Index == ActiveRack && !Offline)
                dc.DrawRectangle(Res("Accent"), null, new Rect(x, size.Height - 3, CellW, 3));
            dc.DrawLine(line, new Point(x + CellW - 0.5, 0), new Point(x + CellW - 0.5, size.Height));
        }
        dc.DrawLine(line, new Point(0, size.Height - 0.5), new Point(size.Width, size.Height - 0.5));
    }

    // ---------------------------------------------------------------- layers

    enum LayerKind
    {
        Cells,
        Columns,
        Rows,
    }

    sealed class Layer : FrameworkElement
    {
        readonly PatchView _owner;
        readonly LayerKind _kind;

        public Layer(PatchView owner, LayerKind kind)
        {
            _owner = owner;
            _kind = kind;
            if (kind != LayerKind.Columns) Cursor = Cursors.Hand;
        }

        protected override Size MeasureOverride(Size availableSize) => _kind switch
        {
            LayerKind.Cells => new Size(_owner.Racks.Count * CellW, _owner.RowCount * CellH),
            LayerKind.Columns => new Size(_owner.Racks.Count * CellW, ColHeaderH),
            _ => new Size(RowHeaderW, _owner.RowCount * CellH),
        };

        protected override void OnRender(DrawingContext dc)
        {
            switch (_kind)
            {
                case LayerKind.Cells:
                    _owner.RenderCells(dc, RenderSize);
                    break;
                case LayerKind.Columns:
                    _owner.RenderColumns(dc, RenderSize);
                    break;
                default:
                    _owner.RenderRows(dc, RenderSize);
                    break;
            }
        }

        (int Row, int Col) Hit(MouseEventArgs e)
        {
            var p = e.GetPosition(this);
            int row = (int)(p.Y / CellH), col = (int)(p.X / CellW);
            return (row < _owner.RowCount ? row : -1, col < _owner.Racks.Count ? col : -1);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            var (row, col) = Hit(e);
            _owner.SetHover(_kind == LayerKind.Columns ? -1 : row, _kind == LayerKind.Rows ? -1 : col);
        }

        protected override void OnMouseLeave(MouseEventArgs e) => _owner.SetHover(-1, -1);

        protected override void OnMouseUp(MouseButtonEventArgs e)
        {
            var (row, col) = Hit(e);
            if (row < 0 || e.ChangedButton != MouseButton.Left) return;
            if (_kind == LayerKind.Cells && col >= 0)
                _owner.CellClicked?.Invoke(_owner.Rows[row], _owner.Racks[col]);
            else if (_kind == LayerKind.Rows)
                _owner.ChannelClicked?.Invoke(_owner.Rows[row]);
        }
    }
}
