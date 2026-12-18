namespace AxmolHub;

/// <summary>
/// The C# half of <c>Theme/HubMetrics.axaml</c>: the numbers surfaces built in code need.
/// </summary>
internal static class HubMetrics
{
    /// <summary>The chat column's ceiling: the transcript, the composer and the two decision surfaces all
    /// center inside it.</summary>
    public const double ColumnMaxWidth = 820;

    /// <summary>Hub's <c>ScrollBar</c>, which is 10px wide (<c>Theme/HubControls.axaml</c> owns the number) and
    /// is painted <i>over</i> whatever fills its scroller rather than taking a column of its own. A surface whose
    /// text has to stay readable therefore stops one bar-width short of its scroller's edge: the reading column,
    /// the composer under it and the cards above that (see <c>ChatPanel.axaml</c>'s gutter), the way
    /// <c>ChatSidebar</c>'s list and the inspector's plan host already clear theirs.</summary>
    public const double ScrollBarThickness = 10;
}
