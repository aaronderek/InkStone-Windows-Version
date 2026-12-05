using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using InkStone.App.Controls;
using InkStone.App.Models;
using InkStone.App.Native;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace InkStone.App.Views;

public sealed partial class NewCanvasDialog : ContentDialog
{
    private const int MaxCanvasSide = 8192;
    private const int MaxDpi = 2400;

    private readonly List<CanvasPresetModel> _presets = [];
    private readonly bool _editPropertiesMode;
    private bool _syncing;

    public NewCanvasDialog(StudioViewModel viewModel, CanvasSpec? initial = null, bool editPropertiesMode = false)
    {
        InitializeComponent();
        _editPropertiesMode = editPropertiesMode;

        ResultSpec = initial != null
            ? new CanvasSpec
            {
                Title = initial.Title,
                Width = initial.Width,
                Height = initial.Height,
                Dpi = initial.Dpi,
                ColorSpace = initial.ColorSpace,
                Paper = initial.Paper,
            }
            : new CanvasSpec();

        if (editPropertiesMode)
        {
            Title = "画布属性";
            DialogHeaderSubtitle.Text = "查看画布规格并修改作品标题";
            EditModeHeaderSubtitle.Text = "查看当前画布规格并修改作品标题（画布尺寸、分辨率与色彩空间在创建后保持不变）";
            EditModeHeaderSubtitle.Visibility = Visibility.Visible;
            PrimaryButtonText = "保存标题";
            AutomationProperties.SetName(this, "画布属性对话框");

            PresetsPane.Visibility = Visibility.Collapsed;
            PresetsColumn.Width = new GridLength(0);
            InspectorColumn.Width = new GridLength(1, GridUnitType.Star);
            RootDialogGrid.ColumnSpacing = 0;
            RootDialogGrid.Width = 340;
            RootDialogGrid.Height = double.NaN;
            Resources["ContentDialogMinWidth"] = 380.0;
            Resources["ContentDialogMaxWidth"] = 420.0;

            PortraitToggle.IsEnabled = false;
            LandscapeToggle.IsEnabled = false;
            SwapDimensionsButton.IsEnabled = false;
            WidthBox.IsEnabled = false;
            HeightBox.IsEnabled = false;
            Dpi72Btn.IsEnabled = false;
            Dpi144Btn.IsEnabled = false;
            Dpi300Btn.IsEnabled = false;
            DpiBox.IsEnabled = false;
            ColorSpaceCombo.IsEnabled = false;
            WhitePaperToggle.IsEnabled = false;
            TransparentPaperToggle.IsEnabled = false;
            Loaded += (_, _) =>
            {
                TitleBox.Focus(FocusState.Programmatic);
                TitleBox.SelectAll();
            };
        }
        else
        {
            Title = "新建画布";
            DialogHeaderSubtitle.Text = "从常用预设开始，或在右侧精确设置画布规格";
            PrimaryButtonText = "创建画布";
        }

        if (!editPropertiesMode)
        {
            foreach (var group in viewModel.TemplateGroups)
            {
                foreach (var p in group.Presets)
                {
                    if (_presets.All(existing => existing.Id != p.Id))
                    {
                        _presets.Add(p);
                    }
                }
            }

            PresetCountText.Text = $"{_presets.Count} 项";
            ActualThemeChanged += (_, _) => BuildPresetCards();
            BuildPresetCards();
        }
        SyncControlsFromSpec();
    }

    public CanvasSpec ResultSpec { get; private set; }

    private void BuildPresetCards()
    {
        PresetsGridView.Items.Clear();
        foreach (var preset in _presets)
        {
            var card = CreatePresetCardElement(preset);
            PresetsGridView.Items.Add(new GridViewItem
            {
                Content = card,
                Tag = preset,
                Width = 128,
                Height = 114,
            });
        }
    }

    private StackPanel CreatePresetCardElement(CanvasPresetModel preset)
    {
        double boxW = 84;
        double boxH = 58;
        double aspect = preset.Width / (double)Math.Max(1, preset.Height);
        double pageW = aspect >= boxW / boxH ? boxW : boxH * aspect;
        double pageH = aspect >= boxW / boxH ? boxW / aspect : boxH;
        pageW = Math.Max(14, Math.Round(pageW));
        pageH = Math.Max(14, Math.Round(pageH));

        var page = new Border
        {
            Width = pageW,
            Height = pageH,
            CornerRadius = new CornerRadius(3),
            Background = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(64, 0, 0, 0)),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = preset.Category,
                FontSize = 9.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 38, 64, 115)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };

        var artBox = new Grid
        {
            Height = 64,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Children = { page },
        };

        var titleText = new TextBlock
        {
            Text = preset.Title,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var dimText = new TextBlock
        {
            Text = $"{preset.Width} × {preset.Height}",
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = PanelThemeHelper.GetBrush(this, "InspectorSecondaryTextBrush"),
        };

        var panel = new StackPanel
        {
            Spacing = 2,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Children = { artBox, titleText, dimText },
        };
        ToolTipService.SetToolTip(panel, $"{preset.Title} · {preset.Width}×{preset.Height} px · {preset.Dpi} DPI · {preset.ColorSpace.Title()}");
        return panel;
    }

    private void SyncControlsFromSpec()
    {
        _syncing = true;
        TitleBox.Text = ResultSpec.Title;
        WidthBox.Text = ResultSpec.Width.ToString(CultureInfo.InvariantCulture);
        HeightBox.Text = ResultSpec.Height.ToString(CultureInfo.InvariantCulture);
        DpiBox.Text = ResultSpec.Dpi.ToString(CultureInfo.InvariantCulture);
        ColorSpaceCombo.SelectedIndex = (int)ResultSpec.ColorSpace;
        _syncing = false;

        RefreshDerived();
    }

    private void RefreshDerived()
    {
        PortraitToggle.IsChecked = ResultSpec.Height >= ResultSpec.Width;
        LandscapeToggle.IsChecked = ResultSpec.Width > ResultSpec.Height;
        WhitePaperToggle.IsChecked = ResultSpec.Paper;
        TransparentPaperToggle.IsChecked = !ResultSpec.Paper;

        Dpi72Btn.IsChecked = ResultSpec.Dpi == 72;
        Dpi144Btn.IsChecked = ResultSpec.Dpi == 144;
        Dpi300Btn.IsChecked = ResultSpec.Dpi == 300;
        ColorSpaceSubtitleText.Text = ResultSpec.ColorSpace.Subtitle();

        int matchedIndex = _presets.FindIndex(p =>
            p.Width == ResultSpec.Width &&
            p.Height == ResultSpec.Height &&
            p.Dpi == ResultSpec.Dpi &&
            p.ColorSpace == ResultSpec.ColorSpace);
        if (PresetsGridView.SelectedIndex != matchedIndex)
        {
            PresetsGridView.SelectedIndex = matchedIndex;
        }

        ValidateAndUpdateReadout();
    }

    private (int? Width, int? Height, int? Dpi) ParseInputs()
    {
        int? w = int.TryParse(WidthBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int pw) ? pw : null;
        int? h = int.TryParse(HeightBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int ph) ? ph : null;
        int? d = int.TryParse(DpiBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int pd) ? pd : null;
        return (w, h, d);
    }

    private void ValidateAndUpdateReadout()
    {
        var (pw, ph, pd) = ParseInputs();
        bool sizeValid = _editPropertiesMode || (pw is >= 1 and <= MaxCanvasSide && ph is >= 1 and <= MaxCanvasSide);
        bool dpiValid = _editPropertiesMode || pd is >= 1 and <= MaxDpi;

        if (!sizeValid)
        {
            ValidationInfoBar.Message = $"宽高须在 1 至 {MaxCanvasSide} px 之间";
            ValidationInfoBar.IsOpen = true;
        }
        else if (!dpiValid)
        {
            ValidationInfoBar.Message = $"分辨率须在 1 至 {MaxDpi} DPI 之间";
            ValidationInfoBar.IsOpen = true;
        }
        else
        {
            ValidationInfoBar.IsOpen = false;
        }

        IsPrimaryButtonEnabled = sizeValid && dpiValid;

        int displayW = pw ?? ResultSpec.Width;
        int displayH = ph ?? ResultSpec.Height;
        int displayDpi = Math.Max(1, pd ?? ResultSpec.Dpi);
        string paperText = ResultSpec.Paper ? "白色纸张" : "透明画布";

        if (sizeValid)
        {
            double mib = (double)displayW * displayH * 4.0 / (1024.0 * 1024.0);
            double inchW = displayW / (double)displayDpi;
            double inchH = displayH / (double)displayDpi;
            ReadoutPrimaryText.Text = string.Format(CultureInfo.CurrentCulture, "单层铺满 {0:F1} MiB · {1:F1} × {2:F1} 英寸", mib, inchW, inchH);
            ReadoutSecondaryText.Text = string.Format(CultureInfo.CurrentCulture, "{0:F1} × {1:F1} cm · {2} · {3}", inchW * 2.54, inchH * 2.54, ResultSpec.ColorSpace.Title(), paperText);
        }
        else
        {
            ReadoutPrimaryText.Text = $"等待有效像素尺寸 (1–{MaxCanvasSide} px)";
            ReadoutSecondaryText.Text = $"{ResultSpec.ColorSpace.Title()} · {paperText}";
        }
    }

    private void OnPresetItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is GridViewItem item && item.Tag is CanvasPresetModel preset)
        {
            ApplyPreset(preset);
        }
        else if (e.ClickedItem is FrameworkElement fe && fe.Parent is GridViewItem parent && parent.Tag is CanvasPresetModel p2)
        {
            ApplyPreset(p2);
        }
    }

    private void OnPresetDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (PresetsGridView.SelectedItem is GridViewItem item && item.Tag is CanvasPresetModel preset)
        {
            ApplyPreset(preset);
        }
    }

    private void ApplyPreset(CanvasPresetModel preset)
    {
        ResultSpec.Width = preset.Width;
        ResultSpec.Height = preset.Height;
        ResultSpec.Dpi = preset.Dpi;
        ResultSpec.ColorSpace = preset.ColorSpace;
        SyncControlsFromSpec();
    }

    private void OnOrientationClick(object sender, RoutedEventArgs e)
    {
        bool wantPortrait = ReferenceEquals(sender, PortraitToggle);
        int w = ResultSpec.Width;
        int h = ResultSpec.Height;
        if ((wantPortrait && w > h) || (!wantPortrait && h > w))
        {
            ResultSpec.Width = h;
            ResultSpec.Height = w;
        }
        SyncControlsFromSpec();
    }

    private void OnSwapDimensionsClick(object sender, RoutedEventArgs e)
    {
        (ResultSpec.Width, ResultSpec.Height) = (ResultSpec.Height, ResultSpec.Width);
        SyncControlsFromSpec();
    }

    private void OnDimensionTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncing) return;
        var (pw, ph, _) = ParseInputs();
        if (pw is > 0) ResultSpec.Width = pw.Value;
        if (ph is > 0) ResultSpec.Height = ph.Value;
        RefreshDerived();
    }

    private void OnDpiPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton btn && int.TryParse(btn.Tag?.ToString(), out int dpi))
        {
            ResultSpec.Dpi = dpi;
            SyncControlsFromSpec();
        }
    }

    private void OnDpiTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncing) return;
        var (_, _, pd) = ParseInputs();
        if (pd is > 0) ResultSpec.Dpi = pd.Value;
        RefreshDerived();
    }

    private void OnColorSpaceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || ColorSpaceCombo.SelectedIndex < 0) return;
        ResultSpec.ColorSpace = (InkColorSpace)Math.Clamp(ColorSpaceCombo.SelectedIndex, 0, 2);
        RefreshDerived();
    }

    private void OnPaperToggleClick(object sender, RoutedEventArgs e)
    {
        ResultSpec.Paper = ReferenceEquals(sender, WhitePaperToggle);
        RefreshDerived();
    }

    private void OnTitleChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncing) return;
        ResultSpec.Title = TitleBox.Text;
    }

    private void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (_editPropertiesMode)
        {
            string title = TitleBox.Text.Trim();
            ResultSpec.Title = string.IsNullOrEmpty(title) ? "未命名作品" : title;
            return;
        }
        var (pw, ph, pd) = ParseInputs();
        if (pw is not (>= 1 and <= MaxCanvasSide) || ph is not (>= 1 and <= MaxCanvasSide) || pd is not (>= 1 and <= MaxDpi))
        {
            args.Cancel = true;
            ValidateAndUpdateReadout();
            return;
        }
        ResultSpec.Width = pw.Value;
        ResultSpec.Height = ph.Value;
        ResultSpec.Dpi = pd.Value;
        string cleanTitle = TitleBox.Text.Trim();
        ResultSpec.Title = string.IsNullOrEmpty(cleanTitle) ? "未命名作品" : cleanTitle;
    }
}
