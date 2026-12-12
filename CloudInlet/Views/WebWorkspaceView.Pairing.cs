using CloudInlet.Application;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using QRCoder;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;

namespace CloudInlet.Views;

internal sealed partial class WebWorkspaceView
{
    private CancellationTokenSource? _pairingWatch;

    private void StopWatchingPairing()
    {
        _pairingWatch?.Cancel();
        _pairingWatch = null;
    }

    private async Task ShowPairingCode()
    {
        PushPage("Pair a browser");
        await IssueCode(null);
    }

    private async Task IssueCode(WebPairingCode? previous)
    {
        if (previous is not null) await _controller.Web.CancelPairingAsync(previous, WorkToken);
        if (LeftPage) return;
        StopWatchingPairing();
        _body.Children.Clear();
        _body.Children.Add(Command("Get pairing code", () => Run(() => IssueCode(null)), true));
        var pairing = await _controller.Web.CreatePairingCodeAsync(WorkToken);
        if (LeftPage) return;
        var stamp = await PairingQr(pairing.QrPayload);
        if (LeftPage) return;
        _body.Children.Clear();
        var card = new StackPanel { Spacing = 14 };
        card.Children.Add(SourceImportDialog.Heading("Finish pairing"));
        card.Children.Add(SourceImportDialog.Text("Open in browser copies your code. Paste it on the website, then review the browser details on this PC.", true));

        var value = new TextBlock { Text = pairing.Code.Insert(5, " "), IsTextSelectionEnabled = true,
            Style = UiStyle("SubtitleTextBlockStyle"), FontFamily = new("Consolas") };
        var copy = SourceImportDialog.ActionButton("Copy code");
        copy.Click += async (_, _) => await Run(CopyCode);
        var open = Command("Open in browser", () => Run(async () =>
        {
            await CopyCode();
            if (!await global::Windows.System.Launcher.LaunchUriAsync(pairing.Website))
                throw new IOException("Open the website using Copy link.");
        }), true);
        var copyLink = SourceImportDialog.ActionButton("Copy link");
        copyLink.Click += async (_, _) => await Run(() =>
        {
            CopyText(pairing.Website.AbsoluteUri);
            copyLink.Content = "Link copied";
            return Task.CompletedTask;
        });
        var cancel = Command("Cancel pairing", () => Run(async () =>
        {
            await _controller.Web.CancelPairingAsync(pairing, WorkToken);
            if (!LeftPage) await ReloadHome();
        }));
        var label = SourceImportDialog.Text("One-time code", true);
        AutomationProperties.SetLabeledBy(value, label);
        var codeText = new StackPanel { Spacing = 2 }; codeText.Children.Add(label); codeText.Children.Add(value);
        var inset = new Grid { ColumnSpacing = 12 };
        inset.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        inset.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Grid.SetColumn(copy, 1); inset.Children.Add(codeText); inset.Children.Add(copy);
        inset.RowDefinitions.Add(new() { Height = GridLength.Auto });
        inset.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var metrics = new global::Windows.UI.ViewManagement.UISettings();
        inset.SizeChanged += (_, _) =>
        {
            var narrow = inset.ActualWidth < 300 * metrics.TextScaleFactor;
            Grid.SetColumnSpan(codeText, narrow ? 2 : 1); Grid.SetColumn(copy, narrow ? 0 : 1); Grid.SetRow(copy, narrow ? 1 : 0);
            inset.RowSpacing = narrow ? 6 : 0;
        };
        card.Children.Add(new Border { Child = inset, CornerRadius = new(8), Padding = new(14),
            Background = (Brush)Microsoft.UI.Xaml.Application.Current.Resources["SubtleFillColorSecondaryBrush"] });
        card.Children.Add(SourceImportDialog.Text($"Expires at {pairing.ExpiresAt.ToLocalTime():t} · {pairing.Website.Authority}", true));
        ToolTipService.SetToolTip(open, "Copy the pairing code and open " + pairing.Website.Authority);
        ToolTipService.SetToolTip(copyLink, pairing.Website.AbsoluteUri);
        card.Children.Add(Commands(open, copyLink, cancel));
        var waiting = SourceImportDialog.Text("Waiting for a browser to request access…", true);
        AutomationProperties.SetLiveSetting(waiting, AutomationLiveSetting.Polite);
        var ring = new ProgressRing { Width = 16, Height = 16, IsActive = true };
        var status = new Grid { ColumnSpacing = 8 };
        status.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        status.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        Grid.SetColumn(waiting, 1); status.Children.Add(ring); status.Children.Add(waiting);
        card.Children.Add(status);
        var renew = Command("Generate a new code", () => Run(() => IssueCode(pairing)));
        card.Children.Add(renew);

        var qrCard = new StackPanel { Spacing = 10, HorizontalAlignment = HorizontalAlignment.Center };
        qrCard.Children.Add(SourceImportDialog.Heading("Scan on another device"));
        qrCard.Children.Add(stamp);
        qrCard.Children.Add(SourceImportDialog.Text($"Open {pairing.Website.Authority} and choose Scan QR code.", true));
        var left = FormSurface(card); var right = FormSurface(qrCard);
        var layout = new Grid { ColumnSpacing = 12 };
        layout.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        layout.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto }); layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.Children.Add(left); layout.Children.Add(right);
        layout.SizeChanged += (_, _) =>
        {
            var narrow = layout.ActualWidth < 760 * metrics.TextScaleFactor;
            right.Width = narrow ? double.NaN : 236 * metrics.TextScaleFactor;
            Grid.SetColumn(right, narrow ? 0 : 1); Grid.SetRow(right, narrow ? 1 : 0);
            layout.RowSpacing = narrow ? 12 : 0;
        };
        _body.Children.Add(layout);

        Task CopyCode()
        {
            if (DateTimeOffset.UtcNow >= pairing.ExpiresAt) throw new InvalidOperationException("This code expired. Generate a new code.");
            CopyText(pairing.Code); copy.Content = "Copied";
            return Task.CompletedTask;
        }

        _pairingWatch = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _ = WatchPairing(pairing, _pairingWatch, (state, finished) =>
        {
            waiting.Text = state;
            if (!finished) return;
            copy.IsEnabled = open.IsEnabled = cancel.IsEnabled = false;
            ring.IsActive = false; ring.Visibility = Visibility.Collapsed;
            value.Text = "—"; stamp.Visibility = Visibility.Collapsed;
            qrCard.Visibility = Visibility.Collapsed; right.Visibility = Visibility.Collapsed;
        });
    }

    private async Task WatchPairing(WebPairingCode pairing, CancellationTokenSource watch, Action<string, bool> update)
    {
        var token = watch.Token;
        using var prompt = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<bool>? answer = null;
        string? requestId = null;
        bool approved = false;
        try
        {
            while (!token.IsCancellationRequested && DateTimeOffset.UtcNow < pairing.ExpiresAt)
            {
                using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
                request.CancelAfter(TimeSpan.FromSeconds(7));
                try
                {
                    var state = await _controller.Web.PairingStatusAsync(pairing, request.Token);
                    token.ThrowIfCancellationRequested();
                    switch (state.State)
                    {
                        case "requested":
                            if (answer is null)
                            {
                                requestId = state.RequestId!;
                                update("Check the browser details in the pairing window.", false);
                                answer = ApprovalWindow.PairAsync(_controller.Settings.Theme,
                                    [$"Browser · {state.Browser}", $"Device · {state.Device} · {state.System}",
                                     $"IP address · {state.Ip}", $"Website · {pairing.Website.Authority}",
                                     $"Requested · {state.RequestedAt?.ToLocalTime():g}"], prompt.Token);
                            }
                            if (state.RequestId != requestId) throw new InvalidDataException("Pairing request changed. Generate a new code.");
                            if (!answer.IsCompleted) break;
                            var allow = await answer;
                            token.ThrowIfCancellationRequested();
                            await _controller.Web.DecidePairingAsync(pairing, requestId!, allow, request.Token);
                            if (!allow) { update("Pairing declined. This browser has no new access.", true); return; }
                            approved = true;
                            update("Approved. Waiting for the browser to finish pairing…", false);
                            break;
                        case "approved":
                            approved = true;
                            update("Approved. Waiting for the browser to finish pairing…", false);
                            break;
                        case "paired":
                            update("Browser paired. You can revoke access in Manage devices.", true);
                            return;
                        case "declined":
                        case "inactive":
                            update("Pairing cancelled. Generate a new code to try again.", true);
                            return;
                        default:
                            update("Waiting for a browser to request access…", false);
                            break;
                    }
                }
                catch (HttpRequestException) { update("Reconnecting to CloudInlet Web…", false); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { update("Reconnecting to CloudInlet Web…", false); }
                var delay = Task.Delay(TimeSpan.FromSeconds(1.5), token);
                if (answer is { IsCompleted: false }) await Task.WhenAny(answer, delay);
                else await delay;
            }
            if (!token.IsCancellationRequested) update("This code expired. Generate a new code to try again.", true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { if (!token.IsCancellationRequested) { update("Pairing stopped.", true); ShowError(error); } }
        finally
        {
            prompt.Cancel();
            if (answer is not null) { try { await answer; } catch (OperationCanceledException) { } }
            if (!approved && token.IsCancellationRequested)
            {
                // Back, navigation and closing the app withdraw an unused code. The server
                // also expires it and refuses redemption unless this PC approved the request.
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await _controller.Web.CancelPairingAsync(pairing, timeout.Token); }
                catch (Exception error) when (error is HttpRequestException or OperationCanceledException or InvalidOperationException or IOException) { }
            }
            if (ReferenceEquals(_pairingWatch, watch)) _pairingWatch = null;
            watch.Dispose();
        }
    }

    private static void CopyText(string value)
    {
        var data = new DataPackage(); data.SetText(value);
        if (!Clipboard.SetContentWithOptions(data, new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false }))
            throw new InvalidOperationException("The clipboard is busy. Try copying again.");
    }

    private static async Task<Grid> PairingQr(string payload)
    {
        using var code = QRCodeGenerator.GenerateQrCode(payload, QRCodeGenerator.ECCLevel.H);
        using var png = new PngByteQRCode(code);
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream)) { writer.WriteBytes(png.GetGraphic(8)); await writer.StoreAsync(); writer.DetachStream(); }
        stream.Seek(0);
        var bitmap = new BitmapImage(); await bitmap.SetSourceAsync(stream);
        var stamp = new Grid { Width = 168, Height = 168 };
        AutomationProperties.SetName(stamp, "QR for the one-time pairing code");
        stamp.Children.Add(new Image { Source = bitmap });
        stamp.Children.Add(new Border { Background = new SolidColorBrush(Microsoft.UI.Colors.White), CornerRadius = new(3),
            Width = 22, Height = 22, Padding = new(2), Child = new Image { Source = new BitmapImage(new Uri("ms-appx:///Assets/CloudInlet-32.png")) } });
        return stamp;
    }
}
