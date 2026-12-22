using CommunityToolkit.Mvvm.ComponentModel;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.ViewModels.Sub;
using System.ComponentModel;

namespace SyncClipboard.Core.ViewModels;

public partial class ServiceStatusViewModel(IThreadDispatcher dispatcher) : ObservableObject
{
    public BindingList<ServiceStatus> StatusList { get; } = [];

    internal ServiceStatus GetOrAdd(string name)
    {
        var item = StatusList.FirstOrDefault(item => item.Name == name);
        if (item is null)
        {
            item = new ServiceStatus { Name = name };
            StatusList.Add(item);
        }
        return item;
    }

    public void SetStatusString(string name, string statusStr, bool? error = null)
    {
        dispatcher.RunOnMainThreadAsync(() =>
        {
            var item = GetOrAdd(name);
            item.IsError = error ?? item.IsError;
            item.StatusString = statusStr;
        });
    }
}
