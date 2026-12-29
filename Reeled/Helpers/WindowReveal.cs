using System;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Reeled.Helpers;

/// <summary>
/// Shows a window only once it has something to show. A WinUI window is on screen before XAML has drawn its
/// first frame, and until then the title bar and drag regions are plain black patches. Here DWM keeps the
/// window cloaked (it is open, active and rendering, just not composed on screen) for its first frames.
/// </summary>
internal static class WindowReveal
{
    private const int DWMWA_CLOAK = 13;
    /// <summary>Frames to wait: one is drawn, one commits it, one reaches the screen.</summary>
    private const int FramesBeforeReveal = 3;
    /// <summary>The window always appears after this long, whatever happened to its content.</summary>
    private const int MaxHiddenMs = 1500;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>Activates the window hidden and reveals it when its content has been drawn.</summary>
    public static void ActivateWhenDrawn(Window window)
    {
        IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        if (window.Content is not FrameworkElement content || !SetCloaked(hwnd, true))
        {
            window.Activate();
            return;
        }

        bool revealed = false;
        bool counting = false;
        int frames = 0;
        var timeout = window.DispatcherQueue.CreateTimer();

        void Reveal()
        {
            if (revealed) return;
            revealed = true;
            timeout.Stop();
            CompositionTarget.Rendering -= OnFrame;
            content.Loaded -= OnLoaded;
            SetCloaked(hwnd, false);
        }
        void OnFrame(object? sender, object e)
        {
            if (++frames >= FramesBeforeReveal) Reveal();
        }
        void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (counting || revealed) return;
            counting = true;
            CompositionTarget.Rendering += OnFrame;
        }

        content.Loaded += OnLoaded;
        window.Closed += (_, _) => Reveal();
        timeout.Interval = TimeSpan.FromMilliseconds(MaxHiddenMs);
        timeout.IsRepeating = false;
        timeout.Tick += (_, _) => Reveal();
        timeout.Start();

        try
        {
            window.Activate();
        }
        catch
        {
            Reveal();
            throw;
        }
        if (content.IsLoaded) OnLoaded(content, null!);
    }

    private static bool SetCloaked(IntPtr hwnd, bool cloaked)
    {
        int value = cloaked ? 1 : 0;
        return DwmSetWindowAttribute(hwnd, DWMWA_CLOAK, ref value, sizeof(int)) == 0;
    }
}
