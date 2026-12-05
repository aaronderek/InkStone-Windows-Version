using System;
using System.Threading;
using System.Threading.Tasks;
using InkStone.App.Models;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace InkStone.App.Views;

public sealed partial class AboutDialog : ContentDialog
{
    private readonly Func<Task> _openNoticesAsync;
    private readonly Func<Task> _openLogsAsync;
    private readonly string _clipboardText;
    private CancellationTokenSource? _copyFeedbackCts;

    public AboutDialog(
        string productName,
        string version,
        string copyright,
        string? gpuInfoJson,
        Func<Task> openNoticesAsync,
        Func<Task> openLogsAsync)
    {
        InitializeComponent();

        _openNoticesAsync = openNoticesAsync;
        _openLogsAsync = openLogsAsync;

        ProductTitleText.Text = productName;
        VersionText.Text = $"版本 {version}";
        CopyrightText.Text = copyright;
        AutomationProperties.SetName(this, $"关于 {productName}");

        GpuInfoPresentation presentation = GpuInfoFormatter.Parse(gpuInfoJson);
        _clipboardText = presentation.ClipboardText;
        GpuSummaryBadgeText.Text = presentation.SummaryBadge;

        PopulateGpuFields(presentation);
        Closed += OnDialogClosed;
    }

    public bool IsGpuInfoExpanded
    {
        get => GpuInfoExpander.IsExpanded;
        set => GpuInfoExpander.IsExpanded = value;
    }

    private void PopulateGpuFields(GpuInfoPresentation presentation)
    {
        GpuFieldsGrid.RowDefinitions.Clear();
        GpuFieldsGrid.Children.Clear();

        if (presentation.Fields.Count == 0)
        {
            GpuFieldsGrid.Visibility = Visibility.Collapsed;
            GpuFallbackText.Text = presentation.FallbackText ?? "Direct3D 12";
            GpuFallbackText.Visibility = Visibility.Visible;
            return;
        }

        GpuFieldsGrid.Visibility = Visibility.Visible;
        GpuFallbackText.Visibility = Visibility.Collapsed;

        var monoFont = new FontFamily("Cascadia Mono, Consolas");
        var labelStyle = (Style)Resources["AboutGpuLabelStyle"];
        var valueStyle = (Style)Resources["AboutGpuValueStyle"];

        for (int i = 0; i < presentation.Fields.Count; i++)
        {
            GpuInfoField field = presentation.Fields[i];
            GpuFieldsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var labelText = new TextBlock
            {
                Text = field.Label,
                Style = labelStyle,
            };
            Grid.SetRow(labelText, i);
            Grid.SetColumn(labelText, 0);
            GpuFieldsGrid.Children.Add(labelText);

            var valueText = new TextBlock
            {
                Text = field.Value,
                Style = valueStyle,
            };
            if (field.IsMonospace)
            {
                valueText.FontFamily = monoFont;
                valueText.FontSize = 12;
            }
            if (field.IsEmphasized)
            {
                valueText.FontWeight = FontWeights.SemiBold;
            }
            Grid.SetRow(valueText, i);
            Grid.SetColumn(valueText, 1);
            GpuFieldsGrid.Children.Add(valueText);
        }
    }

    private async void NoticesLink_Click(object sender, RoutedEventArgs e)
    {
        await _openNoticesAsync();
    }

    private async void LogsLink_Click(object sender, RoutedEventArgs e)
    {
        await _openLogsAsync();
    }

    private async void CopyGpuInfoButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var data = new DataPackage();
            data.SetText(_clipboardText);
            Clipboard.SetContent(data);
        }
        catch
        {
            return;
        }

        _copyFeedbackCts?.Cancel();
        _copyFeedbackCts?.Dispose();
        _copyFeedbackCts = new CancellationTokenSource();
        CancellationToken ct = _copyFeedbackCts.Token;

        CopyGpuInfoIcon.Glyph = "\uE73E";
        CopyGpuInfoLabel.Text = "已复制";

        try
        {
            await Task.Delay(1800, ct);
            if (!ct.IsCancellationRequested)
            {
                CopyGpuInfoIcon.Glyph = "\uE8C8";
                CopyGpuInfoLabel.Text = "复制渲染信息";
            }
        }
        catch (TaskCanceledException)
        {
        }
    }

    private void OnDialogClosed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        _copyFeedbackCts?.Cancel();
        _copyFeedbackCts?.Dispose();
        _copyFeedbackCts = null;
    }
}
