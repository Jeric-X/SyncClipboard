using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace SyncClipboard.WinUI3.Controls;

// Measure in unscaled units so the list, gallery and sidebar lay out against the real viewport.
public sealed class HistoryScalePanel : Panel
{
    private double _scale = 1;

    public void SetScale(double scale)
    {
        if (_scale == scale)
            return;

        _scale = scale;
        Children[0].RenderTransform = new ScaleTransform { ScaleX = scale, ScaleY = scale };
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var content = Children[0];
        content.Measure(new Size(availableSize.Width / _scale, availableSize.Height / _scale));
        return new Size(content.DesiredSize.Width * _scale, content.DesiredSize.Height * _scale);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Children[0].Arrange(new Rect(0, 0, finalSize.Width / _scale, finalSize.Height / _scale));
        return finalSize;
    }
}
