using System.Windows;
using System.Windows.Controls;

namespace WingRackSwitch.UI;

/// <summary>
/// A row of three: a title on the left, a value in the middle, buttons on the right. The buttons always
/// get the width they need. The value sits in the middle of the row and moves left when the buttons
/// reach it, so it never lies over them; the title takes what is left.
/// </summary>
public sealed class MiddleRow : Panel
{
    const double Gap = 12;

    /// <summary>Room from the left edge to the buttons.</summary>
    double Free(double width) => Math.Max(0, width - Buttons.DesiredSize.Width - Gap);

    /// <summary>Left edge of the value.</summary>
    double ValueLeft(double width) =>
        Math.Max(0, Math.Min((width - Value.DesiredSize.Width) / 2, Free(width) - Value.DesiredSize.Width));

    double TitleWidth(double width) =>
        Value.DesiredSize.Width > 0 ? Math.Max(0, ValueLeft(width) - Gap) : Free(width);

    UIElement Title => InternalChildren[0];
    UIElement Value => InternalChildren[1];
    UIElement Buttons => InternalChildren[2];

    protected override Size MeasureOverride(Size available)
    {
        Buttons.Measure(available);
        Value.Measure(available);
        if (double.IsInfinity(available.Width)) Title.Measure(available);
        else Title.Measure(new Size(TitleWidth(available.Width), available.Height));
        double height = Math.Max(Title.DesiredSize.Height, Math.Max(Value.DesiredSize.Height, Buttons.DesiredSize.Height));
        double width = Title.DesiredSize.Width + Value.DesiredSize.Width + Buttons.DesiredSize.Width + 2 * Gap;
        return new Size(Math.Min(width, available.Width), height);
    }

    protected override Size ArrangeOverride(Size size)
    {
        Title.Arrange(new Rect(0, 0, TitleWidth(size.Width), size.Height));
        Value.Arrange(new Rect(ValueLeft(size.Width), 0, Value.DesiredSize.Width, size.Height));
        Buttons.Arrange(new Rect(Math.Max(0, size.Width - Buttons.DesiredSize.Width), 0, Buttons.DesiredSize.Width, size.Height));
        return size;
    }
}
