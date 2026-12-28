using CommunityToolkit.Mvvm.ComponentModel;
using SyncClipboard.Core.Models.UserConfigs;
using System.Collections.ObjectModel;

namespace SyncClipboard.Core.ViewModels;

public abstract record HistoryCategoryRequest
{
    public sealed record Edit(HistoryCategory? Rule) : HistoryCategoryRequest;
    public sealed record Delete(HistoryCategory Rule) : HistoryCategoryRequest;
    public static HistoryCategoryRequest Create { get; } = new Edit(null);
}

public sealed class HistoryCategoryRow(HistoryCategoryOption option, bool shown)
{
    public HistoryCategoryOption Option { get; } = option;
    public bool IsShown { get; set; } = shown;
    public HistoryCategoryRequest? Edit { get; } = option.Custom is null ? null : new HistoryCategoryRequest.Edit(option.Custom);
    public HistoryCategoryRequest? Delete { get; } = option.Custom is null ? null : new HistoryCategoryRequest.Delete(option.Custom);
}

public sealed partial class HistoryCategoryManagerViewModel(HistoryCategoriesViewModel categories) : ObservableObject
{
    public HistoryCategoryRequest? Next { get; set; }
    public bool ShowFallback => !Rows.Any(row => row.IsShown);

    [ObservableProperty]
    private ObservableCollection<HistoryCategoryRow> rows = categories.CreateRows();

    [ObservableProperty]
    private bool showTransfers = categories.ShowTransfersButton;

    [ObservableProperty]
    private string error = string.Empty;

    public void SaveLayout()
    {
        try
        {
            categories.SaveLayout(Rows, ShowTransfers);
            Error = string.Empty;
        }
        catch (IOException ex)
        {
            Rows = categories.CreateRows();
            ShowTransfers = categories.ShowTransfersButton;
            Error = ex.Message;
        }
        OnPropertyChanged(nameof(ShowFallback));
    }
}
