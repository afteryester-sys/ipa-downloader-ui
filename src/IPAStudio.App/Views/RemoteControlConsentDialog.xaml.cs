using System.Windows;
using IPAStudio.Core.Localization;
using IPAStudio.Core.Services;

namespace IPAStudio.App.Views;

public enum RemoteControlConsentDecision
{
    Deny,
    ViewOnly,
    FullControl,
}

public partial class RemoteControlConsentDialog : Window
{
    public RemoteControlConsentDecision Decision { get; private set; } = RemoteControlConsentDecision.Deny;
    public bool RememberPeer => RememberCheckBox.IsChecked == true;

    public RemoteControlConsentDialog(string peerName, RemoteControlAccessMode requestedMode)
    {
        InitializeComponent();
        PeerNameText.Text = string.IsNullOrWhiteSpace(peerName) ? "Windows PC" : peerName;
        MessageText.Text = requestedMode == RemoteControlAccessMode.FullControl
            ? Loc.Format("L.RC.Consent.MessageControl", PeerNameText.Text)
            : Loc.Format("L.RC.Consent.MessageView", PeerNameText.Text);
    }

    private void OnAllowClick(object sender, RoutedEventArgs e)
    {
        Decision = RemoteControlConsentDecision.FullControl;
        DialogResult = true;
    }

    private void OnViewOnlyClick(object sender, RoutedEventArgs e)
    {
        Decision = RemoteControlConsentDecision.ViewOnly;
        DialogResult = true;
    }

    private void OnDenyClick(object sender, RoutedEventArgs e)
    {
        Decision = RemoteControlConsentDecision.Deny;
        DialogResult = false;
    }
}
