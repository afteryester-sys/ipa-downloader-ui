using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using IPAStudio.App.ViewModels;

namespace IPAStudio.App.Views;

public partial class ICloudView : UserControl
{
    private ICloudViewModel? _vm;

    public ICloudView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Unloaded += OnUnloaded;
    }

    private ICloudViewModel? ViewModel => DataContext as ICloudViewModel;
    private ICloudAccountTabViewModel? ActiveTab => ViewModel?.ActiveTab;

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm is not null)
            _vm.PropertyChanged -= OnVmPropertyChanged;

        _vm = e.NewValue as ICloudViewModel;
        if (_vm is not null)
            _vm.PropertyChanged += OnVmPropertyChanged;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_vm is not null)
            _vm.PropertyChanged -= OnVmPropertyChanged;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_vm is null) return;

        if (e.PropertyName == nameof(ICloudViewModel.ActiveTab))
        {
            if (PasswordInput is not null)
                PasswordInput.Password = ActiveTab?.Password ?? "";

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var dur = TimeSpan.FromMilliseconds(220);
            ActiveTabHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0.15, 1.0, dur) { EasingFunction = ease });
            ActiveTabSlide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(14, 0, dur) { EasingFunction = ease });
        }
        else if (e.PropertyName == nameof(ICloudViewModel.ShowResumePrompt) && _vm.ShowResumePrompt)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var dur = TimeSpan.FromMilliseconds(220);
            ResumePromptCard.BeginAnimation(OpacityProperty, new DoubleAnimation(0.2, 1.0, dur) { EasingFunction = ease });
            ResumePromptScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.95, 1.0, dur) { EasingFunction = ease });
            ResumePromptScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.95, 1.0, dur) { EasingFunction = ease });
        }
    }

    // PasswordBox deliberately does not support binding, so the value is pushed to the
    // active tab viewmodel by hand. It is cleared there as soon as sign-in completes.
    private void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (ActiveTab is { } tab && sender is PasswordBox box) tab.Password = box.Password;
    }

    private void OnPasswordKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (ActiveTab is not { } tab) return;

        if (tab.SignInCommand.CanExecute(null)) tab.SignInCommand.Execute(null);
    }

    // The checkbox updates IsSelected through the binding; this just refreshes the
    // "N selected" counter and the Download button's enabled state.
    private void OnPhotoCheckChanged(object sender, RoutedEventArgs e)
        => ActiveTab?.OnPhotoSelectionChanged();

    // Double-click and Enter both open a note. Selection alone deliberately does not: the
    // body costs a request, and arrowing through the list would fire one per note.
    private void OnNoteActivated(object sender, MouseButtonEventArgs e) => OpenSelectedNote(sender);

    private void OnNoteKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Space)) return;
        OpenSelectedNote(sender);
        e.Handled = true;
    }

    private void OpenSelectedNote(object sender)
    {
        if (ActiveTab is not { } tab) return;
        if (sender is not ListBox { SelectedItem: { } note }) return;

        if (tab.OpenNoteBodyCommand.CanExecute(note)) tab.OpenNoteBodyCommand.Execute(note);
    }
}
