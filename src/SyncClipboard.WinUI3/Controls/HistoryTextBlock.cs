using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SyncClipboard.Core.Utilities.History;
using Windows.Foundation;

namespace SyncClipboard.WinUI3.Controls;

public sealed class HistoryTextBlock : Panel
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(HistoryTextBlock), new PropertyMetadata(null, OnTextChanged));

    public static readonly DependencyProperty TrimMiddleProperty = DependencyProperty.Register(
        nameof(TrimMiddle), typeof(bool), typeof(HistoryTextBlock), new PropertyMetadata(false, OnTextChanged));

    public string? Text
    {
        get => (string?)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public bool TrimMiddle
    {
        get => (bool)GetValue(TrimMiddleProperty);
        set => SetValue(TrimMiddleProperty, value);
    }

    public double FontSize
    {
        get => _label.FontSize;
        set => _label.FontSize = value;
    }

    private readonly TextBlock _label = new() { TextTrimming = TextTrimming.CharacterEllipsis };
    private TextBlock? _probe;

    public HistoryTextBlock() => Children.Add(_label);

    private static void OnTextChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args) =>
        ((HistoryTextBlock)sender).InvalidateMeasure();

    protected override Size MeasureOverride(Size availableSize)
    {
        var text = Text ?? string.Empty;
        _label.Text = TrimMiddle ? HistoryFileName.Fit(text, availableSize.Width, MeasureWidth) : text;
        _label.Measure(availableSize);
        return _label.DesiredSize;
    }

    private double MeasureWidth(string candidate)
    {
        _probe ??= new TextBlock();
        _probe.FontFamily = _label.FontFamily;
        _probe.FontSize = FontSize;
        _probe.FontWeight = _label.FontWeight;
        _probe.Text = candidate;
        _probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return _probe.DesiredSize.Width;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _label.Arrange(new Rect(0, 0, finalSize.Width, finalSize.Height));
        return finalSize;
    }
}
