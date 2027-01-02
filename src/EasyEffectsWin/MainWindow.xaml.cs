using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace EasyEffectsWin;

public partial class MainWindow : Window
{
    private const double MeterFloorDb = -80.0;
    private const double GrScaleDb = 24.0;

    private static readonly string VolumeIconData =
        "M3 9v6h4l5 5V4L7 9H3zm13.5 3c0-1.77-1.02-3.29-2.5-4.03v8.05c1.48-.73 2.5-2.25 2.5-4.02zM14 3.23v2.06c2.89.86 5 3.54 5 6.71s-2.11 5.85-5 6.71v2.06c4.01-.91 7-4.49 7-8.77s-2.99-7.86-7-8.77z";

    private static readonly string MuteIconData =
        "M16.5 12c0-1.77-1.02-3.29-2.5-4.03v2.21l2.45 2.45c.03-.2.05-.41.05-.63zm2.5 0c0 .94-.2 1.82-.54 2.64l1.51 1.51C20.63 14.91 21 13.5 21 12c0-4.28-2.99-7.86-7-8.77v2.06c2.89.86 5 3.54 5 6.71zM4.27 3L3 4.27 7.73 9H3v6h4l5 5v-6.73l4.25 4.25c-.67.52-1.42.93-2.25 1.18v2.06c1.38-.31 2.63-.95 3.69-1.81L19.73 21 21 19.73l-9-9L4.27 3zM12 4L9.91 6.09 12 8.18V4z";

    private readonly AppConfig _config;
    private readonly string _configPath;
    private readonly AudioEngine _engine;
    private readonly DispatcherTimer _statsTimer;
    private readonly DispatcherTimer _saveTimer;
    private readonly DispatcherTimer _mixerTimer;
    private readonly Dictionary<string, AppRowUi> _appRows = new(StringComparer.Ordinal);
    private readonly List<AppRowUi> _appRowOrder = [];

    private List<DeviceItem> _captureDevices = [];
    private List<DeviceItem> _renderDevices = [];
    private List<DeviceItem> _monitorDevices = [];
    private string _virtualOutputId = "";
    private readonly HashSet<string> _routedApps = new(StringComparer.OrdinalIgnoreCase);
    private bool _loading = true;
    private bool _mixerVisible;
    private bool _engineBusy;
    private bool _mixerRefreshRunning;
    private bool _mixerRefreshQueued;
    private double _inMeter;
    private double _outMeter;
    private double _grMeter;

    // Reading MMDevice.FriendlyName hits the device property store (~35 ms per endpoint on this machine).
    // Cache names by endpoint id so the 2 s App Mixer scan only pays that cost once per endpoint.
    private static readonly Dictionary<string, string> DeviceNameCache = new(StringComparer.OrdinalIgnoreCase);

    public MainWindow(AppConfig config, string configPath)
    {
        _config = config;
        _configPath = configPath;

        InitializeComponent();

        _engine = new AudioEngine(_config, _ => { });

        // 10 Hz is smooth for meters and halves UI/COM work compared to 20 Hz; 1 Hz while minimised.
        _statsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _statsTimer.Tick += OnStatsTick;

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _saveTimer.Tick += OnSaveTick;

        // Session scans are expensive COM work: run them every 2 s while the App Mixer tab is visible, and while
        // it is hidden only rescan when a routed app's process ids actually died / a routed app is not tracked yet.
        _mixerTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _mixerTimer.Tick += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
            {
                return;
            }

            if (_mixerVisible)
            {
                RefreshMixerAsync();
            }
            else if (_routedApps.Count > 0 && RoutedAppsNeedRescan())
            {
                RefreshMixerAsync();
            }
        };

        _config.Preset = Presets.Normalize(_config.Preset);
        _config.RoutedApps ??= [];
        _routedApps.Clear();
        foreach (var app in _config.RoutedApps.Where(a => !string.IsNullOrWhiteSpace(a)))
        {
            _routedApps.Add(app);
        }

        LoadDevices();
        LoadConfigToUi();
        _loading = false;

        ApplyTabStyles(mixerSelected: false);
        ApplyPresetStyles();
        UpdateValueLabels();
        UpdateHints();
        UpdateMonitorControls();
        UpdateRunningUi(false);
        ResetMeterVisuals();
        StatsText.Text = "Stopped. Pick your microphone and press â€œStart microphoneâ€.";

        _statsTimer.Start();
        _mixerTimer.Start();

        // Lightweight when minimized: poll meters 10x less often and pause session scans / peak queries.
        StateChanged += (_, _) =>
        {
            if (_statsTimer != null)
            {
                _statsTimer.Interval = WindowState == WindowState.Minimized
                    ? TimeSpan.FromSeconds(1)
                    : TimeSpan.FromMilliseconds(100);
            }

            if (WindowState != WindowState.Minimized && (_mixerVisible || _routedApps.Count > 0 || _appRowOrder.Count > 0))
            {
                // Catch up on app state as soon as the window is visible again.
                RefreshMixerAsync();
            }
        };

        Loaded += (_, _) =>
        {
            if (_config.AutoStart && !_engine.IsRunning)
            {
                StartEngine();
            }

            if (_routedApps.Count > 0)
            {
                // Resolve the process ids of previously routed apps and resume their taps.
                RefreshMixerAsync();
            }
        };
    }

    /// <summary>Used only by the --screenshot development mode to render a "running" state.</summary>
    public void StartForScreenshot() => StartEngine();

    /// <summary>Used only by the --screenshot development mode to render the App Mixer tab.</summary>
    public void ShowMixerForScreenshot()
    {
        if (_loading)
        {
            return;
        }

        ShowTab(mixer: true);
    }

    // ================================================================================================
    // Models / helpers
    // ================================================================================================

    private sealed class DeviceItem
    {
        /// <summary>Full Windows endpoint friendly name (used for matching and persisted in the config).</summary>
        public string Name { get; init; } = "";

        /// <summary>WASAPI endpoint id (e.g. {0.0.0.00000000}.{guid}), used for per-app routing.</summary>
        public string Id { get; init; } = "";

        /// <summary>Compact label shown in the dropdown (long parenthetical descriptions are trimmed).</summary>
        public string DisplayName { get; init; } = "";

        public string FormatText { get; init; } = "";
        public bool Is48k { get; init; } = true;
        public override string ToString() => DisplayName;
    }

    private static string F(double value, string format) => value.ToString(format, CultureInfo.InvariantCulture);

    private static string Signed(double value, string format)
        => (value > 0 ? "+" : "") + value.ToString(format, CultureInfo.InvariantCulture);

    private static string FormatLevel(double db)
        => db <= -99.0 ? "âˆ’âˆž dBFS" : $"{F(db, "0.0")} dBFS";

    private static double MeterFraction(double db)
        => Math.Clamp((db - MeterFloorDb) / (0.0 - MeterFloorDb), 0.0, 1.0);

    private static string ShortName(string friendlyName)
    {
        var idx = friendlyName.IndexOf(" (", StringComparison.Ordinal);
        return idx > 0 ? friendlyName[..idx] : friendlyName;
    }

    // ================================================================================================
    // Tabs & App Mixer
    // ================================================================================================

    private sealed class AppRowUi
    {
        public Border Root = null!;
        public Slider Volume = null!;
        public TextBlock Percent = null!;
        public Button MuteButton = null!;
        public Path MuteIcon = null!;
        public Grid MeterTrack = null!;
        public Border MeterFill = null!;
        public ScaleTransform MeterScale = null!;
        public Button RouteButton = null!;
        public TextBlock Subtitle = null!;
        public List<AudioSessionControl> Sessions = [];
        public HashSet<int> Pids = [];
        public HashSet<string> Devices = new(StringComparer.OrdinalIgnoreCase);
        public string Key = "";
        public string AppName = "";
        public bool Routed;
        public bool Updating;
        public double MeterLevel;
    }

    /// <summary>One application (all of its sessions across every playback device are merged into a single row).</summary>
    private sealed class AppAudioGroup
    {
        public string Key { get; init; } = "";
        public string AppName { get; init; } = "";
        public bool Routed { get; set; }
        public List<AudioSessionControl> Sessions { get; init; } = [];
        public HashSet<int> Pids { get; init; } = [];
        public HashSet<string> Devices { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly HashSet<string> IgnoredAppNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "audiodg", "EasyAudio", "EasyEffectsWin", "System", "Registry", "MemCompression", "Secure System", "Idle",
    };

    private void OnTabClick(object sender, RoutedEventArgs e)
    {
        var tag = (sender as FrameworkElement)?.Tag as string;
        ShowTab(mixer: string.Equals(tag, "mixer", StringComparison.Ordinal));
    }

    private void ShowTab(bool mixer)
    {
        StudioPanel.Visibility = mixer ? Visibility.Collapsed : Visibility.Visible;
        MixerPanel.Visibility = mixer ? Visibility.Visible : Visibility.Collapsed;
        _mixerVisible = mixer;
        ApplyTabStyles(mixer);

        // Never scan synchronously here: switching tabs must be instant. The App Mixer fills in asynchronously.
        if (mixer)
        {
            RefreshMixerAsync();
        }
    }

    private void ApplyTabStyles(bool mixerSelected)
    {
        var selectedBg = (Brush)FindResource("AccentSoftBrush");
        var selectedFg = (Brush)FindResource("TextPrimaryBrush");
        var normalFg = (Brush)FindResource("TextSecondaryBrush");

        StudioTab.Background = mixerSelected ? Brushes.Transparent : selectedBg;
        StudioTab.Foreground = mixerSelected ? normalFg : selectedFg;
        MixerTab.Background = mixerSelected ? selectedBg : Brushes.Transparent;
        MixerTab.Foreground = mixerSelected ? selectedFg : normalFg;
    }

    // ================================================================================================
    // Presets
    // ================================================================================================

    private void ApplyPresetStyles()
    {
        var selectedBg = (Brush)FindResource("AccentSoftBrush");
        var selectedFg = (Brush)FindResource("TextPrimaryBrush");
        var normalFg = (Brush)FindResource("TextSecondaryBrush");
        var easy = _config.Preset == Presets.EasyId;

        PresetEasyButton.Background = easy ? selectedBg : Brushes.Transparent;
        PresetEasyButton.Foreground = easy ? selectedFg : normalFg;
        PresetNaturalButton.Background = easy ? Brushes.Transparent : selectedBg;
        PresetNaturalButton.Foreground = easy ? normalFg : selectedFg;
    }

    private void OnPresetClick(object sender, RoutedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        var id = (sender as FrameworkElement)?.Tag as string;
        Presets.Apply(id, _config);

        // Refresh the effect cards from the newly applied preset without triggering per-control change handlers.
        _loading = true;
        LoadConfigToUi();
        _loading = false;

        UpdateValueLabels();
        ApplyPresetStyles();

        if (_engine.IsRunning)
        {
            try
            {
                _engine.ApplyConfig(_config);
            }
            catch (Exception ex)
            {
                ShowErrorBanner("Could not apply preset", ex.Message);
            }
        }

        ScheduleSave();
    }

    private void OnRefreshMixerClick(object sender, RoutedEventArgs e) => RefreshMixerAsync();

    private void OnOpenWindowsMixerClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:apps-volume") { UseShellExecute = true });
        }
        catch
        {
            try
            {
                Process.Start(new ProcessStartInfo("mmsys.cpl") { UseShellExecute = true });
            }
            catch
            {
                // Nothing else to try; the Windows mixer couldn't be opened.
            }
        }
    }

    /// <summary>
    /// Non-blocking App Mixer refresh: switching tabs is instant and the session scan runs incrementally on the UI
    /// thread, yielding between endpoints so painting and clicks stay responsive. Concurrent requests are coalesced.
    /// </summary>
    private void RefreshMixerAsync()
    {
        if (_mixerRefreshRunning)
        {
            _mixerRefreshQueued = true;
            return;
        }

        _mixerRefreshRunning = true;
        try
        {
            do
            {
                _mixerRefreshQueued = false;
                ScanAndApplyMixer();
            } while (_mixerRefreshQueued);
        }
        finally
        {
            _mixerRefreshRunning = false;
        }
    }

    /// <summary>
    /// Resolves the endpoint's id and friendly name. FriendlyName goes through the device property store and
    /// costs ~35 ms per endpoint, so names are cached by id for the lifetime of the process.
    /// </summary>
    private static string GetDeviceFriendlyName(MMDevice device, out string deviceId)
    {
        deviceId = "";
        try
        {
            deviceId = device.ID;
        }
        catch
        {
            // Some endpoints transiently fail to report an id; the name is read without caching then.
        }

        if (deviceId.Length > 0 && DeviceNameCache.TryGetValue(deviceId, out var cached))
        {
            return cached;
        }

        var name = device.FriendlyName;
        if (deviceId.Length > 0)
        {
            DeviceNameCache[deviceId] = name;
        }

        return name;
    }

    /// <summary>
    /// Scans every active render endpoint for audio sessions and updates the App Mixer rows. Runs synchronously
    /// on the UI thread and takes ~10 ms once endpoint names are cached (the old 2 s scans spent ~350 ms re-reading
    /// each endpoint's FriendlyName property store and yielding between endpoints).
    /// </summary>
    private void ScanAndApplyMixer()
    {
        var ownPid = Environment.ProcessId;

        if (_appRowOrder.Count == 0)
        {
            MixerEmptyText.Text = "Scanning applications…";
            MixerEmptyText.Visibility = Visibility.Visible;
        }

        var groups = new Dictionary<string, AppAudioGroup>(StringComparer.OrdinalIgnoreCase);
        var order = new List<AppAudioGroup>();

        var devices = new List<MMDevice>();
        MMDeviceEnumerator? enumerator = null;

        try
        {
            enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                devices.Add(device);
            }
        }
        catch
        {
            // Keep whatever rows we already have if enumeration fails transiently.
        }

        try
        {
            foreach (var device in devices)
            {
                string deviceId;
                string deviceName;
                try
                {
                    deviceName = GetDeviceFriendlyName(device, out deviceId);
                }
                catch
                {
                    continue;
                }

                SessionCollection sessions;
                try
                {
                    var manager = device.AudioSessionManager;
                    manager.RefreshSessions();
                    sessions = manager.Sessions;
                }
                catch
                {
                    continue;
                }

                var shortDevice = ShortName(deviceName);

                for (var i = 0; i < sessions.Count; i++)
                {
                    AudioSessionControl session;
                    int pid;
                    string key;
                    string appName;

                    try
                    {
                        session = sessions[i];
                        pid = (int)session.GetProcessID;
                        if (pid == 0 || pid == ownPid)
                        {
                            continue;
                        }

                        key = session.GetSessionInstanceIdentifier;
                        if (string.IsNullOrEmpty(key))
                        {
                            key = deviceId + "|" + pid;
                        }

                        appName = AudioSessionScanner.ResolveAppName(pid);
                    }
                    catch
                    {
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(appName) || IgnoredAppNames.Contains(appName))
                    {
                        continue;
                    }

                    // One row per application: sessions on different playback devices are merged so switching
                    // a route never creates duplicate rows.
                    var groupKey = appName;
                    if (!groups.TryGetValue(groupKey, out var group))
                    {
                        group = new AppAudioGroup
                        {
                            Key = groupKey,
                            AppName = appName,
                            Sessions = [],
                            Pids = [],
                        };
                        groups[groupKey] = group;
                        order.Add(group);
                    }

                    group.Sessions.Add(session);
                    group.Pids.Add(pid);

                    if (!string.IsNullOrEmpty(shortDevice))
                    {
                        group.Devices.Add(shortDevice);
                    }
                }
            }
        }
        finally
        {
            foreach (var device in devices)
            {
                try { device.Dispose(); } catch { }
            }

            try { enumerator?.Dispose(); } catch { }
        }

        ApplyMixerGroups(order);
    }
    private void ApplyMixerGroups(List<AppAudioGroup> groups)
    {
        groups.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.AppName, b.AppName));

        var alive = new HashSet<string>(groups.Select(g => g.Key), StringComparer.OrdinalIgnoreCase);

        // Remove rows whose sessions disappeared.
        foreach (var row in _appRowOrder.Where(r => !alive.Contains(r.Key)).ToList())
        {
            AppListPanel.Children.Remove(row.Root);
            _appRows.Remove(row.Key);
            _appRowOrder.Remove(row);
        }

        // Add new rows and refresh the session references / route state of existing ones.
        foreach (var group in groups)
        {
            group.Routed = _routedApps.Contains(group.Key);

            if (_appRows.TryGetValue(group.Key, out var existing))
            {
                existing.Sessions = group.Sessions;
                existing.Pids = group.Pids;
                existing.Devices = group.Devices;
                UpdateRowRouteVisual(existing, group);
                continue;
            }

            var row = CreateAppRow(group);
            _appRows[group.Key] = row;
            _appRowOrder.Add(row);
            AppListPanel.Children.Add(row.Root);
        }

        // Keep the process-loopback taps in sync with the currently visible processes of routed apps.
        ApplyRoutedAppsToEngine();

        if (_appRowOrder.Count == 0)
        {
            MixerEmptyText.Text = "No apps are playing audio right now. Start something like Discord, Steam or a game and it will appear here automatically.";
            MixerEmptyText.Visibility = Visibility.Visible;
        }
        else
        {
            MixerEmptyText.Visibility = Visibility.Collapsed;
        }
    }

    private AppRowUi CreateAppRow(AppAudioGroup group)
    {
        var info = group;
        var row = new AppRowUi
        {
            Key = group.Key,
            AppName = group.AppName,
            Sessions = group.Sessions,
            Pids = group.Pids,
            Devices = group.Devices,
        };

        var (badgeBg, badgeFg) = BadgeColorsFor(info.AppName);
        var badge = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(9),
            Background = badgeBg,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = Initials(info.AppName),
                Foreground = badgeFg,
                FontWeight = FontWeights.SemiBold,
                FontSize = 11.5,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };

        var nameText = new TextBlock
        {
            Text = info.AppName,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("TextPrimaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        row.Subtitle = new TextBlock
        {
            FontSize = 11,
            Foreground = (Brush)FindResource("TextMutedBrush"),
            Margin = new Thickness(0, 2, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var infoStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 10, 0) };
        infoStack.Children.Add(nameText);
        infoStack.Children.Add(row.Subtitle);

        // One-click routing: send this app's audio into the virtual mic cable so everyone hears it.
        row.RouteButton = new Button
        {
            Style = (Style)FindResource("OutlineButton"),
            Height = 32,
            MinWidth = 156,
            Padding = new Thickness(12, 0, 12, 0),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 14, 0),
            Content = "Route through mic",
            ToolTip = "Sends this app's audio into Stream mix so everyone hears it through nigga mic. Click again to send it back to your normal output.",
        };
        row.RouteButton.Click += (_, _) => OnRouteThroughMicClick(row);

        row.MeterTrack = new Grid
        {
            Width = 96,
            Height = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 12, 0),
        };
        row.MeterTrack.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(3),
            Background = (Brush)FindResource("TrackBrush"),
        });
        // Full-width bar scaled with a RenderTransform (GPU/render-thread only): meter ticks never trigger layout.
        row.MeterScale = new ScaleTransform(0, 1);
        row.MeterFill = new Border
        {
            CornerRadius = new CornerRadius(3),
            Background = (Brush)FindResource("MeterGradient"),
            HorizontalAlignment = HorizontalAlignment.Left,
            Width = 96,
            RenderTransformOrigin = new Point(0, 0.5),
            RenderTransform = row.MeterScale,
        };
        row.MeterTrack.Children.Add(row.MeterFill);

        row.MuteButton = new Button
        {
            Style = (Style)FindResource("GhostButton"),
            Width = 34,
            Height = 30,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Mute",
        };
        row.MuteIcon = new Path
        {
            Data = Geometry.Parse(VolumeIconData),
            Fill = (Brush)FindResource("TextSecondaryBrush"),
            Width = 15,
            Height = 15,
            Stretch = Stretch.Uniform,
        };
        row.MuteButton.Content = row.MuteIcon;

        row.Volume = new Slider
        {
            Style = (Style)FindResource("ModernSlider"),
            Minimum = 0,
            Maximum = 100,
            Width = 112,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 8, 0),
        };

        row.Percent = new TextBlock
        {
            Style = (Style)FindResource("ValueTextStyle"),
            Width = 42,
            Text = "100 %",
        };

        // Initial state comes from the first live session in the group; if the app closed meanwhile, defaults remain.
        try
        {
            var first = row.Sessions.FirstOrDefault();
            if (first != null)
            {
                var volume = Math.Clamp(first.SimpleAudioVolume.Volume * 100.0, 0.0, 100.0);
                var muted = first.SimpleAudioVolume.Mute;

                row.Updating = true;
                row.Volume.Value = volume;
                row.Updating = false;

                row.Percent.Text = $"{volume:0} %";
                row.MuteIcon.Data = Geometry.Parse(muted ? MuteIconData : VolumeIconData);
                row.MuteButton.ToolTip = muted ? "Unmute" : "Mute";
            }
        }
        catch
        {
            row.Updating = false;
        }

        row.Volume.ValueChanged += (_, e) =>
        {
            if (row.Updating)
            {
                return;
            }

            row.Percent.Text = $"{e.NewValue:0} %";
            SetGroupVolume(row, (float)(e.NewValue / 100.0));
        };

        row.MuteButton.Click += (_, _) =>
        {
            var first = row.Sessions.FirstOrDefault();
            if (first == null)
            {
                RefreshMixerAsync();
                return;
            }

            try
            {
                var newMute = !first.SimpleAudioVolume.Mute;
                foreach (var session in row.Sessions)
                {
                    try
                    {
                        session.SimpleAudioVolume.Mute = newMute;
                    }
                    catch
                    {
                        // One session of the group may have ended; the rest are still updated.
                    }
                }

                row.MuteIcon.Data = Geometry.Parse(newMute ? MuteIconData : VolumeIconData);
                row.MuteButton.ToolTip = newMute ? "Unmute" : "Mute";
            }
            catch
            {
                RefreshMixerAsync();
            }
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        grid.Children.Add(badge);
        Grid.SetColumn(infoStack, 1);
        grid.Children.Add(infoStack);
        Grid.SetColumn(row.RouteButton, 2);
        grid.Children.Add(row.RouteButton);
        Grid.SetColumn(row.MeterTrack, 3);
        grid.Children.Add(row.MeterTrack);
        Grid.SetColumn(row.MuteButton, 4);
        grid.Children.Add(row.MuteButton);
        Grid.SetColumn(row.Volume, 5);
        grid.Children.Add(row.Volume);
        Grid.SetColumn(row.Percent, 6);
        grid.Children.Add(row.Percent);

        row.Root = new Border
        {
            Style = (Style)FindResource("InsetCardStyle"),
            Padding = new Thickness(10, 6, 12, 6),
            Margin = new Thickness(0, 3, 0, 3),
            Child = grid,
        };

        UpdateRowRouteVisual(row, group);
        return row;
    }

    private void UpdateRowRouteVisual(AppRowUi row, AppAudioGroup group)
    {
        row.Routed = group.Routed;

        if (group.Routed)
        {
            SetRouteButtonRoutedStyle(row);
            row.Subtitle.Text = "Routed through mic â€” mixed into Stream mix (nigga mic)";
            row.Subtitle.Foreground = (Brush)FindResource("SuccessBrush");
        }
        else
        {
            SetRouteButtonNormalStyle(row);
            var devices = group.Devices.Count > 0 ? string.Join(", ", group.Devices.Take(2)) : "default output";
            row.Subtitle.Text = $"Playing to {devices}";
            row.Subtitle.Foreground = (Brush)FindResource("TextMutedBrush");
        }
    }

    private void SetRouteButtonRoutedStyle(AppRowUi row)
    {
        row.RouteButton.Content = "Routed through mic âœ“";
        row.RouteButton.Background = (Brush)FindResource("SuccessSoftBrush");
        row.RouteButton.BorderBrush = (Brush)FindResource("SuccessBrush");
        row.RouteButton.Foreground = (Brush)FindResource("SuccessBrush");
    }

    private void SetRouteButtonNormalStyle(AppRowUi row)
    {
        row.RouteButton.Content = "Route through mic";
        row.RouteButton.Background = (Brush)FindResource("InsetBrush");
        row.RouteButton.BorderBrush = (Brush)FindResource("StrongBorderBrush");
        row.RouteButton.Foreground = (Brush)FindResource("TextPrimaryBrush");
    }

    /// <summary>
    /// Toggles "Route through mic": taps the app's audio with WASAPI process loopback and mixes it into Stream mix
    /// (so everyone hears it through nigga mic) while the app keeps playing normally for you.
    /// </summary>
    private async void OnRouteThroughMicClick(AppRowUi row)
    {
        if (!_engine.IsRunning)
        {
            ShowErrorBanner("Start the microphone first", "Click â€œStart microphoneâ€ before routing apps through the mic.");
            return;
        }

        if (_routedApps.Contains(row.Key))
        {
            _routedApps.Remove(row.Key);
            SyncConfigFromUi();
            ApplyRoutedAppsToEngine();
            ScheduleSave();

            row.Routed = false;
            SetRouteButtonNormalStyle(row);
            row.Subtitle.Text = "Returned to its normal output";
            row.Subtitle.Foreground = (Brush)FindResource("TextMutedBrush");
            StatsText.Text = $"{row.AppName}: no longer routed through mic.";

            try { await Task.Delay(600); } catch { return; }
            RefreshMixerAsync();
            return;
        }

        // Apps playing on virtual endpoints (SteelSeries Sonar / VB-Cable / Steam) cannot be tapped: those
        // drivers' APOs swallow the audio before WASAPI loopback sees it. Point the app at the audible headphone
        // device instead; Spotify's live stream only reopens there after a restart.
        var onVirtualEndpoint = row.Devices.Any(IsVirtualEndpoint);
        if (onVirtualEndpoint)
        {
            var targetId = GetAudibleOutputEndpointId();
            if (!string.IsNullOrWhiteSpace(targetId))
            {
                foreach (var pid in row.Pids)
                {
                    AppRouting.SetOutputDevice(pid, targetId);
                }
            }

            if (string.Equals(row.AppName, "Spotify", StringComparison.OrdinalIgnoreCase))
            {
                RestartSpotify();
            }
        }

        _routedApps.Add(row.Key);
        SyncConfigFromUi();
        ApplyRoutedAppsToEngine();
        ScheduleSave();

        row.Routed = true;
        SetRouteButtonRoutedStyle(row);
        row.Subtitle.Text = "Routed through mic â€” mixed into Stream mix (nigga mic)";
        row.Subtitle.Foreground = (Brush)FindResource("SuccessBrush");
        StatsText.Text = $"{row.AppName}: tapped and mixed into Stream mix.";

        if (onVirtualEndpoint)
        {
            if (string.Equals(row.AppName, "Spotify", StringComparison.OrdinalIgnoreCase))
            {
                ShowWarningBanner("Spotify moved to your headphones and restarted",
                    "Spotify's old stream was stuck on the silent SteelSeries Sonar virtual device. It now plays to your headphones (so you hear it) and Easy Audio taps it into nigga mic (so everyone hears it). Press Play in Spotify if it came back paused.");
            }
            else
            {
                ShowWarningBanner($"Restart {row.AppName} to finish routing",
                    $"{row.AppName}'s existing stream was stuck on a virtual device. It was switched to your headphones for future streams â€” restart {row.AppName} (or start its next track) and it will play in your ears and through nigga mic.");
            }
        }

        try { await Task.Delay(1500); } catch { return; }
        RefreshMixerAsync();
    }

    private static bool IsVirtualEndpoint(string name)
        => name.Contains("Sonar", StringComparison.OrdinalIgnoreCase) ||
           name.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase) ||
           name.Contains("CABLE", StringComparison.OrdinalIgnoreCase) ||
           name.Contains("Steam Streaming", StringComparison.OrdinalIgnoreCase);

    private string GetAudibleOutputEndpointId()
    {
        if (MonitorCombo.SelectedItem is DeviceItem monitor && !string.IsNullOrWhiteSpace(monitor.Id))
        {
            return monitor.Id;
        }

        var physical = _renderDevices.FirstOrDefault(d =>
            !IsVirtualEndpoint(d.Name) && d.Name.Contains("Headphone", StringComparison.OrdinalIgnoreCase));
        return physical?.Id ?? "";
    }

    private static void RestartSpotify()
    {
        try
        {
            var processes = Process.GetProcessesByName("Spotify");
            string? exePath = null;

            foreach (var process in processes)
            {
                try
                {
                    if (exePath == null && !string.IsNullOrEmpty(process.MainModule?.FileName))
                    {
                        exePath = process.MainModule.FileName;
                    }
                }
                catch
                {
                    // Some helper processes do not expose their module path; ignore them.
                }

                try { process.Kill(entireProcessTree: true); } catch { }
                process.Dispose();
            }

            exePath ??= Environment.ExpandEnvironmentVariables(@"%APPDATA%\Spotify\Spotify.exe");
            if (!System.IO.File.Exists(exePath))
            {
                return;
            }

            Thread.Sleep(700);
            Process.Start(new ProcessStartInfo(exePath) { UseShellExecute = true });
        }
        catch
        {
            // Best-effort restart; the banner still tells the user what to do.
        }
    }

    private void ApplyRoutedAppsToEngine()
    {
        if (!_engine.IsRunning)
        {
            return;
        }

        var targets = new List<int>();
        foreach (var row in _appRowOrder)
        {
            if (!_routedApps.Contains(row.Key))
            {
                continue;
            }

            var pid = PickPrimaryPid(row.Pids);
            if (pid > 0)
            {
                targets.Add(pid);
            }
        }

        try
        {
            var error = _engine.UpdateRoutedApps(targets);
            if (error != null)
            {
                ShowErrorBanner("Couldn't tap routed app audio", error);
            }
        }
        catch (Exception ex)
        {
            ShowErrorBanner("Couldn't tap routed app audio", ex.Message);
        }
    }

    private static int PickPrimaryPid(HashSet<int> pids)
    {
        var fallback = 0;

        foreach (var pid in pids)
        {
            if (fallback == 0 || pid < fallback)
            {
                fallback = pid;
            }

            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.MainWindowHandle != IntPtr.Zero)
                {
                    return pid;
                }
            }
            catch
            {
                // Process may have exited.
            }
        }

        return fallback;
    }

    private static string Initials(string name)
    {
        var parts = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
        {
            return string.Concat(char.ToUpperInvariant(parts[0][0]), char.ToUpperInvariant(parts[1][0]));
        }

        return name.Length >= 2 ? name[..2].ToUpperInvariant() : name.ToUpperInvariant();
    }

    private static (Brush Background, Brush Foreground) BadgeColorsFor(string appName)
    {
        (Color Background, Color Foreground)[] palette =
        [
            (Color.FromRgb(0x22, 0x32, 0x4F), Color.FromRgb(0x7F, 0xA6, 0xF5)),
            (Color.FromRgb(0x16, 0x3A, 0x2F), Color.FromRgb(0x4F, 0xDD, 0xA3)),
            (Color.FromRgb(0x27, 0x23, 0x52), Color.FromRgb(0xA8, 0x9B, 0xFF)),
            (Color.FromRgb(0x33, 0x29, 0x0F), Color.FromRgb(0xF5, 0xB0, 0x4D)),
            (Color.FromRgb(0x3A, 0x1A, 0x20), Color.FromRgb(0xFF, 0x7D, 0x89)),
            (Color.FromRgb(0x1A, 0x33, 0x3F), Color.FromRgb(0x5B, 0xC8, 0xE0)),
        ];

        var hash = 0;
        foreach (var ch in appName)
        {
            hash = ((hash * 31) + ch) & 0x7FFFFFFF;
        }

        var pick = palette[hash % palette.Length];
        return (new SolidColorBrush(pick.Background), new SolidColorBrush(pick.Foreground));
    }

    private static void SetGroupVolume(AppRowUi row, float volume)
    {
        foreach (var session in row.Sessions)
        {
            try
            {
                session.SimpleAudioVolume.Volume = volume;
            }
            catch
            {
                // Session ended; the periodic refresh removes the row.
            }
        }
    }

    private void UpdateMixerMeters()
    {
        foreach (var row in _appRowOrder)
        {
            var peak = 0.0;

            foreach (var session in row.Sessions)
            {
                try
                {
                    var sessionPeak = session.AudioMeterInformation.MasterPeakValue;
                    if (sessionPeak > peak)
                    {
                        peak = sessionPeak;
                    }
                }
                catch
                {
                    // Session closed while the row is still displayed; the next periodic refresh removes it.
                }
            }

            var fraction = Math.Clamp(Math.Sqrt(Math.Max(0.0, peak)), 0.0, 1.0);
            var next = Math.Max(fraction, row.MeterLevel - 0.12);
            if (Math.Abs(next - row.MeterLevel) >= 0.004)
            {
                row.MeterLevel = next;
                row.MeterScale.ScaleX = next;
            }
        }
    }

    /// <summary>
    /// True when the background mixer scan has to run to keep routed apps tapped: missing row for a routed app,
    /// or all tracked process ids of a routed app have exited (app restarted). Process lookups are far cheaper
    /// than enumerating every WASAPI session on every render endpoint.
    /// </summary>
    private bool RoutedAppsNeedRescan()
    {
        foreach (var app in _routedApps)
        {
            AppRowUi? row = null;
            foreach (var candidate in _appRowOrder)
            {
                if (string.Equals(candidate.Key, app, StringComparison.OrdinalIgnoreCase))
                {
                    row = candidate;
                    break;
                }
            }

            if (row == null)
            {
                return true;
            }

            var anyAlive = false;
            foreach (var pid in row.Pids)
            {
                try
                {
                    using var process = Process.GetProcessById(pid);
                    if (!process.HasExited)
                    {
                        anyAlive = true;
                        break;
                    }
                }
                catch
                {
                    // Process exited or id reused by something we do not track.
                }
            }

            if (!anyAlive)
            {
                return true;
            }
        }

        return false;
    }

    // ================================================================================================
    // Device enumeration
    // ================================================================================================

    private static List<DeviceItem> EnumerateDevices(MMDeviceEnumerator enumerator, DataFlow flow)
    {
        var items = new List<DeviceItem>();
        foreach (var device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
        {
            WaveFormat fmt;
            try
            {
                fmt = device.AudioClient.MixFormat;
            }
            catch
            {
                continue;
            }

            var isFloat = (fmt.Encoding == WaveFormatEncoding.IeeeFloat || fmt.Encoding == WaveFormatEncoding.Extensible)
                          && fmt.BitsPerSample == 32;
            var formatText = $"{F(fmt.SampleRate / 1000.0, "0.#")} kHz Â· {fmt.Channels} ch Â· " +
                             (isFloat ? "32-bit float" : $"{fmt.BitsPerSample}-bit {fmt.Encoding}");

            string id;
            try
            {
                id = device.ID;
            }
            catch
            {
                id = "";
            }

            items.Add(new DeviceItem
            {
                Id = id,
                Name = device.FriendlyName,
                DisplayName = device.FriendlyName.Length > 44 ? ShortName(device.FriendlyName) : device.FriendlyName,
                FormatText = formatText,
                Is48k = fmt.SampleRate == 48000 && isFloat,
            });
        }

        return items;
    }

    private void LoadDevices()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            _captureDevices = EnumerateDevices(enumerator, DataFlow.Capture);
            _renderDevices = EnumerateDevices(enumerator, DataFlow.Render);
        }
        catch (Exception ex)
        {
            _captureDevices = [];
            _renderDevices = [];
            ShowErrorBanner("Could not enumerate audio devices", ex.Message);
        }

        // Monitoring should only target real playback devices (speakers / headphones), never virtual cables.
        _monitorDevices = _renderDevices
            .Where(d => !d.Name.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase) &&
                        !d.Name.Contains("VD-Audio", StringComparison.OrdinalIgnoreCase) &&
                        !d.Name.Contains("Sonar", StringComparison.OrdinalIgnoreCase) &&
                        !d.Name.Contains("Steam Streaming", StringComparison.OrdinalIgnoreCase) &&
                        !d.Name.Contains("CABLE", StringComparison.OrdinalIgnoreCase))
            .ToList();

        InputCombo.ItemsSource = _captureDevices;
        OutputCombo.ItemsSource = _renderDevices;
        MonitorCombo.ItemsSource = _monitorDevices;

        InputCombo.SelectedItem = _captureDevices.FirstOrDefault(d =>
            !string.IsNullOrWhiteSpace(_config.InputDevice) &&
            d.Name.Contains(_config.InputDevice, StringComparison.OrdinalIgnoreCase));

        OutputCombo.SelectedItem = _renderDevices.FirstOrDefault(d =>
            !string.IsNullOrWhiteSpace(_config.OutputDevice) &&
            d.Name.Contains(_config.OutputDevice, StringComparison.OrdinalIgnoreCase));

        MonitorCombo.SelectedItem = _monitorDevices.FirstOrDefault(d =>
            !string.IsNullOrWhiteSpace(_config.MonitorDevice) &&
            d.Name.Contains(_config.MonitorDevice, StringComparison.OrdinalIgnoreCase));
    }

    private void UpdateHints()
    {
        if (InputCombo.SelectedItem is DeviceItem input)
        {
            InputHint.Foreground = (Brush)FindResource("TextMutedBrush");
            InputHint.Text = input.Is48k
                ? input.FormatText
                : $"{input.FormatText}  Â·  set the mic to 48 kHz 32-bit float in Windows Sound settings";
        }
        else
        {
            InputHint.Foreground = (Brush)FindResource("DangerBrush");
            InputHint.Text = $"Configured microphone not found: â€œ{_config.InputDevice}â€";
        }

        if (OutputCombo.SelectedItem is DeviceItem output)
        {
            _virtualOutputId = output.Id;
            var captureSide = FindCaptureSideName(output.Name);
            if (captureSide != null)
            {
                OutputHint.Foreground = (Brush)FindResource("TextMutedBrush");
                OutputHint.Text = $"{output.FormatText}  Â·  apps record from â€œ{captureSide}â€";
            }
            else
            {
                // A normal speaker/headphone endpoint is not a virtual microphone: games cannot record from it.
                OutputHint.Foreground = (Brush)FindResource("WarningBrush");
                OutputHint.Text = "Not a virtual microphone â€” games can't use this as a mic. Pick â€œStream mixâ€; use Personal mix to hear yourself.";
            }
        }
        else
        {
            OutputHint.Foreground = (Brush)FindResource("DangerBrush");
            OutputHint.Text = $"Configured output not found: â€œ{_config.OutputDevice}â€";
        }
    }

    private string? FindCaptureSideName(string renderName)
    {
        var exact = _captureDevices.FirstOrDefault(d => string.Equals(d.Name, renderName, StringComparison.OrdinalIgnoreCase));
        if (exact != null)
        {
            return ShortName(exact.Name);
        }

        // VB-Cable style: render "CABLE Input (...)" -> capture "CABLE Output (...)".
        var derived = renderName.Replace("Input", "Output", StringComparison.OrdinalIgnoreCase);
        var paired = _captureDevices.FirstOrDefault(d => string.Equals(d.Name, derived, StringComparison.OrdinalIgnoreCase));
        if (paired != null)
        {
            return ShortName(paired.Name);
        }

        // Own VB-Cable 2-bus pair (see tools/setup-own-audio-device.ps1 -Target TwoBus):
        // render "Stream mix" (and the spare cable input "Nigga X") loop back to capture "nigga mic".
        if (renderName.Contains("Stream mix", StringComparison.OrdinalIgnoreCase) ||
            renderName.Contains("Nigga X", StringComparison.OrdinalIgnoreCase) ||
            renderName.Contains("nigga headphones", StringComparison.OrdinalIgnoreCase))
        {
            var own = _captureDevices.FirstOrDefault(d =>
                d.Name.Contains("nigga mic", StringComparison.OrdinalIgnoreCase) ||
                d.Name.Contains("Mic input", StringComparison.OrdinalIgnoreCase) ||
                d.Name.Contains("nigga microphone", StringComparison.OrdinalIgnoreCase));
            if (own != null)
            {
                return ShortName(own.Name);
            }
        }

        return null;
    }

    // ================================================================================================
    // Config <-> UI
    // ================================================================================================

    private EffectConfig EnsureEffect(string type)
    {
        var existing = _config.Effects.FirstOrDefault(e =>
            string.Equals(e.Type.Trim(), type, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            return existing;
        }

        var created = new EffectConfig { Type = type, Enabled = true };
        _config.Effects.Add(created);
        return created;
    }

    private static void SetSlider(Slider slider, double value)
        => slider.Value = Math.Clamp(value, slider.Minimum, slider.Maximum);

    private void LoadConfigToUi()
    {
        var rn = EnsureEffect("rnnoise");
        RnEnabled.IsChecked = rn.Enabled;
        SetSlider(RnWet, rn.WetDb);
        RnVad.IsChecked = rn.VadEnabled;
        SetSlider(RnVadThres, rn.VadThreshold);
        SetSlider(RnVadRelease, rn.VadReleaseMs);

        var pitch = EnsureEffect("pitch");
        PitchEnabled.IsChecked = pitch.Enabled;
        SetSlider(PitchSemitones, pitch.Semitones);
        SetSlider(PitchCents, pitch.Cents);
        SetSlider(PitchOctaves, pitch.Octaves);
        PitchQuickSeek.IsChecked = pitch.QuickSeek;
        PitchAntiAlias.IsChecked = pitch.AntiAlias;
        SetSlider(PitchSequence, pitch.SequenceLengthMs);
        SetSlider(PitchSeekWindow, pitch.SeekWindowMs);
        SetSlider(PitchOverlap, pitch.OverlapLengthMs);

        var comp = EnsureEffect("compressor");
        CompEnabled.IsChecked = comp.Enabled;
        SetSlider(CompThreshold, comp.ThresholdDb);
        SetSlider(CompRatio, comp.Ratio);
        SetSlider(CompAttack, comp.AttackMs);
        SetSlider(CompRelease, comp.ReleaseMs);
        SetSlider(CompKnee, comp.KneeDb);
        SetSlider(CompMakeup, comp.MakeupDb);

        MonitorSwitch.IsChecked = _config.MonitorEnabled;
        if (MonitorCombo.SelectedItem == null && _monitorDevices.Count > 0)
        {
            MonitorCombo.SelectedIndex = 0;
        }
        SetSlider(MonitorVolume, _config.MonitorVolumePercent);
    }

    private void SyncConfigFromUi()
    {
        var rn = EnsureEffect("rnnoise");
        rn.Enabled = RnEnabled.IsChecked == true;
        rn.WetDb = RnWet.Value;
        rn.VadEnabled = RnVad.IsChecked == true;
        rn.VadThreshold = RnVadThres.Value;
        rn.VadReleaseMs = RnVadRelease.Value;

        var pitch = EnsureEffect("pitch");
        pitch.Enabled = PitchEnabled.IsChecked == true;
        pitch.Semitones = PitchSemitones.Value;
        pitch.Cents = PitchCents.Value;
        pitch.Octaves = PitchOctaves.Value;
        pitch.QuickSeek = PitchQuickSeek.IsChecked == true;
        pitch.AntiAlias = PitchAntiAlias.IsChecked == true;
        pitch.SequenceLengthMs = (int)Math.Round(PitchSequence.Value);
        pitch.SeekWindowMs = (int)Math.Round(PitchSeekWindow.Value);
        pitch.OverlapLengthMs = (int)Math.Round(PitchOverlap.Value);

        var comp = EnsureEffect("compressor");
        comp.Enabled = CompEnabled.IsChecked == true;
        comp.ThresholdDb = CompThreshold.Value;
        comp.Ratio = CompRatio.Value;
        comp.AttackMs = CompAttack.Value;
        comp.ReleaseMs = CompRelease.Value;
        comp.KneeDb = CompKnee.Value;
        comp.MakeupDb = CompMakeup.Value;

        if (InputCombo.SelectedItem is DeviceItem input)
        {
            _config.InputDevice = input.Name;
        }

        if (OutputCombo.SelectedItem is DeviceItem output)
        {
            _config.OutputDevice = output.Name;
        }

        _config.MonitorEnabled = MonitorSwitch.IsChecked == true;
        if (MonitorCombo.SelectedItem is DeviceItem monitor)
        {
            _config.MonitorDevice = monitor.Name;
        }
        _config.MonitorVolumePercent = MonitorVolume.Value;
        _config.RoutedApps = _routedApps.OrderBy(a => a, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private void UpdateValueLabels()
    {
        if (RnWetVal == null)
        {
            return;
        }

        RnWetVal.Text = RnWet.Value <= -99.5 ? "Dry" : $"{F(RnWet.Value, "0")} dB";
        RnVadThresVal.Text = $"{F(RnVadThres.Value, "0")} %";
        RnVadReleaseVal.Text = $"{F(RnVadRelease.Value, "0")} ms";

        PitchSemitonesVal.Text = $"{Signed(PitchSemitones.Value, "0.0")} st";
        PitchCentsVal.Text = $"{Signed(PitchCents.Value, "0")} ct";
        PitchOctavesVal.Text = $"{Signed(PitchOctaves.Value, "0.0")} oct";
        PitchSequenceVal.Text = $"{F(PitchSequence.Value, "0")} ms";
        PitchSeekWindowVal.Text = $"{F(PitchSeekWindow.Value, "0")} ms";
        PitchOverlapVal.Text = $"{F(PitchOverlap.Value, "0")} ms";

        CompThresholdVal.Text = $"{F(CompThreshold.Value, "0.0")} dB";
        CompRatioVal.Text = $"{F(CompRatio.Value, "0.0")} : 1";
        CompAttackVal.Text = $"{F(CompAttack.Value, "0")} ms";
        CompReleaseVal.Text = $"{F(CompRelease.Value, "0")} ms";
        CompKneeVal.Text = $"{F(CompKnee.Value, "0.0")} dB";
        CompMakeupVal.Text = $"{Signed(CompMakeup.Value, "0.0")} dB";

        if (MonitorVolumeVal != null)
        {
            MonitorVolumeVal.Text = $"{F(MonitorVolume.Value, "0")} %";
        }
    }

    private void UpdateMonitorControls()
    {
        var enabled = MonitorSwitch.IsChecked == true;
        if (MonitorCombo != null)
        {
            MonitorCombo.IsEnabled = enabled;
        }
        if (MonitorVolume != null)
        {
            MonitorVolume.IsEnabled = enabled;
            MonitorVolume.Opacity = enabled ? 1.0 : 0.4;
        }
    }

    private void OnMonitorToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || MonitorVolumeVal == null)
        {
            return;
        }

        OnMonitorSettingsChanged();
    }

    private void OnMonitorDeviceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || MonitorVolumeVal == null)
        {
            return;
        }

        if (sender is ComboBox combo)
        {
            combo.IsDropDownOpen = false;
        }

        OnMonitorSettingsChanged();
    }

    private void OnMonitorSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || MonitorVolumeVal == null)
        {
            return;
        }

        MonitorVolumeVal.Text = $"{F(MonitorVolume.Value, "0")} %";
        OnMonitorSettingsChanged();
    }

    private void OnMonitorSettingsChanged()
    {
        SyncConfigFromUi();
        UpdateMonitorControls();

        if (_engine.IsRunning)
        {
            var error = _engine.UpdateMonitor();
            if (error != null)
            {
                ShowErrorBanner("Couldn't start audio monitoring", error + " â€” the microphone chain is still running.");
            }
            else if (Banner.Visibility == Visibility.Visible && BannerTitle.Text == "Couldn't start audio monitoring")
            {
                HideBanner();
            }
        }

        ScheduleSave();
    }

    // ================================================================================================
    // Event handlers
    // ================================================================================================

    private void OnSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || RnWetVal == null)
        {
            return;
        }

        UpdateValueLabels();
        OnParameterChanged();
    }

    private void OnToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || RnWetVal == null)
        {
            return;
        }

        OnParameterChanged();
    }

    private void OnDeviceSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || InputHint == null)
        {
            return;
        }

        if (sender is ComboBox combo)
        {
            combo.IsDropDownOpen = false;
        }

        UpdateHints();

        if (InputCombo.SelectedItem is DeviceItem input)
        {
            _config.InputDevice = input.Name;
        }

        if (OutputCombo.SelectedItem is DeviceItem output)
        {
            _config.OutputDevice = output.Name;
        }

        if (_engine.IsRunning)
        {
            RestartEngine();
        }

        ScheduleSave();
    }

    private void OnParameterChanged()
    {
        if (_loading)
        {
            return;
        }

        SyncConfigFromUi();

        if (_engine.IsRunning)
        {
            try
            {
                _engine.ApplyConfig(_config);
            }
            catch (Exception ex)
            {
                ShowErrorBanner("Could not apply settings", ex.Message);
                StopEngine();
            }
        }

        ScheduleSave();
    }

    private void OnStartStopClick(object sender, RoutedEventArgs e)
    {
        if (_engine.IsRunning)
        {
            StopEngine();
        }
        else
        {
            StartEngine();
        }
    }

    private async void StartEngine()
    {
        if (_engineBusy)
        {
            return;
        }

        _engineBusy = true;
        StartStopButton.IsEnabled = false;

        // Paint the disabled "Startingâ€¦" state immediately, before the synchronous WASAPI setup begins.
        StartStopText.Text = "Startingâ€¦";
        StartStopIcon.Data = Geometry.Parse("M8 5v14l11-7z");
        StartStopIcon.Fill = new SolidColorBrush(Color.FromRgb(0x07, 0x10, 0x1E));

        try
        {
            await Task.Yield();
            SyncConfigFromUi();
            HideBanner();

            try
            {
                _engine.ApplyConfig(_config);
                _engine.Start();
                ApplyRoutedAppsToEngine();
                ResetMeterVisuals();
                UpdateRunningUi(true);
                ShowPostStartBanner();
            }
            catch (Exception ex)
            {
                try
                {
                    _engine.Stop();
                }
                catch
                {
                    // Ignore cleanup errors while reporting the start failure.
                }

                UpdateRunningUi(false);
                ShowErrorBanner("Couldn't start audio processing", ex.Message);
            }
        }
        finally
        {
            _engineBusy = false;
            StartStopButton.IsEnabled = true;
        }
    }

    private void StopEngine()
    {
        if (_engineBusy)
        {
            return;
        }

        _engineBusy = true;
        StartStopButton.IsEnabled = false;

        try
        {
            try
            {
                _engine.Stop();
            }
            catch
            {
                // Stopping should never throw in normal use; keep the UI responsive regardless.
            }

            UpdateRunningUi(false);
            ResetMeterVisuals();
            HideBanner();
            StatsText.Text = "Stopped. Press â€œStart microphoneâ€ to resume.";
        }
        finally
        {
            _engineBusy = false;
            StartStopButton.IsEnabled = true;
        }
    }

    private void RestartEngine()
    {
        if (_engineBusy)
        {
            return;
        }

        _engineBusy = true;
        StartStopButton.IsEnabled = false;

        try
        {
            try
            {
                _engine.Stop();
                _engine.ApplyConfig(_config);
                _engine.Start();
                ApplyRoutedAppsToEngine();
                ResetMeterVisuals();
                UpdateRunningUi(true);
                ShowPostStartBanner();
            }
            catch (Exception ex)
            {
                try
                {
                    _engine.Stop();
                }
                catch
                {
                    // Ignore cleanup errors while reporting the restart failure.
                }

                UpdateRunningUi(false);
                ShowErrorBanner("Couldn't start audio processing", ex.Message);
            }
        }
        finally
        {
            _engineBusy = false;
            StartStopButton.IsEnabled = true;
        }
    }

    private void OnPitchAdvancedClick(object sender, RoutedEventArgs e)
    {
        var expand = PitchAdvancedPanel.Visibility != Visibility.Visible;
        PitchAdvancedPanel.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
        PitchAdvancedToggle.Content = expand ? "Hide advanced settings" : "Advanced settings";
    }

    private void OnDismissBannerClick(object sender, RoutedEventArgs e)
    {
        HideBanner();
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    // ================================================================================================
    // Status / banner UI
    // ================================================================================================

    private void UpdateRunningUi(bool running)
    {
        if (running)
        {
            StartStopButton.Background = new SolidColorBrush(Color.FromRgb(0xC9, 0x50, 0x6A));
            StartStopButton.Foreground = Brushes.White;
            StartStopText.Text = "Stop microphone";
            StartStopIcon.Data = Geometry.Parse("M6 6h12v12H6z");
            StartStopIcon.Fill = Brushes.White;
            StatusDot.Fill = (Brush)FindResource("SuccessBrush");
            StatusText.Text = "Running";
            StatusText.Foreground = (Brush)FindResource("SuccessBrush");
            StatusPill.Background = (Brush)FindResource("SuccessSoftBrush");
        }
        else
        {
            StartStopButton.Background = (Brush)FindResource("AccentBrush");
            StartStopButton.Foreground = new SolidColorBrush(Color.FromRgb(0x07, 0x10, 0x1E));
            StartStopText.Text = "Start microphone";
            StartStopIcon.Data = Geometry.Parse("M8 5v14l11-7z");
            StartStopIcon.Fill = new SolidColorBrush(Color.FromRgb(0x07, 0x10, 0x1E));
            StatusDot.Fill = (Brush)FindResource("TextMutedBrush");
            StatusText.Text = "Stopped";
            StatusText.Foreground = (Brush)FindResource("TextSecondaryBrush");
            StatusPill.Background = (Brush)FindResource("InsetBrush");
        }
    }

    private void HideBanner()
    {
        Banner.Visibility = Visibility.Collapsed;
    }

    private void ShowErrorBanner(string title, string message)
    {
        Banner.Background = (Brush)FindResource("DangerBgBrush");
        Banner.BorderBrush = (Brush)FindResource("DangerBorderBrush");
        BannerIcon.Fill = (Brush)FindResource("DangerBrush");
        BannerTitle.Text = title;
        BannerText.Text = message;
        Banner.Visibility = Visibility.Visible;
    }

    private void ShowWarningBanner(string title, string message)
    {
        Banner.Background = (Brush)FindResource("WarningBgBrush");
        Banner.BorderBrush = (Brush)FindResource("WarningBorderBrush");
        BannerIcon.Fill = (Brush)FindResource("WarningBrush");
        BannerTitle.Text = title;
        BannerText.Text = message;
        Banner.Visibility = Visibility.Visible;
    }

    private void ShowPostStartBanner()
    {
        if (_engine.MonitorError != null)
        {
            ShowErrorBanner("Couldn't start audio monitoring", _engine.MonitorError + " â€” the microphone chain is still running.");
            return;
        }

        if (_engine.OtherRenderApps.Count > 0)
        {
            ShowConflictBanner(_engine.OtherRenderApps);
            return;
        }

        if (FindCaptureSideName(_engine.RenderDeviceName) == null)
        {
            ShowWarningBanner("This output is not a virtual microphone",
                $"â€œ{ShortName(_engine.RenderDeviceName)}â€ is a normal playback device, so games and chat apps cannot record your processed mic from it. " +
                "Pick â€œStream mixâ€ as the Stream Mix Output to feed the game, and use Personal mix to hear yourself in headphones.");
            return;
        }

        HideBanner();
    }

    private void ShowConflictBanner(IReadOnlyList<string> others)
    {
        Banner.Background = (Brush)FindResource("WarningBgBrush");
        Banner.BorderBrush = (Brush)FindResource("WarningBorderBrush");
        BannerIcon.Fill = (Brush)FindResource("WarningBrush");
        BannerTitle.Text = "Virtual microphone is shared with another app";

        var who = string.Join(", ", others.Select(a => a.Replace("SteelSeriesSonar", "SteelSeries Sonar")));
        BannerText.Text =
            $"{who} is also sending audio into â€œ{ShortName(_engine.RenderDeviceName)}â€. " +
            "If that is SteelSeries Sonar still using your microphone as its Mic input, apps will hear your voice twice. " +
            "In Sonar â†’ Mic pick a silent input device (e.g. Steam Streaming Microphone), or choose the VB-Cable output instead.";
        Banner.Visibility = Visibility.Visible;
    }

    // ================================================================================================
    // Live stats / meters
    // ================================================================================================

    private void OnStatsTick(object? sender, EventArgs e)
    {
        // Peak queries + row updates only when the user can actually see them.
        if (_mixerVisible && WindowState != WindowState.Minimized)
        {
            UpdateMixerMeters();
        }

        if (!_engine.IsRunning)
        {
            return;
        }

        var s = _engine.TakeStats();

        var inFraction = MeterFraction(s.InputRmsDb);
        var outFraction = MeterFraction(s.OutputRmsDb);
        var grFraction = Math.Clamp(-s.GainReductionAvgDb / GrScaleDb, 0.0, 1.0);

        // Instant rise, smooth fall for a pleasant meter feel (tuned for the 100 ms tick).
        _inMeter = Math.Max(inFraction, _inMeter - 0.085);
        _outMeter = Math.Max(outFraction, _outMeter - 0.085);
        _grMeter = Math.Max(grFraction, _grMeter - 0.065);

        // Transform-only meter updates: no layout passes on every tick.
        InputMeterScale.ScaleX = _inMeter;
        OutputMeterScale.ScaleX = _outMeter;
        GrScale.ScaleX = _grMeter;

        var inputText = FormatLevel(s.InputRmsDb);
        if (!string.Equals(InputLevelText.Text, inputText, StringComparison.Ordinal))
        {
            InputLevelText.Text = inputText;
        }

        var outputText = FormatLevel(s.OutputRmsDb);
        if (!string.Equals(OutputLevelText.Text, outputText, StringComparison.Ordinal))
        {
            OutputLevelText.Text = outputText;
        }

        var grText = s.GainReductionAvgDb <= -0.05f ? $"{F(s.GainReductionAvgDb, "0.0")} dB" : "0.0 dB";
        if (!string.Equals(GrValue.Text, grText, StringComparison.Ordinal))
        {
            GrValue.Text = grText;
        }

        if (!string.Equals(EngineInfoText.Text, _engine.FormatSummary, StringComparison.Ordinal))
        {
            EngineInfoText.Text = _engine.FormatSummary;
        }

        var path = s.LowLatencyOutput ? "low-latency" : "event";
        var gainText = s.AutoGainDb >= 0.05 ? $"auto gain {F(s.AutoGainDb, "+0.0")} dB  ·  " : "";
        var statsText =
            $"Voice activity {F(s.VadProbability, "0.00")}  ·  queue {F(s.QueueMs, "0")} ms  ·  " +
            $"output {path} {F(s.OutputEnginePeriodMs, "0.0")} ms  ·  {gainText}underruns {s.UnderrunFrames}  ·  overruns {s.OverrunFrames}";
        if (!string.Equals(StatsText.Text, statsText, StringComparison.Ordinal))
        {
            StatsText.Text = statsText;
        }
    }

    private void ResetMeterVisuals()
    {
        _inMeter = 0;
        _outMeter = 0;
        _grMeter = 0;

        InputMeterScale.ScaleX = 0;
        OutputMeterScale.ScaleX = 0;
        GrScale.ScaleX = 0;

        InputLevelText.Text = "âˆ’âˆž dBFS";
        OutputLevelText.Text = "âˆ’âˆž dBFS";
        GrValue.Text = "0.0 dB";
        EngineInfoText.Text = "48 kHz Â· 2 ch Â· 32-bit float";
        StatsText.Text = "Startingâ€¦";
    }

    // ================================================================================================
    // Persistence
    // ================================================================================================

    private void ScheduleSave()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void OnSaveTick(object? sender, EventArgs e)
    {
        _saveTimer.Stop();
        SaveConfig();
    }

    private void SaveConfig()
    {
        try
        {
            _config.Save(_configPath);
        }
        catch (Exception ex)
        {
            if (_engine.IsRunning)
            {
                StatsText.Text = $"Couldn't save settings: {ex.Message}";
            }
            else
            {
                ShowErrorBanner("Couldn't save settings", ex.Message);
            }
        }
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        _statsTimer.Stop();
        _saveTimer.Stop();

        try
        {
            SaveConfig();
        }
        catch
        {
            // Closing must not be blocked by save errors.
        }

        try
        {
            _engine.Dispose();
        }
        catch
        {
            // Ignore engine teardown errors while closing.
        }

        base.OnClosing(e);
    }

    // ================================================================================================
    // Custom chrome: proper maximize bounds with WindowChrome + WindowStyle=None
    // ================================================================================================

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public int dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            source.AddHook(WndProc);
        }
    }

    private static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_GETMINMAXINFO = 0x0024;
        const uint MONITOR_DEFAULTTONEAREST = 2;

        if (msg == WM_GETMINMAXINFO)
        {
            var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
            var monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            if (monitor != IntPtr.Zero)
            {
                var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfo(monitor, ref info))
                {
                    mmi.ptMaxPosition.X = Math.Abs(info.rcWork.Left - info.rcMonitor.Left);
                    mmi.ptMaxPosition.Y = Math.Abs(info.rcWork.Top - info.rcMonitor.Top);
                    mmi.ptMaxSize.X = Math.Abs(info.rcWork.Right - info.rcWork.Left);
                    mmi.ptMaxSize.Y = Math.Abs(info.rcWork.Bottom - info.rcWork.Top);
                    mmi.ptMaxTrackSize.X = mmi.ptMaxSize.X;
                    mmi.ptMaxTrackSize.Y = mmi.ptMaxSize.Y;
                    Marshal.StructureToPtr(mmi, lParam, true);
                    handled = true;
                }
            }
        }

        return IntPtr.Zero;
    }
}
