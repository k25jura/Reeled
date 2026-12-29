using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Reeled.Helpers;
using Reeled.Services;

namespace Reeled.Views;

internal enum AgentAnswer { No, Yes, TimedOut, Busy }

/// <summary>
/// Asks the user about something an AI agent wants to do. A window of its own rather than a dialog, because
/// Reeled is usually behind the agent's program at that moment. It comes up on top without taking the keyboard
/// (someone typing a chat message must not answer by accident), and "no" is what every other way out means.
/// </summary>
internal sealed class AgentConfirmWindow : Window
{
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(2);
    private static AgentConfirmWindow? _open;

    private readonly TaskCompletionSource<AgentAnswer> _answer = new();
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DateTime _until = DateTime.UtcNow + Patience;
    private readonly ILocalizationService _loc = App.GetService<ILocalizationService>();
    private readonly StackPanel _panel;
    private readonly Grid _root;

    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool FlashWindow(nint hwnd, bool invert);

    /// <summary>Shows the question and waits for the answer. Only one at a time, so agents can't pile them up.</summary>
    public static async Task<AgentAnswer> AskAsync(string client, string title, IReadOnlyList<string> items, string note, string yes, CancellationToken token)
    {
        if (_open != null) return AgentAnswer.Busy;
        var window = _open = new AgentConfirmWindow(client, title, items, note, yes);
        try
        {
            using var cancelled = token.Register(() => window.DispatcherQueue.TryEnqueue(() => window.Finish(AgentAnswer.No)));
            window.ShowOnTop();
            return await window._answer.Task;
        }
        finally
        {
            _open = null;
        }
    }

    private AgentConfirmWindow(string client, string title, IReadOnlyList<string> items, string note, string yes)
    {
        var theme = App.CurrentTheme;
        Title = "Reeled";

        TextBlock Line(string text, double size, string brush, bool strong = false) => new()
        {
            Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap,
            FontWeight = strong ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
            Foreground = ThemeBrushes.Get(brush, theme)
        };

        var heading = Line(title, 18, "TextFillColorPrimaryBrush", strong: true);
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level1);
        var who = Line(client.Length > 0 ? string.Format(_loc["Agents_ConfirmFrom"], client) : _loc["Agents_ConfirmFromUnknown"], 13, "TextFillColorSecondaryBrush");

        var list = new StackPanel { Spacing = 4 };
        foreach (var item in items) list.Children.Add(Line(item, 13, "TextFillColorPrimaryBrush"));
        // All of them, however many: what isn't shown can't be agreed to
        var scroll = new ScrollViewer { Content = list, MaxHeight = 180, IsTabStop = items.Count > 5, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        AutomationProperties.SetName(scroll, title);

        var remaining = Line(string.Empty, 12, "TextFillColorTertiaryBrush");
        remaining.VerticalAlignment = VerticalAlignment.Center;
        // Off for a moment: the window can come up right under a click that was meant for something else
        var allow = new Button { Content = yes, MinWidth = 110, IsEnabled = false };
        AutomationProperties.SetAutomationId(allow, "AgentAllow");
        var deny = new Button { Content = _loc["Agents_ConfirmNo"], MinWidth = 110, Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        AutomationProperties.SetAutomationId(deny, "AgentDeny");
        allow.Click += (_, _) => Finish(AgentAnswer.Yes);
        deny.Click += (_, _) => Finish(AgentAnswer.No);

        var buttons = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 6, 0, 0) };
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(allow, 1);
        Grid.SetColumn(deny, 2);
        buttons.Children.Add(remaining);
        buttons.Children.Add(allow);
        buttons.Children.Add(deny);

        _panel = new StackPanel { Spacing = 10, Padding = new Thickness(24, 16, 24, 20), VerticalAlignment = VerticalAlignment.Top };
        foreach (var part in new UIElement[] { heading, who, scroll, Line(note, 13, "TextFillColorSecondaryBrush"), buttons }) _panel.Children.Add(part);
        _root = new Grid { RequestedTheme = theme, Background = ThemeBrushes.Get("ApplicationPageBackgroundThemeBrush", theme) };
        _root.Children.Add(_panel);
        Content = _root;

        var escape = new Microsoft.UI.Xaml.Input.KeyboardAccelerator { Key = Windows.System.VirtualKey.Escape };
        escape.Invoked += (_, e) => { e.Handled = true; Finish(AgentAnswer.No); };
        _root.KeyboardAccelerators.Add(escape);
        _root.KeyboardAcceleratorPlacementMode = Microsoft.UI.Xaml.Input.KeyboardAcceleratorPlacementMode.Hidden;

        void Tick()
        {
            var left = _until - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) Finish(AgentAnswer.TimedOut);
            else remaining.Text = string.Format(_loc["Agents_ConfirmTime"], left.ToString(@"m\:ss"));
        }
        Tick();
        _clock.Tick += (_, _) => { allow.IsEnabled = true; Tick(); };

        _root.Loaded += (_, _) =>
        {
            FitToContent();
            deny.Focus(FocusState.Programmatic);
            FrameworkElementAutomationPeer.CreatePeerForElement(heading)?.RaiseNotificationEvent(AutomationNotificationKind.Other,
                AutomationNotificationProcessing.ImportantAll, $"{title}. {who.Text}", "ReeledAgentConfirm");
        };
        Closed += (_, _) =>
        {
            _clock.Stop();
            _answer.TrySetResult(AgentAnswer.No);
        };
    }

    private void Finish(AgentAnswer answer)
    {
        if (!_answer.TrySetResult(answer)) return;
        Close();
    }

    private void ShowOnTop()
    {
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsAlwaysOnTop = true;
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
        }
        try
        {
            AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
            AppWindow.TitleBar.PreferredTheme = App.CurrentTheme == ElementTheme.Light ? TitleBarTheme.Light : TitleBarTheme.Dark;
        }
        catch { }
        Place(320);
        AppWindow.Show(activateWindow: false);
        FlashWindow(WinRT.Interop.WindowNative.GetWindowHandle(this), true);
        _clock.Start();
    }

    private void FitToContent()
    {
        _panel.Measure(new Windows.Foundation.Size(_root.ActualWidth, double.PositiveInfinity));
        Place(_panel.DesiredSize.Height);
    }

    private void Place(double height)
    {
        double scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;
        var area = DisplayArea.GetFromWindowId(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(App.WindowHandle), DisplayAreaFallback.Primary).WorkArea;
        AppWindow.ResizeClient(new Windows.Graphics.SizeInt32((int)(480 * scale), (int)Math.Ceiling(height * scale)));
        AppWindow.Move(new Windows.Graphics.PointInt32(area.X + (area.Width - AppWindow.Size.Width) / 2, area.Y + (area.Height - AppWindow.Size.Height) / 2));
    }
}
