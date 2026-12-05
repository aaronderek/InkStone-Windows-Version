using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using InkStone.App.Controls;
using InkStone.App.Models;
using InkStone.App.Native;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI;

namespace InkStone.App.Views;

public sealed partial class GalleryView : UserControl
{
    private enum NavMode
    {
        All,
        Templates,
        Locked,
        Stack,
    }

    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".inkstone", ".psd", ".png", ".jpg", ".jpeg", ".tif", ".tiff", ".bmp", ".webp",
    };

    private StudioViewModel? _viewModel;
    private NavMode _navMode = NavMode.All;
    private Guid? _selectedStackId;
    private bool _syncingNav;
    private readonly List<NavigationViewItemBase> _stackMenuItems = [];
    private readonly CanvasSpec _templateSpec = new();
    private bool _syncingTemplate;
    private bool _galleryActionInProgress;
    private bool _refreshQueued;
    private bool _pendingFullRefresh;
    private bool _dirtyWhileHidden;

    public GalleryView()
    {
        InitializeComponent();
        ArtworkGridView.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(OnArtworkKeyDown), handledEventsToo: true);
        ActualThemeChanged += (_, _) =>
        {
            if (_viewModel?.IsGalleryVisible == true) QueueRefresh(full: true);
            else _dirtyWhileHidden = true;
        };
        SyncTemplatePanelFromSpec();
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
                _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            }
            _viewModel = value;
            if (_viewModel != null)
            {
                _viewModel.StateSynced += OnViewModelStateSynced;
                _viewModel.PropertyChanged += OnViewModelPropertyChanged;
                if (_viewModel.IsGalleryVisible) QueueRefresh(full: true);
                else _dirtyWhileHidden = true;
            }
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_viewModel?.IsGalleryVisible == true)
        {
            if (_dirtyWhileHidden || ArtworkGridView.Items.Count == 0) RefreshUI();
        }
        else
        {
            _dirtyWhileHidden = true;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(StudioViewModel.IsGalleryVisible) && _viewModel?.IsGalleryVisible == true && _dirtyWhileHidden)
        {
            QueueRefresh(full: true);
        }
    }

    private void OnViewModelStateSynced()
    {
        if (_viewModel?.IsGalleryVisible != true)
        {
            _dirtyWhileHidden = true;
            return;
        }
        QueueRefresh(full: true);
    }

    private void QueueRefresh(bool full)
    {
        if (full) _pendingFullRefresh = true;
        if (_refreshQueued) return;
        _refreshQueued = DispatcherQueue.TryEnqueue(() =>
        {
            bool runFull = _pendingFullRefresh;
            _refreshQueued = false;
            _pendingFullRefresh = false;
            if (_viewModel?.IsGalleryVisible != true)
            {
                _dirtyWhileHidden = true;
                return;
            }
            _dirtyWhileHidden = false;
            if (runFull) RefreshUI();
            else RefreshContentOnly();
        });
    }

    public void FocusSearch()
    {
        if (!GalleryNavView.IsPaneOpen)
        {
            GalleryNavView.IsPaneOpen = true;
        }
        InlineSearchBox.Focus(FocusState.Programmatic);
    }

    private void ClearSearchQuery()
    {
        InlineSearchBox.Text = string.Empty;
        RefreshContentOnly();
    }

    internal void RefreshUI()
    {
        if (_viewModel == null) return;
        if (!_viewModel.IsGalleryVisible)
        {
            _dirtyWhileHidden = true;
            return;
        }
        _dirtyWhileHidden = false;
        SyncNavigationPane();
        RefreshContentOnly();
    }

    private void SyncNavigationPane()
    {
        if (_viewModel == null) return;
        _syncingNav = true;

        var projects = AllGalleryProjects(_viewModel).ToList();
        AllCountBadge.Value = projects.Count;
        LockedCountBadge.Value = projects.Count(p => p.IsLocked);

        foreach (var item in _stackMenuItems)
        {
            GalleryNavView.MenuItems.Remove(item);
        }
        _stackMenuItems.Clear();

        if (_viewModel.GalleryStacks.Count == 0)
        {
            var emptyStackHint = new NavigationViewItem
            {
                Content = "暂无作品堆叠",
                IsEnabled = false,
                SelectsOnInvoked = false,
                Icon = new FontIcon
                {
                    Glyph = "\uF168",
                    FontFamily = ResolveSymbolFontFamily(),
                },
            };
            AutomationProperties.SetName(emptyStackHint, "暂无作品堆叠");
            GalleryNavView.MenuItems.Add(emptyStackHint);
            _stackMenuItems.Add(emptyStackHint);
            if (_navMode == NavMode.Stack)
            {
                _navMode = NavMode.All;
                _selectedStackId = null;
            }
        }
        else
        {
            bool foundSelectedStack = false;
            foreach (var stack in _viewModel.GalleryStacks)
            {
                var stackItem = new NavigationViewItem
                {
                    Content = stack.Title,
                    Tag = stack.Id,
                    Icon = new FontIcon
                    {
                        Glyph = "\uE8B7",
                        FontFamily = ResolveSymbolFontFamily(),
                    },
                    InfoBadge = new InfoBadge { Value = stack.Children.Count },
                };
                AutomationProperties.SetAutomationId(stackItem, $"GalleryNavStack_{stack.Id:N}");
                AutomationProperties.SetName(stackItem, $"{stack.Title}，{stack.Children.Count} 幅作品");
                GalleryNavView.MenuItems.Add(stackItem);
                _stackMenuItems.Add(stackItem);
                if (_navMode == NavMode.Stack && _selectedStackId == stack.Id)
                {
                    GalleryNavView.SelectedItem = stackItem;
                    foundSelectedStack = true;
                }
            }
            if (_navMode == NavMode.Stack && !foundSelectedStack)
            {
                _navMode = NavMode.All;
                _selectedStackId = null;
            }
        }

        if (_navMode != NavMode.Stack)
        {
            GalleryNavView.SelectedItem = _navMode switch
            {
                NavMode.Templates => TemplatesNavItem,
                NavMode.Locked => LockedNavItem,
                _ => AllNavItem,
            };
        }

        _syncingNav = false;
    }

    private static FontFamily ResolveSymbolFontFamily() =>
        Application.Current.Resources.TryGetValue("SymbolThemeFontFamily", out object? res) && res is FontFamily family
            ? family
            : new FontFamily("Segoe Fluent Icons");

    internal void RefreshContentOnly()
    {
        if (_viewModel == null) return;
        if (!_viewModel.IsGalleryVisible)
        {
            _dirtyWhileHidden = true;
            return;
        }
        _dirtyWhileHidden = false;

        SortButton.Visibility = _navMode == NavMode.Templates ? Visibility.Collapsed : Visibility.Visible;
        SortButton.Label = _viewModel.GallerySort.Title();

        ArtworkModePanel.Visibility = _navMode == NavMode.Templates ? Visibility.Collapsed : Visibility.Visible;
        TemplatesModePanel.Visibility = _navMode == NavMode.Templates ? Visibility.Visible : Visibility.Collapsed;

        if (_navMode == NavMode.Templates)
        {
            PageHeaderTitle.Text = "新建与模板";
            PageHeaderSubtitle.Text = "选择模板，或在右侧调整画布属性";
            RebuildTemplatesCatalogue();
        }
        else
        {
            RebuildArtworkGrid();
        }
    }

    private static IEnumerable<GalleryProjectModel> AllGalleryProjects(StudioViewModel viewModel) =>
        viewModel.GalleryProjects.Concat(viewModel.GalleryStacks.SelectMany(stack => stack.Children)).DistinctBy(project => project.Id);

    private void RebuildArtworkGrid()
    {
        if (_viewModel == null) return;

        string query = InlineSearchBox.Text.Trim();
        GalleryStackModel? activeStack = _navMode == NavMode.Stack && _selectedStackId.HasValue
            ? _viewModel.GalleryStacks.FirstOrDefault(s => s.Id == _selectedStackId.Value)
            : null;

        IEnumerable<GalleryProjectModel> source = _navMode == NavMode.Stack
            ? activeStack?.Children ?? Enumerable.Empty<GalleryProjectModel>()
            : AllGalleryProjects(_viewModel);

        var filtered = source
            .Where(p => _navMode != NavMode.Locked || p.IsLocked)
            .Where(p => string.IsNullOrEmpty(query) || p.Title.Contains(query, StringComparison.OrdinalIgnoreCase));
        var sorted = _viewModel.GallerySort switch
        {
            InkLibrarySort.CreatedDesc => filtered.OrderByDescending(p => p.CreatedAt),
            InkLibrarySort.NameAsc => filtered.OrderBy(p => p.Title, StringComparer.OrdinalIgnoreCase),
            InkLibrarySort.SizeDesc => filtered.OrderByDescending(p => (long)p.Width * p.Height).ThenByDescending(p => p.ModifiedAt),
            _ => filtered.OrderByDescending(p => p.ModifiedAt),
        };
        var items = sorted.ThenBy(p => p.Id).ToList();

        PageHeaderTitle.Text = _navMode switch
        {
            NavMode.Locked => "已锁定",
            NavMode.Stack => activeStack?.Title ?? "作品堆叠",
            _ => "全部作品",
        };
        PageHeaderSubtitle.Text = $"{items.Count} 幅作品 · 按{_viewModel.GallerySort.Title()}排序";

        ArtworkGridView.Items.Clear();
        foreach (var project in items)
        {
            ArtworkGridView.Items.Add(CreateArtworkCard(project));
        }

        if (items.Count == 0)
        {
            EmptyStatePanel.Visibility = Visibility.Visible;
            if (!string.IsNullOrEmpty(query))
            {
                EmptyIcon.Glyph = "\uE721";
                EmptyTitleText.Text = $"未找到“{query}”";
                EmptySubtitleText.Text = "尝试更换关键词，或清除搜索查看全部作品";
                EmptyPrimaryButton.Content = "清除搜索";
                EmptySecondaryButton.Visibility = Visibility.Collapsed;
            }
            else if (_navMode == NavMode.Locked)
            {
                EmptyIcon.Glyph = "\uE72E";
                EmptyTitleText.Text = "暂无已锁定作品";
                EmptySubtitleText.Text = "右键点击作品，选择“锁定作品”以保护它。";
                EmptyPrimaryButton.Content = "新建画布";
                EmptySecondaryButton.Visibility = Visibility.Visible;
            }
            else
            {
                EmptyIcon.Glyph = "\uE790";
                EmptyTitleText.Text = "开始创作第一幅作品";
                EmptySubtitleText.Text = "从模板新建一块画布，或直接拖入 PSD、PNG、JPEG 文件";
                EmptyPrimaryButton.Content = "新建画布";
                EmptySecondaryButton.Visibility = Visibility.Visible;
            }
        }
        else
        {
            EmptyStatePanel.Visibility = Visibility.Collapsed;
        }
    }

    private GridViewItem CreateArtworkCard(GalleryProjectModel project)
    {
        var coverContainer = new Grid
        {
            Width = 228,
            Height = 168,
            CornerRadius = new CornerRadius(12),
            Background = PanelThemeHelper.GetBrush(this, "CardSurfaceBrush"),
            BorderBrush = PanelThemeHelper.GetBrush(this, "CardBorderBrush"),
            BorderThickness = new Thickness(1),
        };

        if (project.IsLocked)
        {
            var secondaryText = PanelThemeHelper.GetBrush(this, "InspectorSecondaryTextBrush");
            var status = new TextBlock { Text = "已锁定", FontSize = 12, Foreground = secondaryText };
            AutomationProperties.SetAutomationId(status, "GalleryLockedPlaceholder");
            coverContainer.Children.Add(new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Spacing = 8,
                Children =
                {
                    new FontIcon { Glyph = "\uE72E", FontSize = 26, Foreground = secondaryText },
                    status,
                },
            });
        }
        else if (!string.IsNullOrEmpty(project.ThumbnailPath) && File.Exists(project.ThumbnailPath))
        {
            coverContainer.Children.Add(new Image
            {
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Source = new BitmapImage { DecodePixelWidth = 512, UriSource = new Uri(project.ThumbnailPath) },
            });
        }

        var titleText = new TextBlock
        {
            Text = project.Title,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        string rel = project.ModifiedAt.LocalDateTime.ToString("g", CultureInfo.CurrentCulture);
        var metaText = new TextBlock
        {
            Text = $"{project.Width}×{project.Height} · {project.ColorSpace.Title()} · {rel}",
            FontSize = 11,
            Foreground = PanelThemeHelper.GetBrush(this, "InspectorSecondaryTextBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var root = new StackPanel
        {
            Width = 228,
            Spacing = 6,
            Children = { coverContainer, titleText, metaText },
        };

        ToolTipService.SetToolTip(root, $"{project.Title} · {project.DimensionsSummary} · {project.ColorSpace.Title()}");

        var item = new GridViewItem
        {
            Content = root,
            Tag = project,
            ContextFlyout = BuildProjectContextMenu(project),
        };
        AutomationProperties.SetAutomationId(item, $"GalleryArtwork_{project.Id:N}");
        string lockStatus = project.IsLocked ? "已锁定，" : string.Empty;
        AutomationProperties.SetName(item, $"{project.Title}，{lockStatus}{project.Width} 乘 {project.Height} 像素，{project.ColorSpace.Title()}");
        return item;
    }

    private MenuFlyout BuildProjectContextMenu(GalleryProjectModel project)
    {
        var flyout = new MenuFlyout();

        flyout.Items.Add(ProjectMenuItem("打开", "GalleryProjectOpen", model => model.OpenGalleryProjectAsync(project.Id)));
        flyout.Items.Add(ProjectMenuItem("重命名…", "GalleryProjectRename", model => PromptRenameProjectAsync(model, project)));
        flyout.Items.Add(ProjectMenuItem("复制作品", "GalleryProjectDuplicate", model => model.DuplicateGalleryProjectAsync(project.Id)));
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(ProjectMenuItem(project.IsLocked ? "取消锁定" : "锁定作品", "GalleryProjectToggleLock",
            model => model.SetGalleryProjectLockedAsync(project.Id, !project.IsLocked)));
        flyout.Items.Add(ProjectMenuItem("删除作品…", "GalleryProjectDelete", model => PromptDeleteProjectAsync(model, project)));
        return flyout;
    }

    private MenuFlyoutItem ProjectMenuItem(string label, string automationId, Func<StudioViewModel, Task<bool>> action)
    {
        var item = new MenuFlyoutItem { Text = label };
        AutomationProperties.SetAutomationId(item, automationId);
        item.Click += async (_, _) => await RunGalleryActionAsync(action);
        return item;
    }

    private void RebuildTemplatesCatalogue()
    {
        if (_viewModel == null) return;
        TemplatesGroupsHost.Children.Clear();

        string query = InlineSearchBox.Text.Trim();
        var tokens = query.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);

        int totalMatches = 0;
        foreach (var group in _viewModel.TemplateGroups)
        {
            var matched = group.Presets.Where(preset =>
            {
                if (tokens.Length == 0) return true;
                string haystack = $"{preset.Title} {preset.Category} {group.Title} {preset.Width}x{preset.Height} {preset.Dpi} DPI {preset.ColorSpace.Title()}";
                return tokens.All(t => haystack.Contains(t, StringComparison.OrdinalIgnoreCase));
            }).ToList();

            if (matched.Count == 0) continue;
            totalMatches += matched.Count;

            var header = new Grid { Margin = new Thickness(0, 4, 0, 4) };
            header.Children.Add(new TextBlock
            {
                Text = group.Title,
                Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"],
            });
            header.Children.Add(new TextBlock
            {
                Text = $"{matched.Count} 个模板",
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = PanelThemeHelper.GetBrush(this, "InspectorSecondaryTextBrush"),
            });

            var wrap = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            var gridWrap = new GridView
            {
                SelectionMode = ListViewSelectionMode.Single,
                IsItemClickEnabled = true,
            };
            gridWrap.ItemClick += (_, args) =>
            {
                if (args.ClickedItem is GridViewItem gvi && gvi.Tag is CanvasPresetModel p)
                {
                    ApplyTemplatePreset(p);
                }
            };
            gridWrap.DoubleTapped += (_, _) =>
            {
                if (gridWrap.SelectedItem is GridViewItem gvi && gvi.Tag is CanvasPresetModel p)
                {
                    ApplyTemplatePreset(p);
                    CreateTemplateCanvas();
                }
            };

            foreach (var preset in matched)
            {
                var card = new StackPanel { Width = 148, Spacing = 4 };
                double aspect = preset.Width / (double)Math.Max(1, preset.Height);
                double pw = aspect >= 1.3 ? 110 : 84 * aspect;
                double ph = aspect >= 1.3 ? 110 / aspect : 84;
                pw = Math.Max(24, Math.Round(pw));
                ph = Math.Max(24, Math.Round(ph));

                card.Children.Add(new Grid
                {
                    Height = 96,
                    Children =
                    {
                        new Border
                        {
                            Width = pw,
                            Height = ph,
                            CornerRadius = new CornerRadius(4),
                            Background = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255)),
                            BorderBrush = new SolidColorBrush(Color.FromArgb(64, 0, 0, 0)),
                            BorderThickness = new Thickness(1),
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center,
                            Child = new TextBlock
                            {
                                Text = group.ShowsDimensions ? $"{preset.Width}×{preset.Height}" : preset.Category,
                                FontSize = 10,
                                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                                Foreground = new SolidColorBrush(Color.FromArgb(255, 38, 64, 115)),
                                HorizontalAlignment = HorizontalAlignment.Center,
                                VerticalAlignment = VerticalAlignment.Center,
                            },
                        },
                    },
                });
                card.Children.Add(new TextBlock
                {
                    Text = preset.Title,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    FontSize = 12.5,
                    HorizontalAlignment = HorizontalAlignment.Center,
                });
                card.Children.Add(new TextBlock
                {
                    Text = $"{preset.Width} × {preset.Height}",
                    FontSize = 11,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Foreground = PanelThemeHelper.GetBrush(this, "InspectorSecondaryTextBrush"),
                });

                var gvi = new GridViewItem
                {
                    Content = card,
                    Tag = preset,
                    Padding = new Thickness(6),
                    Margin = new Thickness(4),
                    CornerRadius = new CornerRadius(10),
                };
                AutomationProperties.SetName(gvi, $"{preset.Title}，{preset.Width} 乘 {preset.Height} 像素");
                gridWrap.Items.Add(gvi);
            }

            TemplatesGroupsHost.Children.Add(header);
            TemplatesGroupsHost.Children.Add(gridWrap);
        }

        if (totalMatches == 0)
        {
            TemplatesGroupsHost.Children.Add(new TextBlock
            {
                Text = "未找到匹配的模板，试试模板名称、类别、尺寸或 DPI",
                Foreground = PanelThemeHelper.GetBrush(this, "InspectorSecondaryTextBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 48, 0, 0),
            });
        }
    }

    private void ApplyTemplatePreset(CanvasPresetModel preset)
    {
        _templateSpec.Width = preset.Width;
        _templateSpec.Height = preset.Height;
        _templateSpec.Dpi = preset.Dpi;
        _templateSpec.ColorSpace = preset.ColorSpace;
        SyncTemplatePanelFromSpec();
    }

    private void SyncTemplatePanelFromSpec()
    {
        _syncingTemplate = true;
        TplWidthBox.Text = _templateSpec.Width.ToString(CultureInfo.InvariantCulture);
        TplHeightBox.Text = _templateSpec.Height.ToString(CultureInfo.InvariantCulture);
        TplDpiBox.Text = _templateSpec.Dpi.ToString(CultureInfo.InvariantCulture);
        TplColorSpaceCombo.SelectedIndex = (int)_templateSpec.ColorSpace;
        TplTitleBox.Text = _templateSpec.Title;
        _syncingTemplate = false;

        TplPortraitToggle.IsChecked = _templateSpec.Height >= _templateSpec.Width;
        TplLandscapeToggle.IsChecked = _templateSpec.Width > _templateSpec.Height;
        TplWhitePaperToggle.IsChecked = _templateSpec.Paper;
        TplTransparentPaperToggle.IsChecked = !_templateSpec.Paper;
        TplDpi72Btn.IsChecked = _templateSpec.Dpi == 72;
        TplDpi144Btn.IsChecked = _templateSpec.Dpi == 144;
        TplDpi300Btn.IsChecked = _templateSpec.Dpi == 300;

        bool valid = _templateSpec.Width is >= 1 and <= 8192 && _templateSpec.Height is >= 1 and <= 8192 && _templateSpec.Dpi is >= 1 and <= 2400;
        TplCreateButton.IsEnabled = valid;
        if (valid)
        {
            double mib = _templateSpec.RawSingleLayerBytes / (1024.0 * 1024.0);
            double iw = _templateSpec.Width / (double)_templateSpec.Dpi;
            double ih = _templateSpec.Height / (double)_templateSpec.Dpi;
            TplReadoutPrimary.Text = $"单层铺满 {mib:F1} MiB · {iw:F1} × {ih:F1} 英寸";
            TplReadoutSecondary.Text = $"{iw * 2.54:F1} × {ih * 2.54:F1} cm · {_templateSpec.ColorSpace.Title()} · {(_templateSpec.Paper ? "白色纸张" : "透明画布")}";
        }
        else
        {
            TplReadoutPrimary.Text = "宽高须在 1–8192 px，DPI 1–2400";
            TplReadoutSecondary.Text = string.Empty;
        }
    }

    private void CreateTemplateCanvas()
    {
        if (_viewModel == null) return;
        string clean = TplTitleBox.Text.Trim();
        _templateSpec.Title = string.IsNullOrEmpty(clean) ? "未命名作品" : clean;
        _ = _viewModel.CreateNewDocumentAsync(new CanvasSpec
        {
            Title = _templateSpec.Title,
            Width = _templateSpec.Width,
            Height = _templateSpec.Height,
            Dpi = _templateSpec.Dpi,
            ColorSpace = _templateSpec.ColorSpace,
            Paper = _templateSpec.Paper,
        });
    }

    private async Task RunGalleryActionAsync(Func<StudioViewModel, Task<bool>> action)
    {
        if (_viewModel is not { } viewModel || _galleryActionInProgress) return;
        _galleryActionInProgress = true;
        try
        {
            if (await action(viewModel)) RefreshUI();
        }
        finally
        {
            _galleryActionInProgress = false;
        }
    }

    private async Task<bool> PromptRenameProjectAsync(StudioViewModel viewModel, GalleryProjectModel project)
    {
        if (XamlRoot == null) return false;
        var box = new TextBox
        {
            Text = project.Title,
            SelectionStart = 0,
            SelectionLength = project.Title.Length,
        };
        AutomationProperties.SetName(box, "新作品名称");

        var dlg = new ContentDialog
        {
            Title = "重命名作品",
            Content = box,
            PrimaryButtonText = "确定",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        AutomationProperties.SetAutomationId(dlg, "GalleryProjectRenameDialog");
        return await dlg.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(box.Text) &&
            await viewModel.RenameGalleryProjectAsync(project.Id, box.Text);
    }

    private async Task<bool> PromptDeleteProjectAsync(StudioViewModel viewModel, GalleryProjectModel project)
    {
        if (XamlRoot == null) return false;
        var dlg = new ContentDialog
        {
            Title = $"确定删除“{project.Title}”？",
            Content = "作品文件与缩略图将从作品库中永久移除，此操作无法撤销。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        AutomationProperties.SetAutomationId(dlg, "GalleryProjectDeleteDialog");
        return await dlg.ShowAsync() == ContentDialogResult.Primary && await viewModel.DeleteGalleryProjectAsync(project.Id);
    }

    private async void OnImportClick(object sender, RoutedEventArgs e) => await RunGalleryActionAsync(async viewModel =>
    {
        var picker = new FileOpenPicker
        {
            ViewMode = PickerViewMode.Thumbnail,
            SuggestedStartLocation = PickerLocationId.PicturesLibrary,
        };
        foreach (string ext in SupportedExtensions)
        {
            picker.FileTypeFilter.Add(ext);
        }

        var files = await ModalPickerHost.PickMultipleFilesAsync(picker, source: this, fallback: App.MainWindowInstance);
        if (files == null || files.Count == 0) return false;
        await ImportArtworkFilesAsync(viewModel, files);
        return true;
    });

    private static async Task ImportArtworkFilesAsync(StudioViewModel viewModel, IEnumerable<StorageFile> files)
    {
        foreach (var file in files)
        {
            if (SupportedExtensions.Contains(Path.GetExtension(file.Path)))
                await viewModel.ImportExternalFileAsync(file.Path);
        }
    }

    private void OnNewCanvasClick(object sender, RoutedEventArgs e)
    {
        _navMode = NavMode.Templates;
        _selectedStackId = null;
        RefreshUI();
    }

    private void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_syncingNav) return;
        if (args.SelectedItem is NavigationViewItem item)
        {
            if (item.Tag is Guid stackId)
            {
                _navMode = NavMode.Stack;
                _selectedStackId = stackId;
                RefreshContentOnly();
                return;
            }

            string? tag = item.Tag?.ToString();
            _selectedStackId = null;
            _navMode = tag switch
            {
                "templates" => NavMode.Templates,
                "locked" => NavMode.Locked,
                _ => NavMode.All,
            };
            RefreshContentOnly();
        }
    }

    private async void OnNavItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (!ReferenceEquals(args.InvokedItemContainer, VaultSettingsNavItem)) return;
        await RunGalleryActionAsync(async viewModel =>
        {
            await viewModel.ManageGalleryVaultAsync();
            return true;
        });
    }

    private void OnSortMenuItemClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel != null && sender is MenuFlyoutItem item && int.TryParse(item.Tag?.ToString(), out int idx))
        {
            _viewModel.SetGallerySort((InkLibrarySort)idx);
            RefreshUI();
        }
    }

    private void OnSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args) => RefreshContentOnly();

    private void OnSearchQuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args) => RefreshContentOnly();

    private void OnSearchBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape && !string.IsNullOrEmpty(InlineSearchBox.Text))
        {
            ClearSearchQuery();
            e.Handled = true;
        }
    }

    private GalleryProjectModel? ArtworkFromSource(object source)
    {
        for (var element = source as DependencyObject;
             element != null && element != ArtworkGridView;
             element = VisualTreeHelper.GetParent(element))
        {
            if (element is GridViewItem { Tag: GalleryProjectModel project }) return project;
        }
        return null;
    }

    private async void OnArtworkDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (ArtworkFromSource(e.OriginalSource) is not { } project) return;
        e.Handled = true;
        await RunGalleryActionAsync(viewModel => viewModel.OpenGalleryProjectAsync(project.Id));
    }

    private void OnEmptyPrimaryClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(InlineSearchBox.Text))
        {
            ClearSearchQuery();
        }
        else
        {
            _navMode = NavMode.Templates;
            _selectedStackId = null;
            RefreshUI();
        }
    }

    private async void OnArtworkKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.Enter or VirtualKey.Delete) ||
            ArtworkFromSource(e.OriginalSource) is not { } project || e.KeyStatus.WasKeyDown)
            return;
        e.Handled = true;
        if (e.Key == VirtualKey.Enter)
        {
            await RunGalleryActionAsync(viewModel => viewModel.OpenGalleryProjectAsync(project.Id));
        }
        else
        {
            await RunGalleryActionAsync(viewModel => PromptDeleteProjectAsync(viewModel, project));
        }
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
        }
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var deferral = e.GetDeferral();
        e.Handled = true;
        IReadOnlyList<IStorageItem> items;
        try
        {
            items = await e.DataView.GetStorageItemsAsync();
        }
        finally
        {
            deferral.Complete();
        }
        await RunGalleryActionAsync(async viewModel =>
        {
            await ImportArtworkFilesAsync(viewModel, items.OfType<StorageFile>());
            return true;
        });
    }

    private void OnTemplateOrientationClick(object sender, RoutedEventArgs e)
    {
        bool portrait = ReferenceEquals(sender, TplPortraitToggle);
        if ((portrait && _templateSpec.Width > _templateSpec.Height) || (!portrait && _templateSpec.Height > _templateSpec.Width))
        {
            (_templateSpec.Width, _templateSpec.Height) = (_templateSpec.Height, _templateSpec.Width);
        }
        SyncTemplatePanelFromSpec();
    }

    private void OnTemplateSwapClick(object sender, RoutedEventArgs e)
    {
        (_templateSpec.Width, _templateSpec.Height) = (_templateSpec.Height, _templateSpec.Width);
        SyncTemplatePanelFromSpec();
    }

    private void OnTemplateFieldChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingTemplate) return;
        if (int.TryParse(TplWidthBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int w) && w > 0)
            _templateSpec.Width = w;
        if (int.TryParse(TplHeightBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int h) && h > 0)
            _templateSpec.Height = h;
        if (int.TryParse(TplDpiBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int d) && d > 0)
            _templateSpec.Dpi = d;
        SyncTemplatePanelFromSpec();
    }

    private void OnTemplateDpiPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton btn && int.TryParse(btn.Tag?.ToString(), out int dpi))
        {
            _templateSpec.Dpi = dpi;
            SyncTemplatePanelFromSpec();
        }
    }

    private void OnTemplateColorSpaceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingTemplate || TplColorSpaceCombo.SelectedIndex < 0) return;
        _templateSpec.ColorSpace = (InkColorSpace)Math.Clamp(TplColorSpaceCombo.SelectedIndex, 0, 2);
        SyncTemplatePanelFromSpec();
    }

    private void OnTemplatePaperClick(object sender, RoutedEventArgs e)
    {
        _templateSpec.Paper = ReferenceEquals(sender, TplWhitePaperToggle);
        SyncTemplatePanelFromSpec();
    }

    private void OnTemplateTitleChanged(object sender, TextChangedEventArgs e)
    {
        if (!_syncingTemplate) _templateSpec.Title = TplTitleBox.Text;
    }

    private void OnTemplateCancelClick(object sender, RoutedEventArgs e)
    {
        _navMode = NavMode.All;
        RefreshUI();
    }

    private void OnTemplateCreateClick(object sender, RoutedEventArgs e) => CreateTemplateCanvas();
}
