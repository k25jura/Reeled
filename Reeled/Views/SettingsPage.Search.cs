using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading.Tasks;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace Reeled.Views;

/// <summary>One line in the settings search list. Screen readers read <see cref="ToString"/>.</summary>
public sealed class SettingsSearchResult
{
    public string Title { get; init; } = string.Empty;
    public string Place { get; init; } = string.Empty;
    public Visibility PlaceVisibility => Place.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    /// <summary>What to jump to. Null on the "nothing found" line.</summary>
    internal FrameworkElement? Target { get; init; }
    internal string Section { get; init; } = string.Empty;
    internal string? Group { get; init; }
    public override string ToString() => Place.Length > 0 ? $"{Title}, {Place}" : Title;
}

/// <summary>
/// Search in Settings. The index is read from the page's own labels each time the box gets focus, so it always
/// matches the language on screen and a new card needs nothing extra, as long as its title is named
/// ...TitleText (or ...Label for a row inside a card), like the rest of the page.
/// </summary>
public sealed partial class SettingsPage
{
    private sealed class SearchEntry
    {
        public required TextBlock Title;
        public required string Section;
        public required string Place;
        public string? Group;
        public Border? Card;
        public string FoldedTitle = string.Empty;
        public string FoldedPlace = string.Empty;
        /// <summary>Descriptions, button texts and dropdown choices that belong to this setting.</summary>
        public readonly List<(string Text, FrameworkElement Source)> Details = new();
    }

    private List<SearchEntry>? _searchIndex;

    // ---- Index ----------------------------------------------------------------------------------

    private List<SearchEntry> BuildSearchIndex()
    {
        var index = new List<SearchEntry>();
        var groupNames = SubCategories.SelectMany(s => s.Headers).ToHashSet();
        FrameworkElement[] sections = { FoldersSection, PlaybackSection, AppearanceSection, EditorSection,
            SharingSection, AgentsSection, LocalizationSection, StorageSection, UpdateSection, AboutSection };

        foreach (var section in sections)
        {
            SearchEntry? sectionEntry = null, last = null;
            TextBlock? group = null;

            void Detail(string? text, FrameworkElement source, Border? card)
            {
                if (string.IsNullOrWhiteSpace(text)) return;
                var owner = card != null && ReferenceEquals(last?.Card, card) ? last : sectionEntry;
                owner?.Details.Add((Fold(text), source));
            }

            void Walk(object? node, Border? card)
            {
                switch (node)
                {
                    case TextBlock text when groupNames.Contains(text.Name):
                        group = text;
                        break;
                    case TextBlock text when IsSettingTitle(text):
                        bool isSection = sectionEntry == null;
                        string place = isSection ? string.Empty
                            : group == null ? sectionEntry!.Title.Text
                            : $"{sectionEntry!.Title.Text} · {group.Text}";
                        last = new SearchEntry
                        {
                            Title = text, Section = section.Name, Place = place, Group = group?.Name, Card = card,
                            FoldedTitle = Fold(text.Text), FoldedPlace = Fold(place)
                        };
                        if (isSection) sectionEntry = last;
                        index.Add(last);
                        break;
                    case TextBlock text:
                        Detail(text.Text, text, card);
                        break;
                    case Panel panel:
                        foreach (var child in panel.Children) Walk(child, card);
                        break;
                    case Border border:
                        Walk(border.Child, card ?? (border.CornerRadius.TopLeft == 8 && border.BorderThickness.Left > 0 ? border : null));
                        break;
                    case ComboBox combo:
                        foreach (var item in combo.Items) Detail((item as ContentControl)?.Content as string ?? item as string, combo, card);
                        break;
                    case ItemsControl:
                        break; // the user's own folders and projects, not settings
                    case PasswordBox box:
                        Detail(box.Header as string, box, card);
                        break;
                    case TextBox box:
                        Detail(box.Header as string, box, card);
                        break;
                    case ContentControl control:
                        if (control.Content is string content) Detail(content, control, card);
                        else Walk(control.Content, card);
                        break;
                }
            }

            Walk(section, null);
        }
        return index;
    }

    private static bool IsSettingTitle(TextBlock text)
    {
        string name = text.Name;
        if (!name.EndsWith("Title") && !name.EndsWith("TitleText") && !name.EndsWith("Label")) return false;
        // Values and states that only look like labels
        return !name.StartsWith("Diag") && !name.EndsWith("StatusLabel") && !name.EndsWith("DiskLabel")
            && name != nameof(FoldersEmptyTitleText) && !string.IsNullOrWhiteSpace(text.Text);
    }

    /// <summary>Lower case without accents, so "dzwiek" finds "dźwięk".</summary>
    private static string Fold(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (char c in text.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            char lower = char.ToLowerInvariant(c);
            result.Append(lower == 'ł' ? 'l' : lower);
        }
        return result.ToString();
    }

    // ---- Matching -------------------------------------------------------------------------------

    private static bool HasWordStart(string text, string term)
    {
        for (int at = text.IndexOf(term, StringComparison.Ordinal); at >= 0; at = text.IndexOf(term, at + 1, StringComparison.Ordinal))
        {
            if (at == 0 || !char.IsLetterOrDigit(text[at - 1])) return true;
        }
        return false;
    }

    /// <summary>Best first: name starts with it, a word in the name does, name contains it, a detail is exactly it, details, section name.</summary>
    private List<SettingsSearchResult> SearchSettings(string query)
    {
        string whole = Fold(query.Trim());
        var terms = whole.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (terms.Length == 0) return new();

        var hits = new List<(int Rank, SettingsSearchResult Result)>();
        foreach (var entry in _searchIndex ??= BuildSearchIndex())
        {
            int rank = 0;
            FrameworkElement target = entry.Title;
            foreach (string term in terms)
            {
                int termRank;
                if (entry.FoldedTitle.Contains(term))
                {
                    termRank = HasWordStart(entry.FoldedTitle, term) ? 1 : 2;
                }
                else
                {
                    // A choice called just "Dark" says more than "dark" somewhere in a description
                    var detail = entry.Details.FirstOrDefault(d => d.Text == term);
                    bool exact = detail.Source != null;
                    if (!exact) detail = entry.Details.FirstOrDefault(d => HasWordStart(d.Text, term));
                    if (detail.Source != null)
                    {
                        termRank = exact ? 3 : 4;
                        // The word is on something folded away in this card: that is the place to show
                        if (FoldAround(detail.Source) != null) target = detail.Source;
                    }
                    else if (HasWordStart(entry.FoldedPlace, term)) termRank = 5;
                    else { rank = -1; break; }
                }
                rank = Math.Max(rank, termRank);
            }
            if (rank < 0) continue;
            if (entry.FoldedTitle.StartsWith(whole, StringComparison.Ordinal)) rank = 0;
            hits.Add((rank, new SettingsSearchResult
            {
                Title = entry.Title.Text, Place = entry.Place, Target = target, Section = entry.Section, Group = entry.Group
            }));
        }
        return hits.OrderBy(h => h.Rank).Select(h => h.Result).ToList(); // stable: page order within a rank
    }

    // ---- The box --------------------------------------------------------------------------------

    private void OnSettingsSearchGotFocus(object sender, RoutedEventArgs e) => _searchIndex = null;

    private void OnSettingsSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        if (string.IsNullOrWhiteSpace(sender.Text))
        {
            sender.ItemsSource = null;
            return;
        }
        var results = SearchSettings(sender.Text);
        if (results.Count == 0)
        {
            string none = ViewModel.Loc["Settings_SearchNoResults"];
            results.Add(new SettingsSearchResult { Title = none });
            FrameworkElementAutomationPeer.FromElement(sender)?.RaiseNotificationEvent(AutomationNotificationKind.Other,
                AutomationNotificationProcessing.ImportantMostRecent, none, "SettingsSearch");
        }
        sender.ItemsSource = results;
    }

    private void OnSettingsSearchSubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        // Enter without picking a line takes the first one
        var result = args.ChosenSuggestion as SettingsSearchResult ?? SearchSettings(sender.Text).FirstOrDefault();
        if (result?.Target == null) return;
        ClearSettingsSearch();
        SetSettingsSearchOpen(false);
        _ = JumpToSettingAsync(result);
    }

    private void OnSettingsSearchPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // Handled even when empty: left alone, the box answers Esc by bringing back the last text typed
        if (e.Key != Windows.System.VirtualKey.Escape) return;
        e.Handled = true;
        if (SettingsSearchBox.Text.Length > 0)
        {
            ClearSettingsSearch();
            return;
        }
        SettingsSearchButton.Focus(FocusState.Programmatic);
        SetSettingsSearchOpen(false);
    }

    // ---- The button that opens into the field (the library's search works the same way) ----------

    private const double SettingsSearchClosedWidth = 34;
    private const double SettingsSearchOpenWidth = 280;
    private bool _isSettingsSearchOpen;
    private Storyboard? _settingsSearchStoryboard;

    private void SetSettingsSearchOpen(bool open)
    {
        if (_isSettingsSearchOpen != open)
        {
            _isSettingsSearchOpen = open;
            double from = SettingsSearchHost.ActualWidth;
            _settingsSearchStoryboard?.Stop();
            Helpers.Tip.Set(SettingsSearchButton, open ? null : ViewModel.Loc["Settings_SearchPlaceholder"]);
            if (open) SettingsSearchBox.Visibility = Visibility.Visible;
            UpdateTitleBarDragArea(); // makes room when the window is narrow

            double to = open ? _settingsSearchRoom : SettingsSearchClosedWidth;
            SettingsSearchHost.Width = to;
            SettingsSearchBox.Opacity = open ? 1 : 0;
            if (Helpers.Motion.IsReduced)
            {
                if (!open) SettingsSearchBox.Visibility = Visibility.Collapsed;
            }
            else
            {
                var sb = new Storyboard();
                if (open)
                {
                    // Space first, then the text field fades into it
                    sb.Children.Add(Helpers.Motion.Spline(SettingsSearchHost, "Width", to, Helpers.Motion.Long, from: from, dependent: true));
                    sb.Children.Add(Helpers.Motion.Spline(SettingsSearchBox, "Opacity", 1, Helpers.Motion.Medium, from: 0, delayMs: 110));
                }
                else
                {
                    sb.Children.Add(Helpers.Motion.Spline(SettingsSearchBox, "Opacity", 0, 140, from: 1, accelerate: true));
                    sb.Children.Add(Helpers.Motion.Spline(SettingsSearchHost, "Width", to, Helpers.Motion.Medium, from: from, delayMs: 60, dependent: true));
                }
                sb.Completed += (_, _) =>
                {
                    if (_settingsSearchStoryboard != sb) return;
                    _settingsSearchStoryboard = null;
                    sb.Stop(); // hands the width back, so it can follow the window
                    if (!_isSettingsSearchOpen) SettingsSearchBox.Visibility = Visibility.Collapsed;
                    UpdateTitleBarDragArea();
                };
                _settingsSearchStoryboard = sb;
                Helpers.Motion.BeginExact(sb);
            }
        }
        if (!open) return;
        SettingsSearchBox.UpdateLayout(); // its text field has to exist before it can take focus
        SettingsSearchBox.Focus(FocusState.Keyboard);
    }

    private double _settingsSearchRoom = SettingsSearchOpenWidth;

    /// <summary>
    /// Keeps the field clear of the caption buttons and, in a narrow window, of the title: "Restore defaults"
    /// steps aside while the field is open if both don't fit. Returns where the title's part ends.
    /// </summary>
    private double PlaceSettingsSearch(double resetLeft, double resetRight)
    {
        const double gap = 64; // some title bar always stays free for dragging the window
        double right = MainWindow.CaptionInset + 8;
        if (SettingsSearchHost.Margin.Right != right) SettingsSearchHost.Margin = new Thickness(0, 0, right, 0);

        double room = ActualWidth - right - gap;
        bool fits = room - resetRight >= SettingsSearchOpenWidth;
        bool hide = _isSettingsSearchOpen && !fits;
        ResetDefaultsHeaderButton.Opacity = hide ? 0 : 1;
        ResetDefaultsHeaderButton.IsHitTestVisible = !hide;
        ResetDefaultsHeaderButton.IsTabStop = !hide;
        double titleRight = hide ? resetLeft : resetRight;
        _settingsSearchRoom = Math.Clamp(room - titleRight, 140, SettingsSearchOpenWidth);
        if (_isSettingsSearchOpen && _settingsSearchStoryboard == null) SettingsSearchHost.Width = _settingsSearchRoom;
        return titleRight;
    }

    private void OnSettingsSearchHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_settingsSearchStoryboard == null) UpdateTitleBarDragArea();
    }

    private void OnSettingsSearchButtonClick(object sender, RoutedEventArgs e) =>
        SetSettingsSearchOpen(!_isSettingsSearchOpen || SettingsSearchBox.Text.Length > 0);

    private void OnSettingsSearchLostFocus(object sender, RoutedEventArgs e)
    {
        // An empty field folds back into the button once the user moves on. Pressing the button itself is
        // left to its click, which would otherwise open the field again.
        if (SettingsSearchBox.Text.Length > 0) return;
        var focused = XamlRoot == null ? null : FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
        if (focused == SettingsSearchButton && SettingsSearchButton.FocusState == FocusState.Pointer) return;
        for (var at = focused; at != null; at = VisualTreeHelper.GetParent(at))
        {
            if (at == SettingsSearchBox) return;
        }
        SetSettingsSearchOpen(false);
    }

    private void ClearSettingsSearch()
    {
        SettingsSearchBox.Text = string.Empty;
        SettingsSearchBox.ItemsSource = null;
        SettingsSearchBox.IsSuggestionListOpen = false;
    }

    private void OnSettingsSearchShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if ((App.Window as MainWindow)?.IsPlayerVisible == true) return;
        SetSettingsSearchOpen(true);
        args.Handled = true;
    }

    private void LocalizeSettingsSearch(Services.ILocalizationService loc)
    {
        _searchIndex = null;
        SettingsSearchBox.PlaceholderText = loc["Settings_SearchPlaceholder"];
        AutomationProperties.SetName(SettingsSearchBox, loc["Settings_SearchPlaceholder"]);
        if (!_isSettingsSearchOpen) Helpers.Tip.Set(SettingsSearchButton, loc["Settings_SearchPlaceholder"]);
        AutomationProperties.SetName(SettingsSearchButton, loc["Settings_SearchPlaceholder"]);
    }

    // ---- The jump -------------------------------------------------------------------------------

    private int _searchJump;

    /// <summary>The body that opens with a chevron or "show" button and holds this element, if any.</summary>
    private FrameworkElement? FoldAround(FrameworkElement element)
    {
        for (DependencyObject? at = element; at is FrameworkElement here; at = here.Parent)
        {
            if (here == IconSourcesBody || here == PixelDrainBody || here == DiagnosticsDetails) return here;
        }
        return null;
    }

    private void OpenFold(FrameworkElement fold)
    {
        if (fold == IconSourcesBody && !_iconSourcesOpen) OnIconSourcesToggleClick(this, new RoutedEventArgs());
        else if (fold == PixelDrainBody && !_pixelDrainOpen) OnPixelDrainToggleClick(this, new RoutedEventArgs());
        else if (fold == DiagnosticsDetails && !_isDiagnosticsOpen) OnDiagnosticsToggleClick(this, new RoutedEventArgs());
    }

    /// <summary>
    /// The element itself, or, when it only shows with another setting on, the row of that setting: the page
    /// always puts it right above. Search never switches anything.
    /// </summary>
    private static FrameworkElement VisibleStandIn(FrameworkElement element, FrameworkElement? openFold)
    {
        FrameworkElement result = element;
        for (DependencyObject? at = element; at is FrameworkElement here; at = here.Parent)
        {
            if (here.Visibility == Visibility.Visible || here == openFold || here.Parent is not Panel panel) continue;
            for (int i = panel.Children.IndexOf(here) - 1; i >= 0; i--)
            {
                if (panel.Children[i] is FrameworkElement { Visibility: Visibility.Visible } above) { result = above; break; }
            }
        }
        return result;
    }

    private async Task JumpToSettingAsync(SettingsSearchResult result)
    {
        int jump = ++_searchJump;
        EnsureAllSections();
        var fold = FoldAround(result.Target!);
        var target = VisibleStandIn(result.Target!, fold);
        if (target != result.Target) fold = null;

        FrameworkElement section = target, card = target;
        for (DependencyObject? at = target; at is FrameworkElement here && here != SettingsContentStack; at = here.Parent)
        {
            section = here;
            if (here is Border { BorderThickness.Left: > 0 } border && border.CornerRadius.TopLeft == 8) card = border;
        }

        _isProgrammaticScroll = true;
        SetActiveCategory(result.Section, animate: true);
        if (result.Group != null) SetActiveSubHeader(result.Group);
        SettingsScrollViewer.UpdateLayout();

        // The card a little below the top, or the row itself when it sits far down in a tall card
        double Y(FrameworkElement element) => element.TransformToVisual(SettingsContentRoot).TransformPoint(default).Y;
        double cardY = Y(card), rowY = fold == null ? Y(target) : cardY;
        double top = rowY - cardY > SettingsScrollViewer.ViewportHeight * 0.6 ? rowY : cardY;
        await ScrollSettingsAsync(Math.Clamp(top - 60, 0, SettingsScrollViewer.ScrollableHeight));
        if (jump != _searchJump || XamlRoot == null) return;
        _isProgrammaticScroll = false;

        if (fold != null) OpenFold(fold);
        FlashCard(card);

        // The setting's own control: the nearest one around its title, without leaving the card
        FrameworkElement limit = card == target ? section : card;
        for (DependencyObject? at = target; at is FrameworkElement here; at = here.Parent)
        {
            if (FocusManager.FindFirstFocusableElement(here) is DependencyObject control)
            {
                await FocusManager.TryFocusAsync(control, FocusState.Programmatic);
                break;
            }
            if (here == limit) break;
        }
    }

    private async Task ScrollSettingsAsync(double y)
    {
        if (Math.Abs(SettingsScrollViewer.VerticalOffset - y) < 1) return;
        var done = new TaskCompletionSource();
        void OnChanged(object? sender, ScrollViewerViewChangedEventArgs e) { if (!e.IsIntermediate) done.TrySetResult(); }
        SettingsScrollViewer.ViewChanged += OnChanged;
        SettingsScrollViewer.ChangeView(null, y, null, Helpers.Motion.IsReduced);
        await Task.WhenAny(done.Task, Task.Delay(1500));
        SettingsScrollViewer.ViewChanged -= OnChanged;
    }

    /// <summary>An accent outline that fades out. Drawn over the card, so its own brushes keep following the theme.</summary>
    private void FlashCard(FrameworkElement card)
    {
        var compositor = ElementCompositionPreview.GetElementVisual(card).Compositor;
        const float stroke = 2;
        var accent = (Helpers.ThemeBrushes.Get("AccentFillColorDefaultBrush", this) as SolidColorBrush)?.Color
            ?? Microsoft.UI.Colors.DodgerBlue;

        var outline = compositor.CreateRoundedRectangleGeometry();
        outline.CornerRadius = new Vector2(7);
        outline.Offset = new Vector2(stroke / 2);
        var shape = compositor.CreateSpriteShape(outline);
        shape.StrokeBrush = compositor.CreateColorBrush(accent);
        shape.StrokeThickness = stroke;
        var visual = compositor.CreateShapeVisual();
        visual.Shapes.Add(shape);
        // Follows the card while a fold in it is still opening
        void Fit()
        {
            visual.Size = card.ActualSize;
            outline.Size = card.ActualSize - new Vector2(stroke);
        }
        void OnSizeChanged(object sender, SizeChangedEventArgs e) => Fit();
        Fit();
        card.SizeChanged += OnSizeChanged;

        ElementCompositionPreview.SetElementChildVisual(card, visual);
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0, 0);
        fade.InsertKeyFrame(0.1f, 1);
        fade.InsertKeyFrame(0.6f, 1);
        fade.InsertKeyFrame(1, 0);
        fade.Duration = TimeSpan.FromMilliseconds(1800);
        visual.StartAnimation("Opacity", fade);
        batch.Completed += (_, _) =>
        {
            card.SizeChanged -= OnSizeChanged;
            if (ElementCompositionPreview.GetElementChildVisual(card) == visual) ElementCompositionPreview.SetElementChildVisual(card, null);
            visual.Dispose();
        };
        batch.End();
    }
}
