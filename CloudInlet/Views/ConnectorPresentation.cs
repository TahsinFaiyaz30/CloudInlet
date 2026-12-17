using CloudInlet.Core.Connectors;
using Caps = CloudInlet.Connectors.ConnectorCapabilities;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using static CloudInlet.Views.SourceImportDialog;

namespace CloudInlet.Views;

/// <summary>Consistent catalog, package review and account identity presentation.</summary>
internal static class ConnectorPresentation
{
    internal static Grid Label(string icon, string text) => Label(icon, text, out _);

    internal static Grid Label(string icon, string text, out IconElement leading)
    {
        leading = FluentIcons.Create(icon, 21);
        var row = ConnectorBranding.WithIcon(Heading(text), leading);
        FluentIconMotion.TrackRow(row, leading);
        return row;
    }

    internal static Grid Line(string icon, string label, string? detail = null)
    {
        var body = new StackPanel { Spacing = 2 };
        body.Children.Add(Text(label));
        if (!string.IsNullOrWhiteSpace(detail)) body.Children.Add(Text(detail, true));
        var leading = FluentIcons.Create(icon, 20);
        var row = ConnectorBranding.WithIcon(body, leading);
        leading.VerticalAlignment = VerticalAlignment.Top;
        FluentIconMotion.TrackRow(row, leading);
        return row;
    }

    internal static Border Identity(ConnectorManifest m, string? action = null)
    {
        var text = new StackPanel { Spacing = 5 };
        text.Children.Add(Heading($"{m.Name} {m.Version}"));
        text.Children.Add(Text(m.Publisher, true));
        if (!string.IsNullOrWhiteSpace(action)) text.Children.Add(Text(action));
        var row = new Grid { ColumnSpacing = 16 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        var tileIcon = new Border { Width = 64, Height = 64, CornerRadius = new CornerRadius(14),
            Child = ConnectorBranding.Icon(m.LogoPng, 46), Background = ConnectorBranding.IconBackground(m.LogoPng) };
        Grid.SetColumn(text, 1);
        row.Children.Add(tileIcon);
        row.Children.Add(text);
        var tile = Surface(row);
        tile.Padding = new Thickness(18, 16, 18, 16);
        if (ConnectorBranding.Tint(m.LogoPng) is { } background) tile.Background = background;
        return tile;
    }

    internal static string SourceLabel(string source)
    {
        if (!Uri.TryCreate(source, UriKind.Absolute, out var address)) return source;
        if (address.IsFile) return "This PC";
        return address.Host switch
        {
            "github.com" or "raw.githubusercontent.com" or "objects.githubusercontent.com" => "GitHub",
            _ => address.IdnHost
        };
    }

    internal static string ReadableAddress(string source) =>
        Uri.TryCreate(source, UriKind.Absolute, out var address) && address.IsFile ? address.LocalPath : source;

    internal static Grid CopyField(string label, string value, bool fingerprint = false, bool catalog = false)
    {
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(Text(label, true));
        var text = Text(value);
        if (fingerprint && value.Length == 64)
        {
            text.Text = string.Join("  ", Enumerable.Range(0, 8).Select(i => value.Substring(i * 8, 8)));
            text.FontFamily = new FontFamily("Consolas");
            text.FontSize = 13;
        }
        if (catalog && Uri.TryCreate(value, UriKind.Absolute, out var address) &&
            address.Scheme == Uri.UriSchemeHttps && address.UserInfo.Length == 0)
        {
            var link = new HyperlinkButton { NavigateUri = address, Content = text, Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
            text.Foreground = (Brush)Microsoft.UI.Xaml.Application.Current.Resources["AccentTextFillColorPrimaryBrush"];
            text.TextDecorations = global::Windows.UI.Text.TextDecorations.Underline;
            AutomationProperties.SetName(link, "Open catalog on " + address.IdnHost);
            ToolTipService.SetToolTip(link, "Open in your default browser");
            panel.Children.Add(link);
        }
        else
        {
            text.IsTextSelectionEnabled = true;
            panel.Children.Add(text);
        }
        var copy = new Button { Content = new FontIcon { Glyph = "\uE8C8", FontSize = 16 },
            Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["SubtleButtonStyle"], VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(copy, "Copy " + label);
        ToolTipService.SetToolTip(copy, "Copy " + label);
        copy.Click += async (_, _) =>
        {
            try
            {
                var content = new DataPackage();
                content.SetText(value);
                Clipboard.SetContent(content);
                copy.Content = new FontIcon { Glyph = "\uE73E", FontSize = 16 };
            }
            catch (Exception e) when (e is System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
            {
                copy.Content = new FontIcon { Glyph = "\uE7BA", FontSize = 16 };
                if (text.IsTextSelectionEnabled) text.SelectAll();
                ToolTipService.SetToolTip(copy, "Couldn’t copy. Try again.");
            }
            await Task.Delay(1600);
            ToolTipService.SetToolTip(copy, "Copy " + label);
            copy.Content = new FontIcon { Glyph = "\uE8C8", FontSize = 16 };
        };
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Grid.SetColumn(copy, 1);
        row.Children.Add(panel);
        row.Children.Add(copy);
        return row;
    }

    internal static Expander Verification(string fingerprint, string source, string? package = null, string? hash = null)
    {
        var info = new StackPanel { Spacing = 16 };
        info.Children.Add(CopyField("Publisher fingerprint", fingerprint, true));
        if (source != ConnectorManager.Local) info.Children.Add(CopyField("Catalog", ReadableAddress(source), catalog: true));
        if (package is not null) info.Children.Add(CopyField("Package location", ReadableAddress(package)));
        if (hash is not null) info.Children.Add(CopyField("Package SHA-256", hash, true));
        return new Expander
        {
            Header = ConnectorBranding.WithIcon(Text("Signature and source"), FluentIcons.Create("shield", 20)),
            Content = info, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
    }

    internal static StackPanel Highlights(ConnectorManifest manifest)
    {
        var features = new StackPanel { Spacing = 14 };
        features.Children.Add(Heading("What you can do"));
        void Group(string icon, string label, Caps mask)
        {
            var selected = manifest.Capabilities & mask;
            if (selected == Caps.None) return;
            features.Children.Add(Line(icon, label, ConnectorBranding.Features(manifest with { Capabilities = selected })));
        }
        Group("folder", "Files and backup", Caps.FolderBackup | Caps.WindowsSync | Caps.Browse | Caps.HierarchicalFolders | Caps.ObjectKeys);
        Group("sync", "Transfers", Caps.Read | Caps.Write | Caps.ServerCopy | Caps.ResumableUpload | Caps.Verify | Caps.Checksums);
        Group("globe", "Accounts and web", Caps.AccountSetup | Caps.WebReadGrant | Caps.WebConditionalEdit | Caps.WebOrganize);
        Group("delete", "Deletion", Caps.DeleteExactVersion | Caps.Purge);
        if (features.Children.Count == 1) features.Children.Add(Text(ConnectorBranding.Summary(manifest), true));
        return features;
    }

    internal static StackPanel WhatsNew(ConnectorManifest manifest)
    {
        var notes = new StackPanel { Spacing = 14 };
        var title = new ActionWrapPanel();
        var icon = FluentIcons.Create("history", 21);
        var heading = ConnectorBranding.WithIcon(Heading("What’s new"), icon);
        FluentIconMotion.TrackRow(heading, icon);
        title.Children.Add(heading);
        var badge = Surface(Text(manifest.Version));
        badge.CornerRadius = new CornerRadius(6);
        badge.Padding = new Thickness(9, 3, 9, 3);
        FluentIconMotion.TrackRow(badge, icon);
        title.Children.Add(badge);
        notes.Children.Add(title);
        var paragraphs = manifest.ReleaseNotes.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (paragraphs.Length == 1)
            paragraphs = System.Text.RegularExpressions.Regex.Split(paragraphs[0], @"(?<=[.!?]) +(?=[A-Z])");
        foreach (var paragraph in paragraphs)
        {
            var line = Text(paragraph.TrimStart('•', '-', ' '));
            line.IsTextSelectionEnabled = true;
            var item = new Grid { ColumnSpacing = 12 };
            item.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            item.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            var marker = new Border { Width = 5, Height = 5, CornerRadius = new CornerRadius(3),
                Background = (Brush)Microsoft.UI.Xaml.Application.Current.Resources["AccentFillColorDefaultBrush"],
                VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(2, 8, 0, 0) };
            // The space between notes and the empty part of the card are inert.
            line.HorizontalAlignment = HorizontalAlignment.Left;
            FluentIconMotion.TrackRow(line, icon);
            FluentIconMotion.TrackRow(marker, icon);
            Grid.SetColumn(line, 1);
            item.Children.Add(marker);
            item.Children.Add(line);
            notes.Children.Add(item);
        }
        return notes;
    }
}
