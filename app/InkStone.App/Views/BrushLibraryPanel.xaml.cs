using System;
using System.Collections.Generic;
using System.Linq;
using InkStone.App.Controls;
using InkStone.App.Models;
using InkStone.App.Native;
using InkStone.App.Shortcuts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace InkStone.App.Views;

public sealed partial class BrushLibraryPanel : UserControl
{
    private static readonly InkBrushPresetGroup[] GroupOrder =
    [
        InkBrushPresetGroup.Painting,
        InkBrushPresetGroup.Sketching,
        InkBrushPresetGroup.Texture,
        InkBrushPresetGroup.Custom,
    ];

    private sealed record PresetRow(Button Button, TextBlock Title, FontIcon SelectionIcon);

    private sealed record LibraryRow(string Title, InkBrushPresetGroup Group, string Path = "",
        int Depth = 0, bool Expanded = false, BrushPresetModel? Preset = null, bool Empty = false);
    private readonly HashSet<string> _expandedFolders = new(StringComparer.OrdinalIgnoreCase);
    private List<LibraryRow> _rows = [];
    private long _catalogRevision;
    private readonly Dictionary<string, PresetRow> _visibleRows = new(StringComparer.Ordinal);
    private StudioViewModel? _viewModel;
    private string? _selectedPresetId;
    private bool _isEraserMode;
    private bool _syncQueued;
    private bool _searchExpanded;

    public BrushLibraryPanel()
    {
        InitializeComponent();
        ActualThemeChanged += (_, _) =>
        {
            if (IsLoaded) RebuildList();
        };
    }

    public StudioViewModel? ViewModel
    {
        get => _viewModel;
        set
        {
            if (ReferenceEquals(_viewModel, value)) return;
            if (_viewModel != null)
            {
                _viewModel.StateSynced -= OnViewModelStateSynced;
                _viewModel.ShortcutsDisplayChanged -= OnShortcutsDisplayChanged;
            }
            _viewModel = value;
            if (IsLoaded)
            {
                if (_viewModel != null)
                {
                    _viewModel.StateSynced += OnViewModelStateSynced;
                    _viewModel.ShortcutsDisplayChanged += OnShortcutsDisplayChanged;
                }
                UpdateShortcutTooltips();
                RebuildList();
            }
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_viewModel != null)
        {
            _viewModel.StateSynced -= OnViewModelStateSynced;
            _viewModel.StateSynced += OnViewModelStateSynced;
            _viewModel.ShortcutsDisplayChanged -= OnShortcutsDisplayChanged;
            _viewModel.ShortcutsDisplayChanged += OnShortcutsDisplayChanged;
        }
        UpdateShortcutTooltips();
        RebuildList();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_viewModel != null)
        {
            _viewModel.StateSynced -= OnViewModelStateSynced;
            _viewModel.ShortcutsDisplayChanged -= OnShortcutsDisplayChanged;
        }
    }

    private void OnShortcutsDisplayChanged()
    {
        if (!IsLoaded) return;
        DispatcherQueue.TryEnqueue(UpdateShortcutTooltips);
    }

    private void UpdateShortcutTooltips()
    {
        ToolTipService.SetToolTip(
            SyncEraserButton,
            ColorSwatch.FormatDynamicTooltipWithParens(_viewModel, "将橡皮擦同步为当前画笔", ShortcutAction.EraserSyncToCurrentBrush));
        ToolTipService.SetToolTip(
            SearchOpenButton,
            ColorSwatch.FormatDynamicTooltipWithParens(_viewModel, "搜索笔刷", ShortcutAction.EditSearch));
    }

    private void OnViewModelStateSynced()
    {
        if (_syncQueued || !IsLoaded) return;
        _syncQueued = DispatcherQueue.TryEnqueue(() =>
        {
            _syncQueued = false;
            if (!IsLoaded || _viewModel == null) return;

            bool isEraser = _viewModel.ActiveTool == InkTool.Eraser;
            if (_catalogRevision != _viewModel.BrushCatalogRevision)
            {
                RebuildList();
            }
            else if (_selectedPresetId != _viewModel.ActivePresetId || _isEraserMode != isEraser)
            {
                UpdateSelection();
            }
        });
    }

    private void UpdateSelection()
    {
        if (_viewModel == null) return;
        if (_selectedPresetId is { } previous && _visibleRows.TryGetValue(previous, out var oldRow))
        {
            SetRowSelected(oldRow, false);
        }
        _selectedPresetId = _viewModel.ActivePresetId;
        if (_visibleRows.TryGetValue(_selectedPresetId, out var newRow))
        {
            SetRowSelected(newRow, true);
        }

        _isEraserMode = _viewModel.ActiveTool == InkTool.Eraser;
        EraserContextBanner.Visibility = _isEraserMode ? Visibility.Visible : Visibility.Collapsed;
        MenuResetItem.Text = _isEraserMode ? "重置当前橡皮参数" : "重置当前笔刷参数";
        ToolTipService.SetToolTip(
            SavePresetButton,
            _isEraserMode ? "将当前橡皮擦参数保存为新笔刷" : "保存当前画笔及其参数");

        Visibility manageCustom = _viewModel.SelectedPreset is { IsFactory: false } ? Visibility.Visible : Visibility.Collapsed;
        MenuCustomSep.Visibility = manageCustom;
        MenuRenameItem.Visibility = manageCustom;
        MenuDeleteItem.Visibility = manageCustom;
        MenuMoveItem.Visibility = manageCustom;
    }

    private void OnSyncEraserClick(object sender, RoutedEventArgs e)
    {
        _viewModel?.SyncEraserToCurrentBrush();
        _viewModel?.RequestFocusCanvas();
    }

    private void SetRowSelected(PresetRow row, bool selected)
    {
        row.Button.Background = PanelThemeHelper.GetBrush(this, selected ? "LayerSelectedBrush" : "SubtleFillColorTransparentBrush");
        row.Title.FontWeight = selected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
        row.SelectionIcon.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
    }

    public void FocusSearch()
    {
        if (!_searchExpanded)
        {
            _searchExpanded = true;
            SearchOpenButton.Visibility = Visibility.Collapsed;
            SearchBox.Visibility = Visibility.Visible;
            SavePresetLabel.Visibility = Visibility.Collapsed;
        }
        SearchBox.Focus(FocusState.Programmatic);
        SearchBox.SelectAll();
    }

    private void DismissSearch()
    {
        if (!_searchExpanded) return;
        _searchExpanded = false;
        SearchBox.Visibility = Visibility.Collapsed;
        SearchOpenButton.Visibility = Visibility.Visible;
        SavePresetLabel.Visibility = Visibility.Visible;
        SearchBox.Text = string.Empty;
        if (_viewModel != null) _viewModel.BrushSearchQuery = string.Empty;
        RebuildList();
    }

    private void RebuildList()
    {
        _rows = [];
        _visibleRows.Clear();
        if (_viewModel == null)
        {
            FoldersHost.ItemsSource = _rows;
            return;
        }
        _catalogRevision = _viewModel.BrushCatalogRevision;
        string query = _searchExpanded ? SearchBox.Text.Trim() : string.Empty;
        var presets = _viewModel.BrushPresets;
        if (query.Length != 0)
        {
            foreach (var p in presets.Where(p => p.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                         p.Folder.Contains(query, StringComparison.OrdinalIgnoreCase)))
                _rows.Add(new(p.Title, p.Group, Preset: p));
        }
        else
        {
            foreach (var group in GroupOrder)
            {
                bool expanded = _viewModel.ExpandedBrushGroups.Contains(group);
                _rows.Add(new(group.Title(), group, Expanded: expanded));
                if (!expanded) continue;
                var members = presets.Where(p => p.Group == group).ToList();
                if (members.Count == 0) _rows.Add(new("尚未保存笔刷", group, Depth: 1, Empty: true));
                else AppendFolderContents(group, "", 1, members);
            }
        }
        EmptySearchText.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        FoldersHost.ItemsSource = _rows;
        UpdateSelection();
    }

    private void AppendFolderContents(InkBrushPresetGroup group, string prefix, int depth, List<BrushPresetModel> members)
    {
        // Only descend into open folders. Collapsed brush packs do not allocate rows or previews.
        var children = new SortedDictionary<string, List<BrushPresetModel>>(StringComparer.OrdinalIgnoreCase);
        foreach (var preset in members)
        {
            if (preset.Folder.Length <= prefix.Length)
            {
                _rows.Add(new(preset.Title, group, Depth: depth, Preset: preset));
                continue;
            }
            int end = preset.Folder.IndexOf('/', prefix.Length);
            string name = end < 0 ? preset.Folder[prefix.Length..] : preset.Folder[prefix.Length..end];
            if (!children.TryGetValue(name, out var list)) children[name] = list = [];
            list.Add(preset);
        }
        foreach (var (name, contents) in children)
        {
            string path = prefix + name;
            bool expanded = _expandedFolders.Contains(path);
            _rows.Add(new(name, group, path, depth, expanded));
            if (expanded) AppendFolderContents(group, path + "/", depth + 1, contents);
        }
    }

    private void OnRowPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        var host = (ContentControl)args.Element;
        var row = _rows[args.Index];
        host.Margin = new Thickness(Math.Min(row.Depth, 5) * 8, 0, 0, 0);
        host.Tag = row.Preset?.Id;
        if (row.Preset is { } preset) host.Content = CreatePresetRow(preset);
        else if (row.Empty) host.Content = new TextBlock { Text = row.Title, FontSize = 12, Margin = new Thickness(12, 4, 0, 4) };
        else host.Content = CreateFolderButton(row);
    }

    private void OnRowClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        var host = (ContentControl)args.Element;
        if (host.Tag is string id && _visibleRows.TryGetValue(id, out var row) && ReferenceEquals(row.Button, host.Content))
            _visibleRows.Remove(id);
        host.Content = host.Tag = null;
    }

    private Button CreateFolderButton(LibraryRow row)
    {
        var folderBtn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(6, 5, 6, 5),
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children =
                {
                    new FontIcon
                    {
                        Glyph = row.Expanded ? "\uE70D" : "\uE76C",
                        FontFamily = (FontFamily)Application.Current.Resources["SymbolThemeFontFamily"],
                        FontSize = 10,
                        Foreground = PanelThemeHelper.GetBrush(this, "InspectorSecondaryTextBrush"),
                    },
                    new FontIcon
                    {
                        Glyph = "\uE8B7",
                        FontFamily = (FontFamily)Application.Current.Resources["SymbolThemeFontFamily"],
                        FontSize = 13,
                        Foreground = PanelThemeHelper.GetBrush(this, "InspectorSecondaryTextBrush"),
                    },
                    new TextBlock
                    {
                        Text = row.Title,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        FontSize = 12,
                    },
                },
            },
        };
        AutomationProperties.SetName(folderBtn, $"{row.Title}分组");
        folderBtn.Click += (_, _) =>
        {
            if (_viewModel == null) return;
            if (row.Depth == 0)
            {
                if (!_viewModel.ExpandedBrushGroups.Add(row.Group)) _viewModel.ExpandedBrushGroups.Remove(row.Group);
                _viewModel.ScheduleWorkspaceSave();
            }
            else if (!_expandedFolders.Add(row.Path)) _expandedFolders.Remove(row.Path);
            RebuildList();
        };
        return folderBtn;
    }

    private Button CreatePresetRow(BrushPresetModel preset)
    {
        bool isSelected = _viewModel?.ActivePresetId == preset.Id;

        var rowGrid = new Grid { ColumnSpacing = 6, Height = 32 };
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(122) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });

        var titleText = new TextBlock
        {
            Text = preset.Title,
            FontSize = 12,
            FontWeight = isSelected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Grid.SetColumn(titleText, 0);
        rowGrid.Children.Add(titleText);

        var preview = new BrushPreviewControl
        {
            ViewModel = _viewModel,
            Preset = preset,
            RenderWidth = 244,
            RenderHeight = 52,
            Height = 26,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(preview, 1);
        rowGrid.Children.Add(preview);

        var check = new FontIcon
        {
            Glyph = "\uE73E",
            FontFamily = (FontFamily)Application.Current.Resources["SymbolThemeFontFamily"],
            FontSize = 11,
            Foreground = PanelThemeHelper.GetBrush(this, "AccentTextFillColorPrimaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            Visibility = isSelected ? Visibility.Visible : Visibility.Collapsed,
        };
        Grid.SetColumn(check, 2);
        rowGrid.Children.Add(check);

        var btn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(12, 3, 8, 3),
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(0),
            Background = isSelected
                ? PanelThemeHelper.GetBrush(this, "LayerSelectedBrush")
                : PanelThemeHelper.GetBrush(this, "SubtleFillColorTransparentBrush"),
            Content = rowGrid,
        };
        ToolTipService.SetToolTip(btn, $"{preset.Title} · {(int)MathF.Round(preset.Size)} px");
        AutomationProperties.SetName(btn, preset.Title);
        if (preset.IsFactory)
        {
            AutomationProperties.SetAutomationId(btn, $"BrushPreset_{preset.Id}");
        }

        btn.Click += (_, _) =>
        {
            RevealFolder(preset);
            _viewModel?.SelectBrushPreset(preset.Id);
            if (!_searchExpanded)
            {
                _viewModel?.RequestFocusCanvas();
                return;
            }
            DismissSearch();
            int index = _rows.FindIndex(row => row.Preset?.Id == preset.Id);
            if (index < 0) return;
            var item = FoldersHost.GetOrCreateElement(index);
            // A virtualized item needs measured bounds before it can be scrolled into view.
            item.UpdateLayout();
            item.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0.5, AnimationDesired = false });
            _viewModel?.RequestFocusCanvas();
        };

        if (!preset.IsFactory)
        {
            var menu = new MenuFlyout();
            var renameItem = new MenuFlyoutItem { Text = "重命名…" };
            renameItem.Click += (_, _) => PromptRenameBrush(preset);
            var delItem = new MenuFlyoutItem { Text = "删除笔刷…" };
            delItem.Click += (_, _) => PromptDeleteBrush(preset);
            menu.Items.Add(renameItem);
            var moveItem = new MenuFlyoutItem { Text = "移动到文件夹…" };
            moveItem.Click += (_, _) => PromptMoveBrush(preset);
            menu.Items.Add(moveItem);
            menu.Items.Add(delItem);
            btn.ContextFlyout = menu;
        }

        _visibleRows[preset.Id] = new PresetRow(btn, titleText, check);
        return btn;
    }

    private async void OnSaveNewBrushClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel == null || XamlRoot == null) return;
        string defaultName = $"{_viewModel.SelectedPresetTitle} 副本";
        var box = new TextBox
        {
            Text = defaultName,
            SelectionStart = 0,
            SelectionLength = defaultName.Length,
        };
        AutomationProperties.SetName(box, "笔刷名称");

        var dlg = new ContentDialog
        {
            Title = "存为新笔刷",
            Content = box,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await dlg.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(box.Text))
        {
            _viewModel.ExpandedBrushGroups.Add(InkBrushPresetGroup.Custom);
            string? id = _viewModel.SaveCurrentBrushAsCustom(box.Text);
            if (!string.IsNullOrEmpty(id))
            {
                _viewModel.SelectBrushPreset(id);
            }
            DismissSearch();
        }
    }

    private async void PromptRenameBrush(BrushPresetModel preset)
    {
        if (_viewModel == null || XamlRoot == null) return;
        var box = new TextBox
        {
            Text = preset.Title,
            SelectionStart = 0,
            SelectionLength = preset.Title.Length,
        };
        AutomationProperties.SetName(box, "笔刷名称");

        var dlg = new ContentDialog
        {
            Title = "重命名笔刷",
            Content = box,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await dlg.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(box.Text))
        {
            _viewModel.RenameCustomBrush(preset.Id, box.Text);
        }
    }

    private void OnMoveCustomClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel?.SelectedPreset is { IsFactory: false } preset) PromptMoveBrush(preset);
    }

    private async void PromptMoveBrush(BrushPresetModel preset)
    {
        if (_viewModel == null || XamlRoot == null) return;
        var folders = _viewModel.BrushPresets.Select(p => p.Folder).Where(f => f.Length != 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var box = new AutoSuggestBox { Text = preset.Folder, PlaceholderText = "例如：人物/线稿", Header = "文件夹路径（留空移至自定义根目录）" };
        box.TextChanged += (_, args) =>
        {
            if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
                box.ItemsSource = folders.Where(f => f.Contains(box.Text, StringComparison.OrdinalIgnoreCase)).ToArray();
        };
        box.SuggestionChosen += (_, args) => box.Text = (string)args.SelectedItem;
        var dialog = new ContentDialog
        {
            Title = $"移动“{preset.Title}”", Content = box, PrimaryButtonText = "移动",
            CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary, XamlRoot = XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        _viewModel.MoveCustomBrush(preset, box.Text);
        RevealFolder(preset);
        RebuildList();
    }

    private void RevealFolder(BrushPresetModel preset)
    {
        _viewModel?.ExpandedBrushGroups.Add(preset.Group);
        string path = "";
        foreach (var name in preset.Folder.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            path = path.Length == 0 ? name : path + "/" + name;
            _expandedFolders.Add(path);
        }
    }

    private async void PromptDeleteBrush(BrushPresetModel preset)
    {
        if (_viewModel == null || XamlRoot == null) return;
        var dlg = new ContentDialog
        {
            Title = $"删除“{preset.Title}”？",
            Content = "此自定义笔刷将被永久移除。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        if (await dlg.ShowAsync() == ContentDialogResult.Primary)
        {
            _viewModel.DeleteCustomBrush(preset.Id);
        }
    }

    private void OnResetPresetClick(object sender, RoutedEventArgs e) => _viewModel?.ResetCurrentBrushPreset();

    private void OnRenameCustomClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel?.SelectedPreset is { IsFactory: false } p) PromptRenameBrush(p);
    }

    private void OnDeleteCustomClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel?.SelectedPreset is { IsFactory: false } p) PromptDeleteBrush(p);
    }

    private void OnSearchOpenClick(object sender, RoutedEventArgs e) => FocusSearch();

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_searchExpanded) return;
        if (_viewModel != null)
        {
            _viewModel.BrushSearchQuery = SearchBox.Text;
        }
        if (IsLoaded) RebuildList();
    }

    private void OnSearchBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            DismissSearch();
            SearchOpenButton.Focus(FocusState.Keyboard);
            e.Handled = true;
        }
    }

    private void OnSearchBoxLostFocus(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(SearchBox.Text))
        {
            DismissSearch();
        }
    }
}
