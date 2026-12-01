using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Stanza.Interop;

namespace Stanza.Desktop;

/// <summary>主窗口样式、任务栏层级恢复与光标坐标互操作。</summary>
internal sealed class WindowInterop
{
    private const int GwlExstyle = -20;
    private const long WsExNoactivate = 0x08000000;
    private const long WsExTransparent = 0x00000020;
    private const uint GwHwndprev = 3;
    private const uint SwpNomove = 0x0002;
    private const uint SwpNosize = 0x0001;
    private const uint SwpNoactivate = 0x0010;
    private static readonly IntPtr HwndTopmost = new(-1);

    public void ApplyStyles(
        Window window,
        bool adjustingPosition,
        bool clickThrough,
        bool pointerInMediaRegion)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        var currentStyle = NativeMethods.GetWindowLongPtr(hwnd, GwlExstyle).ToInt64();
        var exStyle = CalculateExtendedStyle(currentStyle, adjustingPosition, clickThrough, pointerInMediaRegion);
        if (exStyle == currentStyle)
            return;

        NativeMethods.SetWindowLongPtr(hwnd, GwlExstyle, new IntPtr(exStyle));
        NativeMethods.SetWindowPos(
            hwnd,
            HwndTopmost,
            0,
            0,
            0,
            0,
            SwpNomove | SwpNosize | SwpNoactivate);
    }

    internal void EnsureAboveTaskbar(Window window, IntPtr taskbarHandle)
    {
        if (!window.IsVisible || taskbarHandle == IntPtr.Zero)
            return;

        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        // Win+Tab 可把同属置顶组的任务栏提到歌词前面，WS_EX_TOPMOST 此时仍然存在。
        // 只在目标任务栏确实遮挡时恢复层级，避免周期性置顶干扰其他浮窗与分层渲染。
        for (var above = NativeMethods.GetWindow(hwnd, GwHwndprev);
             above != IntPtr.Zero;
             above = NativeMethods.GetWindow(above, GwHwndprev))
        {
            if (above != taskbarHandle)
                continue;

            if (NativeMethods.SetWindowPos(hwnd, HwndTopmost, 0, 0, 0, 0,
                    SwpNomove | SwpNosize | SwpNoactivate))
                AppLog.Info($"恢复歌词窗口层级: 窗口={hwnd.ToInt64():X} 任务栏={taskbarHandle.ToInt64():X}");
            return;
        }
    }

    internal static long CalculateExtendedStyle(
        long currentStyle, bool adjustingPosition, bool clickThrough, bool pointerInMediaRegion)
    {
        var style = currentStyle | WsExNoactivate;
        // 分层窗口用原生整窗样式穿透；HTTRANSPARENT 只在同线程窗口间传递，不能代替此处。
        return clickThrough && !adjustingPosition && !pointerInMediaRegion
            ? style | WsExTransparent
            : style & ~WsExTransparent;
    }

    public Point GetCursorPositionPixels()
    {
        NativeMethods.GetCursorPos(out var point);
        return new Point(point.X, point.Y);
    }

    public Point GetCursorPositionDips(Visual visual)
    {
        var transform = PresentationSource.FromVisual(visual)?.CompositionTarget?.TransformFromDevice
                        ?? Matrix.Identity;
        return transform.Transform(GetCursorPositionPixels());
    }
}
