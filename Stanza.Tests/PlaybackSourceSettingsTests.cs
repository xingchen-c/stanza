using System.IO;
using System.Text.Json;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Stanza.Core.Ports;
using Stanza.Tests.TestDoubles;
using Xunit;

namespace Stanza.Tests;

public class PlaybackSourceSettingsTests
{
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

                FindButton(window, "保存").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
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
                FindButton(window, "刷新").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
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
                FindButton(window, "保存").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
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
            var combo = (ComboBox)window.FindName("PlaybackSourceCombo");
            var root = (FrameworkElement)window.Content;
            foreach (var width in new[] { 440, 400 })
            {
                window.Width = width;
                root.Measure(new Size(width, 660));
                root.Arrange(new Rect(0, 0, width, 660));
                root.UpdateLayout();
                var scroll = FindVisualChild<ScrollViewer>(root)!;
                scroll.ScrollToVerticalOffset(520);
                root.UpdateLayout();
                Assert.True(combo.ActualWidth > 0);
                var origin = combo.TransformToAncestor(root).Transform(new Point(0, 0));
                Assert.True(origin.X >= 0 && origin.X + combo.ActualWidth <= width);
                Assert.True(origin.Y >= 0 && origin.Y + combo.ActualHeight <= 660);
                Assert.Equal("自动", FindVisualChild<TextBlock>(combo)!.Text);
                var options = (StackPanel)window.FindName("PlaybackWhitelistOptions");
                var optionsOrigin = options.TransformToAncestor(root).Transform(new Point(0, 0));
                Assert.True(optionsOrigin.X >= 0 && optionsOrigin.X + options.ActualWidth <= width);
                Assert.True(optionsOrigin.Y >= 0 && optionsOrigin.Y + options.ActualHeight <= 660);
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
                FindButton(window, "取消").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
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

    private static Button FindButton(DependencyObject root, string text) =>
        FindButtonOrNull(root, text) ?? throw new InvalidOperationException($"找不到按钮：{text}");

    private static Button? FindButtonOrNull(DependencyObject root, string text)
    {
        if (root is Button button && Equals(button.Content, text))
            return button;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            var found = FindButtonOrNull(child, text);
            if (found is not null)
                return found;
        }
        return null;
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
