using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AntizinClips.Models;
using AntizinClips.Services;
using Forms = System.Windows.Forms;

namespace AntizinClips;

public partial class MainWindow : Window
{
    private readonly AppConfig _config;
    private readonly ObservableCollection<LocalClip> _clips = new();
    private readonly ReplayEngine _replayEngine = new();
    private readonly ApiClient _api = new();
    private readonly HotkeyManager _hotkeyManager = new();

    private Forms.NotifyIcon? _trayIcon;
    private UserProfile? _currentUser;
    private bool _capturingHotkey;
    private bool _initializingUi = true;
    private bool _isExplicitExit;
    private bool _savingClip;

    public MainWindow()
    {
        InitializeComponent();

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

        ApplyConfigToUi();
        UpdateClipEmptyState();
        SetupTrayIcon();

        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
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
        _hotkeyManager.Dispose();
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

    private void PlayClip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: LocalClip clip } && File.Exists(clip.FilePath))
        {
            Process.Start(new ProcessStartInfo(clip.FilePath) { UseShellExecute = true });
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

        try
        {
            if (File.Exists(clip.FilePath))
            {
                File.Delete(clip.FilePath);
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
