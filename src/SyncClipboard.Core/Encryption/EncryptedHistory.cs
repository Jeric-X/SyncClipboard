using SyncClipboard.Server.Core.Models;

namespace SyncClipboard.Core.Encryption;

internal static class EncryptedHistory
{
    internal static ProfileDto ToProfile(HistoryRecordDto record, string? transferDataHash = null) => new()
    {
        Type = record.Type,
        Hash = record.Hash,
        Text = record.Text,
        HasData = record.HasData,
        Size = record.Size,
        DataName = record.HasData ? record.Hash + ".sc" : null,
        TransferDataHash = transferDataHash
    };

    internal static HistoryRecordDto Open(this WorkspaceCipher cipher, HistoryRecordDto record, string? expectedId = null)
    {
        if (expectedId is not null && Profile.GetProfileId(record.Type, record.Hash) != expectedId)
            throw new InvalidDataException("Unexpected history record.");
        var profile = cipher.Open(ToProfile(record));
        return Map(record, profile, cipher.Attributes(record.Type, record.Hash, record.ToUpdateDto(), false));
    }

    internal static HistoryRecordDto Seal(this WorkspaceCipher cipher, HistoryRecordDto record, ProfileDto wire) =>
        Map(record, wire, cipher.Attributes(record.Type, wire.Hash, record.ToUpdateDto(), true));

    // Search locally. Only the size of the unfiltered page tells us when the remote history ends.
    internal static async Task<List<HistoryRecordDto>> SearchAsync(
        string text, int page, Func<int, Task<List<HistoryRecordDto>>> readPage)
    {
        var titleTerm = text.Normalize();
        var skip = Math.Max(0L, page - 1L) * HistoryQueryDto.PageSize;
        List<HistoryRecordDto> matches = [];
        for (var index = 1; ; index++)
        {
            var records = await readPage(index);
            foreach (var record in records)
            {
                if (!HistorySearch.Contains(record.Text, text)
                    && (record.Title == null || !HistorySearch.Contains(record.Title, titleTerm)))
                    continue;
                if (skip-- > 0)
                    continue;
                matches.Add(record);
                if (matches.Count == HistoryQueryDto.PageSize)
                    return matches;
            }
            if (records.Count < HistoryQueryDto.PageSize)
                return matches;
        }
    }

    private static HistoryRecordDto Map(HistoryRecordDto source, ProfileDto profile, HistoryRecordUpdateDto attributes) => new()
    {
        Type = profile.Type,
        Text = profile.Text,
        Hash = profile.Hash,
        HasData = profile.HasData,
        Size = profile.Size ?? source.Size,
        Title = attributes.Title,
        Tags = attributes.Tags,
        LastAccessed = source.LastAccessed,
        LastModified = source.LastModified,
        CreateTime = source.CreateTime,
        Pinned = source.Pinned,
        Starred = source.Starred,
        IsDeleted = source.IsDeleted,
        Version = source.Version
    };
}
