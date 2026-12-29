using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Stanza.Core.Ports;
using Stanza.Infrastructure.Plugins;
using Stanza.Tests.TestDoubles;
using Xunit;

namespace Stanza.Tests;

public class PlaybackSourceSettingsTests
{
    [Fact]
    public async Task 独立定位隐藏组件且切回自动保留原放置方向()
    {
        await using var fixture = new ArchitectureFixture();
        var store = new IsolatedSettingsStore();
        await fixture.InStateAsync(() =>
        {
            var window = new SettingsWindow(new AppSettings { PlacementDirection = "Left" }, store, new NoAutoStart(), () => []);
            Navigate(window, "Taskbar");
            var previews = new List<AppSettings>();
            window.PreviewChanged += previews.Add;
            Assert.True(window.AutomaticPlacementOption.IsChecked);
            window.IndependentPlacementOption.IsChecked = true;
            Assert.Equal(["Independent"], Assert.Single(previews).TaskbarLocatorWhitelist);
            Assert.Equal(Visibility.Collapsed, window.TaskbarAnchor.Visibility);
            Assert.Equal(Visibility.Collapsed, window.PlacementDirectionPanel.Visibility);
            Assert.DoesNotContain("贴组件", window.TaskbarPreviewCaption.Text);
            window.SaveButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

            var reopened = new SettingsWindow(store.Load(), store, new NoAutoStart(), () => []);
            Navigate(reopened, "Taskbar");
            Assert.True(reopened.IndependentPlacementOption.IsChecked);
            reopened.AutomaticPlacementOption.IsChecked = true;
            Assert.Equal(Visibility.Visible, reopened.TaskbarAnchor.Visibility);
            Assert.Equal(Visibility.Visible, reopened.PlacementDirectionPanel.Visibility);
            Assert.Equal("Left", ((ComboBoxItem)reopened.DirectionCombo.SelectedItem).Tag);
            reopened.SaveButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Equal(["FluentFlyout", "Independent"], store.Load().TaskbarLocatorWhitelist);
        });
    }

    [Fact]
    public async Task 本地插件需确认信任才能安装且确认后立即生效()
    {
        await using var fixture = new ArchitectureFixture();
        var root = Directory.CreateDirectory(Path.Combine(TestEnvironment.DataDirectory, Guid.NewGuid().ToString("N"))).FullName;
        var zip = Path.Combine(root, "generic.zip");
        ZipFile.CreateFromDirectory(Path.Combine(TestPlugins.Bundled, "generic"), zip);
        var bundled = Path.Combine(root, "bundled");
        var installed = Path.Combine(root, "installed");
        using var catalog = PluginCatalog.Load(bundled, installed);
        var store = new IsolatedSettingsStore();
        store.Save(new AppSettings { FontSize = 16 });
        var window = await fixture.StateDispatcher.InvokeAsync(async () =>
        {
            var settings = new SettingsWindow(store.Load(), store, new NoAutoStart(), () => [], catalog);
            await settings.InspectAndConfirmPluginAsync(zip);
            var confirm = (Button)settings.FindName("DialogPrimaryButton");
            Assert.False(confirm.IsEnabled);
            Assert.Empty(catalog.List());
            ((CheckBox)settings.FindName("TrustPluginCheck")).IsChecked = true;
            Assert.True(confirm.IsEnabled);
            confirm.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            return settings;
        });
        await fixture.WaitUntilAsync(() => window.PluginsList.IsEnabled && window.PluginsList.Items.Count == 1);
        await fixture.InStateAsync(() =>
        {
            Assert.Equal("Generic", Assert.Single(catalog.Playback).Key);
            Assert.True(Assert.Single(Assert.Single(catalog.List()).Versions).Active);
            window.CancelButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        });
        Assert.Equal(16, store.Load().FontSize);
        using var restarted = PluginCatalog.Load(bundled, installed);
        Assert.Equal("Generic", Assert.Single(restarted.Playback).Key);
    }

    [Fact]
    public async Task 取消设置时不保存歌词预览也不撤销已经确认的插件变更()
    {
        await using var fixture = new ArchitectureFixture();
        var installed = Path.Combine(TestEnvironment.DataDirectory, Guid.NewGuid().ToString("N"));
        using var catalog = PluginCatalog.Load(TestPlugins.Bundled, installed);
        var store = new IsolatedSettingsStore();
        var original = new AppSettings { FontSize = 16 };
        store.Save(original);
        var window = await fixture.StateDispatcher.InvokeAsync(() =>
        {
            var settings = new SettingsWindow(original, store, new NoAutoStart(), () => [], catalog);
            var previews = new List<AppSettings>();
            settings.PreviewChanged += previews.Add;
            Assert.Equal(Visibility.Visible, ((FrameworkElement)settings.FindName("PluginsPage")).Visibility);
            Navigate(settings, "Lyrics");
            ((Slider)settings.FindName("FontSizeSlider")).Value = 22;
            Assert.Equal(22, previews.Last().FontSize);
            Assert.Equal(22, ((TextBlock)settings.FindName("LyricPreviewActive")).FontSize);
            ((RadioButton)settings.FindName("CyanColorSwatch")).IsChecked = true;
            Assert.Equal("#FF8AE8FF", previews.Last().LyricColor);
            ((Button)settings.FindName("PreviewPlayButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            ((Slider)settings.FindName("LyricPreviewProgress")).Value = 50;
            Assert.Equal(50, ((Slider)settings.FindName("LyricPreviewProgress")).Value);
            Navigate(settings, "Plugins");
            return Task.FromResult(settings);
        });
        await fixture.WaitUntilAsync(() => ((ItemsControl)window.FindName("PluginsList")).Items.Count == 4);
        await fixture.InStateAsync(() =>
        {
            var root = (FrameworkElement)window.Content;
            root.Measure(new Size(window.Width, window.Height));
            root.Arrange(new Rect(0, 0, window.Width, window.Height));
            root.UpdateLayout();
            var list = (ItemsControl)window.FindName("PluginsList");
            var toggle = Enumerable.Range(0, list.Items.Count)
                .Select(i => FindVisualChild<ToggleButton>(list.ItemContainerGenerator.ContainerFromIndex(i)))
                .Single(t => Equals(t?.Tag, "stanza.qqmusic"))!;
            Assert.True(toggle.IsChecked);
            toggle.IsChecked = false;
            toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        });
        await fixture.WaitUntilAsync(() => window.PluginsList.IsEnabled && !catalog.List().Single(p => p.Id == "stanza.qqmusic").Enabled);
        await fixture.InStateAsync(() =>
        {
            ((Button)window.FindName("CancelButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Equal(16, store.Load().FontSize);
            Assert.Equal(["NetEase", "LRCLIB"], catalog.Lyrics.Select(p => p.Key));
        });
        using var restarted = PluginCatalog.Load(TestPlugins.Bundled, installed);
        Assert.Equal(["NetEase", "LRCLIB"], restarted.Lyrics.Select(p => p.Key));
        Assert.Equal(2, restarted.Playback.Count);
    }

    private static void Navigate(SettingsWindow window, string page)
    {
        var navigation = (ListBox)window.FindName("SettingsNavigation");
        navigation.SelectedItem = navigation.Items.Cast<ListBoxItem>().Single(item => Equals(item.Tag, page));
        Assert.Equal(Visibility.Visible, ((FrameworkElement)window.FindName(page + "Page")).Visibility);
    }

    [Fact]
    public async Task 刷新列表保留选择且手动选择后保存()
    {
        await using var fixture = new ArchitectureFixture();
        var store = new IsolatedSettingsStore();
        try
        {
            await fixture.InStateAsync(() =>
            {
                IReadOnlyList<PlaybackSourceOption> detected = [new("app:musicfree", "MusicFree")];
                var settings = new AppSettings { PlaybackSourceId = "app:musicfree", PlaybackSourceName = "MusicFree" };
                var window = new SettingsWindow(settings, store, new NoAutoStart(), () => detected);
                var combo = (ComboBox)window.FindName("PlaybackSourceCombo");
                var previews = new List<AppSettings>();
                var saved = 0;
                window.PreviewChanged += previews.Add;
                window.Saved += () => saved++;

                Assert.Equal("app:musicfree", combo.SelectedValue);
                detected = [new("app:musicfree", "MusicFree"), new("app:QQMusic.exe", "QQ 音乐")];
                typeof(ComboBox).GetMethod("OnDropDownOpened", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(combo, [EventArgs.Empty]);
                Assert.Contains(combo.Items.Cast<PlaybackSourceOption>(), option => option.Id == "app:QQMusic.exe");
                Assert.Equal("app:musicfree", combo.SelectedValue);
                Assert.Empty(previews);

                combo.SelectedValue = "app:QQMusic.exe";
                var preview = Assert.Single(previews);
                Assert.Equal("app:QQMusic.exe", preview.PlaybackSourceId);
                Assert.Equal("QQ 音乐", preview.PlaybackSourceName);

                window.SaveButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal(1, saved);
                Assert.Equal("app:QQMusic.exe", store.Load().PlaybackSourceId);
                Assert.Equal("QQ 音乐", store.Load().PlaybackSourceName);
            });
        }
        finally
        {
            store.Delete();
        }
    }

    [Fact]
    public async Task 白名单刷新选择和保存保留离线项且不修改原设置()
    {
        await using var fixture = new ArchitectureFixture();
        var store = new IsolatedSettingsStore();
        try
        {
            await fixture.InStateAsync(() =>
            {
                IReadOnlyList<PlaybackSourceOption> detected = [new("app:qq", "QQ 音乐")];
                var settings = new AppSettings
                {
                    PlaybackSourceWhitelistEnabled = true,
                    PlaybackSourceWhitelist = [new("app:musicfree", "MusicFree")]
                };
                var window = new SettingsWindow(settings, store, new NoAutoStart(), () => detected);
                var options = (StackPanel)window.FindName("PlaybackWhitelistOptions");
                var toggle = (ToggleButton)window.FindName("PlaybackWhitelistCheck");
                var combo = (ComboBox)window.FindName("PlaybackSourceCombo");
                var previews = new List<AppSettings>();
                window.PreviewChanged += previews.Add;
                Assert.Equal("MusicFree（未运行）", ((CheckBox)options.Children[1]).Content);
                Assert.True(((CheckBox)options.Children[1]).IsChecked);
                ((CheckBox)options.Children[0]).IsChecked = true;
                Assert.Equal(2, previews.Last().PlaybackSourceWhitelist.Count);
                Assert.Single(settings.PlaybackSourceWhitelist);

                detected = [new("app:qq", "QQ 音乐"), new("app:musicfree", "MusicFree")];
                var previewCount = previews.Count;
                window.RefreshPlaybackSourcesButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal(previewCount, previews.Count);
                Assert.All(options.Children.Cast<CheckBox>(), check => Assert.True(check.IsChecked));
                Assert.Equal("MusicFree", ((CheckBox)options.Children[1]).Content);

                combo.SelectedValue = "app:qq";
                Assert.False(toggle.IsEnabled);
                combo.SelectedValue = "Auto";
                Assert.True(toggle.IsEnabled);
                toggle.IsChecked = false;
                Assert.False(previews.Last().PlaybackSourceWhitelistEnabled);
                Assert.Equal(2, previews.Last().PlaybackSourceWhitelist.Count);
                toggle.IsChecked = true;
                Assert.All(options.Children.Cast<CheckBox>(), check => Assert.True(check.IsChecked));
                toggle.IsChecked = false;
                window.SaveButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                var saved = store.Load();
                Assert.False(saved.PlaybackSourceWhitelistEnabled);
                Assert.Equal([new PlaybackSourceOption("app:musicfree", "MusicFree"), new("app:qq", "QQ 音乐")], saved.PlaybackSourceWhitelist);
                Assert.Equal([new PlaybackSourceOption("app:musicfree", "MusicFree")], settings.PlaybackSourceWhitelist);
            });
        }
        finally { store.Delete(); }
    }

    [Fact]
    public async Task 离屏布局在默认和最小宽度下显示播放器选择()
    {
        await using var fixture = new ArchitectureFixture();
        await fixture.InStateAsync(() =>
        {
            var window = new SettingsWindow(new AppSettings { PlaybackSourceWhitelistEnabled = true, PlaybackSourceWhitelist = [new("app:musicfree", "MusicFree")] }, new IsolatedSettingsStore(), new NoAutoStart(),
                () => [new("app:QQMusic.exe", "QQ 音乐"), new("app:musicfree", "MusicFree")]);
            Navigate(window, "Player");
            var combo = (ComboBox)window.FindName("PlaybackSourceCombo");
            var root = (FrameworkElement)window.Content;
            foreach (var (width, height) in new[] { (window.Width, window.Height), (window.MinWidth, window.MinHeight) })
            {
                window.Width = width;
                window.Height = height;
                root.Measure(new Size(width, height));
                root.Arrange(new Rect(0, 0, width, height));
                root.UpdateLayout();
                Assert.True(combo.ActualWidth > 0);
                var origin = combo.TransformToAncestor(root).Transform(new Point(0, 0));
                Assert.True(origin.X >= 0 && origin.X + combo.ActualWidth <= width);
                Assert.True(origin.Y >= 0 && origin.Y + combo.ActualHeight <= height);
                Assert.Equal("自动", FindVisualChild<TextBlock>(combo)!.Text);
                var options = (StackPanel)window.FindName("PlaybackWhitelistOptions");
                var optionsOrigin = options.TransformToAncestor(root).Transform(new Point(0, 0));
                Assert.True(optionsOrigin.X >= 0 && optionsOrigin.X + options.ActualWidth <= width);
                Assert.True(optionsOrigin.Y >= 0 && optionsOrigin.Y + options.ActualHeight <= height);
            }
            window.Close();
        });
    }

    private static T? FindVisualChild<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found)
                return found;
            var nested = FindVisualChild<T>(child);
            if (nested is not null)
                return nested;
        }
        return null;
    }

    [Fact]
    public async Task 未运行播放器可以切回自动且取消不保存()
    {
        await using var fixture = new ArchitectureFixture();
        var store = new IsolatedSettingsStore();
        try
        {
            await fixture.InStateAsync(() =>
            {
                var settings = new AppSettings
                {
                    PlaybackSourceId = "app:musicfree", PlaybackSourceName = "MusicFree",
                    PlaybackSourceWhitelistEnabled = true,
                    PlaybackSourceWhitelist = [new("app:musicfree", "MusicFree")]
                };
                store.Save(settings);
                var window = new SettingsWindow(settings, store, new NoAutoStart(), () => []);
                var combo = (ComboBox)window.FindName("PlaybackSourceCombo");
                var previews = new List<AppSettings>();
                var saved = 0;
                window.PreviewChanged += previews.Add;
                window.Saved += () => saved++;

                Assert.Equal("MusicFree（未运行）", ((PlaybackSourceOption)combo.SelectedItem).DisplayName);
                combo.SelectedValue = "Auto";
                var preview = Assert.Single(previews);
                Assert.Equal("Auto", preview.PlaybackSourceId);
                Assert.Equal("", preview.PlaybackSourceName);
                var options = (StackPanel)window.FindName("PlaybackWhitelistOptions");
                ((CheckBox)options.Children[0]).IsChecked = false;
                Assert.Single(settings.PlaybackSourceWhitelist);
                window.CancelButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.Equal(0, saved);
                Assert.Equal("app:musicfree", store.Load().PlaybackSourceId);
                Assert.Equal("MusicFree", store.Load().PlaybackSourceName);
                Assert.Single(store.Load().PlaybackSourceWhitelist);
            });
        }
        finally
        {
            store.Delete();
        }
    }

    private sealed class IsolatedSettingsStore : ISettingsStore
    {
        private readonly string _path = Path.Combine(TestEnvironment.DataDirectory, Guid.NewGuid() + ".settings.json");
        public AppSettings Load() => JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_path))!;
        public void Save(AppSettings settings) => File.WriteAllText(_path, JsonSerializer.Serialize(settings));
        public void Delete() => File.Delete(_path);
    }

    private sealed class NoAutoStart : IAutoStart
    {
        public void Apply(bool enabled) { }
    }
}
