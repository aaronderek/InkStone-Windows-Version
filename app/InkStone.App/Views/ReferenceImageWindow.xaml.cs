using InkStone.App.Models;
using InkStone.App.Native;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;

namespace InkStone.App.Views;

public sealed partial class ReferenceImageWindow : Window
{
    private bool _closed;
    private bool _isPinned;
    private int _imageRevision;
    private bool _canClearSaved = true;

    public ReferenceImageWindow(Window owner, ElementTheme theme)
    {
        InitializeComponent();
        InitializeReferenceChrome();
        Root.RequestedTheme = theme;
        Title = "参考图 — 砚绘 InkStone";
        SwapChainPanelInterop.ApplyAppIcon(AppWindow);
        double dpi = SwapChainPanelInterop.GetWindowDpiScale(owner);
        var area = DisplayArea.GetFromWindowId(owner.AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        int width = Math.Min(area.Width, (int)Math.Round(440 * dpi));
        int height = Math.Min(area.Height, (int)Math.Round(400 * dpi));
        int x = Math.Clamp(owner.AppWindow.Position.X + owner.AppWindow.Size.Width - width,
            area.X, area.X + area.Width - width);
        int y = Math.Clamp(owner.AppWindow.Position.Y + (int)Math.Round(64 * dpi),
            area.Y, area.Y + area.Height - height);
        var appWindow = AppWindow;
        appWindow.MoveAndResize(new RectInt32(x, y, width, height));
        TopmostWindowRegistry.Register(appWindow, () => !_closed && _isPinned);
        Root.Loaded += RestoreOnLoaded;
        Closed += (_, _) =>
        {
            _closed = true;
            TopmostWindowRegistry.Unregister(appWindow);
        };
    }

    internal void UpdateTheme(ElementTheme theme) => Root.RequestedTheme = theme;

    private bool IsCurrent(int revision) => !_closed && revision == _imageRevision;

    private async void RestoreOnLoaded(object sender, RoutedEventArgs e)
    {
        Root.Loaded -= RestoreOnLoaded;
        int revision = _imageRevision;
        ClearButton.IsEnabled = true;
        try
        {
            var saved = await ReferenceImageStore.LoadAsync();
            if (!IsCurrent(revision)) return;
            _canClearSaved = saved.HasValue;
            ClearButton.IsEnabled = _canClearSaved || !ChooseButton.IsEnabled;
            if (saved is { } snapshot) ShowImage(snapshot.Image, snapshot.Name);
        }
        catch (Exception ex)
        {
            if (IsCurrent(revision)) ShowError($"无法恢复参考图：{ex.Message}");
        }
    }

    private async void Choose_Click(object sender, RoutedEventArgs e)
    {
        int revision = _imageRevision;
        ChooseButton.IsEnabled = false;
        ClearButton.IsEnabled = true;
        try
        {
            var file = await RasterImagePicker.PickAsync(this);
            if (file == null || !IsCurrent(revision)) return;
            var image = await ReferenceImageStore.ReplaceAsync(file, () => IsCurrent(revision));
            if (image == null || !IsCurrent(revision)) return;
            _imageRevision++;
            _canClearSaved = true;
            ShowImage(image, file.Name);
        }
        catch (Exception ex)
        {
            if (IsCurrent(revision)) ShowError($"无法打开参考图：{ex.Message}");
        }
        finally
        {
            if (!_closed)
            {
                ChooseButton.IsEnabled = true;
                ClearButton.IsEnabled = _canClearSaved;
            }
        }
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            ReferenceImageStore.Clear();
            _imageRevision++;
            _canClearSaved = false;
            ClearButton.IsEnabled = false;
            ShowImage(null, null);
        }
        catch (Exception ex)
        {
            ShowError($"无法清除参考图：{ex.Message}");
        }
    }

    private void ShowImage(BitmapImage? image, string? name)
    {
        Preview.Source = image;
        Title = string.IsNullOrEmpty(name) ? "参考图 — 砚绘 InkStone" : $"{name} — 参考图";
        Message.Visibility = Visibility.Collapsed;
        ResetImageView();
    }

    private void ShowError(string text)
    {
        Message.Text = text;
        Message.Visibility = Visibility.Visible;
    }

    private void Pin_Click(object sender, RoutedEventArgs e)
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter) return;
        bool pinned = PinButton.IsChecked == true;
        _isPinned = pinned;
        presenter.IsAlwaysOnTop = pinned;
        PinFill.Visibility = pinned ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(PinButton, pinned ? "取消置顶" : "置顶参考图");
    }
}
