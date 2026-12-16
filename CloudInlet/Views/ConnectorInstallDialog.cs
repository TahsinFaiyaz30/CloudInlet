using CloudInlet.Core.Connectors;
using CloudInlet.Windows;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CloudInlet.Views;

internal sealed class ConnectorInstallDialog : ContentDialog
{
    private readonly ConnectorPlan _plan;
    private readonly Dictionary<string, ComboBox> _choices = new();
    public ConnectorPlan SelectedPlan => new(_plan.Ordered.Select(o => _choices.TryGetValue(o.Manifest.Id, out var choice)
        ? o with { Locations = new[] { (string)((ComboBoxItem)choice.SelectedItem).Tag }.Concat(o.Locations).Distinct().ToArray() } : o).ToArray(), _plan.Notices);

    public ConnectorInstallDialog(ConnectorPlan plan, ConnectorRegistry state, StoreConnectorDelivery delivery, bool updating = false, string? verb = null)
    {
        _plan = plan;
        var action = verb ?? (updating ? "Update" : "Install");
        Title = action switch
        {
            "Enable" => "Enable connector", "Repair" => "Repair connector", "Update" => "Review updates",
            _ => plan.Ordered.Count == 1 ? "Install connector" : "Review installation"
        };
        PrimaryButtonText = action;
        CloseButtonText = "Cancel";
        DefaultButton = ContentDialogButton.None;
        PrimaryButtonStyle = (Style)Microsoft.UI.Xaml.Application.Current.Resources["AccentButtonStyle"];
        var panel = new StackPanel { Spacing = 16, Margin = new Thickness(0, 0, 8, 0) };
        var required = plan.Ordered.SelectMany(o => o.Manifest.Dependencies
            .Where(d => !d.Optional).Select(d => (d.Id, o.Manifest.Name))).ToLookup(d => d.Id, d => d.Name);
        if (required.Count > 0)
            panel.Children.Add(ConnectorPresentation.Line("link", $"{plan.Ordered.Count} packages in this plan",
                "Includes required dependencies. Optional packages stay separate."));
        foreach (var offer in plan.Ordered)
        {
            var m = offer.Manifest;
            var package = new StackPanel { Spacing = 8 };
            var previous = state.Installed.GetValueOrDefault(m.Id);
            var purpose = required.Contains(m.Id) ? $"Required by {string.Join(", ", required[m.Id].Distinct())}" :
                previous is not null && previous.Current.Hash != offer.Hash ? "Update from " + previous.Current.Manifest.Version :
                verb == "Repair" ? "Check the installed files and restore missing or damaged ones. Your settings stay in place." :
                verb == "Enable" ? "Make this connector available to your accounts and transfers." : ConnectorBranding.Summary(m);
            package.Children.Add(ConnectorPresentation.Identity(m, purpose));
            if (updating && m.ReleaseNotes.Length > 0 && previous?.Current.Hash != offer.Hash)
                package.Children.Add(ConnectorPresentation.WhatsNew(m));
            string? packageLocation = null;
            if (delivery.UsesStore(offer.Hash))
                package.Children.Add(ConnectorPresentation.Line("apps", delivery.StoreLabel(offer.Hash)));
            else
            {
                if (delivery.Packaged && offer.Source != ConnectorManager.Local)
                    package.Children.Add(SourceImportDialog.Text("This version is available through the signed catalog instead of the Microsoft Store."));
                if (offer.Locations.Length > 1)
                {
                    var list = new ComboBox { Header = "Download source", HorizontalAlignment = HorizontalAlignment.Stretch };
                    foreach (var location in offer.Locations)
                    {
                        var option = new ComboBoxItem { Content = ConnectorPresentation.SourceLabel(location), Tag = location };
                        ToolTipService.SetToolTip(option, ConnectorPresentation.ReadableAddress(location));
                        list.Items.Add(option);
                    }
                    list.SelectedIndex = 0;
                    package.Children.Add(list); _choices.Add(m.Id, list);
                }
                else if (offer.Locations.Length == 1)
                {
                    packageLocation = offer.Locations[0];
                    var local = new Uri(packageLocation).IsFile;
                    var origin = ConnectorPresentation.SourceLabel(packageLocation);
                    package.Children.Add(ConnectorPresentation.Line(local ? "folder" : "globe", local ?
                        "Local package" : "Download from " + origin, local ? Path.GetFileName(new Uri(packageLocation).LocalPath) : null));
                }
            }
            var verification = ConnectorPresentation.Verification(m.Fingerprint, offer.Source, packageLocation, offer.Hash);
            var details = (StackPanel)verification.Content;
            if (m.Kind == "provider") details.Children.Add(ConnectorPresentation.Highlights(m));
            foreach (var dependency in m.Dependencies)
                details.Children.Add(ConnectorPresentation.Line("link", (dependency.Optional ? "Optional · " : "Required · ") + dependency.Id,
                    $"{dependency.Versions.Min} to below {dependency.Versions.Max}"));
            package.Children.Add(verification);
            panel.Children.Add(package);
        }
        foreach (var notice in plan.Notices)
        {
            if (verb == "Enable" && plan.Ordered.Count == 1 && notice == $"Enable {plan.Ordered[0].Manifest.Name}.") continue;
            panel.Children.Add(ConnectorPresentation.Line("info", notice));
        }
        panel.Children.Add(ConnectorPresentation.Line("info", "Only proceed if you trust the publisher",
            "Connectors run under your Windows account and can access files, credentials and the network."));
        Content = new ScrollViewer { Content = panel, MaxHeight = 420, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }
}
