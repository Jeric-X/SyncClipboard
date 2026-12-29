using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models;
using SyncClipboard.Core.Utilities.History;

namespace SyncClipboard.Core.ViewModels.Sub;

public sealed record HistoryPreviewTag(HistoryRecordKey Record, string Name);

public partial class HistoryRecordVM : ObservableObject
{
    public HistoryRecordVM(HistoryRecord record)
    {
        Id = record.ID;
        text = record.Text;
        title = record.Title;
        Type = record.Type;
        filePath = RestoreFilePath(record.FilePath, record.Type, record.Hash);
        Hash = record.Hash;
        TransferDataFile = record.TransferDataFile;
        TransferDataHash = record.TransferDataHash;
        Size = record.Size;
        timestamp = record.Timestamp;
        lastAccessed = record.LastAccessed;
        tags = record.Tags?.ToArray();
        stared = record.Stared;
        pinned = record.Pinned;
        syncState = record.SyncStatus == HistorySyncStatus.LocalOnly ? SyncStatus.LocalOnly :
            record.IsLocalFileReady ? SyncStatus.Synced : SyncStatus.ServerOnly;
        isLocalFileReady = record.IsLocalFileReady;
        previewImage = isLocalFileReady && filePath.Length > 0 ? filePath[0] : null;
        UpdateRelativeTime();
    }

    internal int Id { get; }
    private readonly IThreadDispatcher _threadDispatcher = AppCore.Current.Services.GetRequiredService<IThreadDispatcher>();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewDetails), nameof(GalleryName))]
    private string text;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTitle), nameof(TitleActionText), nameof(PreviewHeading), nameof(GalleryName))]
    private string? title;

    public bool IsFileName => Type is ProfileType.File or ProfileType.Image or ProfileType.Group;
    internal string? OriginalFileName => Path.GetFileName(string.IsNullOrEmpty(Text) ? FilePath.FirstOrDefault() : Text);
    public string GalleryName => !HasTitle && OriginalFileName is { Length: > 0 } name ? name : PreviewHeading;
    public string GallerySize => Size < 0 ? string.Empty : Converter.FormatFileSize(Size);
    public string PreviewHeading => HasTitle ? Title! : Converter.ProfileTypeToLocalizedString(Type);
    public string PreviewDetails => $"{Converter.GetPreviewDetails(this)} · {RelativeTime}";
    public bool HasTitle => !string.IsNullOrEmpty(Title);
    public string TitleActionText => HasTitle ? Strings.HistoryEditTitle : Strings.HistoryAddTitle;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFileName), nameof(PreviewHeading), nameof(PreviewDetails), nameof(GalleryName))]
    private ProfileType type;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewDetails), nameof(GalleryName))]
    private string[] filePath;
    partial void OnFilePathChanged(string[]? oldValue, string[] newValue) => UpdatePreviewImage();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewTags))]
    private string[]? tags;

    public IEnumerable<HistoryPreviewTag> PreviewTags => (Tags ?? []).Select(tag => new HistoryPreviewTag(Key, tag));

    public string Hash { get; set; }
    public string? TransferDataFile { get; set; }
    public string? TransferDataHash { get; set; }
    public HistoryRecordKey Key => new(Type, Hash);
    [ObservableProperty]
    private bool isSelected;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewDetails), nameof(GallerySize))]
    private long size;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FullDateTime))]
    private DateTime timestamp;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FullDateTime))]
    private DateTime lastAccessed;
    [ObservableProperty]
    private bool stared;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FullDateTime))]
    private bool sortByLastAccessed;

    partial void OnSortByLastAccessedChanged(bool oldValue, bool newValue) => UpdateRelativeTime();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewDetails))]
    private string relativeTime = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasQuickActionKeys), nameof(QuickActionShortcutName))]
    private HistoryKeycap[] quickActionKeys = [];
    public bool HasQuickActionKeys => QuickActionKeys.Length != 0;
    public string QuickActionShortcutName => string.Join("+", QuickActionKeys.Select(key => key.Name));

    private DateTime DisplayTime => (SortByLastAccessed ? LastAccessed : Timestamp).ToLocalTime();
    public string FullDateTime => DisplayTime.ToString("yyyy-MM-dd HH:mm:ss");

    public void UpdateRelativeTime() => RelativeTime = FormatRelativeTime(DisplayTime);

    private static string FormatRelativeTime(DateTime time)
    {
        var now = DateTime.Now;
        var diff = now - time;

        if (diff.TotalSeconds < 60)
        {
            return Strings.JustNow;
        }
        else if (diff.TotalMinutes < 60)
        {
            return string.Format(Strings.MinutesAgo, (int)diff.TotalMinutes);
        }
        else if (diff.TotalHours < 24)
        {
            return string.Format(Strings.HoursAgo, (int)diff.TotalHours);
        }
        else if (diff.TotalDays < 30)
        {
            return string.Format(Strings.DaysAgo, (int)diff.TotalDays);
        }
        else if (diff.TotalDays < 365)
        {
            return string.Format(Strings.MonthsAgo, (int)(diff.TotalDays / 30));
        }
        else
        {
            return string.Format(Strings.YearsAgo, (int)(diff.TotalDays / 365));
        }
    }

    [ObservableProperty]
    private bool pinned;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowUploadButton))]
    [NotifyPropertyChangedFor(nameof(ShowDownloadButton))]
    private SyncStatus syncState;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDownloadButton))]
    [NotifyPropertyChangedFor(nameof(ShowDownloadProgress))]
    private bool isDownloading = false;

    [ObservableProperty]
    private double downloadProgress = 0; // 0.0 - 100.0 百分比

    [ObservableProperty]
    private bool isDownloadPending = false;

    // 上传相关属性
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowUploadButton))]
    [NotifyPropertyChangedFor(nameof(ShowUploadProgress))]
    private bool isUploading = false;

    [ObservableProperty]
    private double uploadProgress = 0; // 0.0 - 100.0 百分比

    [ObservableProperty]
    private bool isUploadPending = false;

    public bool ShowUploadButton => SyncState == SyncStatus.LocalOnly && IsLocalFileReady && !IsUploading;
    public bool ShowUploadProgress => IsUploading;

    [ObservableProperty]
    private bool hasError = false;

    [ObservableProperty]
    private string errorMessage = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDownloadButton))]
    [NotifyPropertyChangedFor(nameof(ShowUploadButton))]
    private bool isLocalFileReady;
    partial void OnIsLocalFileReadyChanged(bool oldValue, bool newValue) => UpdatePreviewImage();

    public bool ShowDownloadButton => !IsLocalFileReady && SyncState != SyncStatus.LocalOnly && !IsDownloading;
    public bool ShowDownloadProgress => IsDownloading;

    [ObservableProperty]
    public string? previewImage;

    private void UpdatePreviewImage()
    {
        PreviewImage = IsLocalFileReady && FilePath.Length > 0 ? FilePath[0] : null;
    }

    private Progress<HttpDownloadProgress>? downloadProgressReporter;
    private Progress<HttpDownloadProgress>? uploadProgressReporter;

    internal void DetachProgress()
    {
        SetReporter(ref downloadProgressReporter, null);
        SetReporter(ref uploadProgressReporter, null);
    }

    private void SetReporter(ref Progress<HttpDownloadProgress>? current, Progress<HttpDownloadProgress>? next)
    {
        if (ReferenceEquals(current, next))
            return;

        current?.ProgressChanged -= OnProgressChanged;
        current = next;
        current?.ProgressChanged += OnProgressChanged;
    }

    private void OnProgressChanged(object? sender, HttpDownloadProgress progress)
    {
        if (progress.TotalBytesToReceive is not > 0 || progress.BytesReceived == 0)
            return;

        var percent = 100.0 * progress.BytesReceived / progress.TotalBytesToReceive.Value;
        _ = _threadDispatcher.RunOnMainThreadAsync(() =>
        {
            // A retry or reload can replace the reporter while its callback waits for the UI.
            if (ReferenceEquals(sender, downloadProgressReporter))
            {
                DownloadProgress = percent;
                IsDownloadPending = false;
            }
            else if (ReferenceEquals(sender, uploadProgressReporter))
            {
                UploadProgress = percent;
                IsUploadPending = false;
            }
        });
    }

    internal void UpdateFromTask(TransferTask task)
    {
        var reporter = task.Status == TransferTaskStatus.Running ? task.ProgressReporter : null;
        var waiting = task.IsActive && (reporter is null || task.Progress == 0);
        if (task.Type == TransferType.Download)
        {
            SetReporter(ref downloadProgressReporter, reporter);
            IsDownloading = task.IsActive;
            IsDownloadPending = waiting;
            DownloadProgress = task.Progress;
        }
        else
        {
            SetReporter(ref uploadProgressReporter, reporter);
            IsUploading = task.IsActive;
            IsUploadPending = waiting;
            UploadProgress = task.Progress;
        }

        HasError = task.Status is TransferTaskStatus.Failed or TransferTaskStatus.WaitForRetry;
        ErrorMessage = HasError ? task.ErrorMessage ?? string.Empty : string.Empty;
        if (task.Status == TransferTaskStatus.Completed)
            SyncState = SyncStatus.Synced;
    }

    public HistoryRecord ToHistoryRecord()
    {
        return new HistoryRecord
        {
            ID = Id,
            Text = Text,
            Title = Title,
            Type = Type,
            FilePath = FilePath,
            Hash = Hash,
            TransferDataFile = TransferDataFile,
            TransferDataHash = TransferDataHash,
            Timestamp = Timestamp,
            LastAccessed = LastAccessed,
            Stared = Stared,
            Tags = Tags?.ToArray(),
            Pinned = Pinned,
            IsLocalFileReady = IsLocalFileReady,
            Size = Size
        };
    }

    public void Update(HistoryRecordVM record)
    {
        Text = record.Text;
        Title = record.Title;
        Type = record.Type;
        FilePath = record.FilePath;
        TransferDataFile = record.TransferDataFile;
        TransferDataHash = record.TransferDataHash;
        Size = record.Size;
        Timestamp = record.Timestamp;
        LastAccessed = record.LastAccessed;
        UpdateRelativeTime();
        Stared = record.Stared;
        Tags = record.Tags;
        Pinned = record.Pinned;
        SyncState = record.SyncState;
        IsLocalFileReady = record.IsLocalFileReady;
    }

    public override bool Equals(object? obj) => obj is HistoryRecordVM other && Type == other.Type
        && StringComparer.OrdinalIgnoreCase.Equals(Hash, other.Hash);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Type);
        hash.Add(Hash, StringComparer.OrdinalIgnoreCase);
        return hash.ToHashCode();
    }

    public static bool operator ==(HistoryRecordVM? left, HistoryRecordVM? right) => Equals(left, right);
    public static bool operator !=(HistoryRecordVM? left, HistoryRecordVM? right) => !Equals(left, right);

    private static string[] RestoreFilePath(string[]? persistentPaths, ProfileType type, string hash)
    {
        if (persistentPaths is null || persistentPaths.Length == 0)
        {
            return [];
        }

        var profileEnv = AppCore.Current.Services.GetRequiredService<IProfileEnv>();
        var workingDir = Profile.QueryGetWorkingDir(profileEnv.GetHistoryPersistentDir(), type, hash);
        var restoredPaths = new string[persistentPaths.Length];
        for (int i = 0; i < persistentPaths.Length; i++)
        {
            restoredPaths[i] = Profile.GetFullPath(workingDir, persistentPaths[i]);
        }

        return restoredPaths;
    }
}
