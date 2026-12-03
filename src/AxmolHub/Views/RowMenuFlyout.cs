using Avalonia.Controls;

namespace AxmolHub;

internal sealed class RowMenuFlyout : MenuFlyout
{
    public RowMenuFlyout()
    {
        // Keep the menu and its light-dismiss layer in the same input surface as the rows.
        // A click closing the menu should not also activate a row underneath it.
        Popup.ShouldUseOverlayLayer = true;
        OverlayDismissEventPassThrough = false;
    }
}
