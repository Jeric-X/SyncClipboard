using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using SyncClipboard.Core.Utilities.History;

namespace SyncClipboard.Desktop.Controls;

public sealed class HistoryTextBlock : Decorator
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<HistoryTextBlock, string?>(nameof(Text));

    public static readonly StyledProperty<bool> TrimMiddleProperty =
        AvaloniaProperty.Register<HistoryTextBlock, bool>(nameof(TrimMiddle));

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public bool TrimMiddle
    {
        get => GetValue(TrimMiddleProperty);
        set => SetValue(TrimMiddleProperty, value);
    }

    public double FontSize
    {
        get => _label.FontSize;
        set => _label.FontSize = value;
    }

    private readonly TextBlock _label = new() { TextTrimming = TextTrimming.CharacterEllipsis };
    private TextBlock? _probe;

    static HistoryTextBlock() => AffectsMeasure<HistoryTextBlock>(TextProperty, TrimMiddleProperty);

    public HistoryTextBlock() => Child = _label;

    protected override Size MeasureOverride(Size availableSize)
    {
        var text = Text ?? string.Empty;
        _label.Text = TrimMiddle ? HistoryFileName.Fit(text, availableSize.Width, MeasureWidth) : text;
        return base.MeasureOverride(availableSize);
    }

    private double MeasureWidth(string candidate)
    {
        _probe ??= new TextBlock();
        _probe.FontFamily = _label.FontFamily;
        _probe.FontSize = FontSize;
        _probe.FontWeight = _label.FontWeight;
        _probe.Text = candidate;
        _probe.Measure(Size.Infinity);
        return _probe.DesiredSize.Width;
    }
}
