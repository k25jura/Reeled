using System;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Reeled.Views;

/// <summary>
/// First opening of Settings. The page is one long list of cards, and laying all of it out at once froze the
/// window before anything was drawn. The sections below the first start collapsed (collapsed controls cost
/// no templates and no layout) and come in one per frame, top to bottom, so the page and its navigation are
/// there right away. Anything that needs a position further down brings in the rest first.
/// </summary>
public sealed partial class SettingsPage
{
    private FrameworkElement[] _stagedSections = Array.Empty<FrameworkElement>();
    private int _nextStagedSection;
    private bool _stagingRunning;

    private void StageSections()
    {
        _stagedSections = new FrameworkElement[]
        {
            PlaybackSection, AppearanceSection, EditorSection, SharingSection, AgentsSection,
            LocalizationSection, StorageSection, UpdateSection, AboutSection
        };
        foreach (var section in _stagedSections) section.Visibility = Visibility.Collapsed;
    }

    /// <summary>Starts bringing the sections in, once the first frame of the page is out.</summary>
    private void StartRevealingSections()
    {
        if (_stagingRunning || _nextStagedSection >= _stagedSections.Length) return;
        _stagingRunning = true;
        CompositionTarget.Rendering += OnStagingFrame;
    }

    private bool _stagingFirstFrame = true;

    private void OnStagingFrame(object? sender, object e)
    {
        if (_stagingFirstFrame)
        {
            _stagingFirstFrame = false;
            return;
        }
        RevealNextSection();
    }

    private void RevealNextSection()
    {
        if (_nextStagedSection < _stagedSections.Length)
        {
            _stagedSections[_nextStagedSection++].Visibility = Visibility.Visible;
        }
        if (_nextStagedSection < _stagedSections.Length) return;
        if (_stagingRunning)
        {
            _stagingRunning = false;
            CompositionTarget.Rendering -= OnStagingFrame;
        }
        _scrollOffsetsDirty = true;
    }

    /// <summary>Everything in layout now, for a jump to a place further down the page.</summary>
    private void EnsureAllSections()
    {
        if (_nextStagedSection >= _stagedSections.Length) return;
        while (_nextStagedSection < _stagedSections.Length) RevealNextSection();
        SettingsContentRoot.UpdateLayout();
    }
}
