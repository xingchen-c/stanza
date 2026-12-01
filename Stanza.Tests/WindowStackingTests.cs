using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Interop;
using Stanza.Desktop;
using Stanza.Interop;
using Xunit;

namespace Stanza.Tests;

/// <summary>用屏幕外的透明测试窗口验证真实 Win32 层级，不操作系统任务栏或播放器。</summary>
public sealed class WindowStackingTests
{
    [Fact]
    public void 任务栏升到歌词前面后无需切换显隐即可恢复且不抢焦点()
    {
        RunOnSta(() =>
        {
            var lyrics = CreateWindow();
            var taskbar = CreateWindow();
            try
            {
                var interop = new WindowInterop();
                lyrics.Show();
                interop.ApplyStyles(lyrics, false, true, false);
                taskbar.Show();
                var lyricsHandle = new WindowInteropHelper(lyrics).Handle;
                var taskbarHandle = new WindowInteropHelper(taskbar).Handle;
                Raise(taskbarHandle);
                AssertAbove(taskbarHandle, lyricsHandle);

                // 两者仍在置顶组且歌词保持可见；重复应用未变化的穿透样式无法恢复顺序。
                Assert.NotEqual(0, NativeMethods.GetWindowLongPtr(lyricsHandle, -20).ToInt64() & 8);
                Assert.NotEqual(0, NativeMethods.GetWindowLongPtr(taskbarHandle, -20).ToInt64() & 8);
                interop.ApplyStyles(lyrics, false, true, false);
                AssertAbove(taskbarHandle, lyricsHandle);
                var foreground = NativeMethods.GetForegroundWindow();
                var style = NativeMethods.GetWindowLongPtr(lyricsHandle, -20);
                Assert.True(NativeMethods.GetWindowRect(lyricsHandle, out var bounds));

                interop.EnsureAboveTaskbar(lyrics, taskbarHandle);

                AssertAbove(lyricsHandle, taskbarHandle);
                Assert.True(lyrics.IsVisible);
                Assert.Equal(foreground, NativeMethods.GetForegroundWindow());
                Assert.Equal(style, NativeMethods.GetWindowLongPtr(lyricsHandle, -20));
                Assert.True(NativeMethods.GetWindowRect(lyricsHandle, out var restoredBounds));
                Assert.Equal(bounds, restoredBounds);
            }
            finally
            {
                taskbar.Close();
                lyrics.Close();
            }
        });
    }

    [Fact]
    public void 歌词已在任务栏前面时不越过其他置顶窗口且无任务栏时不调整()
    {
        RunOnSta(() =>
        {
            var taskbar = CreateWindow();
            var lyrics = CreateWindow();
            var popup = CreateWindow();
            try
            {
                taskbar.Show();
                lyrics.Show();
                popup.Show();
                var taskbarHandle = new WindowInteropHelper(taskbar).Handle;
                var lyricsHandle = new WindowInteropHelper(lyrics).Handle;
                var popupHandle = new WindowInteropHelper(popup).Handle;
                Raise(lyricsHandle);
                Raise(popupHandle);
                AssertAbove(lyricsHandle, taskbarHandle);
                AssertAbove(popupHandle, lyricsHandle);
                var interop = new WindowInterop();

                interop.EnsureAboveTaskbar(lyrics, taskbarHandle);
                interop.EnsureAboveTaskbar(lyrics, taskbarHandle);

                AssertAbove(popupHandle, lyricsHandle);
                Raise(taskbarHandle);
                interop.EnsureAboveTaskbar(lyrics, IntPtr.Zero);
                AssertAbove(taskbarHandle, lyricsHandle);
            }
            finally
            {
                popup.Close();
                lyrics.Close();
                taskbar.Close();
            }
        });
    }

    [Fact]
    public void 已隐藏的歌词不会因层级恢复而重新显示()
    {
        RunOnSta(() =>
        {
            var lyrics = CreateWindow();
            var taskbar = CreateWindow();
            try
            {
                lyrics.Show();
                taskbar.Show();
                lyrics.Hide();
                var handle = new WindowInteropHelper(lyrics).Handle;

                new WindowInterop().EnsureAboveTaskbar(lyrics, new WindowInteropHelper(taskbar).Handle);

                Assert.False(lyrics.IsVisible);
                Assert.False(NativeMethods.IsWindowVisible(handle));
            }
            finally
            {
                taskbar.Close();
                lyrics.Close();
            }
        });
    }

    private static Window CreateWindow() => new()
    {
        Width = 80, Height = 40, Left = -30000, Top = -30000,
        WindowStartupLocation = WindowStartupLocation.Manual,
        WindowStyle = WindowStyle.None, AllowsTransparency = true, Opacity = 0,
        ShowActivated = false, ShowInTaskbar = false, Topmost = true
    };

    private static void Raise(IntPtr handle)
        => Assert.True(NativeMethods.SetWindowPos(handle, new IntPtr(-1), 0, 0, 0, 0, 0x13));

    private static void AssertAbove(IntPtr above, IntPtr below)
    {
        // 枚举完整顺序作为独立证据，不复用待测的相对层级判断。
        var windows = new List<IntPtr>();
        Assert.True(NativeMethods.EnumWindows((handle, _) => { windows.Add(handle); return true; }, IntPtr.Zero));
        Assert.Contains(above, windows);
        Assert.Contains(below, windows);
        Assert.True(windows.IndexOf(above) < windows.IndexOf(below));
    }

    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
