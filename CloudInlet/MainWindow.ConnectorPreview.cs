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
    private ConnectorPreview? _preview;
    private ConnectorPreview? _departingPreview;
    private int _previewVersion;
    private bool _previewWindowInactive;

    private void AttachConnectorPreview(CloudServiceRow row, ConnectorManifest package, ConnectorLayout layout)
    {
        // The commands and overflow menu remain ordinary click targets, even after a long dwell.
        var anchor = row.PreviewTarget;
        row.RequestPreview = () => ScheduleConnectorPreviewAsync(row, package, layout);
        anchor.PointerEntered += async (_, args) =>
        {
            if (args.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse ||
                args.Pointer.IsInContact || _previewSource == row || _activeDialog is not null || _previewWindowInactive) return;
            await row.RequestPreview();
        };
        anchor.PointerExited += (_, _) =>
        {
            if (_previewSource == row && _preview?.IsOpen != true) LeaveConnectorPreview();
        };
        anchor.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => DismissConnectorPreview()), true);
        row.Unloaded += (_, _) =>
        {
            if (_previewSource == row || _departingPreview?.Source == row) DismissConnectorPreview();
        };
    }

    // Navigation, scrolling, activation changes and commands invalidate both sets of coordinates.
    private void DismissConnectorPreview()
    {
        _previewVersion++;
        _previewSource = null;
        _preview = _departingPreview = null;
        ConnectorPreviewLayer.Children.Clear();
    }

    private void LeaveConnectorPreview()
    {
        _previewVersion++;
        _previewSource = null;
        var previous = _preview;
        _preview = null;
        if (previous is null) return;
        var frames = ConnectorPreviewLayer.Children;
        if (!previous.IsOpen || !_uiSettings.AnimationsEnabled || !previous.Frame.IsLoaded)
        {
            frames.Remove(previous.Frame);
            return;
        }

        if (_departingPreview is not null) frames.Remove(_departingPreview.Frame);
        _departingPreview = previous;
        previous.Close(() =>
        {
            if (_departingPreview != previous) return;
            _departingPreview = null;
            frames.Remove(previous.Frame);
        });
    }

    private bool CanPreview(CloudServiceRow row) =>
        !_closed && !_connectorBusy && _activeDialog is null && row.IsLoaded && row.IsEnabled &&
        _serviceId is null && ServicesPage.Visibility == Visibility.Visible && ServicesPage.IsEnabled;

    private async Task ScheduleConnectorPreviewAsync(CloudServiceRow row, ConnectorManifest package, ConnectorLayout layout)
    {
        if (!CanPreview(row)) return;
        if (_previewSource == row) return;
        // Moving directly to a neighbour should allow the first card to finish closing.
        LeaveConnectorPreview();
        _previewSource = row;
        var request = ++_previewVersion;
        if (_departingPreview?.Source == row && _uiSettings.AnimationsEnabled)
        {
            _preview = _departingPreview;
            _departingPreview = null;
            _preview.Open(animate: true);
            return;
        }

        // Ignore quick passes. Prepare the XAML during the rest of the dwell so layout,
        // icon decoding and the first visible animation frame do not compete.
        await Task.Delay(110);
        if (request != _previewVersion) return;
        if (!CanPreview(row))
        {
            LeaveConnectorPreview();
            return;
        }
        var dwell = Task.Delay(220);
        var layer = ConnectorPreviewLayer;
        var bounds = row.TransformToVisual(layer).TransformBounds(new Rect(0, 0, row.ActualWidth, row.ActualHeight));
        var top = ServicesPage.TransformToVisual(layer).TransformPoint(new Point()).Y + 6;
        var bottom = top + ServicesPage.ViewportHeight - 12;
        var available = layer.ActualWidth - 24;
        if (available < 260 || bottom <= top || bounds.Bottom <= top || bounds.Top >= bottom)
        {
            LeaveConnectorPreview();
            return;
        }
        var scale = Math.Max(1, _uiSettings.TextScaleFactor);
        var width = Math.Min(available, layout switch
        {
            ConnectorLayout.Grid => Math.Max(bounds.Width, 342 * scale),
            ConnectorLayout.Cards => Math.Max(402 * scale, bounds.Width + 32),
            _ => bounds.Width + 16
        });
        var preview = new ConnectorPreview(row, package, layout, width, DismissConnectorPreview,
            () => OpenConnectorDetail((string)row.Tag));
        _preview = preview;
        var frame = preview.Frame;
        frame.MinHeight = Math.Min(bounds.Height, bottom - top);
        layer.Children.Add(frame);
        frame.Measure(new Size(width, double.PositiveInfinity));
        var height = frame.DesiredSize.Height;
        // Never obscure controls below the viewport when large accessibility fonts are in use.
        if (height > bottom - top || height <= 0)
        {
            LeaveConnectorPreview();
            return;
        }
        // Keep the filter and view buttons reachable whenever the viewport has room.
        var toolbarBottom = ConnectorToolbar.TransformToVisual(layer).TransformPoint(new Point(0, ConnectorToolbar.ActualHeight)).Y;
        if (toolbarBottom + 8 <= bounds.Top && toolbarBottom + 8 + height <= bottom)
            top = Math.Max(top, toolbarBottom + 8);
        Canvas.SetLeft(frame, Math.Clamp(bounds.X + (bounds.Width - width) / 2, 8, Math.Max(8, available - width + 8)));
        Canvas.SetTop(frame, Math.Clamp(bounds.Y + (bounds.Height - height) / 2, top, bottom - height));
        frame.Loaded += (_, _) =>
        {
            if (_preview == preview && _uiSettings.AnimationsEnabled && row.IsLoaded && frame.ActualHeight > 0)
                preview.PrepareMotion();
        };
        frame.PointerEntered += (_, _) =>
        {
            if (_preview == preview) _previewVersion++;
        };
        frame.PointerExited += async (_, _) =>
        {
            if (_preview != preview || !preview.IsOpen) return;
            // Absorb brief excursions across the rounded edge without restarting the dwell.
            var exit = ++_previewVersion;
            await Task.Delay(48);
            if (exit == _previewVersion) LeaveConnectorPreview();
        };

        await dwell;
        if (request != _previewVersion) return;
        if (!CanPreview(row) || !frame.IsLoaded || frame.ActualHeight <= 0)
        {
            LeaveConnectorPreview();
            return;
        }
        preview.Open(_uiSettings.AnimationsEnabled);
    }
}
