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
using SixSevenClipping.Models;
using SixSevenClipping.Services;
using Forms = System.Windows.Forms;

namespace SixSevenClipping;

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
    private readonly DispatcherTimer _playerTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };

    private Forms.NotifyIcon? _trayIcon;
    private EventWaitHandle? _restoreEvent;
    private RegisteredWaitHandle? _restoreWait;
    private CancellationTokenSource? _filmstripCts;
    private UserProfile? _currentUser;
    private LocalClip? _activePlayerClip;
    private UpdateManifest? _pendingUpdate;
    private bool _updatingApp;
    private bool _capturingHotkey;
    private bool _initializingUi = true;
    private bool _isExplicitExit;
    private bool _savingClip;
    private bool _trimmingClip;
    private bool _playerPlaying;
    private bool _isScrubbing;
    private bool _wasPlayingBeforeScrub;
    private double _lastPlayheadSec;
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
        TimelineTrimmerControl.DragStarted += () =>
        {
            if (PlayerMedia.Source == null) return;
            _isScrubbing = true;
            _wasPlayingBeforeScrub = _playerPlaying;
            if (_playerPlaying)
            {
                PlayerMedia.Pause();
                _playerPlaying = false;
            }
        };
        TimelineTrimmerControl.SeekRequested += sec =>
        {
            if (PlayerMedia.Source == null) return;
            PlayerMedia.Position = TimeSpan.FromSeconds(sec);
            UpdatePlayerTimeLabel(sec);
        };
        TimelineTrimmerControl.DragCompleted += sec =>
        {
            _isScrubbing = false;
            if (PlayerMedia.Source == null) return;
            double clamped = ClampPlaybackSeconds(sec);
            _lastPlayheadSec = clamped;
            PlayerMedia.Position = TimeSpan.FromSeconds(clamped);
            UpdatePlayerTimeLabel(clamped);
            if (_wasPlayingBeforeScrub)
            {
                PlayerMedia.Play();
                _playerPlaying = true;
                PlayerPlayPauseButton.Content = "Pause";
            }
            else
            {
                PlayerPlayPauseButton.Content = "Play";
            }
        };
        TimelineTrimmerControl.TrimRangeChanged += (startSec, endSec) =>
        {
            if (!_trimmingClip)
            {
                TrimStatusText.Text = $"{FormatTimePrecise(startSec)} – {FormatTimePrecise(endSec)} ({Math.Max(0, endSec - startSec):F1}s)";
            }
        };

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
        double available = Math.Max(260, ActualWidth - 144 - 56);
        int cols = Math.Max(1, (int)Math.Floor((available + 14) / 250.0));
        if (cols < 3 && available >= 660) cols = 3;
        double w = Math.Floor((available - (cols * 14)) / cols);
        CardWidth = Math.Max(200, w);
    }

    private void ClipsTabButton_Click(object sender, RoutedEventArgs e) => SelectTab(showClips: true);

    private void SettingsTabButton_Click(object sender, RoutedEventArgs e) => SelectTab(showClips: false);

    private void SelectTab(bool showClips)
    {
        ClipsView.Visibility = showClips ? Visibility.Visible : Visibility.Collapsed;
        SettingsView.Visibility = showClips ? Visibility.Collapsed : Visibility.Visible;

        var activeBg = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#1B1C28"));
        var activeBorder = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#5865F2"));
        var activeFg = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#FFFFFF"));
        var idleFg = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#9A9AA6"));
        var transparent = System.Windows.Media.Brushes.Transparent;

        ClipsTabButton.Background = showClips ? activeBg : transparent;
        ClipsTabButton.BorderBrush = showClips ? activeBorder : transparent;
        ClipsTabButton.Foreground = showClips ? activeFg : idleFg;
        ClipsTabIndicator.Background = showClips ? activeBorder : transparent;

        SettingsTabButton.Background = showClips ? transparent : activeBg;
        SettingsTabButton.BorderBrush = showClips ? transparent : activeBorder;
        SettingsTabButton.Foreground = showClips ? idleFg : activeFg;
        SettingsTabIndicator.Background = showClips ? transparent : activeBorder;
    }

    private void ApplyConfigToUi()
    {
        _initializingUi = true;
        LookbackTextBox.Text = _config.LookbackSeconds.ToString();
        ClipsFolderText.Text = _config.OutputDirectory;
        AppVersionText.Text = $"Version {UpdateChecker.CurrentVersionString}";
        UpdateHotkeyUi();
        AudioCheckBox.IsChecked = _config.CaptureAudio;

        double vol = Math.Clamp(_config.PlayerVolume, 0, 1);
        PlayerVolumeSlider.Value = vol;
        PlayerMedia.Volume = vol;
        PlayerMuteButton.Content = vol <= 0.001 ? "Mute" : "Vol";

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
        Icon trayIcon = SystemIcons.Application;
        try
        {
            var res = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"));
            if (res?.Stream != null)
            {
                using (res.Stream)
                {
                    trayIcon = new Icon(res.Stream);
                }
            }
            else if (!string.IsNullOrWhiteSpace(Environment.ProcessPath))
            {
                trayIcon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath) ?? SystemIcons.Application;
            }
        }
        catch { }

        _trayIcon = new Forms.NotifyIcon
        {
            Icon = trayIcon,
            Text = "67 Clipping",
            Visible = true,
        };

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open 67 Clipping", null, (_, _) => Dispatcher.Invoke(RestoreFromTray));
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
        await SyncRemoteClipsAsync();
        _ = BackfillThumbnailsAsync();
        _ = CheckForUpdatesAsync(silent: true);

        if (!_replayEngine.RefreshFfmpegPath())
        {
            StatusText.Text = "FFmpeg not found — run 'winget install Gyan.FFmpeg' or place ffmpeg.exe next to 67Clipping.exe.";
            UpdateBufferIndicator();
            return;
        }

        if (_config.AutoStartBuffer)
        {
            await StartBufferSafeAsync();
        }
    }

    private async void CheckUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        await CheckForUpdatesAsync(silent: false);
    }

    private async Task CheckForUpdatesAsync(bool silent)
    {
        CheckUpdateButton.IsEnabled = false;
        if (!silent) UpdateStatusText.Text = "Checking for updates...";

        try
        {
            var manifest = await UpdateChecker.CheckForUpdateAsync(_config.SiteBaseUrl);
            if (manifest != null)
            {
                _pendingUpdate = manifest;
                UpdateButton.Content = $"Update v{manifest.Version}";
                UpdateButton.Visibility = Visibility.Visible;
                UpdateStatusText.Text = $"Version {manifest.Version} available — click Update in the top bar.";
            }
            else if (!silent)
            {
                UpdateStatusText.Text = "You are on the latest version.";
            }
        }
        catch (Exception ex)
        {
            if (!silent) UpdateStatusText.Text = $"Update check failed: {ex.Message}";
        }
        finally
        {
            CheckUpdateButton.IsEnabled = true;
        }
    }

    private async void UpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingApp) return;
        if (_pendingUpdate == null)
        {
            await CheckForUpdatesAsync(silent: false);
            if (_pendingUpdate == null) return;
        }

        _updatingApp = true;
        UpdateButton.IsEnabled = false;
        try
        {
            await UpdateChecker.DownloadAndInstallAsync(
                _pendingUpdate,
                msg => Dispatcher.Invoke(() =>
                {
                    StatusText.Text = msg;
                    UpdateStatusText.Text = msg;
                }),
                () => Dispatcher.Invoke(ExitApplication)
            );
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Update error: {ex.Message}";
            UpdateStatusText.Text = $"Update error: {ex.Message}";
            _updatingApp = false;
            UpdateButton.IsEnabled = true;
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
            _trayIcon?.ShowBalloonTip(2000, "67 Clipping", "Still recording replay buffer in the background.", Forms.ToolTipIcon.Info);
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
            await SyncRemoteClipsAsync();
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

        for (int i = _clips.Count - 1; i >= 0; i--)
        {
            if (_clips[i].IsRemoteOnly)
            {
                _clips.RemoveAt(i);
            }
        }
        UpdateClipEmptyState();
        RefreshClipListBindings();
    }

    private async void SyncButton_Click(object sender, RoutedEventArgs e)
    {
        await SyncRemoteClipsAsync(manual: true);
    }

    private async Task SyncRemoteClipsAsync(bool manual = false)
    {
        if (string.IsNullOrWhiteSpace(_config.AuthToken) || _currentUser == null)
        {
            if (manual) StatusText.Text = "Sign in with Discord to sync website clips.";
            return;
        }

        SyncButton.IsEnabled = false;
        if (manual) StatusText.Text = "Syncing clips with antizin.xyz...";

        try
        {
            var remoteClips = await _api.GetClipsAsync(_config.SiteBaseUrl, _config.AuthToken);
            var remoteById = new System.Collections.Generic.Dictionary<string, RemoteClipDto>(StringComparer.Ordinal);
            foreach (var r in remoteClips)
            {
                if (!string.IsNullOrWhiteSpace(r.Id))
                {
                    remoteById[r.Id] = r;
                }
            }

            bool localChanged = false;

            for (int i = _clips.Count - 1; i >= 0; i--)
            {
                var c = _clips[i];
                if (string.IsNullOrWhiteSpace(c.RemoteClipId)) continue;

                if (remoteById.TryGetValue(c.RemoteClipId, out var matched))
                {
                    bool nextPub = matched.IsPublic == 1;
                    if (c.IsPublic != nextPub || !string.Equals(c.ShareUrl, matched.ShareUrl, StringComparison.Ordinal))
                    {
                        c.IsPublic = nextPub;
                        c.ShareUrl = matched.ShareUrl;
                        if (!c.IsRemoteOnly) localChanged = true;
                    }
                    remoteById.Remove(c.RemoteClipId);
                }
                else
                {
                    if (c.IsRemoteOnly)
                    {
                        _clips.RemoveAt(i);
                    }
                    else
                    {
                        c.RemoteClipId = null;
                        c.IsPublic = false;
                        c.ShareUrl = null;
                        localChanged = true;
                    }
                }
            }

            foreach (var r in remoteById.Values)
            {
                DateTime createdUtc = DateTime.TryParse(
                    r.CreatedAt,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                    out var dt)
                    ? dt
                    : DateTime.UtcNow;

                string cachedVideo = Path.Combine(ConfigStore.CacheDir, $"{r.Id}.mp4");
                string cloudThumb = Path.Combine(ConfigStore.ThumbsDir, $"cloud_{r.Id}.jpg");

                _clips.Add(new LocalClip
                {
                    LocalId = $"cloud_{r.Id}",
                    Title = string.IsNullOrWhiteSpace(r.Title) ? "Clip" : r.Title,
                    FilePath = File.Exists(cachedVideo) ? cachedVideo : "",
                    ThumbnailPath = File.Exists(cloudThumb) ? cloudThumb : null,
                    SizeBytes = r.SizeBytes,
                    DurationSeconds = r.DurationSeconds ?? 0,
                    Width = r.Width ?? 0,
                    Height = r.Height ?? 0,
                    CreatedAtUtc = createdUtc,
                    RemoteClipId = r.Id,
                    IsPublic = r.IsPublic == 1,
                    ShareUrl = r.ShareUrl,
                    IsRemoteOnly = true,
                });
            }

            var sorted = System.Linq.Enumerable.OrderByDescending(_clips, c => c.CreatedAtUtc).ToList();
            _clips.Clear();
            foreach (var item in sorted)
            {
                _clips.Add(item);
            }

            if (localChanged)
            {
                ConfigStore.SaveClips(_clips);
            }

            UpdateClipEmptyState();
            RefreshClipListBindings();
            if (manual) StatusText.Text = $"Synced {remoteClips.Count} cloud clip(s).";

            _ = FetchMissingCloudThumbnailsAsync();
        }
        catch (Exception ex)
        {
            if (manual) StatusText.Text = $"Sync error: {ex.Message}";
        }
        finally
        {
            SyncButton.IsEnabled = true;
        }
    }

    private async Task FetchMissingCloudThumbnailsAsync()
    {
        if (string.IsNullOrWhiteSpace(_config.AuthToken)) return;
        bool updated = false;

        foreach (var clip in System.Linq.Enumerable.ToList(_clips))
        {
            if (!clip.IsRemoteOnly || string.IsNullOrWhiteSpace(clip.RemoteClipId)) continue;
            if (!string.IsNullOrWhiteSpace(clip.ThumbnailPath) && File.Exists(clip.ThumbnailPath)) continue;

            string dest = Path.Combine(ConfigStore.ThumbsDir, $"cloud_{clip.RemoteClipId}.jpg");
            try
            {
                bool ok = await _api.DownloadThumbnailAsync(_config.SiteBaseUrl, _config.AuthToken, clip.RemoteClipId, dest);
                if (ok && File.Exists(dest))
                {
                    clip.ThumbnailPath = dest;
                    updated = true;
                }
            }
            catch { }
        }

        if (updated)
        {
            RefreshClipListBindings();
        }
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
        if (PlayerOverlay.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape)
            {
                ClosePlayerOverlay();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Space && Keyboard.FocusedElement is not System.Windows.Controls.TextBox)
            {
                TogglePlayerPlayPause();
                e.Handled = true;
                return;
            }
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

    private async void Thumbnail_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: LocalClip clip }) return;

        if (!string.IsNullOrWhiteSpace(clip.FilePath) && File.Exists(clip.FilePath))
        {
            OpenPlayerOverlay(clip);
            return;
        }

        if (clip.IsRemoteOnly && !string.IsNullOrWhiteSpace(clip.RemoteClipId) && !string.IsNullOrWhiteSpace(_config.AuthToken))
        {
            string cachePath = Path.Combine(ConfigStore.CacheDir, $"{clip.RemoteClipId}.mp4");
            try
            {
                StatusText.Text = $"Downloading '{clip.Title}' from cloud...";
                await _api.DownloadClipVideoAsync(_config.SiteBaseUrl, _config.AuthToken, clip.RemoteClipId, cachePath);
                clip.FilePath = cachePath;

                if (string.IsNullOrWhiteSpace(clip.ThumbnailPath) || !File.Exists(clip.ThumbnailPath))
                {
                    clip.ThumbnailPath = await _replayEngine.GenerateThumbnailAsync(cachePath, clip.LocalId);
                    RefreshClipListBindings();
                }

                StatusText.Text = $"Loaded '{clip.Title}'";
                OpenPlayerOverlay(clip);
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Download error: {ex.Message}";
            }
        }
    }

    private void OpenPlayerOverlay(LocalClip clip)
    {
        _activePlayerClip = clip;
        _lastPlayheadSec = 0;
        PlayerTitleText.Text = clip.Title;
        TimelineTrimmerControl.Configure(Math.Max(0.2, clip.DurationSeconds));
        PlayerTimeText.Text = $"0:00 / {clip.DurationBadge}";
        PlayerOverlay.Visibility = Visibility.Visible;

        PlayerMedia.Volume = PlayerVolumeSlider.Value;
        PlayerMedia.Source = new Uri(clip.FilePath, UriKind.Absolute);
        PlayerMedia.Play();
        _playerPlaying = true;
        PlayerPlayPauseButton.Content = "Pause";
        _playerTimer.Start();

        _filmstripCts?.Cancel();
        _filmstripCts = new CancellationTokenSource();
        _ = EnsureAccurateDurationAndFilmstripAsync(clip, _filmstripCts.Token);
    }

    private async Task EnsureAccurateDurationAndFilmstripAsync(LocalClip clip, CancellationToken ct)
    {
        double prevDur = clip.DurationSeconds;
        var (w, h, probedDur) = await _replayEngine.ProbeClipAsync(clip.FilePath);
        if (ct.IsCancellationRequested || _activePlayerClip != clip) return;

        bool durChanged = false;
        if (probedDur > 0.2)
        {
            if (Math.Abs(probedDur - prevDur) > 0.05)
            {
                clip.DurationSeconds = probedDur;
                durChanged = true;
            }
            if (w > 0) clip.Width = w;
            if (h > 0) clip.Height = h;
            TimelineTrimmerControl.SetDurationKeepHandlesIfValid(probedDur);
            UpdatePlayerTimeLabel(_lastPlayheadSec);

            if (durChanged)
            {
                if (!clip.IsRemoteOnly) ConfigStore.SaveClips(_clips);
                RefreshClipListBindings();
            }
        }

        double filmDur = Math.Max(0.5, clip.DurationSeconds);
        await LoadFilmstripAsync(clip, filmDur, forceRegenerate: prevDur <= 0.5 || durChanged, ct);
    }

    private async Task LoadFilmstripAsync(LocalClip clip, double durationSeconds, bool forceRegenerate, CancellationToken ct)
    {
        string? strip = await _replayEngine.GenerateFilmstripAsync(clip.FilePath, clip.LocalId, Math.Max(0.5, durationSeconds), forceRegenerate, ct);
        if (!ct.IsCancellationRequested && _activePlayerClip == clip && !string.IsNullOrWhiteSpace(strip))
        {
            TimelineTrimmerControl.SetFilmstrip(strip);
        }
    }

    private void ClosePlayerOverlay()
    {
        _filmstripCts?.Cancel();
        _playerTimer.Stop();
        _playerPlaying = false;
        _isScrubbing = false;
        _wasPlayingBeforeScrub = false;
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
        if (PlayerMedia.NaturalDuration.HasTimeSpan && TimelineTrimmerControl.DurationSeconds <= 0.5)
        {
            double total = PlayerMedia.NaturalDuration.TimeSpan.TotalSeconds;
            TimelineTrimmerControl.SetDurationKeepHandlesIfValid(total);
        }
    }

    private double ClampPlaybackSeconds(double sec)
    {
        double max = TimelineTrimmerControl.DurationSeconds;
        if (max <= 0.1) return Math.Max(0, sec);
        return Math.Clamp(sec, 0, Math.Max(0, max - 0.05));
    }

    private void PlayerMedia_MediaEnded(object sender, RoutedEventArgs e)
    {
        if (_isScrubbing) return;
        _lastPlayheadSec = TimelineTrimmerControl.TrimStartSeconds;
        PlayerMedia.Position = TimeSpan.FromSeconds(_lastPlayheadSec);
        PlayerMedia.Play();
        _playerPlaying = true;
        PlayerPlayPauseButton.Content = "Pause";
    }

    private double _lastNonZeroVolume = 0.8;

    private void PlayerVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (PlayerMedia == null || PlayerMuteButton == null) return;
        double vol = Math.Clamp(e.NewValue, 0, 1);
        PlayerMedia.Volume = vol;
        if (vol > 0.001) _lastNonZeroVolume = vol;
        PlayerMuteButton.Content = vol <= 0.001 ? "Mute" : "Vol";

        if (!_initializingUi && _config != null)
        {
            _config.PlayerVolume = vol;
            ConfigStore.SaveConfig(_config);
        }
    }

    private void PlayerMute_Click(object sender, RoutedEventArgs e)
    {
        if (PlayerVolumeSlider.Value > 0.001)
        {
            _lastNonZeroVolume = PlayerVolumeSlider.Value;
            PlayerVolumeSlider.Value = 0;
        }
        else
        {
            PlayerVolumeSlider.Value = _lastNonZeroVolume > 0.05 ? _lastNonZeroVolume : 0.8;
        }
    }

    private void PlayerVideo_Click(object sender, MouseButtonEventArgs e)
    {
        TogglePlayerPlayPause();
        e.Handled = true;
    }

    private void PlayerPlayPause_Click(object sender, RoutedEventArgs e)
    {
        TogglePlayerPlayPause();
    }

    private void TogglePlayerPlayPause()
    {
        if (PlayerMedia.Source == null) return;
        if (_playerPlaying)
        {
            PlayerMedia.Pause();
            _playerPlaying = false;
            PlayerPlayPauseButton.Content = "Play";
        }
        else
        {
            double pos = PlayerMedia.Position.TotalSeconds;
            if (pos < TimelineTrimmerControl.TrimStartSeconds ||
                pos >= TimelineTrimmerControl.TrimEndSeconds - 0.05)
            {
                PlayerMedia.Position = TimeSpan.FromSeconds(TimelineTrimmerControl.TrimStartSeconds);
            }
            PlayerMedia.Play();
            _playerPlaying = true;
            PlayerPlayPauseButton.Content = "Pause";
        }
    }

    private void PlayerTimer_Tick(object? sender, EventArgs e)
    {
        if (_isScrubbing || PlayerMedia.Source == null) return;
        double posSec = PlayerMedia.Position.TotalSeconds;

        // WPF MediaElement can clamp Position to a truncated NaturalDuration right before MediaEnded.
        if (_playerPlaying && PlayerMedia.NaturalDuration.HasTimeSpan)
        {
            double natDur = PlayerMedia.NaturalDuration.TimeSpan.TotalSeconds;
            if (Math.Abs(posSec - natDur) < 0.01 && _lastPlayheadSec > natDur + 0.02)
            {
                posSec = Math.Min(TimelineTrimmerControl.DurationSeconds, _lastPlayheadSec + 0.05);
            }
        }

        bool hasEndTrim = TimelineTrimmerControl.TrimEndSeconds < TimelineTrimmerControl.DurationSeconds - 0.05;
        if (_playerPlaying && hasEndTrim && posSec >= TimelineTrimmerControl.TrimEndSeconds && TimelineTrimmerControl.TrimEndSeconds > TimelineTrimmerControl.TrimStartSeconds)
        {
            posSec = TimelineTrimmerControl.TrimStartSeconds;
            PlayerMedia.Position = TimeSpan.FromSeconds(posSec);
        }

        _lastPlayheadSec = posSec;
        TimelineTrimmerControl.SetPlayhead(posSec);
        UpdatePlayerTimeLabel(posSec);
    }

    private void UpdatePlayerTimeLabel(double posSec)
    {
        double totalSec = TimelineTrimmerControl.DurationSeconds;
        int p = Math.Max(0, (int)Math.Floor(posSec));
        int t = Math.Max(0, (int)Math.Floor(totalSec));
        PlayerTimeText.Text = $"{p / 60}:{p % 60:D2} / {t / 60}:{t % 60:D2}";
    }

    private static string FormatTimePrecise(double sec)
    {
        int mins = (int)(sec / 60);
        double rem = sec - (mins * 60);
        return $"{mins}:{rem:00.0}";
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

    private void TrimReset_Click(object sender, RoutedEventArgs e)
    {
        TimelineTrimmerControl.ResetTrim();
        _lastPlayheadSec = 0;
        PlayerMedia.Position = TimeSpan.Zero;
        TimelineTrimmerControl.SetPlayhead(0);
    }

    private async void TrimApply_Click(object sender, RoutedEventArgs e)
    {
        if (_trimmingClip || _activePlayerClip == null) return;

        double startSec = TimelineTrimmerControl.TrimStartSeconds;
        double endSec = TimelineTrimmerControl.TrimEndSeconds;

        if (endSec - startSec < 0.2)
        {
            TrimStatusText.Text = "Selection must be at least 0.2s.";
            return;
        }

        var clip = _activePlayerClip;
        _trimmingClip = true;
        TrimApplyButton.IsEnabled = false;
        TrimStatusText.Text = "Trimming...";

        try
        {
            _filmstripCts?.Cancel();
            _playerTimer.Stop();
            _playerPlaying = false;
            PlayerMedia.Stop();
            PlayerMedia.Close();
            PlayerMedia.Source = null;

            await _replayEngine.TrimClipAsync(clip, startSec, endSec);
            clip.IsRemoteOnly = false;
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
                StatusText.Text = $"Copied share link: {clip.ShareUrl}";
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

    private async void DeleteClip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: LocalClip clip } btn) return;

        bool hasRemote = !string.IsNullOrWhiteSpace(clip.RemoteClipId);
        if (hasRemote)
        {
            if (string.IsNullOrWhiteSpace(_config.AuthToken) || _currentUser == null)
            {
                StatusText.Text = "Sign in with Discord to delete uploaded clips from the website.";
                return;
            }

            string promptMsg = clip.IsRemoteOnly
                ? $"Delete '{clip.Title}' from your website account?"
                : $"Delete '{clip.Title}' from both your PC and antizin.xyz?";
            var confirm = System.Windows.MessageBox.Show(
                promptMsg,
                "Delete Clip",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes) return;

            btn.IsEnabled = false;
            try
            {
                await _api.DeleteRemoteClipAsync(_config.SiteBaseUrl, _config.AuthToken, clip.RemoteClipId!);
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Cloud delete error: {ex.Message}";
                btn.IsEnabled = true;
                return;
            }
        }

        if (_activePlayerClip == clip)
        {
            ClosePlayerOverlay();
        }

        try
        {
            if (!string.IsNullOrWhiteSpace(clip.FilePath) && File.Exists(clip.FilePath))
            {
                File.Delete(clip.FilePath);
            }
            if (!string.IsNullOrWhiteSpace(clip.ThumbnailPath) && File.Exists(clip.ThumbnailPath))
            {
                File.Delete(clip.ThumbnailPath);
            }
            string stripPath = Path.Combine(ConfigStore.AppDataDir, "thumbs", $"{clip.LocalId}_strip.jpg");
            if (File.Exists(stripPath))
            {
                File.Delete(stripPath);
            }
        }
        catch { }

        _clips.Remove(clip);
        ConfigStore.SaveClips(_clips);
        UpdateClipEmptyState();
        StatusText.Text = hasRemote
            ? $"Deleted '{clip.Title}' from PC and website."
            : $"Deleted local clip '{clip.Title}'.";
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
