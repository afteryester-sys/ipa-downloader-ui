using System.Windows;
using System.Windows.Input;
using IPAStudio.Core.Localization;

namespace IPAStudio.App.Views;

public partial class PasswordPromptWindow : Window
{
    private readonly string _expectedPassword;

    public PasswordPromptWindow(
        string expectedPassword,
        string? title = null,
        string? subtitle = null,
        string? prompt = null,
        string? confirmText = null,
        bool isDestructive = true)
    {
        _expectedPassword = expectedPassword;
        InitializeComponent();

        if (!string.IsNullOrWhiteSpace(title))
        {
            Title = title;
            TitleText.Text = title;
        }
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            SubtitleText.Text = subtitle;
        }
        if (!string.IsNullOrWhiteSpace(prompt))
        {
            PromptText.Text = prompt;
        }
        if (!string.IsNullOrWhiteSpace(confirmText))
        {
            ConfirmButton.Content = confirmText;
        }
        if (!isDestructive)
        {
            BadgeBorder.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "Brush.AccentSoft");
            BadgeGlyph.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "Brush.Accent");
            ConfirmButton.SetResourceReference(StyleProperty, "Button.Primary");
        }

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
