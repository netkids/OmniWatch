using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using OmniWatch.App.Controls;
using OmniWatch.Core.Models;

namespace OmniWatch.App.Views;

public partial class SiteGroupDialog : Window
{
    private readonly LayoutPreset _preset;
    private readonly List<DvrEndpoint> _endpoints;
    private readonly List<SelectedSlotItem> _selectedItems = [];

    public LayoutPreset? Result { get; private set; }

    public SiteGroupDialog() : this(new LayoutPreset(), []) { }

    public SiteGroupDialog(LayoutPreset preset, IEnumerable<DvrEndpoint> endpoints)
    {
        InitializeComponent();
        _preset = preset;
        _endpoints = endpoints.ToList();

        NameBox.Text = preset.Name;
        AllowDragCheck.IsChecked = preset.AllowDragReorder;

        PopulateGridModeComboBox();
        SelectGridModeBox(preset.AutoFitGrid ? "Auto" : preset.GridMode.ToString());

        // Load existing assignments in slot order
        foreach (var assign in preset.Slots.OrderBy(s => s.SlotIndex))
        {
            var ep = _endpoints.FirstOrDefault(e => e.Id == assign.EndpointId);
            if (ep is null) continue;
            _selectedItems.Add(new SelectedSlotItem(ep.Id, ep.DisplayLabel, assign.ChannelIndex));
        }

        BuildSourceDvrCards();
        RefreshSelectedList();
    }

    private void PopulateGridModeComboBox()
    {
        foreach (var def in GridLayoutHelper.SelectableLayouts)
        {
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                VerticalAlignment = VerticalAlignment.Center
            };
            row.Children.Add(new LayoutIconControl
            {
                LayoutMode = def.Mode,
                Width = 24,
                Height = 16,
                VerticalAlignment = VerticalAlignment.Center
            });
            row.Children.Add(new TextBlock
            {
                Text = def.DisplayName,
                VerticalAlignment = VerticalAlignment.Center
            });

            GridModeBox.Items.Add(new ComboBoxItem
            {
                Tag = def.Mode.ToString(),
                Content = row
            });
        }
    }

    private void SelectGridModeBox(string tag)
    {
        for (var i = 0; i < GridModeBox.Items.Count; i++)
        {
            if (GridModeBox.Items[i] is ComboBoxItem item && string.Equals(item.Tag?.ToString(), tag, StringComparison.Ordinal))
            {
                GridModeBox.SelectedIndex = i;
                return;
            }
        }
        GridModeBox.SelectedIndex = 0;
    }

    private void BuildSourceDvrCards()
    {
        DvrSourcePanel.Children.Clear();
        foreach (var ep in _endpoints)
        {
            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            var titleTb = new TextBlock
            {
                Text = $"{ep.DisplayLabel} ({ep.ChannelCount} 路)",
                FontWeight = FontWeight.SemiBold,
                Foreground = Brush.Parse("#F1F5F9"),
                VerticalAlignment = VerticalAlignment.Center
            };
            titleTb[!TextBlock.FontSizeProperty] = new DynamicResourceExtension("FontSizeMd");
            header.Children.Add(titleTb);

            var addAllBtn = new Button
            {
                Content = "+ 加入全部",
                Classes = { "accent" },
                Padding = new Thickness(8, 3)
            };
            addAllBtn[!Button.FontSizeProperty] = new DynamicResourceExtension("FontSizeSm");
            Grid.SetColumn(addAllBtn, 1);
            addAllBtn.Click += (_, _) =>
            {
                for (var ch = 0; ch < ep.ChannelCount && _selectedItems.Count < 36; ch++)
                {
                    if (!_selectedItems.Any(x => x.EndpointId == ep.Id && x.ChannelIndex == ch))
                        _selectedItems.Add(new SelectedSlotItem(ep.Id, ep.DisplayLabel, ch));
                }
                RefreshSelectedList();
            };
            header.Children.Add(addAllBtn);

            var wrap = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            for (var ch = 0; ch < Math.Clamp(ep.ChannelCount, 1, 36); ch++)
            {
                var chIdx = ch;
                var chBtn = new Button
                {
                    Content = $"CH{chIdx + 1:D2}",
                    Classes = { "tool" },
                    MinWidth = 58,
                    Margin = new Thickness(2),
                    Padding = new Thickness(6, 3),
                    HorizontalContentAlignment = HorizontalAlignment.Center
                };
                chBtn[!Button.FontSizeProperty] = new DynamicResourceExtension("FontSizeSm");
                chBtn.Click += (_, _) =>
                {
                    if (_selectedItems.Count >= 36) return;
                    _selectedItems.Add(new SelectedSlotItem(ep.Id, ep.DisplayLabel, chIdx));
                    RefreshSelectedList();
                };
                wrap.Children.Add(chBtn);
            }

            var card = new Border
            {
                Background = Brush.Parse("#0E1420"),
                BorderBrush = Brush.Parse("#1E293B"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8),
                Child = new StackPanel { Children = { header, wrap } }
            };
            DvrSourcePanel.Children.Add(card);
        }
    }

    private void RefreshSelectedList()
    {
        var prevIdx = SelectedListBox.SelectedIndex;
        SelectedListBox.ItemsSource = _selectedItems
            .Select((item, i) => $"#{i + 1:D2}  {item.EndpointName} · CH{item.ChannelIndex + 1:D2}")
            .ToList();

        if (prevIdx >= 0 && prevIdx < _selectedItems.Count)
            SelectedListBox.SelectedIndex = prevIdx;

        SelectedCountHeader.Text = $"已整合通道順序 ({_selectedItems.Count} / 36)";
        var recommended = GridLayoutHelper.RecommendForChannelCount(Math.Max(1, _selectedItems.Count));
        RecommendLabel.Text = $"建議切割：{GridLayoutHelper.ToDisplayName(recommended)}";
    }

    private void OnMoveUpClick(object? sender, RoutedEventArgs e)
    {
        var idx = SelectedListBox.SelectedIndex;
        if (idx <= 0 || idx >= _selectedItems.Count) return;
        (_selectedItems[idx - 1], _selectedItems[idx]) = (_selectedItems[idx], _selectedItems[idx - 1]);
        RefreshSelectedList();
        SelectedListBox.SelectedIndex = idx - 1;
    }

    private void OnMoveDownClick(object? sender, RoutedEventArgs e)
    {
        var idx = SelectedListBox.SelectedIndex;
        if (idx < 0 || idx >= _selectedItems.Count - 1) return;
        (_selectedItems[idx + 1], _selectedItems[idx]) = (_selectedItems[idx], _selectedItems[idx + 1]);
        RefreshSelectedList();
        SelectedListBox.SelectedIndex = idx + 1;
    }

    private void OnRemoveSelectedClick(object? sender, RoutedEventArgs e)
    {
        var idx = SelectedListBox.SelectedIndex;
        if (idx < 0 || idx >= _selectedItems.Count) return;
        _selectedItems.RemoveAt(idx);
        RefreshSelectedList();
    }

    private void OnClearAllSelectedClick(object? sender, RoutedEventArgs e)
    {
        _selectedItems.Clear();
        RefreshSelectedList();
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        Result = null;
        Close();
    }

    private void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        var selectedTag = (GridModeBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Auto";
        var autoFit = selectedTag == "Auto";
        var gridMode = autoFit
            ? GridLayoutHelper.RecommendForChannelCount(Math.Max(1, _selectedItems.Count))
            : Enum.TryParse<GridLayoutMode>(selectedTag, out var parsed)
                ? parsed
                : GridLayoutHelper.RecommendForChannelCount(Math.Max(1, _selectedItems.Count));

        var name = NameBox.Text?.Trim();
        _preset.Name = string.IsNullOrWhiteSpace(name)
            ? $"多點整合 ({GridLayoutHelper.ToDisplayName(gridMode)})"
            : name;
        _preset.AutoFitGrid = autoFit;
        _preset.GridMode = gridMode;
        _preset.AllowDragReorder = AllowDragCheck.IsChecked == true;
        _preset.Slots = _selectedItems
            .Select((item, i) => new LayoutSlotAssignment
            {
                SlotIndex = i,
                EndpointId = item.EndpointId,
                ChannelIndex = item.ChannelIndex
            })
            .ToList();

        Result = _preset;
        Close();
    }

    private sealed record SelectedSlotItem(string EndpointId, string EndpointName, int ChannelIndex);
}
