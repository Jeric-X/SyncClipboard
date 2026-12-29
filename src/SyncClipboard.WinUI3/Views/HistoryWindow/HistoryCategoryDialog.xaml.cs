using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SyncClipboard.Core.ViewModels;

namespace SyncClipboard.WinUI3.Views;

public sealed partial class HistoryCategoryDialog : ContentDialog
{
    public HistoryCategoryDialog(HistoryCategoryEditorViewModel editor)
    {
        InitializeComponent();
        DataContext = editor;
        _Heading.Text = editor.Title;
        _Tags.Visibility = editor.Tags.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _MatchMode.SelectedIndex = editor.MatchAllTags ? 1 : 0;
        Opened += (_, _) => _Name.Focus(FocusState.Programmatic);
        PrimaryButtonClick += (_, args) =>
        {
            editor.MatchAllTags = _MatchMode.SelectedIndex == 1;
            args.Cancel = !editor.TrySave();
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
