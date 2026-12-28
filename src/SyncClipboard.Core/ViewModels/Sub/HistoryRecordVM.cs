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
        id = record.ID;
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

    private HistoryRecordVM() : this(new HistoryRecord())
    {
    }

    private readonly int id;
    private readonly IThreadDispatcher _threadDispatcher = AppCore.Current.Services.GetRequiredService<IThreadDispatcher>();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewDetails))]
    private string text;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTitle), nameof(GalleryCaption))]
    [NotifyPropertyChangedFor(nameof(TitleActionText), nameof(PreviewHeading))]
    private string? title;

    public string GalleryCaption => HasTitle ? Title! : RelativeTime;
    public string PreviewHeading => HasTitle ? Title! : Converter.ProfileTypeToLocalizedString(Type);
    public string PreviewDetails => $"{Converter.GetPreviewDetails(this)} · {RelativeTime}";
    public bool HasTitle => !string.IsNullOrEmpty(Title);
    public string TitleActionText => HasTitle ? Strings.HistoryEditTitle : Strings.HistoryAddTitle;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewHeading), nameof(PreviewDetails))]
    private ProfileType type;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewDetails))]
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
    [NotifyPropertyChangedFor(nameof(PreviewDetails))]
    private long size;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RelativeTime))]
    private DateTime timestamp;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RelativeTime))]
    private DateTime lastAccessed;
    [ObservableProperty]
    private bool stared;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RelativeTime))]
    [NotifyPropertyChangedFor(nameof(FullDateTime))]
    private bool sortByLastAccessed;

    partial void OnSortByLastAccessedChanged(bool oldValue, bool newValue) => UpdateRelativeTime();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GalleryCaption), nameof(PreviewDetails))]
    private string relativeTime = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasQuickActionKeys), nameof(QuickActionShortcutName))]
    private HistoryKeycap[] quickActionKeys = [];
    public bool HasQuickActionKeys => QuickActionKeys.Length != 0;
    public string QuickActionShortcutName => string.Join("+", QuickActionKeys.Select(key => key.Name));

    public string FullDateTime
    {
        get
        {
            var time = SortByLastAccessed ? LastAccessed : Timestamp;
            var localTime = time.Kind == DateTimeKind.Utc ? time.ToLocalTime() : time;
            return localTime.ToString("yyyy-MM-dd HH:mm:ss");
        }
    }

    public void UpdateRelativeTime()
    {
        var time = SortByLastAccessed ? LastAccessed : Timestamp;
        var localTime = time.Kind == DateTimeKind.Utc ? time.ToLocalTime() : time;
        RelativeTime = FormatRelativeTime(localTime);
    }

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

    private Progress<HttpDownloadProgress>? downloadProgressReporter = null;
    private Progress<HttpDownloadProgress>? uploadProgressReporter = null;

    internal void UnsubscribeDownloadProgress()
    {
        downloadProgressReporter?.ProgressChanged -= OnDownloadProgressChanged;
        downloadProgressReporter = null;
    }

    internal void UnsubscribeUploadProgress()
    {
        uploadProgressReporter?.ProgressChanged -= OnUploadProgressChanged;
        uploadProgressReporter = null;
    }

    internal void SubscribeDownloadProgress(Progress<HttpDownloadProgress> progress)
    {
        downloadProgressReporter = progress;
        downloadProgressReporter.ProgressChanged += OnDownloadProgressChanged;
    }

    internal void SubscribeUploadProgress(Progress<HttpDownloadProgress> progress)
    {
        uploadProgressReporter = progress;
        uploadProgressReporter.ProgressChanged += OnUploadProgressChanged;
    }

    private void OnDownloadProgressChanged(object? sender, HttpDownloadProgress p)
    {
        double progressValue = 0;
        if (p.TotalBytesToReceive.HasValue && p.TotalBytesToReceive.Value > 0)
        {
            progressValue = (double)p.BytesReceived / p.TotalBytesToReceive.Value * 100.0;
        }
        _threadDispatcher.RunOnMainThreadAsync(() =>
        {
            if (progressValue != 0)
            {
                DownloadProgress = progressValue;
                IsDownloadPending = false;
            }
        });
    }

    private void OnUploadProgressChanged(object? sender, HttpDownloadProgress p)
    {
        double progressValue = 0;
        if (p.TotalBytesToReceive.HasValue && p.TotalBytesToReceive.Value > 0)
        {
            progressValue = (double)p.BytesReceived / p.TotalBytesToReceive.Value * 100.0;
        }
        _threadDispatcher.RunOnMainThreadAsync(() =>
        {
            if (progressValue != 0)
            {
                UploadProgress = progressValue;
                IsUploadPending = false;
            }
        });
    }

    internal void UpdateFromTask(TransferTask task)
    {
        if (task.Type == TransferType.Download)
        {
            UnsubscribeDownloadProgress();
        }
        else if (task.Type == TransferType.Upload)
        {
            UnsubscribeUploadProgress();
        }

        var isPending = task.Status == TransferTaskStatus.Pending ||
                        task.Status == TransferTaskStatus.WaitForRetry;
        var isWorking = task.Status == TransferTaskStatus.Running || isPending;
        if (task.Type == TransferType.Download)
        {
            IsDownloading = isWorking;
            IsDownloadPending = isWorking;
            DownloadProgress = task.Progress;
        }
        else
        {
            IsUploading = isWorking;
            IsUploadPending = isWorking;
            UploadProgress = task.Progress;
        }

        HasError = false;
        if (task.Status == TransferTaskStatus.Failed || task.Status == TransferTaskStatus.WaitForRetry)
        {
            HasError = true;
            ErrorMessage = task.ErrorMessage ?? string.Empty;
        }
        else if (task.Status == TransferTaskStatus.Completed)
        {
            SyncState = SyncStatus.Synced;
        }

        if (task.Status == TransferTaskStatus.Running)
        {
            if (task.Type == TransferType.Download)
            {
                SubscribeDownloadProgress(task.ProgressReporter);
            }
            else
            {
                SubscribeUploadProgress(task.ProgressReporter);
            }
        }
    }

    public HistoryRecord ToHistoryRecord()
    {
        return new HistoryRecord
        {
            ID = id,
            Text = Text,
            Title = Title,
            Type = Type,
            FilePath = FilePath,
            Hash = Hash,
            TransferDataFile = TransferDataFile,
            TransferDataHash = TransferDataHash,
            Timestamp = Timestamp,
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
        FilePath = RestoreFilePath(record.FilePath, record.Type, record.Hash);
        TransferDataFile = record.TransferDataFile;
        TransferDataHash = record.TransferDataHash;
        // Hash = record.Hash;
        Size = record.Size;
        Timestamp = record.Timestamp;
        Stared = record.Stared;
        Tags = record.Tags?.ToArray();
        Pinned = record.Pinned;
        SyncState = record.SyncState;
        // IsDownloading = record.IsDownloading;
        // DownloadProgress = record.DownloadProgress;
        // IsDownloadPending = record.IsDownloadPending;
        // IsUploading = record.IsUploading;
        // UploadProgress = record.UploadProgress;
        // IsUploadPending = record.IsUploadPending;
        // HasError = record.HasError;
        // ErrorMessage = record.ErrorMessage;
        IsLocalFileReady = record.IsLocalFileReady;
    }

    public override bool Equals(object? obj)
    {
        if (obj is not HistoryRecordVM other)
        {
            return false;
        }

        if (Type != other.Type)
        {
            return false;
        }

        return string.Equals(Hash, other.Hash, StringComparison.OrdinalIgnoreCase);
    }

    public override int GetHashCode()
    {
        return HashCode.Combine(Type, Hash);
    }

    public static bool operator ==(HistoryRecordVM? left, HistoryRecordVM? right)
    {
        if (ReferenceEquals(left, right))
            return true;
        if (left is null || right is null)
            return false;
        return left.Equals(right);
    }

    public static bool operator !=(HistoryRecordVM? left, HistoryRecordVM? right)
    {
        return !(left == right);
    }

    private static string[] RestoreFilePath(string[]? persistentPaths, ProfileType type, string hash)
    {
        var profileEnv = AppCore.Current.Services.GetRequiredService<IProfileEnv>();
        if (persistentPaths is null || persistentPaths.Length == 0)
        {
            return [];
        }

        var workingDir = Profile.QueryGetWorkingDir(profileEnv.GetHistoryPersistentDir(), type, hash);
        var restoredPaths = new string[persistentPaths.Length];
        for (int i = 0; i < persistentPaths.Length; i++)
        {
            restoredPaths[i] = Profile.GetFullPath(workingDir, persistentPaths[i]);
        }

        return restoredPaths;
    }

    /// <summary>
    /// 创建当前对象的深拷贝
    /// </summary>
    public HistoryRecordVM DeepCopy()
    {
        var copy = new HistoryRecordVM
        {
            Text = this.Text,
            Title = this.Title,
            Type = this.Type,
            FilePath = this.FilePath,
            Hash = this.Hash,
            TransferDataFile = this.TransferDataFile,
            TransferDataHash = this.TransferDataHash,
            Size = this.Size,
            Timestamp = this.Timestamp,
            Stared = this.Stared,
            Tags = this.Tags?.ToArray(),
            Pinned = this.Pinned,
            SyncState = this.SyncState,
            IsDownloading = this.IsDownloading,
            DownloadProgress = this.DownloadProgress,
            IsDownloadPending = this.IsDownloadPending,
            IsUploading = this.IsUploading,
            UploadProgress = this.UploadProgress,
            IsUploadPending = this.IsUploadPending,
            HasError = this.HasError,
            ErrorMessage = this.ErrorMessage,
            IsLocalFileReady = this.IsLocalFileReady,
            SortByLastAccessed = this.SortByLastAccessed
        };

        return copy;
    }
}
