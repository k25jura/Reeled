using System;
using System.Collections.Generic;
using System.IO;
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
using Microsoft.UI.Xaml.Media.Imaging;
using Reeled.Helpers;
using Reeled.Models;
using Reeled.Services;

namespace Reeled.Views;

internal enum AgentAnswer { No, Yes, TimedOut, Busy }

/// <summary>What an agent wants to do. <paramref name="Range"/> and <paramref name="Host"/> are for sharing.</summary>
internal sealed record AgentQuestion(string Client, bool Delete, IReadOnlyList<GameClip> Clips, string? Range, string? Host);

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
    private readonly ElementTheme _theme = App.CurrentTheme;
    private readonly List<(string Path, Image Image)> _previews = new();
    private readonly CheckBox _remember;
    private readonly StackPanel _panel;
    private readonly Grid _root;

    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool FlashWindow(nint hwnd, bool invert);

    /// <summary>Shows the question and waits. Only one at a time, so agents can't pile them up.</summary>
    /// <returns>The answer, and whether the user doesn't want to be asked about this again.</returns>
    public static async Task<(AgentAnswer Answer, bool Remember)> AskAsync(AgentQuestion question, CancellationToken token)
    {
        if (_open != null) return (AgentAnswer.Busy, false);
        var window = _open = new AgentConfirmWindow(question);
        try
        {
            using var cancelled = token.Register(() => window.DispatcherQueue.TryEnqueue(() => window.Finish(AgentAnswer.No)));
            window.ShowOnTop();
            bool remember = false;
            window._remember.Checked += (_, _) => remember = true;
            window._remember.Unchecked += (_, _) => remember = false;
            var answer = await window._answer.Task;
            return (answer, answer == AgentAnswer.Yes && remember);
        }
        finally
        {
            _open = null;
        }
    }

    private AgentConfirmWindow(AgentQuestion question)
    {
        Title = "Reeled";
        string title = !question.Delete ? _loc["Agents_ConfirmShareTitle"]
            : question.Clips.Count == 1 ? _loc["Agents_ConfirmDeleteTitleOne"]
            : string.Format(_loc["Agents_ConfirmDeleteTitle"], question.Clips.Count);
        string from = question.Client.Length > 0 ? string.Format(_loc["Agents_ConfirmFrom"], question.Client) : _loc["Agents_ConfirmFromUnknown"];

        var heading = Line(title, 18, "TextFillColorPrimaryBrush", strong: true);
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level1);
        var headingRow = IconRow(question.Delete ? "\uE74D" : "\uE72D", 20, question.Delete ? "SystemFillColorCriticalBrush" : "AccentTextFillColorPrimaryBrush", heading);

        // All of them, however many: what isn't shown can't be agreed to
        bool single = question.Clips.Count == 1;
        var list = new StackPanel { Spacing = 8 };
        foreach (var clip in question.Clips) list.Children.Add(ClipRow(clip, question.Range, single));
        var scroll = new ScrollViewer
        {
            Content = list, MaxHeight = 232, IsTabStop = question.Clips.Count > 4,
            Padding = new Thickness(0, 0, question.Clips.Count > 4 ? 14 : 0, 0), VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        AutomationProperties.SetName(scroll, title);
        var card = new Border
        {
            Child = scroll, Padding = new Thickness(10), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
            Background = ThemeBrushes.Get("CardBackgroundFillColorDefaultBrush", _theme),
            BorderBrush = ThemeBrushes.Get("CardStrokeColorDefaultBrush", _theme)
        };

        string note = question.Delete ? _loc["Agents_ConfirmDeleteNote"] : string.Format(_loc["Agents_ConfirmShareNote"], question.Host);
        _remember = new CheckBox { Content = Line(_loc["Agents_ConfirmDontAsk"], 13, "TextFillColorPrimaryBrush"), MinHeight = 0, Padding = new Thickness(12, 0, 0, 0), VerticalContentAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAutomationId(_remember, "AgentRemember");
        Tip.Set(_remember, _loc["Agents_ConfirmDontAskHint"]);
        AutomationProperties.SetName(_remember, _loc["Agents_ConfirmDontAsk"]);
        AutomationProperties.SetHelpText(_remember, _loc["Agents_ConfirmDontAskHint"]);

        var remaining = Line(string.Empty, 12, "TextFillColorTertiaryBrush");
        remaining.VerticalAlignment = VerticalAlignment.Center;
        // Off for a moment: the window can come up right under a click that was meant for something else
        var allow = Choice(question.Delete ? "\uE74D" : "\uE72D", _loc[question.Delete ? "Agents_ConfirmDeleteButton" : "Agents_ConfirmShareButton"], "AgentAllow");
        allow.IsEnabled = false;
        var deny = Choice("\uE711", _loc["Agents_ConfirmNo"], "AgentDeny");
        deny.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        allow.Click += (_, _) => Finish(AgentAnswer.Yes);
        deny.Click += (_, _) => Finish(AgentAnswer.No);

        var buttons = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 4, 0, 0) };
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(allow, 1);
        Grid.SetColumn(deny, 2);
        buttons.Children.Add(remaining);
        buttons.Children.Add(allow);
        buttons.Children.Add(deny);

        var body = new StackPanel { Spacing = 12, Padding = new Thickness(24, 12, 24, 20) };
        body.Children.Add(headingRow);
        body.Children.Add(IconRow("\uE99A", 14, "TextFillColorSecondaryBrush", Line(from, 13, "TextFillColorSecondaryBrush")));
        body.Children.Add(card);
        body.Children.Add(IconRow(question.Delete ? "\uE946" : "\uE774", 14, "TextFillColorSecondaryBrush", Line(note, 13, "TextFillColorSecondaryBrush")));
        // A big delete is asked about every time, so there the box would promise something it can't keep
        if (!question.Delete || question.Clips.Count <= Services.Agents.AgentCatalog.MaxUnaskedDeletes) body.Children.Add(_remember);
        body.Children.Add(buttons);

        var titleBar = BuildTitleBar();
        _panel = new StackPanel { VerticalAlignment = VerticalAlignment.Top };
        _panel.Children.Add(titleBar);
        _panel.Children.Add(body);
        _root = new Grid { RequestedTheme = _theme, Background = ThemeBrushes.Get("ApplicationPageBackgroundThemeBrush", _theme) };
        _root.Children.Add(_panel);
        Content = _root;
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(titleBar);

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
                AutomationNotificationProcessing.ImportantAll, $"{title}. {from}", "ReeledAgentConfirm");
            _ = LoadPreviewsAsync();
        };
        Closed += (_, _) =>
        {
            _clock.Stop();
            _answer.TrySetResult(AgentAnswer.No);
        };
    }

    // ---- Parts ------------------------------------------------------------------------------------

    private TextBlock Line(string text, double size, string brush, bool strong = false) => new()
    {
        Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap,
        FontWeight = strong ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
        Foreground = ThemeBrushes.Get(brush, _theme)
    };

    private Grid IconRow(string glyph, double size, string brush, TextBlock text)
    {
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.Children.Add(new FontIcon { Glyph = glyph, FontSize = size, Foreground = ThemeBrushes.Get(brush, _theme), VerticalAlignment = VerticalAlignment.Center });
        text.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        return row;
    }

    private static Button Choice(string glyph, string text, string id)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        content.Children.Add(new FontIcon { Glyph = glyph, FontSize = 13 });
        content.Children.Add(new TextBlock { Text = text });
        var button = new Button { Content = content, MinWidth = 110 };
        AutomationProperties.SetName(button, text);
        AutomationProperties.SetAutomationId(button, id);
        return button;
    }

    /// <summary>Preview, name, and where it is. One clip gets a big preview, several get small ones.</summary>
    private Grid ClipRow(GameClip clip, string? range, bool large)
    {
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var image = new Image { Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var frame = new Grid
        {
            Width = large ? 160 : 80, Height = large ? 90 : 45, CornerRadius = new CornerRadius(5),
            Background = ThemeBrushes.Get("SubtleFillColorSecondaryBrush", _theme)
        };
        frame.Children.Add(new FontIcon { Glyph = "\uE714", FontSize = large ? 20 : 14, Foreground = ThemeBrushes.Get("TextFillColorTertiaryBrush", _theme) });
        frame.Children.Add(image);
        row.Children.Add(frame);
        _previews.Add((clip.FilePath, image));

        var name = Line(clip.DisplayName, large ? 14 : 13, "TextFillColorPrimaryBrush", strong: true);
        name.MaxLines = large ? 2 : 1;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        var text = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(name);
        // A title given in Reeled can differ from the file, and the file is what goes
        if (clip.DisplayName != clip.FileName && clip.DisplayName != Path.GetFileNameWithoutExtension(clip.FileName)) text.Children.Add(Detail(clip.FileName));
        var facts = new List<string> { clip.FolderName };
        if (clip.Duration > TimeSpan.Zero) facts.Add(clip.FormattedDuration);
        text.Children.Add(Detail(string.Join("  ·  ", facts)));
        if (range != null) text.Children.Add(Detail(string.Format(_loc["Agents_ConfirmPart"], range)));
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        row.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent); // so the tip shows between the parts too
        Tip.Set(row, clip.FilePath);
        return row;

        TextBlock Detail(string value)
        {
            var line = Line(value, 12, "TextFillColorSecondaryBrush");
            line.TextWrapping = TextWrapping.NoWrap;
            line.TextTrimming = TextTrimming.CharacterEllipsis;
            return line;
        }
    }

    private async Task LoadPreviewsAsync()
    {
        var thumbnails = App.GetService<IThumbnailService>();
        foreach (var (path, image) in _previews)
        {
            if (_answer.Task.IsCompleted) return;
            try { image.Source = await thumbnails.GetThumbnailAsync(path, highPriority: true); }
            catch (Exception ex) { Log.Error("AgentConfirm.Preview", ex); }
        }
    }

    private Grid BuildTitleBar()
    {
        var bar = new Grid { Height = 32, Padding = new Thickness(16, 0, 48, 0) };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(new Image { Width = 16, Height = 16, Source = new BitmapImage(new Uri("ms-appx:///Assets/AppIcon.ico")) });
        row.Children.Add(Line("Reeled", 12, "TextFillColorSecondaryBrush"));
        bar.Children.Add(row);
        return bar;
    }

    // ---- Window -----------------------------------------------------------------------------------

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
            AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
            var bar = AppWindow.TitleBar;
            bar.PreferredHeightOption = TitleBarHeightOption.Standard;
            bar.PreferredTheme = _theme == ElementTheme.Light ? TitleBarTheme.Light : TitleBarTheme.Dark;
            bar.ButtonBackgroundColor = bar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
            bar.ButtonForegroundColor = bar.ButtonInactiveForegroundColor = _theme == ElementTheme.Light ? Microsoft.UI.Colors.Black : Microsoft.UI.Colors.White;
        }
        catch { }
        Place(400);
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
        int tall = (int)Math.Ceiling(height * scale);
        AppWindow.ResizeClient(new Windows.Graphics.SizeInt32((int)(480 * scale), tall));
        // ResizeClient still adds a system title bar, which this window draws itself
        if (AppWindow.ClientSize.Height is var got && got != tall)
            AppWindow.Resize(new Windows.Graphics.SizeInt32(AppWindow.Size.Width, AppWindow.Size.Height - (got - tall)));
        AppWindow.Move(new Windows.Graphics.PointInt32(area.X + (area.Width - AppWindow.Size.Width) / 2, area.Y + (area.Height - AppWindow.Size.Height) / 2));
    }
}
