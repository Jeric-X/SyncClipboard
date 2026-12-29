using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace SyncClipboard.WinUI3.Controls;

public sealed class HistoryFilterButton : ToggleButton
{
    public HistoryFilterButton() => DefaultStyleKey = typeof(ToggleButton);

    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        // The default template animates its own background even on pointer exit.
        if (GetTemplateChild("ContentPresenter") is ContentPresenter presenter)
            presenter.BackgroundTransition = null;
    }
}
