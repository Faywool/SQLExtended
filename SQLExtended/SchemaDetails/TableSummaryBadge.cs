using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;

namespace SQLExtended.SchemaDetails;

/// <summary>One row of the Summary tab. Public so WPF's binding engine can read the properties.</summary>
public sealed class TableSummaryRow
{
    public string Name { get; set; }
    public string DataType { get; set; }
    public string Nullability { get; set; }
    public IReadOnlyList<TableSummaryBadge> Badges { get; set; }
}

/// <summary>
/// One pill in a row: "PK", "FK", "CI", "NCI", "UQ". The colours carry the clustering distinction because
/// the badge text alone ("CI" vs "NCI") is the thing people misread at a glance.
/// </summary>
public sealed class TableSummaryBadge
{
    public string Text { get; set; }
    public string Tooltip { get; set; }
    public Brush Background { get; set; }
    public Brush Foreground { get; set; }

    /// <summary>The key glyph from Segoe MDL2 Assets, or "" when this badge has none.</summary>
    public string Glyph { get; set; } = "";

    public Visibility GlyphVisibility => string.IsNullOrEmpty(Glyph) ? Visibility.Collapsed : Visibility.Visible;

    // Kept as frozen brushes: a row is built on a worker thread and read on the UI thread, and a brush
    // created inline would be a cross-thread DependencyObject.
    private static readonly Brush PkBackground = Frozen("#8A6D1B");
    private static readonly Brush PkForeground = Frozen("#FFF3D0");
    private static readonly Brush FkBackground = Frozen("#1F4E79");
    private static readonly Brush FkForeground = Frozen("#D6EBFF");
    private static readonly Brush ClusteredBackground = Frozen("#1F5B33");
    private static readonly Brush ClusteredForeground = Frozen("#D3F5DF");
    private static readonly Brush NonClusteredBackground = Frozen("#17474F");
    private static readonly Brush NonClusteredForeground = Frozen("#CFF2F8");
    private static readonly Brush UniqueBackground = Frozen("#4B2E68");
    private static readonly Brush UniqueForeground = Frozen("#EBDCF9");

    public static TableSummaryBadge ForKind(string kind, string tooltip) => kind switch
    {
        "PK" => new TableSummaryBadge { Text = "PK", Tooltip = tooltip, Background = PkBackground, Foreground = PkForeground, Glyph = "\uE192" },
        "FK" => new TableSummaryBadge { Text = "FK", Tooltip = tooltip, Background = FkBackground, Foreground = FkForeground },
        "CI" => new TableSummaryBadge { Text = "CI", Tooltip = tooltip, Background = ClusteredBackground, Foreground = ClusteredForeground },
        "UQ" => new TableSummaryBadge { Text = "UQ", Tooltip = tooltip, Background = UniqueBackground, Foreground = UniqueForeground },
        _ => new TableSummaryBadge { Text = "NCI", Tooltip = tooltip, Background = NonClusteredBackground, Foreground = NonClusteredForeground },
    };

    private static Brush Frozen(string colour)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(colour));
        brush.Freeze();
        return brush;
    }
}