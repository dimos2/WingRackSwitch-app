using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace WingRackSwitch.UI;

public enum IconKind
{
    Up, Down, Left, Right, Swap,
    Cross, Plus, Minus,
    Play, Stop, Record, Flag, PrevMarker, NextMarker,
    Tap, Save, SaveSnapshot,
}

/// <summary>
/// A button's icon, drawn as a shape in a 16 × 16 box. Glyphs of an icon font sit in their line box
/// a pixel or two off and change with the fonts installed; a shape is centred by its own outline.
/// Play is moved right by half a unit: a triangle looks centred by its mass, not by its box.
/// The colour is the button's Foreground.
/// </summary>
public sealed class Icon : FrameworkElement
{
    const double Box = 16;

    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
        nameof(Kind), typeof(IconKind), typeof(Icon), new FrameworkPropertyMetadata(IconKind.Cross, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SizeProperty = DependencyProperty.Register(
        nameof(Size), typeof(double), typeof(Icon), new FrameworkPropertyMetadata(Box, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ForegroundProperty = TextElement.ForegroundProperty.AddOwner(
        typeof(Icon), new FrameworkPropertyMetadata(Brushes.Black, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsRender));

    static readonly Dictionary<IconKind, Geometry> Lines = new()
    {
        [IconKind.Up] = Shape("M3.5,10.25 L8,5.75 L12.5,10.25"),
        [IconKind.Down] = Shape("M3.5,5.75 L8,10.25 L12.5,5.75"),
        [IconKind.Left] = Shape("M10.25,3.5 L5.75,8 L10.25,12.5"),
        [IconKind.Right] = Shape("M5.75,3.5 L10.25,8 L5.75,12.5"),
        [IconKind.Swap] = Shape("M2.5,5 H13.5 M11,2.5 L13.5,5 L11,7.5 M13.5,11 H2.5 M5,8.5 L2.5,11 L5,13.5"),
        [IconKind.Cross] = Shape("M4,4 L12,12 M12,4 L4,12"),
        [IconKind.Plus] = Shape("M3,8 H13 M8,3 V13"),
        [IconKind.Minus] = Shape("M3,8 H13"),
        [IconKind.Play] = Shape("M4.75,3.5 L12.25,8 L4.75,12.5 Z"),
        [IconKind.Stop] = Shape("M4,4 H12 V12 H4 Z"),
        [IconKind.Flag] = Shape("M4.5,13.5 V2.5 H11.5 L9.5,5.5 L11.5,8.5 H4.5"),
        [IconKind.PrevMarker] = Shape("M4,3.5 V12.5 M12,3.5 L6.25,8 L12,12.5 Z"),
        [IconKind.NextMarker] = Shape("M12,3.5 V12.5 M4,3.5 L9.75,8 L4,12.5 Z"),
        [IconKind.Tap] = Shape("M6,10 V3.75 A1.25,1.25 0 0 1 8.5,3.75 V7.5 L11.6,8.2 A1.5,1.5 0 0 1 12.7,9.9 L12,13.5 H7 L3.7,10.4 A1,1 0 0 1 5.1,9 L6,10"),
        [IconKind.Save] = Shape("M2.75,2.75 H11 L13.25,5 V13.25 H2.75 Z M5.25,2.75 V6 H10.25 V2.75 M4.75,13.25 V9 H11.25 V13.25"),
        [IconKind.SaveSnapshot] = Shape("M1.5,1.5 H9.5 L11.5,3.5 V11.5 H1.5 Z M4,1.5 V4.5 H8.5 V1.5"),
    };

    // The camera over the floppy's corner: saving, and of a snapshot, not of the session.
    static readonly Geometry Camera = Shape("F0 M7.5,9 H9 L9.75,8 H12.25 L13,9 H14.5 V14.5 H7.5 Z M11,10.25 A1.4,1.4 0 1 0 11,13.05 A1.4,1.4 0 1 0 11,10.25 Z");
    static readonly Geometry AroundCamera = Outside(new Rect(6.25, 6.75, 10, 10));

    public IconKind Kind
    {
        get => (IconKind)GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    /// <summary>Side of the box.</summary>
    public double Size
    {
        get => (double)GetValue(SizeProperty);
        set => SetValue(SizeProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) => new(Size, Size);

    protected override void OnRender(DrawingContext dc)
    {
        var brush = (Brush)GetValue(ForegroundProperty);
        double scale = Size / Box;
        // The line keeps its width whatever the size of the box.
        var pen = new Pen(brush, 1.25 / scale) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        dc.PushTransform(new ScaleTransform(scale, scale));
        switch (Kind)
        {
            case IconKind.Record:
                dc.DrawEllipse(brush, null, new Point(8, 8), 4, 4);
                break;
            case IconKind.SaveSnapshot:
                dc.PushClip(AroundCamera);
                dc.DrawGeometry(null, pen, Lines[Kind]);
                dc.Pop();
                dc.DrawGeometry(brush, null, Camera);
                break;
            default:
                dc.DrawGeometry(null, pen, Lines[Kind]);
                break;
        }
        dc.Pop();
    }

    static Geometry Shape(string data)
    {
        var g = Geometry.Parse(data);
        g.Freeze();
        return g;
    }

    static Geometry Outside(Rect hole)
    {
        var g = new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(new Rect(-2, -2, 20, 20)), new RectangleGeometry(hole, 2, 2));
        g.Freeze();
        return g;
    }
}

/// <summary>A button's text with a small chevron after it: ▾ opens a menu under the button, › opens a picker beside it.</summary>
public sealed class MenuLabel : DockPanel
{
    readonly TextBlock _text = new() { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    // The chevron does not fill its box: the margin evens the gap at the button's edge with the text's and
    // puts the chevron level with the middle of the letters.
    readonly Icon _icon = new() { Kind = IconKind.Down, Size = 12, Margin = new Thickness(4, 2, -2, 0), VerticalAlignment = VerticalAlignment.Center };

    public MenuLabel()
    {
        SetDock(_icon, Dock.Right);
        Children.Add(_icon);
        Children.Add(_text);
    }

    public string Text
    {
        get => _text.Text;
        set => _text.Text = value;
    }

    public IconKind Kind
    {
        get => _icon.Kind;
        set => _icon.Kind = value;
    }

    // Screen readers name a button after its content.
    public override string ToString() => Text;
}

/// <summary>Corner radius of a button's frame: 8, or half the side for a round one.</summary>
public static class Corner
{
    public static readonly DependencyProperty RadiusProperty = DependencyProperty.RegisterAttached(
        "Radius", typeof(CornerRadius), typeof(Corner), new FrameworkPropertyMetadata(new CornerRadius(8)));

    public static CornerRadius GetRadius(DependencyObject o) => (CornerRadius)o.GetValue(RadiusProperty);
    public static void SetRadius(DependencyObject o, CornerRadius value) => o.SetValue(RadiusProperty, value);
}
