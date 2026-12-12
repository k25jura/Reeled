using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Reeled.Installer.Services;
using Windows.Graphics;

namespace Reeled.Installer.Views;

public sealed partial class UninstallWindow : Window
{
    private const int WindowWidthDip = 590;
    private const int WindowHeightDip = 435;

    private readonly LocalizationService _loc = LocalizationService.Instance;
    private readonly InstallService _installService = new();
    private AppWindow? _appWindow;
    private ElementTheme _currentTheme = ElementTheme.Default;
    private bool _isUninstallCompleted = false;

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr processId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private static readonly IntPtr HWND_NOTOPMOST = new(-2);
    private const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_SHOWWINDOW = 0x40;

    public UninstallWindow()
    {
        InitializeComponent();
        UninstallVersionText.Text = SystemIntegrationService.AppVersion;

        ConfigureWindow();
        ApplyLocalization();

        RootGrid.ActualThemeChanged += (s, e) => UpdateThemeChrome();
        RootGrid.Loaded += (s, e) =>
        {
            UpdateThemeChrome();
            BringToFront();
            UninstallButton.Focus(FocusState.Programmatic);
        };
    }

    public void ActivateAndBringToForeground()
    {
        Activate();
        BringToFront();
    }

    /// <summary>
    /// The uninstaller is started by WMI (outside Settings' job), so Windows doesn't count it as launched
    /// by the user and keeps it behind. The stager hands its foreground right over; if that hasn't
    /// arrived, join the foreground thread's input queue, which lets SetForegroundWindow through, and
    /// pass through topmost so the window is at least on top of Settings.
    /// </summary>
    private void BringToFront()
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            ShowWindow(hwnd, 9); // SW_RESTORE
            if (GetForegroundWindow() == hwnd) return;

            if (!SetForegroundWindow(hwnd))
            {
                uint foregroundThread = GetWindowThreadProcessId(GetForegroundWindow(), IntPtr.Zero);
                uint thisThread = GetCurrentThreadId();
                bool attached = foregroundThread != 0 && foregroundThread != thisThread &&
                                AttachThreadInput(thisThread, foregroundThread, true);
                try
                {
                    SetForegroundWindow(hwnd);
                }
                finally
                {
                    if (attached) AttachThreadInput(thisThread, foregroundThread, false);
                }
            }

            SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
            SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
            BringWindowToTop(hwnd);
            Program.Trace($"Uninstall window shown, foreground={GetForegroundWindow() == hwnd}");
        }
        catch { }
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
            _appWindow.Title = _loc["Uninstall_Title"];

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

            _appWindow.Closing += (s, e) =>
            {
                App.ScheduleTempCleanup();
                Environment.Exit(_isUninstallCompleted ? 0 : 1);
            };
        }

        string installDir = App.TargetInstallDirectory ?? _installService.DefaultInstallDirectory;
        LocationPathText.Text = installDir;
        ToolTipService.SetToolTip(LocationPathText, installDir);
    }

    private ElementTheme EffectiveTheme =>
        _currentTheme == ElementTheme.Default ? RootGrid.ActualTheme : _currentTheme;

    private void UpdateThemeChrome()
    {
        var theme = EffectiveTheme;
        bool isLight = theme == ElementTheme.Light;

        var bannerUri = new Uri(isLight ? "ms-appx:///Assets/dark-banner.svg" : "ms-appx:///Assets/light-banner.svg");
        if (UninstallLogoSvg != null && UninstallLogoSvg.UriSource != bannerUri)
            UninstallLogoSvg.UriSource = bannerUri;

        var authorUri = new Uri(isLight ? "ms-appx:///Assets/author-dark.png" : "ms-appx:///Assets/author-light.png");
        if (UninstallAuthorLogoImage != null && UninstallAuthorLogoImage.UriSource != authorUri)
            UninstallAuthorLogoImage.UriSource = authorUri;

        if (ThemeIcon != null)
            ThemeIcon.Glyph = isLight ? "\uE706" : "\uE708";

        UpdateTitleBarTheme(theme);
    }

    private void UpdateTitleBarTheme(ElementTheme theme)
    {
        if (AppWindowTitleBar.IsCustomizationSupported() && _appWindow?.TitleBar != null)
        {
            var titleBar = _appWindow.TitleBar;
            titleBar.ButtonBackgroundColor = Windows.UI.Color.FromArgb(0, 0, 0, 0);
            titleBar.ButtonInactiveBackgroundColor = Windows.UI.Color.FromArgb(0, 0, 0, 0);

            if (theme == ElementTheme.Dark)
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

    private void ApplyLocalization()
    {
        if (_appWindow != null)
        {
            _appWindow.Title = _loc["Uninstall_Title"];
        }

        TitleText.Text = _loc["Uninstall_Confirm_Title"];
        SubtitleText.Text = _loc["Uninstall_Confirm_Message"];
        LocationLabelText.Text = _loc["Uninstall_LocationLabel"];
        WipeUserDataCheckBox.Content = _loc["Uninstall_WipeData"];
        WipeUserDataHintText.Text = _loc["Uninstall_WipeDataHint"];
        FooterByText.Text = _loc["Footer_By"];
        ToolTipService.SetToolTip(ThemeToggleButton, _loc["Theme_Toggle"]);
        AutomationProperties.SetName(ThemeToggleButton, _loc["Theme_Toggle"]);

        DoneTitleText.Text = _loc["Uninstall_Finished_Title"];
        DoneSubtitleText.Text = _loc["Uninstall_Finished_Message"];

        UninstallButton.Content = _loc["Uninstall_Btn_Uninstall"];
        CancelButton.Content = _loc["Btn_Cancel"];
        CloseButton.Content = _loc["Uninstall_Btn_Close"];
    }

    private void PlayStepTransition()
    {
        var sb = new Storyboard();
        var fade = new DoubleAnimation
        {
            From = 0.0,
            To = 1.0,
            Duration = TimeSpan.FromMilliseconds(180),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(fade, BodyContainer);
        Storyboard.SetTargetProperty(fade, "Opacity");
        sb.Children.Add(fade);

        var slide = new DoubleAnimation
        {
            From = 10.0,
            To = 0.0,
            Duration = TimeSpan.FromMilliseconds(220),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(slide, BodyTransform);
        Storyboard.SetTargetProperty(slide, "Y");
        sb.Children.Add(slide);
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

    private void OnThemeToggleClicked(object sender, RoutedEventArgs e)
    {
        _currentTheme = EffectiveTheme == ElementTheme.Dark ? ElementTheme.Light : ElementTheme.Dark;
        RootGrid.RequestedTheme = _currentTheme;
        UpdateThemeChrome();
    }

    private async void OnUninstallClicked(object sender, RoutedEventArgs e)
    {
        ConfirmPanel.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Visible;
        UninstallProgressRing.IsActive = true;
        UninstallButton.IsEnabled = false;
        CancelButton.IsEnabled = false;
        PlayStepTransition();

        bool wipe = WipeUserDataCheckBox.IsChecked == true;
        string installDir = App.TargetInstallDirectory ?? _installService.DefaultInstallDirectory;

        var progress = new Progress<InstallProgress>(p =>
        {
            UninstallProgressBar.Value = p.Percentage;
            ProgressPercentText.Text = $"{(int)p.Percentage}%";
            ProgressStatusText.Text = p.StatusText;
        });

        try
        {
            await _installService.UninstallAsync(installDir, wipe, progress);
        }
        catch (Exception ex)
        {
            ProgressStatusText.Text = $"Error: {ex.Message}";
        }

        UninstallProgressRing.IsActive = false;
        ProgressPanel.Visibility = Visibility.Collapsed;
        FinishedPanel.Visibility = Visibility.Visible;
        CancelButton.Visibility = Visibility.Collapsed;
        UninstallButton.Visibility = Visibility.Collapsed;
        CloseButton.Visibility = Visibility.Visible;
        _isUninstallCompleted = true;
        PlayStepTransition();
        PlayFinishedBadgePop();
        CloseButton.Focus(FocusState.Programmatic);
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
        this.Close();
    }

    private void OnCloseCaptionPointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        CloseCaptionButton.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 196, 43, 28));
        CloseCaptionIcon.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.White);
    }

    private void OnCloseCaptionPointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        CloseCaptionButton.ClearValue(Button.BackgroundProperty);
        CloseCaptionIcon.ClearValue(FontIcon.ForegroundProperty);
    }

    private void OnCancelClicked(object sender, RoutedEventArgs e)
    {
        App.ScheduleTempCleanup();
        Environment.Exit(1);
    }

    private void OnCloseClicked(object sender, RoutedEventArgs e)
    {
        App.ScheduleTempCleanup();
        Environment.Exit(0);
    }
}
