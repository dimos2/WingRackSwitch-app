using System.Windows.Markup;
using WingRackSwitch.Core;

namespace WingRackSwitch.UI;

/// <summary>A text in the interface language for XAML: <c>Content="{ui:L 'Обучить', 'Learn'}"</c>.</summary>
public sealed class LExtension : MarkupExtension
{
    public LExtension(string ru, string en)
    {
        Ru = ru;
        En = en;
    }

    public string Ru { get; set; }
    public string En { get; set; }

    public override object ProvideValue(IServiceProvider serviceProvider) => Lang.L(Ru, En);
}
