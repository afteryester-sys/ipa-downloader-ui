using System.Windows;
using System.Windows.Input;
using IPAStudio.App.ViewModels;
using IPAStudio.Core.Localization;

namespace IPAStudio.App.Controls;

/// <summary>
/// Attached behavior that makes any element (such as an Apple ID / iCloud email label)
/// copy its bound text to the clipboard on left-click and display a confirmation toast.
/// </summary>
public static class CopyOnClick
{
    public static readonly DependencyProperty TextProperty =
        DependencyProperty.RegisterAttached(
            "Text",
            typeof(string),
            typeof(CopyOnClick),
            new PropertyMetadata(null, OnTextChanged));

    public static string? GetText(DependencyObject obj) => (string?)obj.GetValue(TextProperty);
    public static void SetText(DependencyObject obj, string? value) => obj.SetValue(TextProperty, value);

    public static readonly DependencyProperty OnlyEmailProperty =
        DependencyProperty.RegisterAttached(
            "OnlyEmail",
            typeof(bool),
            typeof(CopyOnClick),
            new PropertyMetadata(false, OnTextChanged));

    public static bool GetOnlyEmail(DependencyObject obj) => (bool)obj.GetValue(OnlyEmailProperty);
    public static void SetOnlyEmail(DependencyObject obj, bool value) => obj.SetValue(OnlyEmailProperty, value);

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element) return;

        element.MouseLeftButtonUp -= OnMouseLeftButtonUp;

        var text = GetText(element);
        var active = IsCopyable(element, text);
        if (active)
        {
            element.MouseLeftButtonUp += OnMouseLeftButtonUp;
            element.Cursor = Cursors.Hand;
            element.ToolTip = Loc.Get("L.Common.CopyHint");
        }
        else
        {
            element.ClearValue(FrameworkElement.CursorProperty);
            element.ClearValue(FrameworkElement.ToolTipProperty);
        }
    }

    private static bool IsCopyable(DependencyObject d, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return !GetOnlyEmail(d) || text.Contains('@');
    }

    private static void OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement element) return;
        var text = GetText(element);
        if (!IsCopyable(element, text)) return;

        try
        {
            Clipboard.SetText(text!.Trim());
            e.Handled = true;
            if (App.Services?.GetService(typeof(ShellViewModel)) is ShellViewModel shell)
            {
                shell.ShowToast(text.Trim(), Loc.Get("L.Common.Copied"), "✓");
            }
        }
        catch
        {
            // Clipboard may be briefly locked by another process.
        }
    }
}
