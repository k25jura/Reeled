using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Reeled.Controls;
using Reeled.Models;
using Reeled.Services;
using Reeled.ViewModels;
using Windows.Devices.Enumeration;
using Windows.Media.Devices;
using Windows.Storage.Pickers;
using Windows.UI;

namespace Reeled.Views;

/// <summary>
/// Extra Settings cards: preferred audio output device, default subtitle style, snapshot folder,
/// default library view, and Clip Editor defaults.
/// </summary>
public sealed partial class SettingsPage
{
    private static readonly int[] EditorPreviewDivisors = { 1, 2, 4, 8 };
    private static readonly int[] EditorAudioBitrates = { 128, 160, 192, 256, 320 };
    private static readonly ViewDensityMode[] LibraryDensityOrder = { ViewDensityMode.Compact, ViewDensityMode.Comfortable, ViewDensityMode.Large };
    private static readonly (int Rgb, string Hex)[] SettingsSubtitleColors =
    {
        (0xFFFFFF, "#FFFFFF"), (0xFFE45C, "#FFE45C"), (0x7CF0FF, "#7CF0FF"), (0x9CFF7C, "#9CFF7C"), (0xFF9EC4, "#FF9EC4")
    };

    private readonly List<(string Id, string Name)> _audioDeviceChoices = new();
    private bool _syncingExtras;
    private bool _subChooserWired;
    private int _audioLoadVersion;

    private static PlayerSessionPreferences SessionPrefs => Storage.CurrentSettings.PlayerSession ??= new PlayerSessionPreferences();

    private void LocalizeExtraSettings(ILocalizationService loc)
    {
        if (AudioOutputTitleText == null) return;

        // Category rail + section title
        if (CatEditorText != null) CatEditorText.Text = loc["Nav_ClipEditor"];
        if (EditorSectionTitle != null) EditorSectionTitle.Text = loc["Nav_ClipEditor"];

        // Audio output device
        AudioOutputTitleText.Text = loc["Playback_AudioOutputTitle"];
        AudioOutputSubtitleText.Text = loc["Playback_AudioOutputSubtitle"];

        // Subtitles & snapshots
        SubStyleTitleText.Text = loc["Playback_SubtitleStyleTitle"];
        SubStyleSubtitleText.Text = loc["Playback_SubtitleStyleSubtitle"];
        SettingsSubSizeLabel.Text = loc["Player_Session_Size"];
        SettingsSubColorLabel.Text = loc["Player_Session_Color"];
        SettingsSubBackLabel.Text = loc["Player_Session_Background"];
        SettingsSubBoldLabel.Text = loc["Player_Session_Bold"];

        SnapshotFolderTitleText.Text = loc["Playback_SnapshotFolderTitle"];
        SnapshotBrowseButton.Content = loc["Playback_SnapshotBrowse"];
        ToolTipService.SetToolTip(SnapshotOpenButton, loc["Playback_SnapshotOpen"]);
        AutomationProperties.SetName(SnapshotOpenButton, loc["Playback_SnapshotOpen"]);
        ToolTipService.SetToolTip(SnapshotResetButton, loc["Playback_SnapshotReset"]);
        AutomationProperties.SetName(SnapshotResetButton, loc["Playback_SnapshotReset"]);

        // Default library view
        LibViewTitleText.Text = loc["Appearance_LibraryViewTitle"];
        LibViewSubtitleText.Text = loc["Appearance_LibraryViewSubtitle"];
        LibViewModeLabel.Text = loc["Appearance_LibraryLayout"];
        LibDensityLabel.Text = loc["View_Density"];
        LibGroupingLabel.Text = loc["View_Grouping"];
        LibHoverDetailsLabel.Text = loc["View_MetadataHoverOnly"];

        // Clip Editor defaults
        EditorWorkspaceTitleText.Text = loc["Settings_EditorWorkspaceTitle"];
        EditorWorkspaceSubtitleText.Text = loc["Settings_EditorWorkspaceSubtitle"];
        EditorPreviewQualityLabel.Text = loc["Editor_PreviewResolution"];
        EditorSnapLabel.Text = loc["Settings_EditorSnapLabel"];
        EditorExportDefaultsTitleText.Text = loc["Settings_EditorExportTitle"];
        EditorExportDefaultsSubtitleText.Text = loc["Settings_EditorExportSubtitle"];
        EditorExportFormatLabel.Text = loc["Settings_EditorExportFormat"];
        EditorHwEncoderLabel.Text = loc["Settings_EditorHwEncoder"];
        EditorAudioBitrateLabel.Text = loc["Settings_EditorAudioBitrate"];
        EditorBesideSourceLabel.Text = loc["Settings_EditorBesideSource"];
        EditorRecentTitleText.Text = loc["Settings_EditorRecentTitle"];
        EditorClearRecentButton.Content = loc["Settings_EditorClearRecent"];

        // Wire subtitle color chooser once
        if (!_subChooserWired && SettingsSubColorChooser != null)
        {
            _subChooserWired = true;
            var presets = SettingsSubtitleColors.Select(c => new ColorChoice
            {
                Value = c.Hex,
                Color = Color.FromArgb(255, (byte)((c.Rgb >> 16) & 0xFF), (byte)((c.Rgb >> 8) & 0xFF), (byte)(c.Rgb & 0xFF)),
                Name = c.Hex
            }).ToList();
            SettingsSubColorChooser.SetChoices(presets, Array.Empty<string>());
            SettingsSubColorChooser.ColorCommitted += OnSettingsSubtitleColorCommitted;
        }

        _syncingExtras = true;
        try
        {
            SettingsSubBackCombo.ItemsSource = new[]
            {
                loc["Player_Sub_Outline"],
                loc["Player_Sub_Box"],
                loc["Player_Sub_None"]
            };

            LibViewModeCombo.ItemsSource = new[]
            {
                loc["View_Cards"],
                loc["View_List"]
            };
            LibDensityCombo.ItemsSource = new[]
            {
                loc["View_Density_Compact"],
                loc["View_Density_Comfortable"],
                loc["View_Density_Large"]
            };
            LibGroupingCombo.ItemsSource = new[]
            {
                loc["View_Grouping_None"],
                loc["View_Grouping_Day"],
                loc["View_Grouping_Month"],
                loc["View_Grouping_Year"]
            };

            EditorPreviewDivisorCombo.ItemsSource = new[]
            {
                loc["Editor_PreviewNative"],
                "1/2",
                "1/4",
                "1/8"
            };
            EditorExportFormatCombo.ItemsSource = new[] { "MP4 · H.264", "WebM · VP9" };
            EditorAudioBitrateCombo.ItemsSource = EditorAudioBitrates.Select(b => $"{b} kbps").ToArray();
        }
        finally
        {
            _syncingExtras = false;
        }

        SyncExtraSettingsState();
    }

    private void SyncExtraSettingsState()
    {
        if (SettingsSubSizeSlider == null) return;
        var settings = Storage.CurrentSettings;
        var session = SessionPrefs;
        var sub = session.Subtitles ??= new SubtitleStyle();
        var loc = ViewModel.Loc;

        _syncingExtras = true;
        try
        {
            int pct = Math.Clamp((int)Math.Round(sub.Scale * 100), 75, 200);
            SettingsSubSizeSlider.Value = pct;
            SettingsSubSizeValueText.Text = $"{pct}%";
            SettingsSubColorChooser.SelectedValue = $"#{(sub.ColorRgb & 0xFFFFFF):X6}";
            SettingsSubBackCombo.SelectedIndex = Math.Clamp((int)sub.Background, 0, 2);
            SettingsSubBoldToggle.IsOn = sub.Bold;

            UpdateSnapshotFolderVisuals();

            LibViewModeCombo.SelectedIndex = settings.LibraryViewMode == LibraryViewMode.List ? 1 : 0;
            int densityIdx = Array.IndexOf(LibraryDensityOrder, settings.ViewDensity);
            LibDensityCombo.SelectedIndex = densityIdx < 0 ? 1 : densityIdx;
            LibGroupingCombo.SelectedIndex = Math.Clamp((int)settings.DateGrouping, 0, 3);
            LibHoverDetailsToggle.IsOn = settings.MetadataHoverOnly;

            int divIdx = Array.IndexOf(EditorPreviewDivisors, settings.EditorPreviewDivisor);
            EditorPreviewDivisorCombo.SelectedIndex = divIdx < 0 ? 0 : divIdx;
            EditorTimelineSnapToggle.IsOn = settings.EditorTimelineSnap;
            EditorExportFormatCombo.SelectedIndex = Math.Clamp(settings.EditorDefaultFormat, 0, 1);
            EditorHwEncoderToggle.IsOn = settings.EditorPreferHardwareEncoder;
            int brIdx = NearestAudioBitrateIndex(settings.EditorDefaultAudioBitrateKbps);
            EditorAudioBitrateCombo.SelectedIndex = brIdx;
            EditorBesideSourceToggle.IsOn = settings.EditorExportBesideSource;

            UpdateEditorRecentStats(loc);
        }
        finally
        {
            _syncingExtras = false;
        }

        _ = LoadAudioOutputDevicesAsync();
    }

    private static int NearestAudioBitrateIndex(int kbps)
    {
        int best = 1;
        for (int i = 0; i < EditorAudioBitrates.Length; i++)
        {
            if (Math.Abs(EditorAudioBitrates[i] - kbps) < Math.Abs(EditorAudioBitrates[best] - kbps)) best = i;
        }
        return best;
    }

    // ---- Audio output device -------------------------------------------------------------------

    private async Task LoadAudioOutputDevicesAsync()
    {
        if (AudioOutputComboBox == null) return;
        int version = ++_audioLoadVersion;
        var loc = ViewModel.Loc;

        var devices = await Task.Run(async () =>
        {
            var list = new List<(string Id, string Name)>();
            try
            {
                var vlcDevices = App.GetService<ILibVlcPlaybackService>().GetAudioOutputDevices();
                if (vlcDevices.Count > 0)
                {
                    list.AddRange(vlcDevices);
                    return list;
                }
            }
            catch { }

            try
            {
                var found = await DeviceInformation.FindAllAsync(MediaDevice.GetAudioRenderSelector());
                foreach (var dev in found)
                {
                    if (!dev.IsEnabled || string.IsNullOrWhiteSpace(dev.Name)) continue;
                    string id = ExtractWasapiEndpointId(dev.Id);
                    if (!string.IsNullOrEmpty(id))
                    {
                        list.Add((id, dev.Name));
                    }
                }
            }
            catch { }
            return list;
        });

        if (version != _audioLoadVersion || AudioOutputComboBox == null) return;

        string? saved = SessionPrefs.AudioOutputDevice;
        _audioDeviceChoices.Clear();
        _audioDeviceChoices.Add((string.Empty, loc["Playback_AudioOutputDefault"]));
        foreach (var d in devices)
        {
            if (!_audioDeviceChoices.Any(x => string.Equals(x.Id, d.Id, StringComparison.OrdinalIgnoreCase)))
            {
                _audioDeviceChoices.Add(d);
            }
        }
        if (!string.IsNullOrEmpty(saved) &&
            !_audioDeviceChoices.Any(x => string.Equals(x.Id, saved, StringComparison.OrdinalIgnoreCase)))
        {
            _audioDeviceChoices.Add((saved, saved));
        }

        _syncingExtras = true;
        AudioOutputComboBox.ItemsSource = _audioDeviceChoices.Select(d => d.Name).ToArray();
        int idx = string.IsNullOrEmpty(saved)
            ? 0
            : _audioDeviceChoices.FindIndex(d => string.Equals(d.Id, saved, StringComparison.OrdinalIgnoreCase));
        AudioOutputComboBox.SelectedIndex = idx < 0 ? 0 : idx;
        _syncingExtras = false;
        AudioOutputComboBox.Width = SettingsComboWidth;
        AudioOutputComboBox.MinWidth = SettingsComboWidth;
        AudioOutputComboBox.MaxWidth = SettingsComboWidth;
    }

    /// <summary>Extracts LibVLC mmdevice's "{0.0.0.00000000}.{guid}" token from a WinRT SWD#MMDEVAPI device id.</summary>
    private static string ExtractWasapiEndpointId(string deviceId)
    {
        int start = deviceId.IndexOf("{0.0.0.", StringComparison.OrdinalIgnoreCase);
        if (start < 0) return string.Empty;
        int end = deviceId.IndexOf('#', start);
        return end > start ? deviceId[start..end] : deviceId[start..];
    }

    private void OnAudioOutputDeviceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingExtras || _isInitializing || AudioOutputComboBox.SelectedIndex < 0 ||
            AudioOutputComboBox.SelectedIndex >= _audioDeviceChoices.Count) return;

        string id = _audioDeviceChoices[AudioOutputComboBox.SelectedIndex].Id;
        SessionPrefs.AudioOutputDevice = string.IsNullOrEmpty(id) ? null : id;
        _ = Storage.SaveSettingsAsync(Storage.CurrentSettings);
        if (!string.IsNullOrEmpty(id))
        {
            try { App.GetService<ILibVlcPlaybackService>().SetAudioOutputDevice(id); } catch { }
        }
    }

    // ---- Default subtitle style ----------------------------------------------------------------

    private void CommitSettingsSubtitleStyle()
    {
        var sub = SessionPrefs.Subtitles ??= new SubtitleStyle();
        sub.Scale = Math.Round(SettingsSubSizeSlider.Value) / 100.0;
        if (SettingsSubBackCombo.SelectedIndex >= 0) sub.Background = (SubtitleBackground)SettingsSubBackCombo.SelectedIndex;
        sub.Bold = SettingsSubBoldToggle.IsOn;
        try { App.GetService<ILibVlcPlaybackService>().SetSubtitleStyle(sub); } catch { }
        _ = Storage.SaveSettingsAsync(Storage.CurrentSettings);
    }

    private void OnSettingsSubtitleSizeChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (SettingsSubSizeValueText != null) SettingsSubSizeValueText.Text = $"{(int)Math.Round(e.NewValue)}%";
        if (_syncingExtras || _isInitializing) return;
        CommitSettingsSubtitleStyle();
    }

    private void OnSettingsSubtitleColorCommitted(object? sender, ColorChooserEventArgs e)
    {
        if (_syncingExtras || _isInitializing) return;
        var sub = SessionPrefs.Subtitles ??= new SubtitleStyle();
        sub.ColorRgb = (e.Color.R << 16) | (e.Color.G << 8) | e.Color.B;
        CommitSettingsSubtitleStyle();
    }

    private void OnSettingsSubtitleStyleChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingExtras || _isInitializing) return;
        CommitSettingsSubtitleStyle();
    }

    private void OnSettingsSubtitleBoldToggled(object sender, RoutedEventArgs e)
    {
        if (_syncingExtras || _isInitializing) return;
        CommitSettingsSubtitleStyle();
    }

    // ---- Snapshot save folder ------------------------------------------------------------------

    private static string DefaultSnapshotFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Reeled");

    private static string EffectiveSnapshotFolder =>
        string.IsNullOrWhiteSpace(Storage.CurrentSettings.SnapshotFolder)
            ? DefaultSnapshotFolder
            : Storage.CurrentSettings.SnapshotFolder!;

    private void UpdateSnapshotFolderVisuals()
    {
        if (SnapshotFolderPathText == null) return;
        bool isDefault = string.IsNullOrWhiteSpace(Storage.CurrentSettings.SnapshotFolder);
        string path = EffectiveSnapshotFolder;
        SnapshotFolderPathText.Text = isDefault
            ? string.Format(ViewModel.Loc["Playback_SnapshotDefaultFormat"], path)
            : path;
        ToolTipService.SetToolTip(SnapshotFolderPathText, path);
        SnapshotResetButton.IsEnabled = !isDefault;
        SnapshotResetButton.Opacity = isDefault ? 0.35 : 1.0;
    }

    private async void OnSnapshotBrowseClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, App.WindowHandle);
            var folder = await picker.PickSingleFolderAsync();
            if (folder == null) return;
            Storage.CurrentSettings.SnapshotFolder = folder.Path;
            await Storage.SaveSettingsAsync(Storage.CurrentSettings);
            UpdateSnapshotFolderVisuals();
        }
        catch { }
    }

    private void OnSnapshotOpenClick(object sender, RoutedEventArgs e)
    {
        try
        {
            string folder = EffectiveSnapshotFolder;
            Directory.CreateDirectory(folder);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
        }
        catch { }
    }

    private async void OnSnapshotResetClick(object sender, RoutedEventArgs e)
    {
        Storage.CurrentSettings.SnapshotFolder = null;
        await Storage.SaveSettingsAsync(Storage.CurrentSettings);
        UpdateSnapshotFolderVisuals();
    }

    // ---- Default library view ------------------------------------------------------------------

    private void OnLibraryViewSettingChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingExtras || _isInitializing) return;
        var settings = Storage.CurrentSettings;
        var home = App.GetService<HomeViewModel>();

        if (ReferenceEquals(sender, LibViewModeCombo) && LibViewModeCombo.SelectedIndex >= 0)
        {
            settings.LibraryViewMode = LibViewModeCombo.SelectedIndex == 1 ? LibraryViewMode.List : LibraryViewMode.Grid;
            _ = Storage.SaveSettingsAsync(settings);
        }
        else if (ReferenceEquals(sender, LibDensityCombo) && LibDensityCombo.SelectedIndex >= 0)
        {
            var density = LibraryDensityOrder[Math.Clamp(LibDensityCombo.SelectedIndex, 0, LibraryDensityOrder.Length - 1)];
            settings.ViewDensity = density;
            home.ViewDensity = density;
            _ = Storage.SaveSettingsAsync(settings);
        }
        else if (ReferenceEquals(sender, LibGroupingCombo) && LibGroupingCombo.SelectedIndex >= 0)
        {
            var grouping = (DateGroupingMode)Math.Clamp(LibGroupingCombo.SelectedIndex, 0, 3);
            settings.DateGrouping = grouping;
            home.DateGrouping = grouping;
            _ = Storage.SaveSettingsAsync(settings);
        }
    }

    private void OnLibraryHoverDetailsToggled(object sender, RoutedEventArgs e)
    {
        if (_syncingExtras || _isInitializing) return;
        var settings = Storage.CurrentSettings;
        settings.MetadataHoverOnly = LibHoverDetailsToggle.IsOn;
        App.GetService<HomeViewModel>().MetadataHoverOnly = LibHoverDetailsToggle.IsOn;
        _ = Storage.SaveSettingsAsync(settings);
    }

    // ---- Clip Editor defaults ------------------------------------------------------------------

    private void OnEditorSettingChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingExtras || _isInitializing) return;
        var settings = Storage.CurrentSettings;
        if (ReferenceEquals(sender, EditorPreviewDivisorCombo) && EditorPreviewDivisorCombo.SelectedIndex >= 0)
        {
            settings.EditorPreviewDivisor = EditorPreviewDivisors[EditorPreviewDivisorCombo.SelectedIndex];
        }
        else if (ReferenceEquals(sender, EditorExportFormatCombo) && EditorExportFormatCombo.SelectedIndex >= 0)
        {
            settings.EditorDefaultFormat = EditorExportFormatCombo.SelectedIndex;
        }
        else if (ReferenceEquals(sender, EditorAudioBitrateCombo) && EditorAudioBitrateCombo.SelectedIndex >= 0)
        {
            settings.EditorDefaultAudioBitrateKbps = EditorAudioBitrates[EditorAudioBitrateCombo.SelectedIndex];
        }
        _ = Storage.SaveSettingsAsync(settings);
    }

    private void OnEditorToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingExtras || _isInitializing) return;
        var settings = Storage.CurrentSettings;
        settings.EditorTimelineSnap = EditorTimelineSnapToggle.IsOn;
        settings.EditorPreferHardwareEncoder = EditorHwEncoderToggle.IsOn;
        settings.EditorExportBesideSource = EditorBesideSourceToggle.IsOn;
        _ = Storage.SaveSettingsAsync(settings);
    }

    private void UpdateEditorRecentStats(ILocalizationService loc)
    {
        if (EditorRecentStatsText == null) return;
        int count = Storage.CurrentSettings.RecentEditorProjects?.Count ?? 0;
        EditorRecentStatsText.Text = count > 0
            ? string.Format(loc["Settings_EditorRecentCount"], count)
            : loc["Settings_EditorRecentEmpty"];
        EditorClearRecentButton.IsEnabled = count > 0;
    }

    private async void OnEditorClearRecentClick(object sender, RoutedEventArgs e)
    {
        var settings = Storage.CurrentSettings;
        if (settings.RecentEditorProjects.Count == 0) return;
        settings.RecentEditorProjects.Clear();
        await Storage.SaveSettingsAsync(settings);
        UpdateEditorRecentStats(ViewModel.Loc);
        ShowToast(ViewModel.Loc["Settings_EditorRecentCleared"], SettingsViewModel.StatusGlyphs.Cleared, false);
    }
}
