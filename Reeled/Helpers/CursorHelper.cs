using System;
using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;

namespace Reeled.Helpers;

[ComImport]
[Guid("ac6f5065-90c4-46ce-beb7-05e138e54117")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IInputCursorStaticsInterop
{
    void GetIids();
    void GetRuntimeClassName();
    void GetTrustLevel();
    [PreserveSig]
    int CreateFromHCursor(IntPtr hcursor, out IntPtr inputCursor);
}

public static class CursorHelper
{
    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursorW(IntPtr hInstance, IntPtr cursorName);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);

    /// <summary>Shows the normal arrow immediately (a freshly opened popup otherwise keeps the previous cursor).</summary>
    public static void ShowArrowNow()
    {
        try { SetCursor(LoadCursorW(IntPtr.Zero, new IntPtr(32512))); } catch { }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateCursor(IntPtr hInst, int xHotSpot, int yHotSpot, int nWidth, int nHeight, byte[] pvANDPlane, byte[] pvXORPlane);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyCursor(IntPtr hCursor);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CopyIcon(IntPtr hIcon);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetSystemCursor(IntPtr hcur, uint id);

    [DllImport("user32.dll")]
    private static extern int ShowCursor(bool bShow);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, IntPtr pvParam, uint fWinIni);

    public const uint OCR_NORMAL = 32512;
    public const uint OCR_IBEAM = 32513;
    public const uint OCR_HAND = 32649;
    public const uint SPI_SETCURSORS = 0x0057;

    private static readonly byte[] BlankAndMask = new byte[128];
    private static readonly byte[] BlankXorMask = new byte[128];
    private static IntPtr _hBlankCursor = IntPtr.Zero;
    private static InputCursor? _blankInputCursor;
    private static bool _initAttempted;
    private static bool _isGlobalHidden;
    private static volatile bool _isShutDown;
    private static readonly object _syncLock = new();

    static CursorHelper()
    {
        Array.Fill(BlankAndMask, (byte)0xFF);
        Array.Fill(BlankXorMask, (byte)0x00);
    }

    public static IntPtr GetBlankHCursor()
    {
        if (_hBlankCursor == IntPtr.Zero)
        {
            try
            {
                _hBlankCursor = CreateCursor(IntPtr.Zero, 0, 0, 32, 32, BlankAndMask, BlankXorMask);
            }
            catch { }
        }
        return _hBlankCursor;
    }

    public static InputCursor? GetBlankInputCursor()
    {
        if (_blankInputCursor != null) return _blankInputCursor;
        if (_initAttempted) return null;
        _initAttempted = true;

        try
        {
            IntPtr hCursor = GetBlankHCursor();
            if (hCursor != IntPtr.Zero)
            {
                var factory = InputCursor.As<IInputCursorStaticsInterop>();
                int hr = factory.CreateFromHCursor(hCursor, out IntPtr pCursor);
                if (hr == 0 && pCursor != IntPtr.Zero)
                {
                    _blankInputCursor = InputCursor.FromAbi(pCursor);
                }
            }
        }
        catch { }

        return _blankInputCursor;
    }

    private static readonly System.Reflection.PropertyInfo? ProtectedCursorProperty =
        typeof(UIElement).GetProperty("ProtectedCursor",
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

    public static void SetElementCursor(UIElement? element, InputCursor? cursor)
    {
        if (element == null || ProtectedCursorProperty == null) return;
        try
        {
            ProtectedCursorProperty.SetValue(element, cursor);
        }
        catch { }
    }

    public static void HideGlobalCursor(bool force = false)
    {
        lock (_syncLock)
        {
            if (_isShutDown) return;
            if (_isGlobalHidden && !force) return;
            if (App.Window is MainWindow mw && !mw.IsWindowActive) return;

            IntPtr blank = GetBlankHCursor();
            if (blank == IntPtr.Zero) return;

            IntPtr copyNormal = CopyIcon(blank);
            if (copyNormal != IntPtr.Zero)
            {
                SetSystemCursor(copyNormal, OCR_NORMAL);
            }

            IntPtr copyHand = CopyIcon(blank);
            if (copyHand != IntPtr.Zero)
            {
                SetSystemCursor(copyHand, OCR_HAND);
            }

            IntPtr copyIBeam = CopyIcon(blank);
            if (copyIBeam != IntPtr.Zero)
            {
                SetSystemCursor(copyIBeam, OCR_IBEAM);
            }

            _isGlobalHidden = true;
        }
    }

    /// <summary>
    /// Puts the system cursors back. <paramref name="force"/> reloads them even when this process believes
    /// nothing is hidden (a previous run that died while the cursor was hidden leaves them blank).
    /// </summary>
    public static void RestoreGlobalCursor(bool force = false)
    {
        lock (_syncLock)
        {
            if (!_isGlobalHidden && !force) return;
            _isGlobalHidden = false;
            try
            {
                SystemParametersInfo(SPI_SETCURSORS, 0, IntPtr.Zero, 0);
            }
            catch { }
            EnsureCursorVisible();
        }
    }

    /// <summary>
    /// The display counter behind ShowCursor must end up at 0 or more or no cursor is drawn at all. This
    /// only raises it when it is negative, and settles it at 0 if something left it above.
    /// </summary>
    private static void EnsureCursorVisible()
    {
        try
        {
            int count = ShowCursor(true);
            for (int i = 0; count < 0 && i < 64; i++) count = ShowCursor(true);
            for (int i = 0; count > 0 && i < 64; i++) count = ShowCursor(false);
            SetCursor(LoadCursorW(IntPtr.Zero, new IntPtr(32512)));
        }
        catch { }
    }

    /// <summary>
    /// Final restore when the app is closing (Alt+F4, window close, process exit, crash). Afterwards the
    /// cursor can no longer be hidden, so a late pointer or timer event can't blank it again mid-shutdown.
    /// </summary>
    public static void Shutdown()
    {
        _isShutDown = true;
        RestoreGlobalCursor(force: true);
    }
}
