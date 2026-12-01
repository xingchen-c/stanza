using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Stanza.Interop;
using Stanza.Core.Models;
using Microsoft.Win32;

namespace Stanza.Desktop.Taskbar;

/// <summary>
///     任务栏定位服务（支持多显示器）：
///     枚举所有任务栏（Shell_TrayWnd / Shell_SecondaryTrayWnd），
///     按白名单过滤定位器：探到锚点组件时按放置方向计算卡片区域，
///     否则用独立定位 / 兜底区域；组件暂隐时保留上次选中的任务栏与位置。
/// </summary>
public sealed class TaskbarMonitor : IDisposable
{
    private const string IndependentLocatorKey = "Independent";

    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly ITaskbarWidgetLocator[] _locators;
    private readonly DispatcherTimer _pollTimer;
    private readonly object _sync = new();
    private int _refreshRunning; // 防重入：上一轮探测未结束时跳过本轮，避免 Shell 繁忙时任务堆积
    private volatile bool _disposed;

    // 卡片区域缓存（屏幕物理像素）：单次探测失败保留上次结果，避免卡片跳位
    private PixelRect _cardRegion;

    // 白名单（定位器 Key）与放置方向，来自 AppSettings；优先级按列表顺序（FluentFlyout > Independent）
    private HashSet<string> _enabledKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "FluentFlyout",
        IndependentLocatorKey
    };

    private bool _hasCardRegion;
    private string _layoutSignature = string.Empty;
    private string _placementDirection = "Auto";

    // 当前选中的任务栏（组件所在的那条；组件暂隐时保留上次）
    private IntPtr _taskbarHwnd;
    private IntPtr _taskbarMonitor;
    private PixelRect _taskbarRect;
    private bool _wasAnchorBased; // 上次有效区域是否来自锚点组件（决定组件暂隐时是否粘性保留）

    /// <summary>默认注册锚点定位器与独立定位器（白名单默认两者都启用）</summary>
    public TaskbarMonitor()
        : this(new FluentFlyoutWidgetLocator(), new IndependentTaskbarLocator())
    {
    }

    /// <summary>可注入自定义组件定位器（按白名单过滤，顺序即优先级）</summary>
    public TaskbarMonitor(params ITaskbarWidgetLocator[] locators)
    {
        _locators = locators.Length > 0
            ? locators
            : [new FluentFlyoutWidgetLocator(), new IndependentTaskbarLocator()];

        // 兜底轮询：任务栏自动隐藏、被移动、组件显隐、显示器变化等场景没有可靠事件，1 秒一次足够
        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        // 探测在后台线程执行：EnumWindows 遍历系统窗口在 Shell 忙时可能卡 UI，不能占住 UI 线程
        _pollTimer.Tick += (_, _) => Task.Run((Action)RefreshCore);
        _pollTimer.Start();

        SystemEvents.DisplaySettingsChanged += OnSystemEvent;
        SystemEvents.UserPreferenceChanged += OnSystemEvent;

        Task.Run((Action)RefreshCore);
    }

    /// <summary>当前定位的任务栏窗口，用于检查歌词是否被该任务栏遮挡。</summary>
    public IntPtr TaskbarHandle
    {
        get
        {
            lock (_sync)
                return _taskbarHwnd;
        }
    }

    /// <summary>是否拿到了有效的任务栏矩形</summary>
    public bool HasTaskbar
    {
        get
        {
            lock (_sync)
                return _taskbarRect.Width > 0 && _taskbarRect.Height > 0;
        }
    }

    /// <summary>当前选中的是否主任务栏（副屏任务栏没有开始按钮，定位回退策略不同）</summary>
    public bool IsPrimaryTaskbar
    {
        get
        {
            lock (_sync)
                return _isPrimaryTaskbar;
        }
    }

    private bool _isPrimaryTaskbar = true;

    /// <summary>本次探测组件是否真的在显示（不读粘性缓存，暂停播放组件隐藏时为 false）</summary>
    public bool IsWidgetPresent
    {
        get
        {
            lock (_sync)
                return _isWidgetPresent;
        }
    }

    private bool _isWidgetPresent;

    /// <summary>停止轮询并退订系统显示设置变化事件。</summary>
    public void Dispose()
    {
        _disposed = true;
        _pollTimer.Stop();
        SystemEvents.DisplaySettingsChanged -= OnSystemEvent;
        SystemEvents.UserPreferenceChanged -= OnSystemEvent;
    }

    /// <summary>任务栏矩形、组件可见区域或开始按钮位置变化时触发（已在 UI 线程）</summary>
    public event Action? TaskbarChanged;

    /// <summary>应用定位相关设置（白名单 + 放置方向）；变化时立即重新定位</summary>
    public void ApplySettings(AppSettings settings)
    {
        var enabled = new HashSet<string>(
            settings.TaskbarLocatorWhitelist,
            StringComparer.OrdinalIgnoreCase);
        var direction = string.IsNullOrWhiteSpace(settings.PlacementDirection)
            ? "Auto"
            : settings.PlacementDirection;

        lock (_sync)
        {
            var changed = !enabled.SetEquals(_enabledKeys) ||
                          !string.Equals(direction, _placementDirection, StringComparison.OrdinalIgnoreCase);
            _enabledKeys = enabled;
            _placementDirection = direction;

            if (!changed)
                return;

            // 白名单/方向变化后清除锚点粘性，重新计算布局，避免旧组件位置残留
            _hasCardRegion = false;
            _wasAnchorBased = false;
        }
        Refresh();
    }

    private void OnSystemEvent(object? sender, EventArgs e)
    {
        Task.Run((Action)RefreshCore);
    }

    /// <summary>立即重新读取任务栏、组件区域与开始按钮位置；探测在后台线程，结果回 UI 应用</summary>
    public void Refresh()
    {
        Task.Run((Action)RefreshCore);
    }

    /// <summary>后台线程执行探测：不改 UI 状态，计算完成后短锁写回并在 UI 线程触发事件</summary>
    private void RefreshCore()
    {
        if (_disposed || Interlocked.CompareExchange(ref _refreshRunning, 1, 0) != 0)
            return;

        try
        {
            // 快照配置（短锁读取，避免与 ApplySettings 竞争）
            HashSet<string> enabledKeys;
            string placement;
            bool hasCardRegion;
            bool wasAnchorBased;
            IntPtr currentTaskbar;
            IntPtr currentMonitor;
            lock (_sync)
            {
                enabledKeys = _enabledKeys;
                placement = _placementDirection;
                hasCardRegion = _hasCardRegion;
                wasAnchorBased = _wasAnchorBased;
                currentTaskbar = _taskbarHwnd;
                currentMonitor = _taskbarMonitor;
            }

            // 锚点优先；无锚点时沿用目标显示器，只有原屏断开才回退主任务栏。
            var chosen = IntPtr.Zero;
            var chosenMonitor = IntPtr.Zero;
            PixelRect chosenRect = default;
            var chosenPrimary = true;
            PixelRect? widget = null;
            PixelRect? start = null;

            var taskbars = TaskbarEnumerator.Enumerate(currentTaskbar, currentMonitor);
            foreach (var taskbar in taskbars)
            {
                var hwnd = taskbar.Handle;
                var tray = taskbar.Rect;
                var detected = TaskbarLayoutCalculator.DetectAnchorWidget(
                    _locators,
                    hwnd,
                    tray,
                    enabledKeys);
                var startRect = TaskbarLayoutCalculator.DetectStartButtonRect(hwnd);

                if (chosen == IntPtr.Zero)
                {
                    chosen = hwnd;
                    chosenMonitor = taskbar.Monitor;
                    chosenRect = tray;
                    chosenPrimary = taskbar.IsPrimary;
                    widget = detected;
                    start = startRect;
                }

                if (detected is not null)
                {
                    chosen = hwnd;
                    chosenMonitor = taskbar.Monitor;
                    chosenRect = tray;
                    chosenPrimary = taskbar.IsPrimary;
                    widget = detected;
                    start = startRect;
                    break;
                }
            }

            if (chosen == IntPtr.Zero)
            {
                if (!hasCardRegion)
                    AppLog.Warn("未找到任何任务栏窗口，等待下一轮轮询");
                return;
            }

            var trayRect = new PixelRect(chosenRect.Left, chosenRect.Top, chosenRect.Right, chosenRect.Bottom);

            // 短锁：写回探测结果 + 签名判断（探测本身不持锁，避免阻塞 UI 读取）
            bool changed;
            lock (_sync)
            {
                // 锚点组件暂隐（暂停/切歌过渡）时保留上次选中的任务栏与卡片区域，避免卡片跳到别处
                if (widget is null && hasCardRegion && wasAnchorBased &&
                    taskbars.Any(t => t.Handle == currentTaskbar && t.Monitor == currentMonitor))
                {
                    _isWidgetPresent = false;
                }
                else
                {
                    _taskbarHwnd = chosen;
                    _taskbarMonitor = chosenMonitor;
                    _taskbarRect = chosenRect;
                    _isPrimaryTaskbar = chosenPrimary;

                    var card = widget is { } w
                        ? TaskbarLayoutCalculator.ComputeAnchorCardRegion(
                              trayRect,
                              w,
                              start,
                              placement,
                              chosenPrimary) ??
                          TaskbarLayoutCalculator.ComputeFallbackRegion(
                              trayRect,
                              start,
                              chosenPrimary)
                        : TaskbarLayoutCalculator.ComputeIndependentRegion(
                              _locators,
                              chosen,
                              trayRect,
                              enabledKeys) ??
                          TaskbarLayoutCalculator.ComputeFallbackRegion(
                              trayRect,
                              start,
                              chosenPrimary);

                    _wasAnchorBased = widget is not null;
                    if (card is { } c)
                    {
                        _cardRegion = c;
                        _hasCardRegion = true;
                    }

                    _isWidgetPresent = widget is not null;
                }

                // 签名：任务栏与显示器句柄 + 矩形 + 卡片区域 + 组件显隐 + 白名单 + 放置方向
                var signature = $"{_taskbarHwnd.ToInt64()}|{_taskbarMonitor.ToInt64()}|{_taskbarRect.Left},{_taskbarRect.Top},{_taskbarRect.Right},{_taskbarRect.Bottom}|" +
                                (_hasCardRegion
                                    ? $"{_cardRegion.Left},{_cardRegion.Top},{_cardRegion.Right},{_cardRegion.Bottom}"
                                    : "-") + "|" +
                                _isWidgetPresent + "|" +
                                string.Join(",", enabledKeys.OrderBy(k => k)) + "|" +
                                placement;

                changed = signature != _layoutSignature;
                if (changed)
                    _layoutSignature = signature;
            }

            if (changed)
            {
                AppLog.Info($"任务栏定位更新: 窗口={_taskbarHwnd.ToInt64():X} 显示器={_taskbarMonitor.ToInt64():X} " +
                            $"任务栏=({_taskbarRect.Left},{_taskbarRect.Top},{_taskbarRect.Right},{_taskbarRect.Bottom}) " +
                            $"卡片={(_hasCardRegion ? $"({_cardRegion.Left},{_cardRegion.Top},{_cardRegion.Right},{_cardRegion.Bottom})" : "无")} " +
                            $"组件可见={_isWidgetPresent} 白名单=[{string.Join(",", enabledKeys)}] 方向={placement}");
                try
                {
                    if (!_disposed)
                        _dispatcher.BeginInvoke(() =>
                        {
                            if (!_disposed)
                                TaskbarChanged?.Invoke();
                        });
                }
                catch
                {
                    // 窗口已关闭 / 调度器已停止：忽略在途事件
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _refreshRunning, 0);
        }
    }

    /// <summary>把当前选中的任务栏矩形换算成 DIP 坐标（相对虚拟屏幕左上角）</summary>
    public System.Windows.Rect GetTaskbarRectDips(Window window)
    {
        PixelRect rect;
        lock (_sync)
            rect = _taskbarRect;
        return ToDips(window, rect);
    }

    /// <summary>当前选中任务栏的物理像素矩形；没有有效任务栏返回 null（全屏检测定位目标显示器用）</summary>
    public PixelRect? GetTaskbarRectPixels()
    {
        lock (_sync)
        {
            if (_taskbarRect.Width <= 0 || _taskbarRect.Height <= 0)
                return null;
            return _taskbarRect;
        }
    }

    /// <summary>推荐卡片区域的 DIP 矩形，来自最近一次成功计算的缓存；没找到返回 null</summary>
    public System.Windows.Rect? GetCardRegionDips(Window window)
    {
        PixelRect rect;
        lock (_sync)
        {
            if (!_hasCardRegion)
                return null;
            rect = _cardRegion;
        }

        return ToDips(window, rect);
    }

    private static System.Windows.Rect ToDips(Window window, PixelRect rect)
    {
        var transform = GetTransform(window);
        var topLeft = transform.Transform(new Point(rect.Left, rect.Top));
        var bottomRight = transform.Transform(new Point(rect.Right, rect.Bottom));
        return new System.Windows.Rect(topLeft, bottomRight);
    }

    private static Matrix GetTransform(Window window)
    {
        return PresentationSource.FromVisual(window)?.CompositionTarget?.TransformFromDevice
               ?? Matrix.Identity;
    }

}
