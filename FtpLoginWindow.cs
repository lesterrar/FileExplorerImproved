using System.Windows;
using System.Windows.Controls;

namespace FileExpImproved;

/// Small modal sign-in dialog for an FTP server. Blank user name means anonymous. The password is only kept in memory.
internal sealed class FtpLoginWindow : Window
{
    readonly TextBox _host = new() { Margin = new Thickness(0, 2, 0, 10) };
    readonly TextBox _user = new() { Margin = new Thickness(0, 2, 0, 10) };
    readonly PasswordBox _pass = new() { Margin = new Thickness(0, 2, 0, 10) };

    public string Host => _host.Text.Trim();
    public string User => _user.Text.Trim();
    public string Password => _pass.Password;
    public bool Encrypted => _ftps.IsChecked == true;
    public bool AcceptAnyCertificate => _acceptAny.IsChecked == true;

    readonly CheckBox _ftps = new() { Content = "Encrypted connection (FTPS)", IsChecked = true, Margin = new Thickness(0, 0, 0, 6) };
    readonly CheckBox _acceptAny = new()
    {
        Content = "Accept untrusted certificate (insecure)",
        ToolTip = "Only for self-signed servers you trust. Without this, FTPS rejects certificates Windows does not trust.",
        Margin = new Thickness(0, 0, 0, 10),
    };

    public FtpLoginWindow(Window owner)
    {
        Title = "Connect to FTP server";
        Owner = owner;
        Width = 380;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock { Text = "Server address (for example ftp.example.com)" });
        panel.Children.Add(_host);
        panel.Children.Add(new TextBlock { Text = "User name (blank for anonymous)" });
        panel.Children.Add(_user);
        panel.Children.Add(new TextBlock { Text = "Password" });
        panel.Children.Add(_pass);
        panel.Children.Add(_ftps);
        panel.Children.Add(_acceptAny);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ok = new Button { Content = "Connect", Padding = new Thickness(16, 4, 16, 4), IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", Padding = new Thickness(16, 4, 16, 4), IsCancel = true };
        ok.Click += (_, _) =>
        {
            if (Host.Length == 0)
            {
                MessageBox.Show(this, "Enter a server address first.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            DialogResult = true;
        };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        Content = panel;
    }
}
