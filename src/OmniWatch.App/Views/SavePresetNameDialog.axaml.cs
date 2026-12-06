using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace OmniWatch.App.Views;

public partial class SavePresetNameDialog : Window
{
    public string? PresetName { get; private set; }

    public SavePresetNameDialog()
    {
        InitializeComponent();
    }

    public SavePresetNameDialog(string suggestedName, int distinctSiteCount, int assignedSlotCount) : this()
    {
        SummaryText.Text =
            $"目前畫面已混排 {distinctSiteCount} 個站點（共 {assignedSlotCount} 路通道），" +
            $"將另存為獨立的「多點整合站點」而不影響原基本站點設定：";
        NameInputBox.Text = suggestedName;

        Opened += (_, _) =>
        {
            NameInputBox.Focus();
            NameInputBox.SelectAll();
        };

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                TryConfirm();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                PresetName = null;
                Close();
                e.Handled = true;
            }
        };
    }

    private void OnConfirmClick(object? sender, RoutedEventArgs e) => TryConfirm();

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        PresetName = null;
        Close();
    }

    private void TryConfirm()
    {
        var text = NameInputBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            ErrorText.Text = "請輸入整合站點名稱";
            ErrorText.IsVisible = true;
            NameInputBox.Focus();
            return;
        }

        PresetName = text;
        Close();
    }
}
