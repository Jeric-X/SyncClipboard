using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.ViewModels;
using System;

namespace SyncClipboard.WinUI3.Views;

public sealed partial class HistoryCategoryDialog : ContentDialog
{
    public HistoryCategoryDialog(HistoryViewModel model, HistoryCategory? rule)
    {
        InitializeComponent();
        var editor = model.CreateCategoryEditor(rule);
        DataContext = editor;
        _Heading.Text = rule is not null ? Strings.HistoryCategoryEdit : Strings.HistoryCategoryNew;
        _Tags.Visibility = editor.Tags.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _MatchMode.SelectedIndex = editor.MatchAllTags ? 1 : 0;
        Opened += (_, _) => _Name.Focus(FocusState.Programmatic);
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
                _Error.Visibility = Visibility.Visible;
            }
        };
    }

    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("BackgroundElement") is FrameworkElement background)
            background.HorizontalAlignment = HorizontalAlignment.Stretch;
        if (GetTemplateChild("Title") is ContentControl title)
        {
            title.HorizontalAlignment = HorizontalAlignment.Stretch;
            title.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        }
    }
}
