using System;
using Microsoft.UI.Windowing;
using Microsoft.UI.System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using InkStone.App.Models;
using InkStone.App.Native;

namespace InkStone.App.Views;

/// <summary>
/// Native detachable WinUI 3 tool window (AppWindow) supporting drag-out and dock-back.
/// </summary>
public sealed partial class FloatingPanelWindow : Window
{
    private readonly ThemeSettings _themeSettings;
    private bool _themeSettingsSubscribed;
    private bool _closed;

    public StudioPanelKind PanelKind { get; }

    public FloatingPanelWindow(
        StudioPanelKind kind,
        UIElement panelContent,
        Window ownerWindow,
        ElementTheme theme)
    {
        InitializeComponent();
        PanelKind = kind;

        Title = kind.Title();
        PanelTitleText.Text = Title;
        PanelHost.Content = panelContent;
        RootGrid.RequestedTheme = theme;

        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(DragTitleBar);
        _themeSettings = ThemeSettings.CreateForWindowId(AppWindow.Id);
        _themeSettings.Changed += OnSystemThemeChanged;
        _themeSettingsSubscribed = true;
        RootGrid.ActualThemeChanged += OnActualThemeChanged;
        ApplyCaptionColors();

        SwapChainPanelInterop.ApplyAppIcon(AppWindow);
        SwapChainPanelInterop.SetOwnerWindow(this, ownerWindow);

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = true;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            // Win32 SetOwnerWindow (GWLP_HWNDPARENT) already keeps floating panels above MainWindow
            // without forcing WS_EX_TOPMOST over system file pickers, dialogs, or other apps (Issue #29).
        }

        double scale = SwapChainPanelInterop.GetWindowDpiScale(ownerWindow);
        var (wDip, hDip) = kind.DefaultFloatingSize();
        AppWindow.Resize(new SizeInt32((int)Math.Round(wDip * scale), (int)Math.Round(hDip * scale)));

        // Position beside the owner's inspector edge
        var ownerPos = ownerWindow.AppWindow.Position;
        var ownerSize = ownerWindow.AppWindow.Size;
        int offset = (int)kind * 28;
        int x = Math.Max(20, ownerPos.X + ownerSize.Width - (int)Math.Round((wDip + 340) * scale) - offset);
        int y = Math.Max(40, ownerPos.Y + (int)Math.Round(72 * scale) + offset);
        AppWindow.Move(new PointInt32(x, y));

        AppWindow.Destroying += OnAppWindowDestroying;
        Closed += OnWindowClosed;
    }

    public void UpdateTheme(ElementTheme theme)
    {
        if (_closed) return;
        RootGrid.RequestedTheme = theme;
    }

    private void OnAppWindowDestroying(AppWindow sender, object args) => DetachThemeSettings();

    private void DetachThemeSettings()
    {
        if (!_themeSettingsSubscribed) return;
        _themeSettingsSubscribed = false;
        _themeSettings.Changed -= OnSystemThemeChanged;
    }

    private void OnSystemThemeChanged(ThemeSettings sender, object args) =>
        DispatcherQueue.TryEnqueue(ApplyCaptionColors);

    private void OnActualThemeChanged(FrameworkElement sender, object args) => ApplyCaptionColors();

    private void ApplyCaptionColors()
    {
        if (_closed) return;
        MainWindow.ApplyCaptionColors(AppWindow.TitleBar, RootGrid.ActualTheme, _themeSettings.HighContrast);
    }

    public UIElement? ReleaseContent()
    {
        var content = PanelHost.Content as UIElement;
        PanelHost.Content = null;
        return content;
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _closed = true;
        StopNativeUiPen();
        RootGrid.ActualThemeChanged -= OnActualThemeChanged;
    }
}
