using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Utilities.History;
using SyncClipboard.Core.ViewModels.Sub;

namespace SyncClipboard.Core.ViewModels;

public class Converter
{
    public static string ProfileTypeToLocalizedString(ProfileType type)
    {
        return type switch
        {
            ProfileType.Text => Strings.HistoryFilterText,
            ProfileType.Image => Strings.HistoryFilterImage,
            ProfileType.File => Strings.HistoryFilterFile,
            ProfileType.Group => Strings.HistoryFilterFile,
            _ => string.Empty
        };
    }

    public static string GetPreviewDetails(HistoryRecordVM record)
    {
        if (record.Type == ProfileType.Text)
            return $"{record.Size:N0} {Strings.Characters}";

        var label = ProfileTypeToLocalizedString(record.Type);
        if (record.Type is ProfileType.File or ProfileType.Image)
        {
            var extension = Path.GetExtension(record.OriginalFileName);
            if (extension is { Length: >= 2 and <= 9 } && extension.Skip(1).All(char.IsAsciiLetterOrDigit))
                label = extension[1..].ToUpperInvariant();
        }

        if (record.Size < 0)
            return label;
        var size = FormatFileSize(record.Size);
        return label.Length == 0 ? size : $"{label} · {size}";
    }

    internal static string FormatFileSize(long size)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double len = size;
        int unitIndex = 0;

        while (len >= 1024 && unitIndex < units.Length - 1)
        {
            len /= 1024;
            unitIndex++;
        }

        return $"{len:0.#} {units[unitIndex]}";
    }

    public static string ServiceStatusToFontIcon(bool isError)
    {
        return isError ? "\uE10A" : "\uE17B";
    }

    public static string BoolToPasswordFontIcon(bool show)
    {
        return show ? "\uF78D" : "\uED1A";
    }

    public static string LimitHistoryListText(string? input, bool isCompactListMode, bool isFileName)
    {
        const int MAX_LINES = 10;
        const int MAX_LINE_LENGTH = 500;
        if (string.IsNullOrEmpty(input))
            return string.Empty;

        string LimitLine(string line)
        {
            if (line.Length <= MAX_LINE_LENGTH)
                return line;
            return isFileName
                ? HistoryFileName.Fit(line, MAX_LINE_LENGTH, static text => text.Length)
                : line[..MAX_LINE_LENGTH] + "...";
        }

        var lines = input.Split(["\r\n", "\r", "\n"], StringSplitOptions.None);
        if (isCompactListMode)
            return LimitLine(lines.FirstOrDefault(line => !string.IsNullOrWhiteSpace(line)) ?? string.Empty);

        var visible = lines.Take(MAX_LINES).Select(LimitLine);
        return string.Join(Environment.NewLine, lines.Length > MAX_LINES ? visible.Append("...") : visible);
    }
}
