using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using static WingRackSwitch.Core.Lang;

namespace WingRackSwitch.UI;

/// <summary>
/// A small circle next to a setting: "i" explains what it is, "?" how to set it up. The text opens
/// in a popover on click, so the window itself carries no explanations. Style: Themes/Controls.xaml.
/// </summary>
public sealed class InfoButton : Button
{
    public static readonly DependencyProperty TextProperty =
        DependencyProperty.Register(nameof(Text), typeof(string), typeof(InfoButton), new PropertyMetadata(""));

    public static readonly DependencyProperty GlyphProperty =
        DependencyProperty.Register(nameof(Glyph), typeof(string), typeof(InfoButton), new PropertyMetadata("i", OnGlyphChanged));

    readonly Popup _popup;
    DateTime _closedAt;

    public InfoButton()
    {
        AutomationProperties.SetName(this, L("Пояснение", "Explanation"));
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 360, FontSize = 14, LineHeight = 20 };
        text.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(Text)) { Source = this });
        text.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        var card = new Border
        {
            Child = text,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 10, 14, 12),
        };
        card.SetResourceReference(Border.BackgroundProperty, "Popover");
        card.SetResourceReference(Border.BorderBrushProperty, "Line");
        _popup = new Popup
        {
            Child = card,
            PlacementTarget = this,
            Placement = PlacementMode.Bottom,
            VerticalOffset = 6,
            StaysOpen = false,
            AllowsTransparency = true,
            PopupAnimation = PopupAnimation.Fade,
        };
        _popup.Closed += (_, _) => _closedAt = DateTime.UtcNow;
    }

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    /// <summary>"i" for an explanation, "?" for how to set something up.</summary>
    public string Glyph
    {
        get => (string)GetValue(GlyphProperty);
        set => SetValue(GlyphProperty, value);
    }

    static void OnGlyphChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        AutomationProperties.SetName(d, (string)e.NewValue == "?" ? L("Подсказка", "Hint") : L("Пояснение", "Explanation"));

    protected override void OnClick()
    {
        base.OnClick();
        // A click on the button while the popover is open first closes it (StaysOpen = false);
        // that click must not open it again.
        if ((DateTime.UtcNow - _closedAt).TotalMilliseconds < 250) return;
        _popup.IsOpen = !_popup.IsOpen;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _popup.IsOpen)
        {
            _popup.IsOpen = false;
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }
}
