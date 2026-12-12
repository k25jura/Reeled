using System;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Reeled.Models;

namespace Reeled.Views;

/// <summary>Player customization in Settings: the bottom-bar editor and the OSD look.</summary>
public sealed partial class SettingsPage
{
    private Controls.ToolbarEditor? _toolbarEditor;
    private string? _toolbarEditorLanguage;
    private bool _syncingPlayerSettings;

    private static readonly int[] OsdDurations = { 700, 1100, 1800, 3000 };

    private void LocalizePlayerSettings(Services.ILocalizationService loc)
    {
        if (ToolbarEditorTitleText == null) return;
        ToolbarEditorTitleText.Text = loc["Toolbar_EditorTitle"];
        ToolbarEditorSubtitleText.Text = loc["Toolbar_SettingsSubtitle"];
        ToolTipService.SetToolTip(ToolbarResetButton, loc["Toolbar_Reset"]);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ToolbarResetButton, loc["Toolbar_Reset"]);
        OsdPositionLabel.Text = loc["Osd_Position"];
        OsdSizeLabel.Text = loc["Osd_Size"];
        OsdDurationLabel.Text = loc["Osd_Duration"];
        OsdBackdropLabel.Text = loc["Osd_Backdrop"];
        OsdDetailsLabel.Text = loc["Osd_Details"];

        // Defer constructing the off-screen ToolbarEditor until after the first frame of Settings paints
        // so opening Settings is instant and responsive right away.
        string targetLang = loc.EffectiveLanguage;
        if (_toolbarEditor == null || _toolbarEditorLanguage != targetLang)
        {
            _toolbarEditorLanguage = targetLang;
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (_toolbarEditorLanguage != targetLang || ToolbarEditorHost == null) return;
                _toolbarEditor = new Controls.ToolbarEditor { AllIds = PlayerPage.ToolbarItemIds };
                _toolbarEditor.LayoutChanged += (s, layout) =>
                {
                    Storage.CurrentSettings.PlayerToolbar = layout.Clone();
                    _ = Storage.SaveSettingsAsync(Storage.CurrentSettings);
                };
                ToolbarEditorHost.Content = _toolbarEditor;
                _toolbarEditor.SetLayout(Storage.CurrentSettings.PlayerToolbar ?? PlayerToolbarLayout.Default);
            });
        }
        _syncingPlayerSettings = true;
        OsdPositionCombo.ItemsSource = new[] { loc["Osd_PositionTop"], loc["Osd_PositionCenter"], loc["Osd_PositionBottom"] };
        OsdDurationCombo.ItemsSource = new[] { loc["Osd_DurationShort"], loc["Osd_DurationNormal"], loc["Osd_DurationLong"], loc["Osd_DurationLonger"] };
        PauseMediaTitleText.Text = loc["Settings_PauseMediaTitle"];
        PauseMediaSubtitleText.Text = loc["Settings_PauseMediaSubtitle"];
        ResumeMediaLabel.Text = loc["Settings_ResumeMediaLabel"];
        ResumeMediaHint.Text = loc["Settings_ResumeMediaHint"];
        _syncingPlayerSettings = false;

        // The bar may have been edited in the player since
        SyncPlayerSettingsState();
    }

    private void SyncPlayerSettingsState()
    {
        if (OsdPositionCombo == null) return;
        _toolbarEditor?.SetLayout(Storage.CurrentSettings.PlayerToolbar ?? PlayerToolbarLayout.Default);

        _syncingPlayerSettings = true;
        var osd = Storage.CurrentSettings.Osd ?? new OsdPreferences();
        OsdPositionCombo.SelectedIndex = (int)osd.Position;
        int durationIndex = Array.FindIndex(OsdDurations, d => d >= osd.DurationMs);
        OsdDurationCombo.SelectedIndex = durationIndex < 0 ? OsdDurations.Length - 1 : durationIndex;
        OsdSizeSlider.Value = osd.FontSize;
        OsdBackdropToggle.IsOn = osd.ShowBackdrop;
        OsdDetailsToggle.IsOn = osd.ShowDetails;
        bool osdOn = Storage.CurrentSettings.EnableOsdNotifications;
        OsdStyleBody.Visibility = osdOn ? Visibility.Visible : Visibility.Collapsed;
        OsdStyleBody.Opacity = osdOn ? 1 : 0;

        var settings = Storage.CurrentSettings;
        PauseMediaToggle.IsOn = settings.PauseOtherMedia;
        ResumeMediaToggle.IsOn = settings.ResumeOtherMedia;
        ResumeMediaHost.Visibility = settings.PauseOtherMedia ? Visibility.Visible : Visibility.Collapsed;
        ResumeMediaHost.Opacity = settings.PauseOtherMedia ? 1 : 0;
        _syncingPlayerSettings = false;
    }

    private void OnBackgroundMediaToggled(object sender, RoutedEventArgs e)
    {
        if (_syncingPlayerSettings || ResumeMediaToggle == null) return;
        var settings = Storage.CurrentSettings;
        bool pauseChanged = settings.PauseOtherMedia != PauseMediaToggle.IsOn;
        settings.PauseOtherMedia = PauseMediaToggle.IsOn;
        settings.ResumeOtherMedia = ResumeMediaToggle.IsOn;
        if (pauseChanged)
        {
            Helpers.Motion.Reveal(ResumeMediaHost, settings.PauseOtherMedia, null, SettingsScrollViewer, OnRevealScrolling);
        }
        _ = Storage.SaveSettingsAsync(Storage.CurrentSettings);
    }

    private void OnToolbarResetClick(object sender, RoutedEventArgs e)
    {
        var layout = PlayerToolbarLayout.Default;
        Storage.CurrentSettings.PlayerToolbar = layout;
        _ = Storage.SaveSettingsAsync(Storage.CurrentSettings);
        _toolbarEditor?.SetLayout(layout);
    }

    private OsdPreferences Osd
    {
        get
        {
            var settings = Storage.CurrentSettings;
            return settings.Osd ??= new OsdPreferences();
        }
    }

    private void OnOsdSettingChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingPlayerSettings) return;
        if (OsdPositionCombo.SelectedIndex >= 0) Osd.Position = (OsdPosition)OsdPositionCombo.SelectedIndex;
        if (OsdDurationCombo.SelectedIndex >= 0) Osd.DurationMs = OsdDurations[OsdDurationCombo.SelectedIndex];
        _ = Storage.SaveSettingsAsync(Storage.CurrentSettings);
    }

    private void OnOsdSizeChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncingPlayerSettings || OsdSizeSlider == null) return;
        Osd.FontSize = OsdSizeSlider.Value;
        _ = Storage.SaveSettingsAsync(Storage.CurrentSettings);
    }

    private void OnOsdMasterToggled(object sender, RoutedEventArgs e)
    {
        if (_syncingPlayerSettings || OsdStyleBody == null) return;
        Helpers.Motion.Reveal(OsdStyleBody, OsdEnabledToggle.IsOn, null, SettingsScrollViewer, OnRevealScrolling);
    }

    private void OnRevealClipSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is FrameworkElement fe)
        {
            fe.Clip = new Microsoft.UI.Xaml.Media.RectangleGeometry
            {
                Rect = new Windows.Foundation.Rect(0, 0, e.NewSize.Width, e.NewSize.Height)
            };
        }
    }

    private void OnOsdToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingPlayerSettings || OsdDetailsToggle == null) return;
        Osd.ShowBackdrop = OsdBackdropToggle.IsOn;
        Osd.ShowDetails = OsdDetailsToggle.IsOn;
        _ = Storage.SaveSettingsAsync(Storage.CurrentSettings);
    }
}
