using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Stanza.Core.Models;
using Stanza.Core.Ports;

namespace Stanza;

/// <summary>设置中心：一般设置实时预览，插件变更独立保存。</summary>
public partial class SettingsWindow
{
    private readonly ISettingsStore _settingsStore;
    private readonly IAutoStart _autoStart;
    private readonly AppSettings _baseSettings;
    private readonly SettingsViewModel _viewModel;
    private readonly Func<IReadOnlyList<PlaybackSourceOption>> _getPlaybackSources;
    private readonly DispatcherTimer _previewTimer;
    private IReadOnlyList<PlaybackSourceOption> _detectedPlaybackSources = [];
    private bool _refreshingPlaybackSources;
    private bool _initialized;
    private bool _hasUnsavedChanges;
    private double _previewPositionMs;

    public SettingsWindow(AppSettings settings, ISettingsStore settingsStore, IAutoStart autoStart,
        Func<IReadOnlyList<PlaybackSourceOption>> getPlaybackSources)
    {
        _settingsStore = settingsStore;
        _autoStart = autoStart;
        _baseSettings = settings;
        _viewModel = SettingsViewModel.FromSettings(settings);
        _getPlaybackSources = getPlaybackSources;
        InitializeComponent();

        FontSizeSlider.Value = settings.FontSize;
        OffsetSlider.Value = settings.LyricOffsetMs;
        ClickThroughCheck.IsChecked = settings.ClickThrough;
        MediaControlsCheck.IsChecked = settings.ShowMediaControls;
        HideOnPauseCheck.IsChecked = settings.HideOnPause;
        AutoStartCheck.IsChecked = settings.AutoStart;
        PlaybackWhitelistCheck.IsChecked = settings.PlaybackSourceWhitelistEnabled;
        AutomaticPlacementOption.IsChecked = _viewModel.AutomaticPlacement;
        IndependentPlacementOption.IsChecked = !_viewModel.AutomaticPlacement;
        AutoWidthCheck.IsChecked = settings.AutoCardWidth;
        WidthSlider.Value = settings.CardWidth;
        SelectOption(DirectionCombo, settings.PlacementDirection);
        foreach (RadioButton swatch in ColorSwatches.Children)
            swatch.IsChecked = string.Equals((string)swatch.Tag, settings.LyricColor, StringComparison.OrdinalIgnoreCase);
        SelectOption(CompatibilityCombo, settings.CompatibilityMode);
        SelectOption(AnimationCombo, settings.AnimationSpeed);
        VersionText.Text = $"Stanza {AppVersion.Display}";
        AboutVersionText.Text = AppVersion.Display;
        RefreshPlaybackSources();
        UpdatePlaybackWhitelistState();
        PlaybackSourceCombo.DropDownOpened += (_, _) => RefreshPlaybackSources();

        _previewTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(40), DispatcherPriority.Background,
            (_, _) =>
            {
                _previewPositionMs = (_previewPositionMs + 40) % 6000;
                UpdateLyricPreview();
            }, Dispatcher);
        _previewTimer.Stop();
        LyricPreviewProgress.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((_, _) => _previewTimer.Stop()));
        LyricPreviewProgress.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) =>
        {
            if (!_previewPaused && LyricsPage.Visibility == Visibility.Visible) _previewTimer.Start();
        }));
        _initialized = true;
        WirePreviewEvents();
        ShowSelectedPage();
        UpdateLocalPreviews();
        InstallPluginButton.IsEnabled = false;
        PluginCountText.Text = "插件管理不可用";
    }

    internal SettingsWindow(AppSettings settings, ISettingsStore settingsStore, IAutoStart autoStart,
        Func<IReadOnlyList<PlaybackSourceOption>> getPlaybackSources, IPluginManager plugins)
        : this(settings, settingsStore, autoStart, getPlaybackSources)
    {
        _plugins = plugins;
        RefreshPluginList();
        InstallPluginButton.IsEnabled = true;
    }

    public event Action? Saved;
    public event Action<AppSettings>? PreviewChanged;

    private static void SelectOption(ComboBox combo, string value)
    {
        foreach (ComboBoxItem item in combo.Items)
            if (string.Equals(item.Tag?.ToString(), value, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (TrySaveSettings()) Close();
    }

    private bool TrySaveSettings()
    {
        var settings = BuildSettings();
        try
        {
            _settingsStore.Save(settings);
            _autoStart.Apply(settings.AutoStart);
            _hasUnsavedChanges = false;
            Saved?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            SettingsStatusText.Text = $"设置未能完整保存：{ex.Message}";
            return false;
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private AppSettings BuildSettings()
    {
        SyncViewModel();
        return _viewModel.ToSettings(_baseSettings);
    }

    private void SyncViewModel()
    {
        _viewModel.FontSize = FontSizeSlider.Value;
        _viewModel.LyricOffsetMs = (int)OffsetSlider.Value;
        _viewModel.ClickThrough = ClickThroughCheck.IsChecked == true;
        _viewModel.ShowMediaControls = MediaControlsCheck.IsChecked == true;
        _viewModel.HideOnPause = HideOnPauseCheck.IsChecked == true;
        _viewModel.AutoStart = AutoStartCheck.IsChecked == true;
        _viewModel.AutomaticPlacement = AutomaticPlacementOption.IsChecked == true;
        _viewModel.PlacementDirection = (DirectionCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Auto";
        _viewModel.AutoCardWidth = AutoWidthCheck.IsChecked == true;
        _viewModel.CardWidth = WidthSlider.Value;
        _viewModel.CompatibilityMode = (CompatibilityCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Auto";
        _viewModel.AnimationSpeed = (AnimationCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Normal";
    }

    private void OnPreviewChanged()
    {
        var settings = BuildSettings();
        _hasUnsavedChanges = _viewModel.HasChanges(_baseSettings);
        UpdateLocalPreviews();
        UpdateSettingsStatus();
        PreviewChanged?.Invoke(settings);
    }

    private void WirePreviewEvents()
    {
        FontSizeSlider.ValueChanged += (_, _) => OnPreviewChanged();
        OffsetSlider.ValueChanged += (_, _) => OnPreviewChanged();
        WidthSlider.ValueChanged += (_, _) => OnPreviewChanged();
        DirectionCombo.SelectionChanged += (_, _) => OnPreviewChanged();
        CompatibilityCombo.SelectionChanged += (_, _) => OnPreviewChanged();
        AnimationCombo.SelectionChanged += (_, _) => OnPreviewChanged();
        PlaybackSourceCombo.SelectionChanged += (_, _) =>
        {
            if (_refreshingPlaybackSources || PlaybackSourceCombo.SelectedItem is not PlaybackSourceOption selected) return;
            _viewModel.PlaybackSourceId = selected.Id;
            _viewModel.PlaybackSourceName = selected.Id == "Auto" ? "" :
                _detectedPlaybackSources.FirstOrDefault(option => option.Id == selected.Id)?.DisplayName
                ?? _viewModel.PlaybackSourceName;
            UpdatePlaybackWhitelistState();
            OnPreviewChanged();
        };
        PlaybackWhitelistCheck.Checked += (_, _) => PlaybackWhitelistChanged();
        PlaybackWhitelistCheck.Unchecked += (_, _) => PlaybackWhitelistChanged();
        AutomaticPlacementOption.Checked += (_, _) => OnPreviewChanged();
        IndependentPlacementOption.Checked += (_, _) => OnPreviewChanged();
        foreach (var toggle in new[] { ClickThroughCheck, MediaControlsCheck, HideOnPauseCheck, AutoStartCheck,
                     AutoWidthCheck })
        {
            toggle.Checked += (_, _) => OnPreviewChanged();
            toggle.Unchecked += (_, _) => OnPreviewChanged();
        }
    }

    private void RefreshPlaybackSources()
    {
        _refreshingPlaybackSources = true;
        try
        {
            _detectedPlaybackSources = _getPlaybackSources();
            PlaybackSourceCombo.ItemsSource = _viewModel.BuildPlaybackSourceOptions(_detectedPlaybackSources);
            PlaybackSourceCombo.SelectedValue = _viewModel.PlaybackSourceId;
            PlaybackWhitelistOptions.Children.Clear();
            var options = _detectedPlaybackSources.Concat(_viewModel.PlaybackSourceWhitelist
                .Where(saved => !_detectedPlaybackSources.Any(option => option.Id == saved.Id)));
            foreach (var option in options)
            {
                var detected = _detectedPlaybackSources.Any(item => item.Id == option.Id);
                var check = new CheckBox
                {
                    Content = detected ? option.DisplayName : $"{option.DisplayName}（未运行）",
                    FontSize = 13,
                    Margin = new Thickness(0, 6, 0, 6),
                    IsChecked = _viewModel.PlaybackSourceWhitelist.Any(saved => saved.Id == option.Id)
                };
                check.Checked += (_, _) =>
                {
                    _viewModel.PlaybackSourceWhitelist.Add(option);
                    OnPreviewChanged();
                };
                check.Unchecked += (_, _) =>
                {
                    _viewModel.PlaybackSourceWhitelist.RemoveAll(saved => saved.Id == option.Id);
                    OnPreviewChanged();
                };
                PlaybackWhitelistOptions.Children.Add(check);
            }
            PlaybackWhitelistEmpty.Visibility = PlaybackWhitelistOptions.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally { _refreshingPlaybackSources = false; }
    }

    private void RefreshPlaybackSources_Click(object sender, RoutedEventArgs e)
    {
        try { RefreshPlaybackSources(); }
        catch (Exception ex) { SettingsStatusText.Text = $"无法刷新播放器：{ex.Message}"; }
    }

    private void PlaybackWhitelistChanged()
    {
        _viewModel.PlaybackSourceWhitelistEnabled = PlaybackWhitelistCheck.IsChecked == true;
        UpdatePlaybackWhitelistState();
        OnPreviewChanged();
    }

    private void UpdatePlaybackWhitelistState()
    {
        var automatic = _viewModel.PlaybackSourceId == "Auto";
        PlaybackWhitelistCheck.IsEnabled = automatic;
        PlaybackWhitelistPanel.Visibility = PlaybackWhitelistCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PlaybackWhitelistPanel.IsEnabled = automatic;
    }

    private void SettingsNavigation_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initialized && e.Source == SettingsNavigation) ShowSelectedPage();
    }

    private void ShowSelectedPage()
    {
        var selected = ((ListBoxItem)SettingsNavigation.SelectedItem).Tag?.ToString();
        foreach (FrameworkElement page in PagesHost.Children)
            page.Visibility = page.Name == $"{selected}Page" ? Visibility.Visible : Visibility.Collapsed;
        PageTitle.Text = selected switch
        {
            "General" => "常规",
            "Lyrics" => "歌词显示",
            "Taskbar" => "任务栏",
            "Player" => "播放器",
            "Advanced" => "高级",
            "About" => "关于",
            _ => "插件管理"
        };
        PageScrollViewer.ScrollToTop();
        if (selected == "Lyrics" && !_previewPaused) _previewTimer.Start();
        else _previewTimer.Stop();
        UpdateSettingsStatus();
    }

    private void UpdateSettingsStatus()
    {
        SettingsStatusText.Text = _pluginBusy ? "正在处理插件，请稍候…" : _hasUnsavedChanges ? "一般设置有未保存的更改" :
            PluginsPage.Visibility == Visibility.Visible ? "插件变更独立保存，不受取消影响。" : "";
    }

    private void UpdateLocalPreviews()
    {
        FontSizeValue.Text = $"{FontSizeSlider.Value:F0} px";
        OffsetValue.Text = $"{OffsetSlider.Value:+0;-0;0} ms";
        WidthValue.Text = $"{WidthSlider.Value:F0} px";
        WidthSlider.IsEnabled = AutoWidthCheck.IsChecked != true;
        PlacementDirectionPanel.Visibility = _viewModel.AutomaticPlacement ? Visibility.Visible : Visibility.Collapsed;
        LyricPreviewBase.FontSize = LyricPreviewActive.FontSize = FontSizeSlider.Value;
        try { LyricPreviewActive.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_viewModel.LyricColor)); }
        catch (FormatException) { LyricPreviewActive.Foreground = Brushes.White; }
        UpdateLyricPreview();
        UpdateTaskbarPreview();
    }

    private bool _previewPaused;
    private bool _updatingPreviewProgress;

    private void ColorSwatch_Checked(object sender, RoutedEventArgs e)
    {
        if (_initialized)
        {
            _viewModel.LyricColor = (string)((RadioButton)sender).Tag;
            OnPreviewChanged();
        }
    }

    private void LyricPreviewProgress_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_initialized && !_updatingPreviewProgress)
        {
            _previewPositionMs = e.NewValue * 60;
            UpdateLyricPreview();
        }
    }

    private void PreviewPlay_Click(object sender, RoutedEventArgs e)
    {
        _previewPaused = !_previewPaused;
        PreviewPlayButton.Content = _previewPaused ? "播放" : "暂停";
        System.Windows.Automation.AutomationProperties.SetName(PreviewPlayButton, _previewPaused ? "播放歌词预览" : "暂停歌词预览");
        if (_previewPaused) _previewTimer.Stop();
        else _previewTimer.Start();
    }

    private void UpdateLyricPreview()
    {
        var progress = Math.Clamp((_previewPositionMs + OffsetSlider.Value) / 6000, 0, 1);
        LyricPreviewActive.Clip = new RectangleGeometry(new Rect(0, 0, LyricPreviewActive.ActualWidth * progress,
            Math.Max(1, LyricPreviewActive.ActualHeight)));
        _updatingPreviewProgress = true;
        LyricPreviewProgress.Value = _previewPositionMs / 60;
        _updatingPreviewProgress = false;
        LyricPreviewTiming.Text = $"偏移 {OffsetSlider.Value:+0;-0;0} ms";
    }

    private void TaskbarPreview_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_initialized) UpdateTaskbarPreview();
    }

    private void UpdateTaskbarPreview()
    {
        var automatic = _viewModel.AutomaticPlacement;
        var direction = (DirectionCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        var left = direction == "Left";
        TaskbarAnchor.Visibility = automatic ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetColumn(TaskbarAnchor, left ? 2 : 0);
        TaskbarAnchor.Margin = left ? new Thickness(8, 4, 0, 4) : new Thickness(0, 4, 8, 4);
        TaskbarLyricCard.HorizontalAlignment = automatic
            ? left ? HorizontalAlignment.Right : HorizontalAlignment.Left
            : HorizontalAlignment.Center;
        var available = Math.Max(60, TaskbarPreviewTrack.ActualWidth - 100);
        TaskbarLyricCard.Width = AutoWidthCheck.IsChecked == true ? Math.Min(180, available) :
            Math.Min(available, Math.Max(60, WidthSlider.Value / 3));
        var placement = automatic ? direction switch
        {
            "Left" => "贴组件左侧",
            "Right" => "贴组件右侧",
            _ => "自动贴靠（图示右侧）"
        } : "独立定位";
        TaskbarPreviewCaption.Text = $"{(AutoWidthCheck.IsChecked == true ? "自动宽度" : $"{WidthSlider.Value:F0} px")} · {placement}";
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        else if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void SettingsWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (_pluginBusy)
        {
            e.Cancel = true;
            SettingsStatusText.Text = "插件操作尚未完成，请稍候。";
        }
    }

    private void SettingsWindow_Closed(object? sender, EventArgs e)
    {
        _previewTimer.Stop();
    }
}
