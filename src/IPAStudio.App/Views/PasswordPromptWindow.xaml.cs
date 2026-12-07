using System.Windows;
using System.Windows.Input;
using IPAStudio.Core.Localization;

namespace IPAStudio.App.Views;

public partial class PasswordPromptWindow : Window
{
    private readonly string _expectedPassword;

    public PasswordPromptWindow(string expectedPassword)
    {
        _expectedPassword = expectedPassword;
        InitializeComponent();
        Loaded += (_, _) => PasswordInput.Focus();
    }

    private void OnPasswordKeyDown(object sender, KeyEventArgs e)
    {
        if (ErrorLabel.Visibility == Visibility.Visible)
        {
            ErrorLabel.Visibility = Visibility.Collapsed;
        }

        if (e.Key == Key.Enter)
        {
            TryConfirm();
            e.Handled = true;
        }
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e) => TryConfirm();

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void TryConfirm()
    {
        if (string.Equals(PasswordInput.Password.Trim(), _expectedPassword, StringComparison.Ordinal))
        {
            DialogResult = true;
            Close();
            return;
        }

        ErrorLabel.Text = Loc.Get("L.Stats.Devices.WrongPassword");
        ErrorLabel.Visibility = Visibility.Visible;
        PasswordInput.SelectAll();
        PasswordInput.Focus();
    }
}
