using System;
using System.Windows.Data;
using System.Windows.Markup;

namespace SQLExtended.Localization;

/// <summary>
/// XAML helper: <c>Text="{loc:Loc History_Refresh}"</c> becomes a one-way binding to
/// <see cref="Loc"/>'s indexer, so a runtime language switch refreshes it automatically.
/// </summary>
[MarkupExtensionReturnType(typeof(Binding))]
public sealed class LocExtension : MarkupExtension
{
    public LocExtension()
    {
    }

    public LocExtension(string key)
    {
        Key = key;
    }

    [ConstructorArgument("key")]
    public string Key { get; set; }

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        if (string.IsNullOrEmpty(Key)) return string.Empty;

        return new Binding($"[{Key}]")
        {
            Source = Loc.Instance,
            Mode = BindingMode.OneWay,
        };
    }
}
