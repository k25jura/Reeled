using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Reeled.Installer.Services;
using Windows.Graphics;

namespace Reeled.Installer;

public sealed partial class MainWindow : Window
{
    private const int WindowWidthDip = 820;
    private const int WindowHeightDip = 520;

    private enum WizardStep { Welcome = 1, Options = 2, Installing = 3, Finished = 4 }
    private WizardStep _currentStep = WizardStep.Welcome;

    private readonly LocalizationService _loc = LocalizationService.Instance;
    private readonly InstallService _installService = new();
    private CancellationTokenSource? _installCts;

    private AppWindow? _appWindow;
    private ElementTheme _currentTheme = ElementTheme.Default;
    private bool _isInitializing = true;
    private int _diskSpaceVersion;
    private string? _resolvedInstallDir;

    // Sliding indicator state
    private double _currentIndicatorY = 0;
    private double _targetIndicatorY = 0;
    private bool _isIndicatorVisible = false;
    private Storyboard? _indicatorStoryboard;

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    public MainWindow()
    {
        InitializeComponent();
        // Version without "v" prefix as requested
        BannerVersionText.Text = Services.SystemIntegrationService.AppVersion;

        ConfigureWindow();
        InitializeLocalization();
        UpdateStepView(animate: false);
        _isInitializing = false;

        RootGrid.ActualThemeChanged += (s, e) => UpdateThemeChrome();
        RootGrid.Loaded += (s, e) =>
        {
            UpdateThemeChrome();
            AnimateIndicatorTo(GetStepRow(_currentStep), false);
            _ = UpdateDiskSpaceAsync();
            NextButton.Focus(FocusState.Programmatic);
        };
    }

    private void ConfigureWindow()
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        if (_appWindow != null)
        {
            _appWindow.Title = _loc["Installer_Title"];

            uint dpi = GetDpiForWindow(hwnd);
            double scale = (dpi > 0 ? dpi : 96) / 96.0;
            int widthPx = (int)Math.Round(WindowWidthDip * scale);
            int heightPx = (int)Math.Round(WindowHeightDip * scale);

            var displayArea = DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Nearest);
            if (displayArea != null)
            {
                var work = displayArea.WorkArea;
                widthPx = Math.Min(widthPx, work.Width);
                heightPx = Math.Min(heightPx, work.Height);
                int x = work.X + Math.Max(0, (work.Width - widthPx) / 2);
                int y = work.Y + Math.Max(0, (work.Height - heightPx) / 2);
                _appWindow.MoveAndResize(new RectInt32(x, y, widthPx, heightPx));
            }
            else
            {
                _appWindow.Resize(new SizeInt32(widthPx, heightPx));
            }

            string iconPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "AppIcon.ico");
            if (File.Exists(iconPath))
            {
                _appWindow.SetIcon(iconPath);
            }

            if (_appWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.IsResizable = false;
                presenter.IsMaximizable = false;
            }

            if (AppWindowTitleBar.IsCustomizationSupported() && _appWindow.TitleBar != null)
            {
                // Hide OS caption buttons so the disabled Maximize box isn't shown; custom Minimize + Close handle it
                _appWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Collapsed;
            }
        }

        InstallPathTextBox.Text = _installService.DefaultInstallDirectory;
        UpdateResetPathVisibility();
    }

    private ElementTheme EffectiveTheme =>
        _currentTheme == ElementTheme.Default ? RootGrid.ActualTheme : _currentTheme;

    private void UpdateThemeChrome()
    {
        var theme = EffectiveTheme;
        bool isLight = theme == ElementTheme.Light;

        // Swap banner and author logos for current theme
        var bannerUri = new Uri(isLight ? "ms-appx:///Assets/dark-banner.svg" : "ms-appx:///Assets/light-banner.svg");
        if (BannerLogoSvg != null && BannerLogoSvg.UriSource != bannerUri)
            BannerLogoSvg.UriSource = bannerUri;

        var authorUri = new Uri(isLight ? "ms-appx:///Assets/author-dark.png" : "ms-appx:///Assets/author-light.png");
        if (AuthorLogoImage != null && AuthorLogoImage.UriSource != authorUri)
            AuthorLogoImage.UriSource = authorUri;

        if (ThemeIcon != null)
            ThemeIcon.Glyph = isLight ? "\uE706" : "\uE708";

        UpdateTitleBarTheme(theme);
    }

    private void UpdateTitleBarTheme(ElementTheme actualTheme)
    {
        if (AppWindowTitleBar.IsCustomizationSupported() && _appWindow?.TitleBar != null)
        {
            var titleBar = _appWindow.TitleBar;
            titleBar.ButtonBackgroundColor = Windows.UI.Color.FromArgb(0, 0, 0, 0);
            titleBar.ButtonInactiveBackgroundColor = Windows.UI.Color.FromArgb(0, 0, 0, 0);

            if (actualTheme == ElementTheme.Dark)
            {
                titleBar.ButtonForegroundColor = Windows.UI.Color.FromArgb(255, 255, 255, 255);
                titleBar.ButtonHoverForegroundColor = Windows.UI.Color.FromArgb(255, 255, 255, 255);
                titleBar.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(30, 255, 255, 255);
                titleBar.ButtonPressedForegroundColor = Windows.UI.Color.FromArgb(180, 255, 255, 255);
                titleBar.ButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(50, 255, 255, 255);
                titleBar.ButtonInactiveForegroundColor = Windows.UI.Color.FromArgb(120, 255, 255, 255);
            }
            else
            {
                titleBar.ButtonForegroundColor = Windows.UI.Color.FromArgb(255, 24, 24, 27);
                titleBar.ButtonHoverForegroundColor = Windows.UI.Color.FromArgb(255, 24, 24, 27);
                titleBar.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(30, 0, 0, 0);
                titleBar.ButtonPressedForegroundColor = Windows.UI.Color.FromArgb(180, 24, 24, 27);
                titleBar.ButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(50, 0, 0, 0);
                titleBar.ButtonInactiveForegroundColor = Windows.UI.Color.FromArgb(120, 0, 0, 0);
            }
        }
    }

    private void InitializeLocalization()
    {
        _loc.LanguageChanged += ApplyLocalization;

        LanguageComboBox.ItemsSource = _loc.SupportedLanguages.Select(l => l.NativeName).ToArray();
        int idx = 0;
        for (int i = 0; i < _loc.SupportedLanguages.Count; i++)
        {
            if (string.Equals(_loc.SupportedLanguages[i].Code, _loc.CurrentLanguage, StringComparison.OrdinalIgnoreCase))
            {
                idx = i;
                break;
            }
        }
        LanguageComboBox.SelectedIndex = idx;
        SyncLanguageTooltip();
        ApplyLocalization();
    }

    private void SyncLanguageTooltip()
    {
        if (LanguageComboBox.SelectedItem is string s && !string.IsNullOrEmpty(s))
        {
            ToolTipService.SetToolTip(LanguageComboBox, s);
        }
    }

    private void ApplyLocalization()
    {
        if (_appWindow != null)
        {
            _appWindow.Title = _loc["Installer_Title"];
        }

        // Left Banner Labels
        StepLabel1.Text = _loc["Installer_Step_Welcome"];
        StepLabel2.Text = _loc["Installer_Step_Options"];
        StepLabel3.Text = _loc["Installer_Step_Installing"];
        StepLabel4.Text = _loc["Installer_Step_Finished"];
        FooterByText.Text = _loc["Footer_By"];
        ToolTipService.SetToolTip(ThemeToggleButton, _loc["Theme_Toggle"]);
        AutomationProperties.SetName(ThemeToggleButton, _loc["Theme_Toggle"]);

        // Step 1
        WelcomeIntroText.Text = _loc["Welcome_Intro"];
        WelcomeHintText.Text = _loc["Welcome_Hint"];
        LanguageLabel.Text = _loc["Welcome_Language"];

        // Step 2
        DestinationFolderLabel.Text = _loc["Options_Destination"];
        BrowseButton.Content = _loc["Options_Browse"];
        ToolTipService.SetToolTip(ResetPathButton, _loc["Options_ResetPath"]);
        AutomationProperties.SetName(ResetPathButton, _loc["Options_ResetPath"]);
        ShortcutsHeaderText.Text = _loc["Options_ShortcutsTitle"];
        DesktopShortcutCheckBox.Content = _loc["Options_Shortcut_Desktop"];
        StartMenuShortcutCheckBox.Content = _loc["Options_Shortcut_StartMenu"];
        VideoAssociationCheckBox.Content = _loc["Options_Association_Video"];
        if (!_isInitializing) _ = UpdateDiskSpaceAsync();

        // Step 4
        FinishedTitleText.Text = _loc["Finished_Title"];
        FinishedSubtitleText.Text = _loc["Finished_Subtitle"];
        LaunchAppCheckBox.Content = _loc["Finished_LaunchApp"];

        // Buttons
        BackButtonText.Text = _loc["Btn_Back"];
        CancelButton.Content = _loc["Btn_Cancel"];

        UpdateStepHeaders();
    }

    private void UpdateStepHeaders()
    {
        switch (_currentStep)
        {
            case WizardStep.Welcome:
                StepHeaderTitle.Text = _loc["Welcome_Title"];
                StepHeaderSubtitle.Text = _loc["Welcome_Subtitle"];
                NextButtonText.Text = _loc["Btn_Next"];
                NextButtonIcon.Glyph = "\uE76C";
                NextButtonIcon.Visibility = Visibility.Visible;
                break;
            case WizardStep.Options:
                StepHeaderTitle.Text = _loc["Options_Title"];
                StepHeaderSubtitle.Text = _loc["Options_Subtitle"];
                NextButtonText.Text = _loc["Btn_Install"];
                NextButtonIcon.Glyph = "\uE896";
                NextButtonIcon.Visibility = Visibility.Visible;
                break;
            case WizardStep.Installing:
                StepHeaderTitle.Text = _loc["Installing_Title"];
                StepHeaderSubtitle.Text = _loc["Installing_Subtitle"];
                break;
            case WizardStep.Finished:
                StepHeaderTitle.Text = _loc["Finished_Title"];
                StepHeaderSubtitle.Text = _loc["Finished_Subtitle"];
                NextButtonText.Text = _loc["Btn_Finish"];
                NextButtonIcon.Glyph = "\uE73E";
                NextButtonIcon.Visibility = Visibility.Visible;
                break;
        }
    }

    private FrameworkElement GetStepRow(WizardStep step) => step switch
    {
        WizardStep.Welcome => StepRow1,
        WizardStep.Options => StepRow2,
        WizardStep.Installing => StepRow3,
        WizardStep.Finished => StepRow4,
        _ => StepRow1
    };

    private void UpdateStepView(bool animate = true)
    {
        WelcomeStepPanel.Visibility = _currentStep == WizardStep.Welcome ? Visibility.Visible : Visibility.Collapsed;
        OptionsStepPanel.Visibility = _currentStep == WizardStep.Options ? Visibility.Visible : Visibility.Collapsed;
        InstallingStepPanel.Visibility = _currentStep == WizardStep.Installing ? Visibility.Visible : Visibility.Collapsed;
        FinishedStepPanel.Visibility = _currentStep == WizardStep.Finished ? Visibility.Visible : Visibility.Collapsed;

        // Button states
        BackButton.IsEnabled = _currentStep == WizardStep.Options;
        BackButton.Visibility = (_currentStep == WizardStep.Installing || _currentStep == WizardStep.Finished)
            ? Visibility.Collapsed : Visibility.Visible;

        CancelButton.IsEnabled = _currentStep != WizardStep.Installing;
        CancelButton.Visibility = _currentStep == WizardStep.Finished ? Visibility.Collapsed : Visibility.Visible;

        NextButton.IsEnabled = _currentStep != WizardStep.Installing;

        UpdateStepIndicators();
        UpdateStepHeaders();
        AnimateIndicatorTo(GetStepRow(_currentStep), animate);

        if (animate)
        {
            PlayEntranceAnimation();
            if (_currentStep == WizardStep.Finished)
            {
                PlayFinishedBadgePop();
            }
        }
    }

    private void AnimateIndicatorTo(FrameworkElement targetRow, bool animate)
    {
        if (ActiveIndicatorPill == null || StepsNavRoot == null || IndicatorTranslation == null)
            return;

        try
        {
            var transform = targetRow.TransformToVisual(StepsNavRoot);
            var pt = transform.TransformPoint(new Windows.Foundation.Point(0, 0));
            double targetY = pt.Y + (targetRow.ActualHeight - 18.0) / 2.0;

            if (!_isIndicatorVisible)
            {
                _currentIndicatorY = targetY;
                _targetIndicatorY = targetY;
                IndicatorTranslation.Y = targetY;
                ActiveIndicatorPill.Opacity = 1.0;
                if (IndicatorScale != null) IndicatorScale.ScaleY = 1.0;
                _isIndicatorVisible = true;
                return;
            }

            if (Math.Abs(_targetIndicatorY - targetY) < 1.0 && _isIndicatorVisible)
                return;

            double fromY = _currentIndicatorY;
            _targetIndicatorY = targetY;

            if (_indicatorStoryboard != null)
            {
                _indicatorStoryboard.Stop();
                _indicatorStoryboard = null;
                IndicatorTranslation.Y = fromY;
                if (IndicatorScale != null) IndicatorScale.ScaleY = 1.0;
            }

            if (!animate)
            {
                _currentIndicatorY = targetY;
                IndicatorTranslation.Y = targetY;
                if (IndicatorScale != null) IndicatorScale.ScaleY = 1.0;
                ActiveIndicatorPill.Opacity = 1.0;
                return;
            }

            double distance = Math.Abs(targetY - fromY);
            var moveSb = new Storyboard();
            var ease = new QuarticEase { EasingMode = EasingMode.EaseOut };

            var animTranslate = new DoubleAnimation
            {
                From = fromY,
                To = targetY,
                Duration = TimeSpan.FromMilliseconds(220),
                EasingFunction = ease
            };
            moveSb.Children.Add(animTranslate);
            Storyboard.SetTarget(animTranslate, IndicatorTranslation);
            Storyboard.SetTargetProperty(animTranslate, "Y");

            if (distance > 5.0 && IndicatorScale != null)
            {
                double stretch = Math.Min(1.18, 1.0 + (distance / 400.0));
                var animScale = new DoubleAnimationUsingKeyFrames();
                animScale.KeyFrames.Add(new DiscreteDoubleKeyFrame { Value = 1.0, KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero) });
                animScale.KeyFrames.Add(new EasingDoubleKeyFrame { Value = stretch, KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(75)), EasingFunction = ease });
                animScale.KeyFrames.Add(new EasingDoubleKeyFrame { Value = 1.0, KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(200)), EasingFunction = ease });
                moveSb.Children.Add(animScale);
                Storyboard.SetTarget(animScale, IndicatorScale);
                Storyboard.SetTargetProperty(animScale, "ScaleY");
            }

            moveSb.Completed += (s, e) =>
            {
                _currentIndicatorY = targetY;
                IndicatorTranslation.Y = targetY;
                if (IndicatorScale != null) IndicatorScale.ScaleY = 1.0;
                _indicatorStoryboard = null;
            };

            _indicatorStoryboard = moveSb;
            moveSb.Begin();
        }
        catch { }
    }

    private void PlayEntranceAnimation()
    {
        var sb = new Storyboard();

        var opacityAnim = new DoubleAnimation
        {
            From = 0.0,
            To = 1.0,
            Duration = new Duration(TimeSpan.FromMilliseconds(180)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(opacityAnim, StepContentContainer);
        Storyboard.SetTargetProperty(opacityAnim, "Opacity");
        sb.Children.Add(opacityAnim);

        var slideAnim = new DoubleAnimation
        {
            From = 10.0,
            To = 0.0,
            Duration = new Duration(TimeSpan.FromMilliseconds(220)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(slideAnim, StepContentTransform);
        Storyboard.SetTargetProperty(slideAnim, "Y");
        sb.Children.Add(slideAnim);

        sb.Begin();
    }

    private void PlayFinishedBadgePop()
    {
        if (FinishedBadgeScale == null) return;
        var sb = new Storyboard();
        var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.35 };
        var sx = new DoubleAnimation { From = 0.72, To = 1.0, Duration = TimeSpan.FromMilliseconds(320), EasingFunction = ease };
        var sy = new DoubleAnimation { From = 0.72, To = 1.0, Duration = TimeSpan.FromMilliseconds(320), EasingFunction = ease };
        Storyboard.SetTarget(sx, FinishedBadgeScale);
        Storyboard.SetTargetProperty(sx, "ScaleX");
        Storyboard.SetTarget(sy, FinishedBadgeScale);
        Storyboard.SetTargetProperty(sy, "ScaleY");
        sb.Children.Add(sx);
        sb.Children.Add(sy);
        sb.Begin();
    }

    private void UpdateStepIndicators()
    {
        UpdateStepRow(StepIcon1, StepLabel1, WizardStep.Welcome, "\uE80F", "\uE80F");
        UpdateStepRow(StepIcon2, StepLabel2, WizardStep.Options, "\uE713", "\uE713");
        UpdateStepRow(StepIcon3, StepLabel3, WizardStep.Installing, "\uE896", "\uE896");
        // Distinct Finished icon: outline circled check while upcoming, filled circled check when reached
        UpdateStepRow(StepIcon4, StepLabel4, WizardStep.Finished, "\uE930", "\uEC61");
    }

    private void UpdateStepRow(FontIcon icon, TextBlock label, WizardStep step, string upcomingGlyph, string activeGlyph)
    {
        if (_currentStep == step)
        {
            icon.Glyph = activeGlyph;
            icon.Opacity = 1.0;
            label.Opacity = 1.0;
            label.FontWeight = FontWeights.SemiBold;
            if (step == WizardStep.Finished &&
                Application.Current.Resources.TryGetValue("AccentTextFillColorPrimaryBrush", out var accentObj) &&
                accentObj is Brush accentBrush)
            {
                icon.Foreground = accentBrush;
            }
            else
            {
                icon.ClearValue(FontIcon.ForegroundProperty);
            }
        }
        else if (_currentStep > step)
        {
            // Completed previous steps use a subtle simple checkmark, visually distinct from Finished's badge
            icon.Glyph = "\uE73E";
            icon.Opacity = 0.6;
            label.Opacity = 0.65;
            label.FontWeight = FontWeights.Normal;
            icon.ClearValue(FontIcon.ForegroundProperty);
        }
        else
        {
            icon.Glyph = upcomingGlyph;
            icon.Opacity = 0.5;
            label.Opacity = 0.5;
            label.FontWeight = FontWeights.Normal;
            icon.ClearValue(FontIcon.ForegroundProperty);
        }
    }

    private void OnNextClicked(object sender, RoutedEventArgs e)
    {
        switch (_currentStep)
        {
            case WizardStep.Welcome:
                _currentStep = WizardStep.Options;
                UpdateStepView();
                break;

            case WizardStep.Options:
                _currentStep = WizardStep.Installing;
                UpdateStepView();
                StartInstallation();
                break;

            case WizardStep.Finished:
                CompleteAndExit();
                break;
        }
    }

    private void OnBackClicked(object sender, RoutedEventArgs e)
    {
        if (_currentStep == WizardStep.Options)
        {
            _currentStep = WizardStep.Welcome;
            UpdateStepView();
        }
    }

    private async void StartInstallation()
    {
        string dest = InstallPathTextBox.Text.Trim();
        if (string.IsNullOrEmpty(dest))
        {
            dest = _installService.DefaultInstallDirectory;
        }
        dest = InstallService.ResolveInstallDirectory(dest);
        _resolvedInstallDir = dest;

        bool desktop = DesktopShortcutCheckBox.IsChecked ?? true;
        bool startMenu = StartMenuShortcutCheckBox.IsChecked ?? true;
        bool videoAssoc = VideoAssociationCheckBox.IsChecked ?? true;

        _installCts = new CancellationTokenSource();
        InstallProgressRing.IsActive = true;
        InstallProgressBar.Value = 0;
        InstallPercentageText.Text = "0%";
        InstallingStatusText.Text = _loc["Installing_Status_Preparing"];
        InstallMetricsRow.Visibility = Visibility.Collapsed;
        InstallMetricLeftText.Text = string.Empty;
        InstallMetricRightText.Text = string.Empty;

        var progress = new Progress<InstallProgress>(p =>
        {
            InstallProgressBar.Value = p.Percentage;
            InstallPercentageText.Text = $"{(int)p.Percentage}%";
            InstallingStatusText.Text = p.StatusText;
            bool hasMetrics = !string.IsNullOrEmpty(p.DetailLeft) || !string.IsNullOrEmpty(p.DetailRight);
            InstallMetricsRow.Visibility = hasMetrics ? Visibility.Visible : Visibility.Collapsed;
            InstallMetricLeftText.Text = p.DetailLeft ?? string.Empty;
            InstallMetricRightText.Text = p.DetailRight ?? string.Empty;
        });

        try
        {
            await _installService.InstallAsync(dest, desktop, startMenu, videoAssoc, progress, _installCts.Token);
            InstallProgressBar.Value = 100;
            InstallPercentageText.Text = "100%";
            InstallingStatusText.Text = _loc["Installing_Status_Finishing"];
            InstallMetricsRow.Visibility = Visibility.Collapsed;
            await Task.Delay(320);
            _currentStep = WizardStep.Finished;
            UpdateStepView();
        }
        catch (OperationCanceledException)
        {
            _currentStep = WizardStep.Options;
            UpdateStepView();
        }
        catch (Exception ex)
        {
            InstallProgressRing.IsActive = false;
            InstallingStatusText.Text = ex.Message;
            CancelButton.IsEnabled = true;
            BackButton.IsEnabled = true;
            BackButton.Visibility = Visibility.Visible;
        }
    }

    private void CompleteAndExit()
    {
        if (LaunchAppCheckBox.IsChecked == true)
        {
            string dest = _resolvedInstallDir ?? InstallPathTextBox.Text.Trim();
            string exe = Path.Combine(dest, "Reeled.exe");
            if (File.Exists(exe))
            {
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = exe,
                        WorkingDirectory = dest,
                        UseShellExecute = true
                    });
                }
                catch { }
            }
        }

        this.Close();
    }

    private void OnMinimizeWindowClicked(object sender, RoutedEventArgs e)
    {
        if (_appWindow?.Presenter is OverlappedPresenter presenter)
        {
            presenter.Minimize();
        }
    }

    private void OnCloseCaptionClicked(object sender, RoutedEventArgs e)
    {
        if (_currentStep == WizardStep.Finished)
        {
            this.Close();
            return;
        }
        OnCancelClicked(sender, e);
    }

    private void OnCloseCaptionPointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        CloseCaptionButton.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 196, 43, 28));
        CloseCaptionIcon.Foreground = new SolidColorBrush(Colors.White);
    }

    private void OnCloseCaptionPointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        CloseCaptionButton.ClearValue(Button.BackgroundProperty);
        CloseCaptionIcon.ClearValue(FontIcon.ForegroundProperty);
    }

    private async void OnCancelClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            Title = _loc["Dialog_Cancel_Title"],
            Content = _loc["Dialog_Cancel_Message"],
            PrimaryButtonText = _loc["Dialog_Cancel_Yes"],
            CloseButtonText = _loc["Dialog_Cancel_No"],
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = EffectiveTheme,
            XamlRoot = RootGrid.XamlRoot
        };

        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary)
        {
            _installCts?.Cancel();
            this.Close();
        }
    }

    private async void OnBrowseClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FolderPicker();
            picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.ComputerFolder;
            picker.FileTypeFilter.Add("*");

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

            var folder = await picker.PickSingleFolderAsync();
            if (folder != null)
            {
                InstallPathTextBox.Text = Path.Combine(folder.Path, "Reeled");
            }
        }
        catch { }
    }

    private void OnResetPathClicked(object sender, RoutedEventArgs e)
    {
        InstallPathTextBox.Text = _installService.DefaultInstallDirectory;
    }

    private void UpdateResetPathVisibility()
    {
        if (ResetPathButton == null || InstallPathTextBox == null) return;
        bool isDefault = string.Equals(
            InstallPathTextBox.Text.Trim().TrimEnd('\\', '/'),
            _installService.DefaultInstallDirectory.TrimEnd('\\', '/'),
            StringComparison.OrdinalIgnoreCase);
        ResetPathButton.Visibility = isDefault ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnInstallPathTextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateResetPathVisibility();
        if (!_isInitializing) _ = UpdateDiskSpaceAsync();
    }

    private async Task UpdateDiskSpaceAsync()
    {
        string path = InstallPathTextBox?.Text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(path)) path = "C:\\";

        int version = ++_diskSpaceVersion;
        if (SpaceRequiredText != null)
            SpaceRequiredText.Text = _loc.Format("Options_SpaceRequired", 220);

        long freeBytes = await Task.Run(() => _installService.GetDriveFreeSpaceBytes(path));
        if (version != _diskSpaceVersion || SpaceAvailableText == null) return;

        double freeGb = freeBytes / (1024.0 * 1024.0 * 1024.0);
        SpaceAvailableText.Text = _loc.Format("Options_SpaceAvailable", $"{freeGb:0.#}");
    }

    private void OnLanguageSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        SyncLanguageTooltip();
        if (_isInitializing) return;
        int idx = LanguageComboBox.SelectedIndex;
        if (idx >= 0 && idx < _loc.SupportedLanguages.Count)
        {
            _loc.SetLanguage(_loc.SupportedLanguages[idx].Code);
        }
    }

    private void OnThemeToggleClicked(object sender, RoutedEventArgs e)
    {
        _currentTheme = EffectiveTheme == ElementTheme.Dark ? ElementTheme.Light : ElementTheme.Dark;
        RootGrid.RequestedTheme = _currentTheme;
        UpdateThemeChrome();
    }
}
