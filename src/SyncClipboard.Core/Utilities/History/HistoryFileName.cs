using System.Globalization;

namespace SyncClipboard.Core.Utilities.History;

public static class HistoryFileName
{
    public static string Fit(string text, double width, Func<string, double> measure)
    {
        if (text.Length == 0 || double.IsPositiveInfinity(width))
            return text;
        if (!text.Contains('\n'))
            return FitLine(text, width, measure);

        // A file group has a separate name (and extension) on each line.
        var lines = text.Split(["\r\n", "\n"], StringSplitOptions.None);
        return string.Join(Environment.NewLine, lines.Select(line => FitLine(line, width, measure)));
    }

    private static string FitLine(string name, double width, Func<string, double> measure)
    {
        if (measure(name) <= width)
            return name;

        const string ellipsis = "...";
        var starts = StringInfo.ParseCombiningCharacters(name);
        var dot = name.LastIndexOf('.');
        var extension = dot > 0 && !name.AsSpan(dot).ContainsAny('/', '\\')
            ? starts.Count(start => start >= dot)
            : 0;

        // Search in graphemes, measuring the complete candidate to account for proportional fonts.
        var best = ellipsis;
        var min = 2;
        var max = starts.Length - 1;
        while (min <= max)
        {
            var keep = min + ((max - min) / 2);
            var tail = Math.Clamp(extension, keep / 2, keep - 1);
            var prefix = name.AsSpan(0, starts[keep - tail]);
            var suffix = name.AsSpan(starts[^tail]);
            var candidate = string.Concat(prefix, suffix[0] == '.' ? ".." : ellipsis, suffix);
            if (measure(candidate) <= width)
            {
                best = candidate;
                min = keep + 1;
            }
            else
            {
                max = keep - 1;
            }
        }
        return best;
    }
}
