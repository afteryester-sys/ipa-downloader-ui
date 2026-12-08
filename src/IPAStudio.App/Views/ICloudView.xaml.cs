using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using IPAStudio.App.ViewModels;

namespace IPAStudio.App.Views;

public partial class ICloudView : UserControl
{
    private ICloudViewModel? _vm;
    private ICloudAccountTabViewModel? _subscribedTab;
    private int _lastTabIndex;
    private int _lastSectionIndex;
    private int _resumeTransitionGeneration;

    public ICloudView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private ICloudViewModel? ViewModel => DataContext as ICloudViewModel;
    private ICloudAccountTabViewModel? ActiveTab => ViewModel?.ActiveTab;

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        DetachVm();
        _vm = e.NewValue as ICloudViewModel;
        if (_vm is not null)
        {
            _vm.PropertyChanged += OnVmPropertyChanged;
            AttachActiveTab(_vm.ActiveTab);
            SyncSurfaceState(animate: IsLoaded);
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnVmPropertyChanged;
            _vm.PropertyChanged += OnVmPropertyChanged;
            AttachActiveTab(_vm.ActiveTab);
        }
        SyncSurfaceState(animate: true);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        DetachVm();
    }

    private void DetachVm()
    {
        if (_subscribedTab is not null)
        {
            _subscribedTab.PropertyChanged -= OnActiveTabPropertyChanged;
            _subscribedTab = null;
        }
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnVmPropertyChanged;
        }
    }

    private void AttachActiveTab(ICloudAccountTabViewModel? tab)
    {
        if (ReferenceEquals(_subscribedTab, tab)) return;
        if (_subscribedTab is not null)
            _subscribedTab.PropertyChanged -= OnActiveTabPropertyChanged;

        _subscribedTab = tab;
        if (_subscribedTab is not null)
        {
            _lastSectionIndex = _subscribedTab.SelectedTab;
            _subscribedTab.PropertyChanged += OnActiveTabPropertyChanged;
        }
        if (_vm is not null && tab is not null)
        {
            var idx = _vm.Tabs.IndexOf(tab);
            if (idx >= 0) _lastTabIndex = idx;
        }
    }

    private void SyncSurfaceState(bool animate)
    {
        if (_vm is null) return;

        var gen = ++_resumeTransitionGeneration;

        if (_vm.IsCheckingSavedSession)
        {
            ActiveTabHost.Visibility = Visibility.Collapsed;
            ResumePromptHost.Visibility = Visibility.Collapsed;
            CheckingSessionHost.Visibility = Visibility.Visible;
            CheckingSessionHost.BeginAnimation(OpacityProperty, null);
            CheckingSessionHost.Opacity = 0;

            var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200))
            {
                BeginTime = TimeSpan.FromMilliseconds(110),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            CheckingSessionHost.BeginAnimation(OpacityProperty, fade);
            return;
        }

        CheckingSessionHost.BeginAnimation(OpacityProperty, null);
        CheckingSessionHost.Visibility = Visibility.Collapsed;

        if (_vm.ShowResumePrompt)
        {
            ActiveTabHost.Visibility = Visibility.Collapsed;
            ResumePromptHost.Visibility = Visibility.Visible;
            if (animate)
            {
                AnimateResumePromptIn();
            }
            else
            {
                ResumePromptCard.BeginAnimation(OpacityProperty, null);
                ResumePromptScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                ResumePromptScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                ResumePromptTranslate.BeginAnimation(TranslateTransform.YProperty, null);
                ResumePromptCard.Opacity = 1;
                ResumePromptScale.ScaleX = 1;
                ResumePromptScale.ScaleY = 1;
                ResumePromptTranslate.Y = 0;
            }
        }
        else
        {
            if (ResumePromptHost.Visibility == Visibility.Visible && animate)
            {
                AnimateResumePromptOutAndShowWorkspace(gen);
            }
            else
            {
                ResumePromptHost.Visibility = Visibility.Collapsed;
                ActiveTabHost.Visibility = Visibility.Visible;
                if (animate)
                {
                    AnimateWorkspaceEnter();
                }
            }
        }
    }

    private void AnimateResumePromptIn()
    {
        ResumePromptCard.BeginAnimation(OpacityProperty, null);
        ResumePromptScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        ResumePromptScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        ResumePromptTranslate.BeginAnimation(TranslateTransform.YProperty, null);

        ResumePromptCard.Opacity = 0;
        ResumePromptScale.ScaleX = 0.94;
        ResumePromptScale.ScaleY = 0.94;
        ResumePromptTranslate.Y = 18;

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_vm is not { ShowResumePrompt: true }) return;

            var ease = new QuarticEase { EasingMode = EasingMode.EaseOut };
            var dur = TimeSpan.FromMilliseconds(310);

            ResumePromptCard.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });
            ResumePromptScale.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(0.94, 1.0, dur) { EasingFunction = ease });
            ResumePromptScale.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(0.94, 1.0, dur) { EasingFunction = ease });
            ResumePromptTranslate.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(18, 0, dur) { EasingFunction = ease });
        }));
    }

    private void AnimateResumePromptOutAndShowWorkspace(int generation)
    {
        var easeIn = new CubicEase { EasingMode = EasingMode.EaseIn };
        var dur = TimeSpan.FromMilliseconds(155);

        var fadeOut = new DoubleAnimation(0, dur) { EasingFunction = easeIn };
        fadeOut.Completed += (_, _) =>
        {
            if (generation != _resumeTransitionGeneration) return;
            ResumePromptHost.Visibility = Visibility.Collapsed;
            ActiveTabHost.Visibility = Visibility.Visible;
            AnimateWorkspaceEnter();
        };

        ResumePromptScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(0.965, dur) { EasingFunction = easeIn });
        ResumePromptScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(0.965, dur) { EasingFunction = easeIn });
        ResumePromptTranslate.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(-10, dur) { EasingFunction = easeIn });
        ResumePromptCard.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void AnimateWorkspaceEnter()
    {
        var ease = new QuarticEase { EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(280);

        ActiveTabSlide.BeginAnimation(TranslateTransform.XProperty, null);
        ActiveTabSlide.X = 0;

        ActiveTabHost.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        ActiveTabScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(0.982, 1.0, dur) { EasingFunction = ease });
        ActiveTabScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(0.982, 1.0, dur) { EasingFunction = ease });
        ActiveTabSlide.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(14, 0, dur) { EasingFunction = ease });
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_vm is null) return;

        if (e.PropertyName is nameof(ICloudViewModel.ShowResumePrompt) or nameof(ICloudViewModel.IsCheckingSavedSession))
        {
            SyncSurfaceState(animate: true);
        }
        else if (e.PropertyName == nameof(ICloudViewModel.ShowAccountTabs) && _vm.ShowAccountTabs)
        {
            var ease = new QuarticEase { EasingMode = EasingMode.EaseOut };
            var dur = TimeSpan.FromMilliseconds(240);
            AccountTabStripHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur) { EasingFunction = ease });
            AccountTabStripSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-8, 0, dur) { EasingFunction = ease });
        }
        else if (e.PropertyName == nameof(ICloudViewModel.ActiveTab))
        {
            var prevIndex = _lastTabIndex;
            AttachActiveTab(_vm.ActiveTab);
            var newIndex = _vm.ActiveTab is not null ? _vm.Tabs.IndexOf(_vm.ActiveTab) : 0;
            var dir = newIndex >= prevIndex ? 1 : -1;

            if (PasswordInput is not null)
                PasswordInput.Password = ActiveTab?.Password ?? "";

            if (!_vm.ShowResumePrompt && !_vm.IsCheckingSavedSession)
            {
                var ease = new QuarticEase { EasingMode = EasingMode.EaseOut };
                var dur = TimeSpan.FromMilliseconds(250);
                ActiveTabSlide.BeginAnimation(TranslateTransform.YProperty, null);
                ActiveTabSlide.Y = 0;
                ActiveTabHost.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0.15, 1.0, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
                ActiveTabSlide.BeginAnimation(TranslateTransform.XProperty,
                    new DoubleAnimation(dir * 18, 0, dur) { EasingFunction = ease });
            }
        }
    }

    private void OnActiveTabPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_vm is null || _vm.ShowResumePrompt || _vm.IsCheckingSavedSession) return;
        if (sender is not ICloudAccountTabViewModel tab) return;

        if (e.PropertyName is nameof(ICloudAccountTabViewModel.IsSignedIn) or nameof(ICloudAccountTabViewModel.NeedsTwoFactorCode))
        {
            AnimateWorkspaceEnter();
        }
        else if (e.PropertyName == nameof(ICloudAccountTabViewModel.SelectedTab))
        {
            var dir = tab.SelectedTab >= _lastSectionIndex ? 1 : -1;
            _lastSectionIndex = tab.SelectedTab;

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var dur = TimeSpan.FromMilliseconds(220);
            SectionContentHost.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0.2, 1.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
            SectionContentSlide.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(dir * 14, 0, dur) { EasingFunction = ease });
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
