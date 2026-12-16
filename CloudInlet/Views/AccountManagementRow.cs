using CloudInlet.Application;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CloudInlet.Views;

internal static class AccountManagementRow
{
    internal static FrameworkElement Create(ClientController controller, string provider, string account, string name,
        Action refresh, Action<Exception> failed, Action? edit = null, bool allowForget = true)
    {
        var panel = new StackPanel { Spacing = 6 };
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var label = SourceImportDialog.Heading(name);
        label.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(label);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        Grid.SetColumn(actions, 1); row.Children.Add(actions); panel.Children.Add(row);
        if (edit is not null)
        {
            var connection = SourceImportDialog.ActionButton("Edit connection");
            connection.Click += (_, _) => edit();
            actions.Children.Add(connection);
        }
        var manage = SourceImportDialog.ActionButton("Manage");
        actions.Children.Add(manage);
        var editor = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
        var field = new TextBox { Header = "Account name", Text = name, MaxLength = 120 };
        var preferred = new CheckBox { Content = "Use as default account", IsChecked = controller.DefaultAccount(provider) == account };
        if (preferred.IsChecked == true) preferred.IsEnabled = false;
        var save = SourceImportDialog.ActionButton("Save");
        editor.Children.Add(field); editor.Children.Add(preferred); editor.Children.Add(save);
        if (allowForget)
        {
            var forget = SourceImportDialog.ActionButton("Disconnect account");
            var confirm = SourceImportDialog.ActionButton("Confirm disconnect");
            confirm.Visibility = Visibility.Collapsed;
            forget.Click += (_, _) => confirm.Visibility = Visibility.Visible;
            confirm.Click += (_, _) => { try { controller.ForgetServiceAccount(provider, account); refresh(); } catch (Exception e) { failed(e); } };
            editor.Children.Add(forget); editor.Children.Add(confirm);
        }
        save.Click += async (_, _) =>
        {
            save.IsEnabled = false;
            try
            {
                await controller.UpdateAccountLabelAsync(provider, account, field.Text, preferred.IsChecked == true);
                editor.Visibility = Visibility.Collapsed;
                refresh();
            }
            catch (Exception e) { failed(e); }
            finally { save.IsEnabled = true; }
        };
        manage.Click += (_, _) => editor.Visibility = editor.Visibility == Visibility.Collapsed ? Visibility.Visible : Visibility.Collapsed;
        if (preferred.IsChecked == true) panel.Children.Add(SourceImportDialog.Text("Default account", true));
        panel.Children.Add(editor);
        return SourceImportDialog.Surface(panel);
    }
}
