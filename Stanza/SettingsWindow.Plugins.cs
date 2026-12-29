using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Microsoft.Win32;
using Stanza.Core.Ports;

namespace Stanza;

public partial class SettingsWindow
{
    private readonly IPluginManager? _plugins;
    private IReadOnlyList<PluginInfo> _pluginItems = [];
    private bool _pluginBusy;
    private bool _requiresTrust;
    private Func<Task>? _dialogPrimary;
    private IInputElement? _dialogPreviousFocus;

    private void RefreshPluginList()
    {
        try { ApplyPluginList(_plugins!.List()); }
        catch (Exception ex)
        {
            PluginCountText.Text = "无法读取插件";
            ShowPluginMessage($"读取失败：{ex.Message}");
        }
    }

    private void ApplyPluginList(IReadOnlyList<PluginInfo> plugins)
    {
        _pluginItems = plugins;
        PluginsList.ItemsSource = plugins.Select(info => new SettingsPluginItem(info)).ToArray();
        PluginCountText.Text = plugins.Count == 0 ? "尚未安装插件" : $"已安装 {plugins.Count} 个插件";
    }

    private void InstallPlugin_Click(object sender, RoutedEventArgs e) => ChoosePluginPackage(null);

    private async void ChoosePluginPackage(string? expectedId)
    {
        var picker = new OpenFileDialog
        {
            Title = expectedId is null ? "选择 Stanza 插件包" : "选择此插件的新版本",
            Filter = "Stanza 插件包 (*.zip)|*.zip",
            CheckFileExists = true,
            Multiselect = false
        };
        if (picker.ShowDialog(this) == true) await InspectAndConfirmPluginAsync(picker.FileName, expectedId);
    }

    internal async Task InspectAndConfirmPluginAsync(string zipPath, string? expectedId = null)
    {
        var package = await RunPluginOperationAsync(() => _plugins!.Inspect(zipPath));
        if (package is null) return;
        if (expectedId is not null && package.Id != expectedId)
        {
            ShowOverlay("插件不匹配", $"所选包为 {package.Name}（{package.Id}），请选择标识为 {expectedId} 的插件包。", "知道了", null);
            return;
        }

        var existing = _pluginItems.Any(p => p.Id == package.Id);
        ShowOverlay(existing ? "确认安装用户版本" : "信任并安装插件",
            "启用时立即选择最高可用版本；已停用的插件保持停用。",
            "信任并安装", async () =>
            {
                if (await UpdatePluginsAsync(() => _plugins!.Install(package)))
                    ShowPluginResult($"已安装 {package.Name} {package.Version}", package.Id);
            });
        PluginTrustPanel.Visibility = Visibility.Visible;
        PackageNameText.Text = $"{package.Name}  {package.Version}";
        PackageIdText.Text = $"插件标识：{package.Id}";
        PackageFileText.Text = Path.GetFileName(package.ZipPath);
        _requiresTrust = true;
        TrustPluginCheck.IsChecked = false;
        DialogPrimaryButton.IsEnabled = false;
        TrustPluginCheck.Focus();
    }

    private async void PluginEnabled_Click(object sender, RoutedEventArgs e)
    {
        var toggle = (ToggleButton)sender;
        await SetPluginEnabledAsync((string)toggle.Tag, toggle.IsChecked == true);
    }

    internal async Task SetPluginEnabledAsync(string id, bool enabled)
    {
        if (await UpdatePluginsAsync(() => _plugins!.SetEnabled(id, enabled)))
        {
            var info = _pluginItems.First(p => p.Id == id);
            if (enabled)
            {
                var active = info.Versions.FirstOrDefault(v => v.Active);
                var error = new SettingsPluginItem(info).Error;
                ShowPluginMessage(active is not null ? $"已启用{info.Name} {active.Version}。" :
                    $"{info.Name} 未能启用：{(string.IsNullOrEmpty(error) ? "宿主未提供失败原因。" : error)}");
            }
            else ShowPluginMessage($"已停用{info.Name}。");
        }
        else if (_plugins is not null) RefreshPluginList();
    }

    private void PluginDetails_Click(object sender, RoutedEventArgs e) => ShowPluginDetails((string)((Button)sender).Tag);

    private void ShowPluginDetails(string id)
    {
        var info = _pluginItems.First(p => p.Id == id);
        ShowOverlay($"{info.Name} · 插件详情", "",
            "从本地升级", () =>
            {
                ChoosePluginPackage(id);
                return Task.CompletedTask;
            });
        DialogCancelButton.Content = "关闭";
        PluginDetailsPanel.Visibility = Visibility.Visible;
        PluginDetailsId.Text = $"插件标识：{info.Id}";
        PluginDetailsCapabilities.Text = $"提供功能：{SettingsPluginItem.DescribeCapabilities(info)}";
        PluginVersionsList.ItemsSource = info.Versions.OrderByDescending(v => v.Version).ThenByDescending(v => v.Bundled)
            .Select(v => new SettingsPluginVersionItem(info.Id, v)).ToArray();
    }

    private void UninstallPlugin_Click(object sender, RoutedEventArgs e)
    {
        var version = (SettingsPluginVersionItem)((Button)sender).Tag;
        var info = _pluginItems.First(p => p.Id == version.Id);
        ShowOverlay("卸载用户版本", $"卸载 {info.Name} {version.Version.Version}？保留随附版本；启用中的插件立即切换到剩余最高可用版本，无可用版本时停止运行。",
            "确认卸载", async () =>
            {
                if (await UninstallPluginAsync(version.Id, version.Version.Version))
                    ShowPluginResult($"已卸载 {info.Name} {version.Version.Version}", version.Id);
            });
    }

    internal Task<bool> UninstallPluginAsync(string id, Version version) =>
        UpdatePluginsAsync(() => _plugins!.Uninstall(id, version));

    private async Task<bool> UpdatePluginsAsync(Action operation)
    {
        var list = await RunPluginOperationAsync(() =>
        {
            operation();
            return _plugins!.List();
        });
        if (list is null) return false;
        ApplyPluginList(list);
        try { RefreshPlaybackSources(); }
        catch (Exception ex) { SettingsStatusText.Text = $"插件变更已应用，无法刷新播放器：{ex.Message}"; }
        return true;
    }

    private async Task<T?> RunPluginOperationAsync<T>(Func<T> operation) where T : class
    {
        if (_pluginBusy || _plugins is null) return null;
        SetPluginBusy(true);
        try { return await Task.Run(operation); }
        catch (Exception ex)
        {
            ShowPluginMessage($"操作失败：{ex.Message}");
            ShowOverlay("插件操作失败", ex.Message, "知道了", null);
            return null;
        }
        finally { SetPluginBusy(false); }
    }

    private void SetPluginBusy(bool busy)
    {
        _pluginBusy = busy;
        PluginsList.IsEnabled = !busy;
        InstallPluginButton.IsEnabled = !busy && _plugins is not null;
        SaveButton.IsEnabled = CancelButton.IsEnabled = !busy && DialogOverlay.Visibility != Visibility.Visible;
        CloseSettingsButton.IsEnabled = !busy;
        PluginProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        UpdateSettingsStatus();
    }

    private void ShowPluginMessage(string message)
    {
        PluginOperationMessage.Text = message;
        PluginOperationMessage.Visibility = Visibility.Visible;
    }

    private void ShowPluginResult(string message, string id)
    {
        var info = _pluginItems.FirstOrDefault(p => p.Id == id);
        var item = info is null ? null : new SettingsPluginItem(info);
        ShowPluginMessage(item is null ? $"{message}；插件已移除。" : $"{message}；{item.Status}。{item.Error}");
    }

    private void ShowOverlay(string title, string description, string primaryText, Func<Task>? primaryAction)
    {
        if (DialogOverlay.Visibility != Visibility.Visible) _dialogPreviousFocus = Keyboard.FocusedElement;
        _requiresTrust = false;
        TrustPluginCheck.IsChecked = false;
        PluginTrustPanel.Visibility = PluginDetailsPanel.Visibility = Visibility.Collapsed;
        DialogTitle.Text = title;
        DialogDescription.Text = description;
        DialogDescription.Visibility = string.IsNullOrEmpty(description) ? Visibility.Collapsed : Visibility.Visible;
        DialogPrimaryButton.Content = primaryText;
        DialogPrimaryButton.IsEnabled = true;
        DialogCancelButton.Content = "取消";
        DialogCancelButton.Visibility = primaryAction is null ? Visibility.Collapsed : Visibility.Visible;
        _dialogPrimary = primaryAction;
        DialogOverlay.Visibility = Visibility.Visible;
        SettingsNavigation.IsEnabled = PagesHost.IsEnabled = SaveButton.IsEnabled = CancelButton.IsEnabled = false;
        DialogPrimaryButton.Focus();
    }

    private void HideOverlay()
    {
        DialogOverlay.Visibility = Visibility.Collapsed;
        SettingsNavigation.IsEnabled = PagesHost.IsEnabled = SaveButton.IsEnabled = CancelButton.IsEnabled = true;
        _dialogPreviousFocus?.Focus();
    }

    private async void DialogPrimary_Click(object sender, RoutedEventArgs e)
    {
        if (_requiresTrust && TrustPluginCheck.IsChecked != true) return;
        var action = _dialogPrimary;
        HideOverlay();
        if (action is not null) await action();
    }

    private void DialogCancel_Click(object sender, RoutedEventArgs e) => HideOverlay();

    private void DialogOverlay_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            HideOverlay();
            e.Handled = true;
        }
    }

    private void TrustPlugin_Changed(object sender, RoutedEventArgs e)
    {
        if (_initialized && _requiresTrust) DialogPrimaryButton.IsEnabled = TrustPluginCheck.IsChecked == true;
    }

    private sealed record SettingsPluginItem(PluginInfo Info)
    {
        public string Glyph => Info.HasLyrics ? "\uE8D6" : "\uE768";
        public string ToggleName => $"启用 {Info.Name}";
        public string DetailsName => $"{Info.Name} 插件详情";
        public string Capabilities => DescribeCapabilities(Info);
        public string Status => !Info.Enabled ? "已停用" : Info.Versions.FirstOrDefault(v => v.Active) is { } active
            ? $"正在使用 {active.Version} · {(active.Bundled ? "随附版本" : "用户版本")}" : "当前未加载";
        public string Error => string.Join("；", Info.Versions.Where(v => !string.IsNullOrEmpty(v.Error))
            .Select(v => $"{v.Version}：{v.Error}"));

        public static string DescribeCapabilities(PluginInfo info) => (info.HasPlayback, info.HasLyrics) switch
        {
            (true, true) => "播放 · 歌词来源",
            (true, false) => "播放",
            (false, true) => "歌词来源",
            _ => "暂无可用功能"
        };
    }

    private sealed record SettingsPluginVersionItem(string Id, PluginVersionInfo Version)
    {
        public string Label => $"{Version.Version} · {(Version.Bundled ? "随附" : "用户")}";
        public string State => Version.Active ? "正在使用" : !string.IsNullOrEmpty(Version.Error) ? "未加载" :
            Version.Bundled ? "随应用提供，保留作为回退版本" : "未使用（按版本优先选择）";
        public string? Error => Version.Error;
        public Visibility UninstallVisibility => Version.Bundled ? Visibility.Collapsed : Visibility.Visible;
        public string UninstallName => $"卸载 {Id} 用户版本 {Version.Version}";
    }
}
