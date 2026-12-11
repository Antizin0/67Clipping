using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AntizinClips.Models;
using AntizinClips.Services;
using Forms = System.Windows.Forms;

namespace AntizinClips;

public sealed class ThumbnailImageConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string path || string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 480;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public partial class MainWindow : Window, INotifyPropertyChanged
{
    private readonly AppConfig _config;
    private readonly ObservableCollection<LocalClip> _clips = new();
    private readonly ReplayEngine _replayEngine = new();
    private readonly ApiClient _api = new();
    private readonly HotkeyManager _hotkeyManager = new();
    private readonly DispatcherTimer _playerTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };

    private Forms.NotifyIcon? _trayIcon;
    private EventWaitHandle? _restoreEvent;
    private RegisteredWaitHandle? _restoreWait;
    private UserProfile? _currentUser;
    private LocalClip? _activePlayerClip;
    private bool _capturingHotkey;
    private bool _initializingUi = true;
    private bool _isExplicitExit;
    private bool _savingClip;
    private bool _trimmingClip;
    private bool _playerPlaying;
    private bool _seeking;
    private double _cardWidth = 285;

    public event PropertyChangedEventHandler? PropertyChanged;

    public double CardWidth
    {
        get => _cardWidth;
        private set
        {
            if (Math.Abs(_cardWidth - value) > 0.5)
            {
                _cardWidth = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CardWidth)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CardThumbHeight)));
            }
        }
    }

    public double CardThumbHeight => Math.Round(_cardWidth * 9.0 / 16.0);

    public MainWindow()
    {
        InitializeComponent();
        DataContext = this;

        _config = ConfigStore.LoadConfig();
        foreach (var clip in ConfigStore.LoadClips())
        {
            _clips.Add(clip);
        }

        ClipsItemsControl.ItemsSource = _clips;
        _replayEngine.StatusChanged += msg => Dispatcher.Invoke(() =>
        {
            StatusText.Text = msg;
            UpdateBufferIndicator();
        });
        _hotkeyManager.HotkeyPressed += () => _ = SaveClipAsync(fromHotkey: true);
        _playerTimer.Tick += PlayerTimer_Tick;

        ApplyConfigToUi();
        UpdateClipEmptyState();
        SetupTrayIcon();
        StartRestoreListener();

        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
    }

    private void StartRestoreListener()
    {
        try
        {
            _restoreEvent = new EventWaitHandle(false, EventResetMode.AutoReset, App.RestoreEventName);
            _restoreWait = ThreadPool.RegisterWaitForSingleObject(
                _restoreEvent,
                (_, _) => Dispatcher.BeginInvoke(RestoreFromTray),
                null,
                -1,
                false
            );
        }
        catch { }
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double available = Math.Max(280, ActualWidth - 56);
        int cols = Math.Max(1, (int)Math.Floor((available + 14) / 285.0));
        if (cols < 3 && available >= 760) cols = 3;
        double w = Math.Floor((available - (cols * 14)) / cols);
        CardWidth = Math.Max(220, w);
    }

    private void ApplyConfigToUi()
    {
        _initializingUi = true;
        LookbackTextBox.Text = _config.LookbackSeconds.ToString();
        UpdateHotkeyUi();
        AudioCheckBox.IsChecked = _config.CaptureAudio;

        SelectComboByTag(FpsCombo, _config.Fps.ToString());
        SelectComboByTag(ResolutionCombo, _config.TargetHeight.ToString());
        _initializingUi = false;
    }

    private void UpdateHotkeyUi()
    {
        string hk = HotkeyManager.FormatHotkey(_config.HotkeyModifiers, _config.HotkeyVirtualKey);
        HotkeyButton.Content = hk;
        SaveClipButton.Content = $"Save Clip ({hk})";
        EmptyHintText.Text = $"Press {hk} or click Save Clip while buffering to save a clip locally.";
    }

    private void UpdateClipEmptyState()
    {
        ClipsCountText.Text = _clips.Count.ToString();
        bool empty = _clips.Count == 0;
        EmptyStateBorder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ClipsScrollViewer.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
    }

    private static void SelectComboByTag(System.Windows.Controls.ComboBox combo, string tag)
    {
        foreach (ComboBoxItem item in combo.Items)
        {
            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.Ordinal))
            {
                combo.SelectedItem = item;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private void SetupTrayIcon()
    {
        _trayIcon = new Forms.NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = "Antizin Clips",
            Visible = true,
        };

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open Antizin Clips", null, (_, _) => Dispatcher.Invoke(RestoreFromTray));
        menu.Items.Add("Save Clip Now", null, (_, _) => Dispatcher.Invoke(() => _ = SaveClipAsync(fromHotkey: false)));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => Dispatcher.Invoke(ExitApplication));

        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(RestoreFromTray);
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Maximized)
        {
            RootBorder.Padding = new Thickness(7);
            MaximizeButton.Content = "❐";
        }
        else
        {
            RootBorder.Padding = new Thickness(0);
            MaximizeButton.Content = "□";
        }
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void MaximizeButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        _hotkeyManager.Attach(this);
        bool hkOk = _hotkeyManager.Register(_config.HotkeyModifiers, _config.HotkeyVirtualKey);
        if (!hkOk)
        {
            StatusText.Text = $"Warning: Could not register global hotkey {HotkeyManager.FormatHotkey(_config.HotkeyModifiers, _config.HotkeyVirtualKey)}";
        }

        await RefreshAccountAsync();
        _ = BackfillThumbnailsAsync();

        if (!_replayEngine.RefreshFfmpegPath())
        {
            StatusText.Text = "FFmpeg not found — run 'winget install Gyan.FFmpeg' or place ffmpeg.exe next to AntizinClips.exe.";
            UpdateBufferIndicator();
            return;
        }

        if (_config.AutoStartBuffer)
        {
            await StartBufferSafeAsync();
        }
    }

    private async Task BackfillThumbnailsAsync()
    {
        bool changed = false;
        foreach (var clip in _clips)
        {
            if ((string.IsNullOrWhiteSpace(clip.ThumbnailPath) || !File.Exists(clip.ThumbnailPath)) &&
                File.Exists(clip.FilePath))
            {
                string? thumb = await _replayEngine.GenerateThumbnailAsync(clip.FilePath, clip.LocalId);
                if (!string.IsNullOrWhiteSpace(thumb))
                {
                    clip.ThumbnailPath = thumb;
                    changed = true;
                }
            }
        }

        if (changed)
        {
            ConfigStore.SaveClips(_clips);
            RefreshClipListBindings();
        }
    }

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (!_isExplicitExit && _replayEngine.IsRunning)
        {
            e.Cancel = true;
            Hide();
            _trayIcon?.ShowBalloonTip(2000, "Antizin Clips", "Still recording replay buffer in the background.", Forms.ToolTipIcon.Info);
            return;
        }

        ExitApplication();
    }

    private async void ExitApplication()
    {
        _isExplicitExit = true;
        ClosePlayerOverlay();
        _hotkeyManager.Dispose();
        try { _restoreWait?.Unregister(null); } catch { }
        try { _restoreEvent?.Dispose(); } catch { }
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        await _replayEngine.StopAsync();
        _api.Dispose();
        System.Windows.Application.Current.Shutdown();
    }

    private async Task RefreshAccountAsync()
    {
        try
        {
            _currentUser = await _api.GetMeAsync(_config.SiteBaseUrl, _config.AuthToken);
        }
        catch
        {
            _currentUser = null;
        }

        if (_currentUser != null)
        {
            AccountText.Text = _currentUser.SiteId.HasValue
                ? $"{_currentUser.DisplayName} · ID {_currentUser.SiteId}"
                : _currentUser.DisplayName;
            LoginButton.Visibility = Visibility.Collapsed;
            LogoutButton.Visibility = Visibility.Visible;
        }
        else
        {
            AccountText.Text = "Not signed in";
            LoginButton.Visibility = Visibility.Visible;
            LogoutButton.Visibility = Visibility.Collapsed;
        }
    }

    private async void LoginButton_Click(object sender, RoutedEventArgs e)
    {
        LoginButton.IsEnabled = false;
        StatusText.Text = "Complete Discord sign-in in your browser...";
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            string token = await _api.LoginWithBrowserAsync(_config.SiteBaseUrl, cts.Token);
            _config.AuthToken = token;
            ConfigStore.SaveConfig(_config);
            await RefreshAccountAsync();
            StatusText.Text = _replayEngine.IsRunning ? StatusText.Text : "Signed in with Discord";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Sign-in error: {ex.Message}";
        }
        finally
        {
            LoginButton.IsEnabled = true;
        }
    }

    private void LogoutButton_Click(object sender, RoutedEventArgs e)
    {
        _config.AuthToken = null;
        ConfigStore.SaveConfig(_config);
        _currentUser = null;
        AccountText.Text = "Not signed in";
        LoginButton.Visibility = Visibility.Visible;
        LogoutButton.Visibility = Visibility.Collapsed;
    }

    private async void BufferToggleButton_Click(object sender, RoutedEventArgs e)
    {
        BufferToggleButton.IsEnabled = false;
        try
        {
            if (_replayEngine.IsRunning)
            {
                await _replayEngine.StopAsync();
                UpdateBufferButtonUi(false);
            }
            else
            {
                await StartBufferSafeAsync();
            }
        }
        finally
        {
            BufferToggleButton.IsEnabled = true;
        }
    }

    private async Task StartBufferSafeAsync()
    {
        try
        {
            await _replayEngine.StartAsync(_config);
            UpdateBufferButtonUi(true);
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
            UpdateBufferButtonUi(false);
        }
    }

    private void UpdateBufferButtonUi(bool running)
    {
        if (running)
        {
            BufferToggleButton.Content = "Stop Buffer";
            BufferToggleButton.Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#5C2424"));
            BufferToggleButton.BorderBrush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#8C3B3B"));
        }
        else
        {
            BufferToggleButton.Content = "Start Buffer";
            BufferToggleButton.Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#1E4627"));
            BufferToggleButton.BorderBrush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#2E6B3C"));
        }
        UpdateBufferIndicator();
    }

    private void UpdateBufferIndicator()
    {
        if (_replayEngine.IsRunning)
        {
            StatusDot.Fill = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#22C55E"));
            StatusPillText.Text = $"Buffering · {_config.LookbackSeconds}s";
            StatusPillText.Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#D4F8DF"));
        }
        else
        {
            StatusDot.Fill = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#71717A"));
            StatusPillText.Text = "Stopped";
            StatusPillText.Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#A1A1AA"));
        }
    }

    private async void SaveClipButton_Click(object sender, RoutedEventArgs e)
    {
        await SaveClipAsync(fromHotkey: false);
    }

    private async Task SaveClipAsync(bool fromHotkey)
    {
        if (_savingClip) return;
        _savingClip = true;
        SaveClipButton.IsEnabled = false;

        try
        {
            StatusText.Text = "Saving replay clip locally...";
            var clip = await _replayEngine.SaveReplayAsync(_config);
            _clips.Insert(0, clip);
            ConfigStore.SaveClips(_clips);
            UpdateClipEmptyState();

            StatusText.Text = $"Saved locally: {Path.GetFileName(clip.FilePath)}";
            if (fromHotkey)
            {
                System.Media.SystemSounds.Asterisk.Play();
                _trayIcon?.ShowBalloonTip(2000, "Clip Saved", $"{clip.Title} saved locally ({clip.SizeLabel}).", Forms.ToolTipIcon.Info);
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Clip error: {ex.Message}";
        }
        finally
        {
            _savingClip = false;
            SaveClipButton.IsEnabled = true;
        }
    }

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(_config.OutputDirectory);
        Process.Start(new ProcessStartInfo(_config.OutputDirectory) { UseShellExecute = true });
    }

    private void HotkeyButton_Click(object sender, RoutedEventArgs e)
    {
        _capturingHotkey = true;
        HotkeyButton.Content = "Press key...";
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (PlayerOverlay.Visibility == Visibility.Visible && e.Key == Key.Escape)
        {
            ClosePlayerOverlay();
            e.Handled = true;
            return;
        }

        if (!_capturingHotkey) return;

        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        {
            return;
        }

        if (key == Key.Escape)
        {
            _capturingHotkey = false;
            UpdateHotkeyUi();
            return;
        }

        uint mods = HotkeyManager.FromModifierKeys(Keyboard.Modifiers);
        uint vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        _capturingHotkey = false;

        if (_hotkeyManager.Register(mods, vk))
        {
            _config.HotkeyModifiers = mods;
            _config.HotkeyVirtualKey = vk;
            ConfigStore.SaveConfig(_config);
            UpdateHotkeyUi();
            StatusText.Text = $"Hotkey set to {HotkeyButton.Content}";
        }
        else
        {
            UpdateHotkeyUi();
            StatusText.Text = "Could not register that hotkey (it may be reserved by Windows).";
        }
    }

    private void PresetLookback_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && int.TryParse(btn.Tag?.ToString(), out int seconds))
        {
            LookbackTextBox.Text = seconds.ToString();
            UpdateLookbackSeconds(seconds);
        }
    }

    private void LookbackTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (int.TryParse(LookbackTextBox.Text.Trim(), out int seconds))
        {
            seconds = Math.Clamp(seconds, 5, 600);
            LookbackTextBox.Text = seconds.ToString();
            UpdateLookbackSeconds(seconds);
        }
        else
        {
            LookbackTextBox.Text = _config.LookbackSeconds.ToString();
        }
    }

    private void UpdateLookbackSeconds(int seconds)
    {
        _config.LookbackSeconds = Math.Clamp(seconds, 5, 600);
        ConfigStore.SaveConfig(_config);
        UpdateBufferIndicator();
    }

    private async void Settings_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializingUi) return;

        if (FpsCombo.SelectedItem is ComboBoxItem fpsItem && int.TryParse(fpsItem.Tag?.ToString(), out int fps))
        {
            _config.Fps = fps;
        }
        if (ResolutionCombo.SelectedItem is ComboBoxItem resItem && int.TryParse(resItem.Tag?.ToString(), out int height))
        {
            _config.TargetHeight = height;
        }
        ConfigStore.SaveConfig(_config);

        if (_replayEngine.IsRunning)
        {
            await _replayEngine.StopAsync();
            await StartBufferSafeAsync();
        }
    }

    private async void AudioCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializingUi) return;
        _config.CaptureAudio = AudioCheckBox.IsChecked == true;
        ConfigStore.SaveConfig(_config);

        if (_replayEngine.IsRunning)
        {
            await _replayEngine.StopAsync();
            await StartBufferSafeAsync();
        }
    }

    private void ClipTitle_LostFocus(object sender, RoutedEventArgs e)
    {
        ConfigStore.SaveClips(_clips);
    }

    private void Thumbnail_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: LocalClip clip } && File.Exists(clip.FilePath))
        {
            OpenPlayerOverlay(clip);
        }
    }

    private void OpenPlayerOverlay(LocalClip clip)
    {
        _activePlayerClip = clip;
        PlayerTitleText.Text = clip.Title;
        PlayerSeekSlider.Value = 0;
        PlayerTimeText.Text = $"0:00 / {clip.DurationBadge}";
        TrimStartBox.Text = "0.0";
        TrimEndBox.Text = Math.Max(0.2, clip.DurationSeconds).ToString("F1", CultureInfo.InvariantCulture);
        TrimStatusText.Text = "";
        PlayerOverlay.Visibility = Visibility.Visible;

        PlayerMedia.Source = new Uri(clip.FilePath, UriKind.Absolute);
        PlayerMedia.Play();
        _playerPlaying = true;
        PlayerPlayPauseButton.Content = "Pause";
        _playerTimer.Start();
    }

    private void ClosePlayerOverlay()
    {
        _playerTimer.Stop();
        _playerPlaying = false;
        try
        {
            PlayerMedia.Stop();
            PlayerMedia.Close();
            PlayerMedia.Source = null;
        }
        catch { }
        _activePlayerClip = null;
        PlayerOverlay.Visibility = Visibility.Collapsed;
    }

    private void ClosePlayer_Click(object sender, RoutedEventArgs e) => ClosePlayerOverlay();

    private void PlayerOverlay_BackdropClick(object sender, MouseButtonEventArgs e) => ClosePlayerOverlay();

    private void PlayerCard_StopPropagation(object sender, MouseButtonEventArgs e) => e.Handled = true;

    private void PlayerMedia_MediaOpened(object sender, RoutedEventArgs e)
    {
        if (PlayerMedia.NaturalDuration.HasTimeSpan)
        {
            double total = PlayerMedia.NaturalDuration.TimeSpan.TotalSeconds;
            PlayerSeekSlider.Maximum = total;
            if (!double.TryParse(TrimEndBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double curEnd) || curEnd <= 0 || curEnd > total)
            {
                TrimEndBox.Text = total.ToString("F1", CultureInfo.InvariantCulture);
            }
        }
    }

    private void PlayerMedia_MediaEnded(object sender, RoutedEventArgs e)
    {
        PlayerMedia.Position = TimeSpan.Zero;
        PlayerMedia.Play();
    }

    private void PlayerPlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (_playerPlaying)
        {
            PlayerMedia.Pause();
            _playerPlaying = false;
            PlayerPlayPauseButton.Content = "Play";
        }
        else
        {
            PlayerMedia.Play();
            _playerPlaying = true;
            PlayerPlayPauseButton.Content = "Pause";
        }
    }

    private void PlayerSeekSlider_DragStart(object sender, MouseButtonEventArgs e) => _seeking = true;

    private void PlayerSeekSlider_DragEnd(object sender, MouseButtonEventArgs e)
    {
        _seeking = false;
        PlayerMedia.Position = TimeSpan.FromSeconds(PlayerSeekSlider.Value);
    }

    private void PlayerTimer_Tick(object? sender, EventArgs e)
    {
        if (_seeking || !PlayerMedia.NaturalDuration.HasTimeSpan) return;
        var pos = PlayerMedia.Position;
        var total = PlayerMedia.NaturalDuration.TimeSpan;
        PlayerSeekSlider.Value = pos.TotalSeconds;
        PlayerTimeText.Text = $"{(int)pos.TotalMinutes}:{pos.Seconds:D2} / {(int)total.TotalMinutes}:{total.Seconds:D2}";
    }

    private void PlayerOpenExternal_Click(object sender, RoutedEventArgs e)
    {
        if (_activePlayerClip != null && File.Exists(_activePlayerClip.FilePath))
        {
            Process.Start(new ProcessStartInfo(_activePlayerClip.FilePath) { UseShellExecute = true });
        }
    }

    private async void PlayerShare_Click(object sender, RoutedEventArgs e)
    {
        if (_activePlayerClip == null || sender is not System.Windows.Controls.Button btn) return;
        await ShareClipInternalAsync(_activePlayerClip, btn);
    }

    private void SetTrimStart_Click(object sender, RoutedEventArgs e)
    {
        double sec = PlayerMedia.Position.TotalSeconds;
        TrimStartBox.Text = sec.ToString("F1", CultureInfo.InvariantCulture);
    }

    private void SetTrimEnd_Click(object sender, RoutedEventArgs e)
    {
        double sec = PlayerMedia.Position.TotalSeconds;
        TrimEndBox.Text = sec.ToString("F1", CultureInfo.InvariantCulture);
    }

    private async void TrimApply_Click(object sender, RoutedEventArgs e)
    {
        if (_trimmingClip || _activePlayerClip == null) return;

        if (!double.TryParse(TrimStartBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double startSec) ||
            !double.TryParse(TrimEndBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double endSec))
        {
            TrimStatusText.Text = "Enter valid start/end seconds.";
            return;
        }

        double maxDur = PlayerMedia.NaturalDuration.HasTimeSpan
            ? PlayerMedia.NaturalDuration.TimeSpan.TotalSeconds
            : _activePlayerClip.DurationSeconds;

        startSec = Math.Max(0, startSec);
        if (maxDur > 0) endSec = Math.Min(maxDur, endSec);

        if (endSec - startSec < 0.2)
        {
            TrimStatusText.Text = "End must be at least 0.2s after Start.";
            return;
        }

        var clip = _activePlayerClip;
        _trimmingClip = true;
        TrimApplyButton.IsEnabled = false;
        TrimStatusText.Text = "Trimming...";

        try
        {
            _playerTimer.Stop();
            _playerPlaying = false;
            PlayerMedia.Stop();
            PlayerMedia.Close();
            PlayerMedia.Source = null;

            await _replayEngine.TrimClipAsync(clip, startSec, endSec);
            ConfigStore.SaveClips(_clips);
            RefreshClipListBindings();

            StatusText.Text = $"Trimmed '{clip.Title}' ({clip.DurationBadge}, {clip.SizeLabel})";
            OpenPlayerOverlay(clip);
            TrimStatusText.Text = "Trimmed!";
        }
        catch (Exception ex)
        {
            TrimStatusText.Text = ex.Message;
            if (File.Exists(clip.FilePath))
            {
                OpenPlayerOverlay(clip);
                TrimStatusText.Text = ex.Message;
            }
        }
        finally
        {
            _trimmingClip = false;
            TrimApplyButton.IsEnabled = true;
        }
    }

    private async void UploadClip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: LocalClip clip } btn) return;
        if (!await EnsureSignedInAsync()) return;

        btn.IsEnabled = false;
        StatusText.Text = $"Uploading '{clip.Title}' privately...";
        try
        {
            if (string.IsNullOrWhiteSpace(clip.RemoteClipId))
            {
                var remote = await _api.UploadClipAsync(_config.SiteBaseUrl, _config.AuthToken!, clip, makePublic: false);
                clip.RemoteClipId = remote.Id;
                clip.IsPublic = remote.IsPublic == 1;
                clip.ShareUrl = remote.ShareUrl;
                ConfigStore.SaveClips(_clips);
                RefreshClipListBindings();
            }
            StatusText.Text = $"Uploaded '{clip.Title}' privately.";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Upload error: {ex.Message}";
        }
        finally
        {
            btn.IsEnabled = true;
        }
    }

    private async void ShareClip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: LocalClip clip } btn) return;
        await ShareClipInternalAsync(clip, btn);
    }

    private async Task ShareClipInternalAsync(LocalClip clip, System.Windows.Controls.Button btn)
    {
        if (!await EnsureSignedInAsync()) return;

        btn.IsEnabled = false;
        try
        {
            if (string.IsNullOrWhiteSpace(clip.RemoteClipId))
            {
                StatusText.Text = $"Uploading & sharing '{clip.Title}'...";
                var remote = await _api.UploadClipAsync(_config.SiteBaseUrl, _config.AuthToken!, clip, makePublic: true);
                clip.RemoteClipId = remote.Id;
                clip.IsPublic = true;
                clip.ShareUrl = remote.ShareUrl ?? $"{_config.SiteBaseUrl.TrimEnd('/')}/c/{remote.Id}";
            }
            else if (!clip.IsPublic || string.IsNullOrWhiteSpace(clip.ShareUrl))
            {
                StatusText.Text = $"Generating share link for '{clip.Title}'...";
                var shared = await _api.ShareClipAsync(_config.SiteBaseUrl, _config.AuthToken!, clip.RemoteClipId);
                clip.IsPublic = true;
                clip.ShareUrl = shared.ShareUrl ?? $"{_config.SiteBaseUrl.TrimEnd('/')}/c/{clip.RemoteClipId}";
            }

            ConfigStore.SaveClips(_clips);
            RefreshClipListBindings();

            if (!string.IsNullOrWhiteSpace(clip.ShareUrl))
            {
                System.Windows.Clipboard.SetText(clip.ShareUrl);
                StatusText.Text = $"Copied Discord share link: {clip.ShareUrl}";
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Share error: {ex.Message}";
        }
        finally
        {
            btn.IsEnabled = true;
        }
    }

    private void DeleteClip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: LocalClip clip }) return;

        if (_activePlayerClip == clip)
        {
            ClosePlayerOverlay();
        }

        try
        {
            if (File.Exists(clip.FilePath))
            {
                File.Delete(clip.FilePath);
            }
            if (!string.IsNullOrWhiteSpace(clip.ThumbnailPath) && File.Exists(clip.ThumbnailPath))
            {
                File.Delete(clip.ThumbnailPath);
            }
        }
        catch { }

        _clips.Remove(clip);
        ConfigStore.SaveClips(_clips);
        UpdateClipEmptyState();
        StatusText.Text = $"Deleted local clip '{clip.Title}'.";
    }

    private async Task<bool> EnsureSignedInAsync()
    {
        if (!string.IsNullOrWhiteSpace(_config.AuthToken) && _currentUser != null)
        {
            return true;
        }

        await RefreshAccountAsync();
        if (_currentUser != null) return true;

        StatusText.Text = "Please sign in with Discord first before uploading or sharing.";
        return false;
    }

    private void RefreshClipListBindings()
    {
        ClipsItemsControl.ItemsSource = null;
        ClipsItemsControl.ItemsSource = _clips;
    }
}
