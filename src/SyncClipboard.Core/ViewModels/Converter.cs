using SyncClipboard.Core.I18n;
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
            var name = string.IsNullOrEmpty(record.Text) ? record.FilePath?.FirstOrDefault() : record.Text;
            var extension = Path.GetExtension(name);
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

    public static string LimitUIText(string input)
    {
        const int MAX_LINES = 10;
        const int MAX_LINE_LENGTH = 500;
        if (input is null)
        {
            return string.Empty;
        }
        var lines = input.Split(["\r\n", "\r", "\n"], StringSplitOptions.None)
            .Take(11)
            .Select(line => line.Length > MAX_LINE_LENGTH ? line[..MAX_LINE_LENGTH] + "..." : line)
            .ToArray();
        if (lines.Length == MAX_LINES + 1)
        {
            lines[MAX_LINES] = "...";
        }
        input = string.Join(Environment.NewLine, lines);
        return input;
    }

    public static string LimitHistoryListText(string? input, bool isCompactListMode)
    {
        if (input is null)
        {
            return string.Empty;
        }

        if (!isCompactListMode)
        {
            return LimitUIText(input);
        }

        var firstContentLine = input
            .Split(["\r\n", "\r", "\n"], StringSplitOptions.None)
            .FirstOrDefault(line => !string.IsNullOrWhiteSpace(line));

        return firstContentLine is null ? string.Empty : LimitUIText(firstContentLine);
    }
}
