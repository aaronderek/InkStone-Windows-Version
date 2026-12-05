using InkStone.App.Models;
using InkStone.App.Native;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;

namespace InkStone.App.Views;

public sealed partial class BrushLibraryPanel
{
    private async void OnImportBrushesClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not { } vm || App.MainWindowInstance is not { } owner || !MenuImportItem.IsEnabled) return;
        MenuImportItem.IsEnabled = false;
        string summary;
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.Downloads };
            foreach (var ext in new[] { ".abr", ".sut", ".brush", ".brushset" }) picker.FileTypeFilter.Add(ext);
            var files = await ModalPickerHost.PickMultipleFilesAsync(picker, source: this, fallback: owner);
            if (files.Count == 0) return;
            ImportProgress.Visibility = Visibility.Visible;
            var report = await vm.ImportBrushesAsync(files.Select(f => f.Path).ToArray());
            if (report.FirstId is { } id && vm.BrushPresets.FirstOrDefault(p => p.Id == id) is { } first)
            {
                RevealFolder(first);
                if (_searchExpanded) DismissSearch();
                else RebuildList();
            }
            summary = $"导入 {report.Imported} 支笔刷，{report.FailedFiles} 个文件未导入，跳过 {report.SkippedPresets} 支笔刷。";
            if (report.Imported > 0)
                summary += "\n\n已转换可识别的基本参数。采样笔尖使用近似形状；纹理、双重笔刷、混色与自定义动态曲线不会完整还原。Procreate 的相对尺寸已换算为像素。";
            if (report.Details.Length > 0) summary += "\n\n" + string.Join("\n", report.Details);
        }
        catch (Exception ex)
        {
            summary = ex.Message;
        }
        finally
        {
            ImportProgress.Visibility = Visibility.Collapsed;
            MenuImportItem.IsEnabled = true;
        }

        try
        {
            var root = IsLoaded ? XamlRoot : owner.Content?.XamlRoot;
            if (root != null && !VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(p => p.Child is ContentDialog))
            {
                var text = new TextBlock { Text = summary, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
                await new ContentDialog
                {
                    Title = "笔刷导入结果", XamlRoot = root, CloseButtonText = "关闭",
                    Content = new ScrollViewer { Content = text, MaxHeight = 360, HorizontalScrollMode = ScrollMode.Disabled },
                }.ShowAsync();
                return;
            }
        }
        catch (System.Runtime.InteropServices.COMException) { } // Another dialog or window teardown can win the race.
        catch (InvalidOperationException) { }
        vm.RaiseNotification(summary);
    }
}
