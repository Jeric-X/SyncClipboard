using Avalonia.Threading;
using FluentAvalonia.UI.Controls;
using SyncClipboard.Core.ViewModels;
using System;

namespace SyncClipboard.Desktop.Views;

public sealed partial class HistoryCategoryDialog : FAContentDialog
{
    protected override Type StyleKeyOverride => typeof(FAContentDialog);

    public HistoryCategoryDialog() => InitializeComponent();

    public HistoryCategoryDialog(HistoryCategoryEditorViewModel editor) : this()
    {
        DataContext = editor;
        _Heading.Text = editor.Title;
        _Tags.IsVisible = editor.Tags.Length > 0;
        _MatchMode.SelectedIndex = editor.MatchAllTags ? 1 : 0;
        Opened += (_, _) => Dispatcher.UIThread.Post(() => _Name.Focus(), DispatcherPriority.Input);
        PrimaryButtonClick += (_, args) =>
        {
            editor.MatchAllTags = _MatchMode.SelectedIndex == 1;
            args.Cancel = !editor.TrySave();
        };
    }
}
