using CloudInlet.Core.Connectors;
using CloudInlet.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;

namespace CloudInlet;

public sealed partial class MainWindow
{
    private CloudServiceRow? _previewSource;
    private int _previewVersion;

    private void AttachConnectorPreview(CloudServiceRow row, ConnectorManifest package, ConnectorLayout layout)
    {
        // The commands and overflow menu remain ordinary click targets, even after a long dwell.
        var anchor = row.PreviewTarget;
        row.RequestPreview = () => ScheduleConnectorPreviewAsync(row, package, layout);
        anchor.PointerEntered += async (_, args) =>
        {
            if (args.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse ||
                args.Pointer.IsInContact || _previewSource == row || _activeDialog is not null) return;
            await row.RequestPreview();
        };
        anchor.PointerExited += (_, _) =>
        {
            if (_previewSource == row && ConnectorPreviewLayer.Children.Count == 0) DismissConnectorPreview();
        };
        anchor.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => DismissConnectorPreview()), true);
        row.Unloaded += (_, _) => { if (_previewSource == row) DismissConnectorPreview(); };
    }

    private void DismissConnectorPreview()
    {
        if (_previewSource is null) return;
        _previewSource = null;
        _previewVersion++;
        ConnectorPreviewLayer.Children.Clear();
    }

    private async Task ScheduleConnectorPreviewAsync(CloudServiceRow row, ConnectorManifest package, ConnectorLayout layout)
    {
        DismissConnectorPreview();
        _previewSource = row;
        var request = ++_previewVersion;
        await Task.Delay(425);
        if (_closed || request != _previewVersion) return;
        if (_connectorBusy || _activeDialog is not null || !row.IsLoaded || !row.IsEnabled ||
            _serviceId is not null || ServicesPage.Visibility != Visibility.Visible || !ServicesPage.IsEnabled)
        {
            DismissConnectorPreview();
            return;
        }
        var layer = ConnectorPreviewLayer;
        var bounds = row.TransformToVisual(layer).TransformBounds(new Rect(0, 0, row.ActualWidth, row.ActualHeight));
        var top = ServicesPage.TransformToVisual(layer).TransformPoint(new Point()).Y + 6;
        var bottom = top + ServicesPage.ViewportHeight - 12;
        var available = layer.ActualWidth - 24;
        if (available < 260 || bounds.Bottom < top || bounds.Top > bottom)
        {
            DismissConnectorPreview();
            return;
        }
        var scale = Math.Max(1, _uiSettings.TextScaleFactor);
        var width = Math.Min(available, layout switch
        {
            ConnectorLayout.Grid => 342 * scale,
            ConnectorLayout.Cards => Math.Max(402 * scale, bounds.Width + 32),
            _ => bounds.Width + 16
        });
        var preview = new ConnectorPreview(row, package, layout, width, DismissConnectorPreview,
            () => OpenConnectorDetail((string)row.Tag));
        var frame = preview.Frame;
        layer.Children.Add(frame);
        frame.Measure(new Size(width, double.PositiveInfinity));
        var height = frame.DesiredSize.Height;
        // Never obscure controls below the viewport when large accessibility fonts are in use.
        if (height > bottom - top || height <= 0)
        {
            DismissConnectorPreview();
            return;
        }
        // Keep the filter and view buttons reachable whenever the viewport has room.
        var toolbarBottom = ConnectorToolbar.TransformToVisual(layer).TransformPoint(new Point(0, ConnectorToolbar.ActualHeight)).Y;
        if (toolbarBottom + 8 <= bounds.Top && toolbarBottom + 8 + height <= bottom)
            top = Math.Max(top, toolbarBottom + 8);
        Canvas.SetLeft(frame, Math.Clamp(bounds.X + (bounds.Width - width) / 2, 8, Math.Max(8, available - width + 8)));
        Canvas.SetTop(frame, Math.Clamp(bounds.Y + (bounds.Height - height) / 2, top, bottom - height));
        layer.UpdateLayout();
        if (request != _previewVersion) return;
        var animate = _uiSettings.AnimationsEnabled;
        if (animate) preview.Animate(true);
        frame.PointerExited += async (_, _) =>
        {
            if (request != _previewVersion || !frame.IsHitTestVisible) return;
            if (animate && _uiSettings.AnimationsEnabled && row.IsLoaded && frame.IsLoaded)
            {
                frame.IsHitTestVisible = false;
                preview.Animate(false);
                await Task.Delay(145);
            }
            if (request == _previewVersion) DismissConnectorPreview();
        };
    }
}
