using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Reeled.Helpers;
using Windows.Graphics;
using WinRT.Interop;

namespace Reeled.Views;

public sealed partial class ClipEditorWindow
{
    private void BindNumericDrag(TextBox input, Border surface, InspectorNumber field, double step, double increment,
        Action commit, Action<double>? preview, Action<bool>? finishPreview)
    {
        uint? pointer = null;
        var previous = 0;
        double value = 0;
        bool dragging = false;
        RectInt32 screen = default;
        var hwnd = WindowNative.GetWindowHandle(this);
        CursorHelper.SetElementCursor(surface, InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast));
        ToolTipService.SetToolTip(surface, L("DragOrTypeNumber"));

        surface.PointerPressed += (_, e) =>
        {
            if (e.Pointer.PointerDeviceType != PointerDeviceType.Mouse)
            {
                FocusInput();
                return;
            }
            if (pointer.HasValue || !e.GetCurrentPoint(surface).Properties.IsLeftButtonPressed ||
                !surface.CapturePointer(e.Pointer)) return;
            var point = ScreenPosition(e);
            previous = point.X;
            screen = DisplayArea.GetFromPoint(point, DisplayAreaFallback.Nearest).OuterBounds;
            pointer = e.Pointer.PointerId;
            e.Handled = true;
        };
        surface.PointerMoved += (_, e) =>
        {
            if (pointer != e.Pointer.PointerId || !e.GetCurrentPoint(surface).Properties.IsLeftButtonPressed) return;
            Move(ScreenPosition(e), wrap: true);
            e.Handled = dragging;
        };
        surface.PointerReleased += (_, e) =>
        {
            if (pointer != e.Pointer.PointerId) return;
            Move(ScreenPosition(e), wrap: false);
            bool wasDragging = dragging;
            End();
            surface.ReleasePointerCapture(e.Pointer);
            if (!wasDragging) FocusInput();
            e.Handled = true;
        };
        surface.PointerCaptureLost += (_, e) =>
        {
            if (pointer == e.Pointer.PointerId) End();
        };
        input.Unloaded += (_, _) =>
        {
            if (dragging) finishPreview?.Invoke(false);
            pointer = null;
            dragging = false;
        };

        PointInt32 ScreenPosition(PointerRoutedEventArgs e)
        {
            var point = e.GetCurrentPoint(Root).Position;
            double scale = Root.XamlRoot?.RasterizationScale ?? 1;
            var screenPoint = new PointInt32((int)Math.Round(point.X * scale), (int)Math.Round(point.Y * scale));
            ClientToScreen(hwnd, ref screenPoint);
            return screenPoint;
        }

        void Move(PointInt32 point, bool wrap)
        {
            int delta = point.X - previous;
            if (!dragging)
            {
                if (Math.Abs(delta) < 5) return;
                dragging = true;
                value = field.Value;
            }
            value = field.ShowDragValue(value + delta * step / (input.XamlRoot?.RasterizationScale ?? 1), increment);
            preview?.Invoke(field.DragValue(value, increment));
            previous = point.X;
            int left = screen.X, right = screen.X + screen.Width - 1;
            if (wrap && screen.Width > 12 && (delta < 0 && point.X <= left + 1 || delta > 0 && point.X >= right - 1))
            {
                var wrapped = delta < 0 ? right - 4 : left + 4;
                if (SetCursorPos(wrapped, point.Y)) previous = wrapped;
            }
        }

        void End()
        {
            pointer = null;
            if (!dragging) return;
            dragging = false;
            finishPreview?.Invoke(field.DragValue(value, increment) != field.Value);
            commit();
        }

        void FocusInput()
        {
            input.Focus(FocusState.Pointer);
            input.SelectAll();
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(nint hwnd, ref PointInt32 point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int x, int y);
}
