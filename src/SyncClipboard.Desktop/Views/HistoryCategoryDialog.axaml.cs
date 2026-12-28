using Avalonia.Threading;
using FluentAvalonia.UI.Controls;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.ViewModels;
using System;

namespace SyncClipboard.Desktop.Views;

public sealed partial class HistoryCategoryDialog : FAContentDialog
{
    protected override Type StyleKeyOverride => typeof(FAContentDialog);

    public HistoryCategoryDialog() => InitializeComponent();

    public HistoryCategoryDialog(HistoryViewModel model, HistoryCategory? rule) : this()
    {
        var editor = model.CreateCategoryEditor(rule);
        DataContext = editor;
        _Heading.Text = rule is not null ? Strings.HistoryCategoryEdit : Strings.HistoryCategoryNew;
        _Tags.IsVisible = editor.Tags.Length > 0;
        _MatchMode.SelectedIndex = editor.MatchAllTags ? 1 : 0;
        Opened += (_, _) => Dispatcher.UIThread.Post(() => _Name.Focus(), DispatcherPriority.Input);
        PrimaryButtonClick += (_, args) =>
        {
            editor.MatchAllTags = _MatchMode.SelectedIndex == 1;
            try
            {
                model.Categories.Save(editor);
            }
            catch (Exception ex)
            {
                args.Cancel = true;
                _Error.Text = ex.Message;
                _Error.IsVisible = true;
            }
        };
    }
}
