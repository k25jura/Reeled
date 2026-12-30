using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Reeled.Models;
using Windows.Foundation;

namespace Reeled.Views;

/// <summary>The library without a mouse: focused clips, and the Menu key / Shift+F10 on clips and folders.</summary>
public sealed partial class HomePage
{
    private Point _cursorAtFocus;
    private GameClip? _playedFromKeyboard;

    private void WireKeyboardAccess()
    {
        ClipsHost.GotFocus += (s, e) => _cursorAtFocus = CursorPosition();
        ClipsGridView.ContextRequested += OnClipContextRequested;
        ClipsListView.ContextRequested += OnClipContextRequested;
        DirectoriesTreeView.ContextRequested += OnFolderContextRequested;
    }

    /// <summary>
    /// The clip reached with the keyboard. It wins over the card that happens to be under a resting mouse,
    /// until the mouse is used again.
    /// </summary>
    private GameClip? KeyboardClip()
    {
        if (XamlRoot == null || FocusManager.GetFocusedElement(XamlRoot) is not SelectorItem item || item.FocusState == FocusState.Pointer) return null;
        if (_hoveredClip != null && CursorPosition() != _cursorAtFocus) return null;
        return ActiveClipsView?.ItemFromContainer(item) as GameClip;
    }

    /// <summary>Back from the player: a clip opened with the keyboard gets the focus back, not the top of the page.</summary>
    private void RestoreKeyboardFocus()
    {
        var clip = _playedFromKeyboard;
        _playedFromKeyboard = null;
        if (clip != null && ActiveClipsView?.ContainerFromItem(clip) is SelectorItem item) item.Focus(FocusState.Keyboard);
    }

    // Right-clicks have a position and are handled by RightTapped; a request without one is the keyboard
    // or a screen reader
    private void OnClipContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (e.TryGetPosition(sender, out _)) return;
        if (e.OriginalSource is not DependencyObject source) return;
        var item = source as SelectorItem ?? FindParent<SelectorItem>(source);
        if (item?.ContentTemplateRoot is not FrameworkElement card || (sender as ListViewBase)?.ItemFromContainer(item) is not GameClip clip) return;
        ShowClipMenu(card, clip, Center(card));
        e.Handled = true;
    }

    private void OnFolderContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (e.TryGetPosition(sender, out _)) return;
        if (e.OriginalSource is not DependencyObject source) return;
        if ((source as TreeViewItem ?? FindParent<TreeViewItem>(source)) is not { } row) return;
        ShowFolderMenu(row, Center(row));
        e.Handled = true;
    }

    private static Point Center(FrameworkElement element) => new(element.ActualWidth / 2, element.ActualHeight / 2);

    private static Point CursorPosition() => GetCursorPos(out var p) ? new Point(p.X, p.Y) : default;

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorPoint { public int X, Y; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out CursorPoint point);
}
