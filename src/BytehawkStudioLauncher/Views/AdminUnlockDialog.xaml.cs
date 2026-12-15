using System.Windows;
using Bytehawk.Launcher.Services;

namespace Bytehawk.Launcher.Views;

/// <summary>Asks for the admin password. Checks it by trying to open the locked part of the catalog.</summary>
public partial class AdminUnlockDialog : Window
{
    private readonly Func<string, bool> _check;
    private int _attempts;

    /// <summary>The password that worked (only set when the dialog returns true).</summary>
    public string? Password { get; private set; }

    public bool Remember => RememberBox.IsChecked == true;

    /// <param name="check">Returns true when the password opens the admin apps.</param>
    /// <param name="catalogMissing">True when the online catalog couldn't be loaded, so nothing can be checked yet.</param>
    public AdminUnlockDialog(Func<string, bool> check, bool catalogMissing)
    {
        InitializeComponent();
        _check = check;
        SourceInitialized += (_, _) => ThemeService.ApplyTitleBar(this);
        if (catalogMissing)
            ShowError("The online catalog hasn't loaded yet, so the password can't be checked. Check your internet connection, then try again (Settings → Reload catalog).");
        Loaded += (_, _) => PasswordInput.Focus();
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private void PasswordInput_Changed(object sender, RoutedEventArgs e)
    {
        if (_attempts > 0) ErrorText.Visibility = Visibility.Collapsed;
    }

    private async void Ok_Click(object sender, RoutedEventArgs e)
    {
        string password = PasswordInput.Password;
        if (password.Length == 0) { ShowError("Enter the admin password."); return; }
        OkButton.IsEnabled = false;
        OkButton.Content = "Checking…";
        // Key stretching takes a moment; keep the window responsive.
        bool ok = await Task.Run(() => _check(password));
        OkButton.IsEnabled = true;
        OkButton.Content = "Unlock";
        if (!ok)
        {
            _attempts++;
            // Slow down guessing a little more with every wrong try.
            if (_attempts > 2) await Task.Delay(Math.Min(10, _attempts) * 400);
            ShowError("That password isn't right.");
            PasswordInput.SelectAll();
            PasswordInput.Focus();
            return;
        }
        Password = password;
        DialogResult = true;
    }
}
