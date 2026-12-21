using System;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using IPAStudio.App.ViewModels;

namespace IPAStudio.App.Views;

/// <summary>Extracts 1–2 uppercase initials for clean contact avatar badges.</summary>
public sealed class InitialsConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string name || string.IsNullOrWhiteSpace(name))
            return "·";

        var parts = name.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return "·";
        if (parts.Length == 1)
        {
            var first = parts[0].FirstOrDefault(char.IsLetterOrDigit);
            return first == '\0' ? "·" : char.ToUpper(first, culture).ToString();
        }

        var c1 = parts[0].FirstOrDefault(char.IsLetterOrDigit);
        var c2 = parts[^1].FirstOrDefault(char.IsLetterOrDigit);
        if (c1 == '\0' && c2 == '\0') return "·";
        if (c2 == '\0') return char.ToUpper(c1, culture).ToString();
        if (c1 == '\0') return char.ToUpper(c2, culture).ToString();
        return $"{char.ToUpper(c1, culture)}{char.ToUpper(c2, culture)}";
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public partial class ICloudView : UserControl
{
    private ICloudViewModel? _vm;
    private ICloudAccountTabViewModel? _subscribedTab;
    private int _lastTabIndex;
    private int _lastSectionIndex;
    private int _resumeTransitionGeneration;
    private string _lastOtpText = "";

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
            var dur = TimeSpan.FromMilliseconds(300);

            ResumePromptCard.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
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
        var dur = TimeSpan.FromMilliseconds(150);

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
        var dur = TimeSpan.FromMilliseconds(260);

        ActiveTabSlide.BeginAnimation(TranslateTransform.XProperty, null);
        ActiveTabSlide.X = 0;

        ActiveTabHost.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
        ActiveTabScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(0.985, 1.0, dur) { EasingFunction = ease });
        ActiveTabScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(0.985, 1.0, dur) { EasingFunction = ease });
        ActiveTabSlide.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(12, 0, dur) { EasingFunction = ease });
    }

    private void AnimateSlideFadeIn(FrameworkElement element, TranslateTransform slide, double fromY = -8)
    {
        var ease = new QuarticEase { EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(230);
        element.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur) { EasingFunction = ease });
        slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(fromY, 0, dur) { EasingFunction = ease });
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
            AnimateSlideFadeIn(AccountTabStripHost, AccountTabStripSlide, fromY: -8);
        }
        else if (e.PropertyName == nameof(ICloudViewModel.ActiveTab))
        {
            if (_vm.ActiveTab is null)
            {
                AttachActiveTab(null);
                return;
            }
            var prevIndex = _lastTabIndex;
            AttachActiveTab(_vm.ActiveTab);
            var newIndex = _vm.ActiveTab is not null ? _vm.Tabs.IndexOf(_vm.ActiveTab) : 0;
            var dir = newIndex >= prevIndex ? 1 : -1;

            if (PasswordInput is not null)
                PasswordInput.Password = ActiveTab?.Password ?? "";

            if (!_vm.ShowResumePrompt && !_vm.IsCheckingSavedSession)
            {
                var ease = new QuarticEase { EasingMode = EasingMode.EaseOut };
                var dur = TimeSpan.FromMilliseconds(240);
                ActiveTabSlide.BeginAnimation(TranslateTransform.YProperty, null);
                ActiveTabSlide.Y = 0;
                ActiveTabHost.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0.15, 1.0, TimeSpan.FromMilliseconds(190)) { EasingFunction = ease });
                ActiveTabSlide.BeginAnimation(TranslateTransform.XProperty,
                    new DoubleAnimation(dir * 16, 0, dur) { EasingFunction = ease });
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
            if (e.PropertyName == nameof(ICloudAccountTabViewModel.NeedsTwoFactorCode) && tab.NeedsTwoFactorCode)
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
                {
                    CodeInput?.Focus();
                    UpdateOtpBoxes(animateAddedIndex: -1);
                });
            }
        }
        else if (e.PropertyName == nameof(ICloudAccountTabViewModel.HasError) && tab.HasError && tab.NeedsTwoFactorCode)
        {
            AnimateOtpShake();
        }
        else if (e.PropertyName == nameof(ICloudAccountTabViewModel.HasPendingRecovery) && tab.HasPendingRecovery)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (RecoveryBanner is not null && RecoveryBannerSlide is not null)
                    AnimateSlideFadeIn(RecoveryBanner, RecoveryBannerSlide, fromY: -10);
            });
        }
        else if (e.PropertyName == nameof(ICloudAccountTabViewModel.OpenNote) && tab.OpenNote is not null)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (NoteReaderHost is not null && NoteReaderSlide is not null)
                    AnimateSlideFadeIn(NoteReaderHost, NoteReaderSlide, fromY: 14);
            });
        }
        else if (e.PropertyName == nameof(ICloudAccountTabViewModel.SelectedTab))
        {
            var dir = tab.SelectedTab >= _lastSectionIndex ? 1 : -1;
            _lastSectionIndex = tab.SelectedTab;

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var dur = TimeSpan.FromMilliseconds(220);
            SectionContentHost.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0.18, 1.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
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

    // ────────────────────────── Animated 6-box OTP Input ──────────────────────────

    private void OnOtpContainerClick(object sender, MouseButtonEventArgs e)
    {
        CodeInput?.Focus();
        if (CodeInput is not null)
            CodeInput.CaretIndex = CodeInput.Text.Length;
    }

    private void OnCodePreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        e.Handled = !e.Text.All(char.IsDigit);
    }

    private void OnCodePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Return)
        {
            e.Handled = true;
            if (ActiveTab is { } tab && tab.SubmitCodeCommand.CanExecute(null))
                tab.SubmitCodeCommand.Execute(null);
        }
        else if (e.Key == Key.V && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            if (Clipboard.ContainsText())
            {
                var digits = new string(Clipboard.GetText().Where(char.IsDigit).Take(6).ToArray());
                if (CodeInput is not null)
                {
                    CodeInput.Text = digits;
                    CodeInput.CaretIndex = digits.Length;
                }
                e.Handled = true;
            }
        }
    }

    private void OnCodeInputFocusChanged(object sender, RoutedEventArgs e)
    {
        UpdateOtpBoxes(animateAddedIndex: -1);
    }

    private void OnCodeInputTextChanged(object sender, TextChangedEventArgs e)
    {
        if (CodeInput is null) return;
        var filtered = new string(CodeInput.Text.Where(char.IsDigit).Take(6).ToArray());
        if (filtered != CodeInput.Text)
        {
            CodeInput.Text = filtered;
            CodeInput.CaretIndex = filtered.Length;
            return;
        }

        var addedIndex = filtered.Length > _lastOtpText.Length ? filtered.Length - 1 : -1;
        _lastOtpText = filtered;
        UpdateOtpBoxes(addedIndex);
    }

    private void UpdateOtpBoxes(int animateAddedIndex)
    {
        Border[] boxes = [OtpBox0, OtpBox1, OtpBox2, OtpBox3, OtpBox4, OtpBox5];
        TextBlock[] chars = [OtpChar0, OtpChar1, OtpChar2, OtpChar3, OtpChar4, OtpChar5];
        ScaleTransform[] scales = [OtpScale0, OtpScale1, OtpScale2, OtpScale3, OtpScale4, OtpScale5];
        TranslateTransform[] slides = [OtpSlide0, OtpSlide1, OtpSlide2, OtpSlide3, OtpSlide4, OtpSlide5];

        var text = CodeInput?.Text ?? "";
        var focused = CodeInput?.IsKeyboardFocused == true;
        var activeIdx = Math.Min(text.Length, 5);

        var accentBrush = TryFindResource("Brush.Accent") as Brush ?? Brushes.DodgerBlue;
        var borderBrush = TryFindResource("Brush.Border") as Brush ?? Brushes.LightGray;
        var accentSoftBrush = TryFindResource("Brush.AccentSoft") as Brush ?? Brushes.AliceBlue;
        var bgBrush = TryFindResource("Brush.Background") as Brush ?? Brushes.White;

        for (var i = 0; i < 6; i++)
        {
            var hasDigit = i < text.Length;
            chars[i].Text = hasDigit ? text[i].ToString() : "";

            var isCurrent = focused && i == activeIdx;
            boxes[i].BorderBrush = (isCurrent || hasDigit) ? accentBrush : borderBrush;
            boxes[i].BorderThickness = new Thickness(isCurrent ? 1.8 : 1.25);
            boxes[i].Background = isCurrent ? accentSoftBrush : bgBrush;

            if (i == animateAddedIndex && hasDigit)
            {
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                var dur = TimeSpan.FromMilliseconds(160);
                chars[i].BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, dur) { EasingFunction = ease });
                scales[i].BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.72, 1.0, dur) { EasingFunction = ease });
                scales[i].BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.72, 1.0, dur) { EasingFunction = ease });
                slides[i].BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(6.0, 0.0, dur) { EasingFunction = ease });
            }
        }
    }

    private void AnimateOtpShake()
    {
        var anim = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(260) };
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(-7, KeyTime.FromPercent(0.18)));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(7, KeyTime.FromPercent(0.38)));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(-5, KeyTime.FromPercent(0.60)));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(4, KeyTime.FromPercent(0.80)));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromPercent(1.0)));
        OtpShakeTransform.BeginAnimation(TranslateTransform.XProperty, anim);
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
