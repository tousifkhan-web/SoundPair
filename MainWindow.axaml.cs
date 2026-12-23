using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace SoundPair
{
    /// <summary>
    /// MainWindow is the core orchestrator of SoundPair (Tri Mode).
    /// 
    /// Architecture Overview:
    /// 1. CAPTURE ENGINE: Captures pre-mute system audio using Windows 11 Process Loopback
    ///    (WasapiRecorder with ExcludeTargetProcessTree), allowing the PC speaker to be
    ///    muted to prevent local room echo while preserving full system audio stream.
    /// 2. STREAM ROUTING & BUFFERING: Duplicates captured IEEE Float 48kHz audio into up to 3
    ///    independent BufferedWaveProviders. Each slot runs its own sample channel, volume scaler,
    ///    and high-performance WDL resampler targeting each output device's native format.
    /// 3. DUAL-PAIRING (MULTIPOINT) CALL ISOLATION:
    ///    Provides dedicated Pause/Resume buttons per slot. When one dual-pairing headset switches
    ///    to a phone call, pausing that slot immediately stops WASAPI audio frames, preventing
    ///    Bluetooth ARQ retry storms and saving 100% of PC radio bandwidth for the other headset.
    /// 4. ZERO-DRIFT SYNC GUARANTEE:
    ///    When unpausing or starting streams, buffers are flushed and pre-filled with calibrated
    ///    silence padding, ensuring sub-millisecond audio alignment with zero accumulated latency drift.
    /// 5. AUTO VIDEO SYNC (MILESTONE 2):
    ///    Broadcasting global audio latency offset to browser extensions via an embedded HTTP server
    ///    and desktop media players (PotPlayer, VLC, MPC-HC, MPV) via IPC / Win32 messages.
    /// </summary>
    [SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "Avalonia Window cleans up owned resources in OnClosed.")]
    public partial class MainWindow : Window
    {
        // --- Core Audio Engine & Crash-Recovery Journal ---
        private readonly EndpointVolumeJournal _journal;
        private readonly AudioEngineService _audioEngine;
        private bool isStreaming => _audioEngine.IsStreaming;

        private readonly List<MMDevice> _cachedDevices = new();               // Cached CoreAudio device enumeration
        private readonly string?[] _slotDesiredDeviceIds = new string?[3];
        private readonly string?[] _slotDesiredDeviceNames = new string?[3];
        private DispatcherTimer? _delayDebounceTimer;                         // Debounce timer for slider latency adjustments

        // Hardware volume synchronization states (bi-directional sync between app sliders & OS master volume)
        private MMDevice? boundDevice1, boundDevice2, boundDevice3;
        private bool _isSyncingVolume1, _isSyncingVolume2, _isSyncingVolume3;
        private long _lastUserVol1ChangeTime, _lastUserVol2ChangeTime, _lastUserVol3ChangeTime;

        private bool isInitialLoad = true;

        // Delay offsets (in milliseconds)
        private int delay1Ms = 0;
        private int delay2Ms = 0;
        private int delay3Ms = 0;
        private int globalOffsetMs = 0;                                       // Master latency offset applied to video sync

        private const int WM_DEVICECHANGE = 0x0219;                           // Win32 device change notification message
        private const int WM_POWERBROADCAST = 0x0218;                         // Win32 power state transition message

        private bool _isSyncingSpeakerMute = false;
        private bool _isApplyingSavedSettings = false;
        private string? originalDefaultDeviceId = null;
        private bool didChangeDefaultDevice = false;

        // UI Brushes for the Pause / Resume slot buttons
        private static readonly IBrush PausedButtonBg = new SolidColorBrush(Color.FromRgb(180, 83, 9)); // Amber / Warning
        private static readonly IBrush PausedButtonBorder = new SolidColorBrush(Color.FromRgb(245, 158, 11));
        private static readonly IBrush AutoPausedButtonBg = new SolidColorBrush(Color.FromRgb(30, 58, 95)); // Slate-blue for auto-paused waiting to auto-resume
        private static readonly IBrush AutoPausedButtonBorder = new SolidColorBrush(Color.FromRgb(56, 189, 248));
        private static readonly IBrush ActiveButtonBg = new SolidColorBrush(Color.FromRgb(56, 56, 56)); // Standard dark grey
        private static readonly IBrush ActiveButtonBorder = new SolidColorBrush(Color.FromRgb(74, 74, 74));

        private TrayIcon? _trayIcon;
        private DispatcherTimer? debounceTimer;
        private DispatcherTimer? _healthLogTimer;
        private DateTime _streamStartUtc;

        // Persistent Device Profiles & App Settings
        private readonly DeviceProfileService _profileService;
        private readonly AppSettingsService _settingsService;

        // Auto Video Sync (Milestone 2: Media Player & Browser Sync)
        private readonly MediaPlayerSyncService _mediaPlayerSyncService = new();
        private readonly BrowserSyncServer _browserSyncServer = new();
        private DispatcherTimer? _mediaPlayerWatcherTimer;
        private volatile bool _isManualSyncRunning;

        // Visual Calibration Studio
        private readonly CalibrationSession _calSession = new();
        private bool isVisualCalibrating = false;
        private int _calActiveSlot { get => _calSession.ActiveSlot; set => _calSession.ActiveSlot = value; }
        private List<double> _recordedRawTaps => _calSession.RecordedRawTaps;
        private int _nudgeOffsetMs { get => _calSession.NudgeOffsetMs; set => _calSession.NudgeOffsetMs = value; }
        private readonly Stopwatch _dropStopwatch = new Stopwatch();
        private DispatcherTimer? _autoDropTimer;
        private bool _isDropping = false;
        private bool _isStartingDrop = false;
        private int _dropAnimGen = 0;
        private int _dropStartGen = 0;
        private bool _isStartStopBusy = false;
        private bool _isLoadingDevices = false;
        private bool _isShowingDialog = false;
        private volatile bool _isClosing = false;
        private bool _hasImpacted = false;
        private bool _awaitingTap = false;
        private bool _spacebarDown = false; // tracks physical key-hold to suppress auto-repeat
        private long _impactTimestamp = 0;
        private const double DropDurationMs = 850.0;
        private const double StartY = 30.0;
        private const double TargetY = 114.0;
        private const double BallDiameter = 22.0;

        // Ripple Animation state
        private bool _rippleActive = false;
        private long _rippleStartTimestamp = 0;

        // Side-panel animation state
        private readonly Stopwatch _panelAnimStopwatch = new Stopwatch();
        private bool _isPanelAnimating = false;
        private bool _panelAnimOpening = false;
        private bool _isFirstAnimFrame = false;
        private int _panelAnimGen = 0;
        private double _animStartWidth = 470.0;
        private double _animTargetWidth = 920.0;
        private const double PanelAnimDurationMs = 260.0;

        // Brushes
        private static readonly IBrush HighlightBrush = new SolidColorBrush(Color.FromRgb(0x60, 0xCD, 0xFF));
        private static readonly IBrush TextSecBrush = new SolidColorBrush(Color.FromRgb(0xA0, 0xA0, 0xA0));
        private static readonly IBrush TabActiveBg = new SolidColorBrush(Color.FromRgb(36, 52, 71));
        private static readonly IBrush TabIdleBg = new SolidColorBrush(Color.FromRgb(46, 46, 46));
        private static readonly IBrush TabIdleFg = new SolidColorBrush(Color.FromRgb(170, 170, 170));
        private static readonly IBrush StopActiveBrush = new SolidColorBrush(Color.FromRgb(210, 60, 80));
        private static readonly IBrush StopIdleBrush = new SolidColorBrush(Color.FromRgb(51, 51, 51));
        private static readonly IBrush SyncIdleBrush = new SolidColorBrush(Color.FromRgb(160, 174, 192));
        private static readonly IBrush SavedBtnBgBrush = new SolidColorBrush(Color.FromRgb(30, 58, 43));
        private static readonly IBrush SavedBtnFgBrush = new SolidColorBrush(Color.FromRgb(112, 255, 160));

        // Win32 Subclassing (static delegate + Weak GCHandle guarantees zero CallbackOnCollectedDelegate crashes)
        private delegate IntPtr SubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, UIntPtr dwRefData);
        private static readonly SubclassProc s_subclassProc = WndProcSubclassStatic;
        private IntPtr _hwnd = IntPtr.Zero;
        private bool _isSubclassed = false;
        private GCHandle _selfGcHandle;
        private const int WM_NCDESTROY = 0x0082;
        private const uint SubclassId = 101;

        [DllImport("comctl32.dll", SetLastError = true)]
        private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass, UIntPtr dwRefData);

        [DllImport("comctl32.dll", SetLastError = true)]
        private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass);

        [DllImport("comctl32.dll")]
        private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

        private const uint MB_OK = 0x00000000;
        private const uint MB_ICONWARNING = 0x00000030;
        private const uint MB_ICONERROR = 0x00000010;

        public MainWindow()
        {
            InitializeComponent();

            if (Design.IsDesignMode)
            {
                _journal = new EndpointVolumeJournal();
                _audioEngine = new AudioEngineService(_journal);
                _profileService = new DeviceProfileService();
                _settingsService = new AppSettingsService();
                // In visual designer / preview mode, supply mock device data without calling hardware COM/audio APIs
                comboDevice1.Items.Add("[0] Headphones (OnePlus Nord Buds 4 Pro)");
                comboDevice2.Items.Add("-- Disabled / Blank --");
                comboDevice3.Items.Add("-- Disabled / Blank --");
                comboDevice1.SelectedIndex = 0;
                comboDevice2.SelectedIndex = 0;
                comboDevice3.SelectedIndex = 0;
                return;
            }

            InitializeTrayIcon();

            string exeDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
            _journal = new EndpointVolumeJournal(exeDir);
            _audioEngine = new AudioEngineService(_journal);
            _audioEngine.SystemVolumeChanged += OnEngineSystemVolumeChanged;
            _audioEngine.SystemMuteObserved += OnSystemMuteObserved;
            _audioEngine.SlotRecoveryNeeded += OnEngineSlotRecoveryNeeded;
            _audioEngine.CaptureRecoveryNeeded += OnEngineCaptureRecoveryNeeded;
            _audioEngine.SlotAutoPaused += OnEngineSlotAutoPaused;
            _audioEngine.SlotRestored += OnEngineSlotRestored;

            _profileService = new DeviceProfileService(exeDir);
            _settingsService = new AppSettingsService(exeDir);
            ApplySavedEngineSettings();

            comboDevice1.SelectionChanged += ComboDevice1_SelectionChanged;
            comboDevice2.SelectionChanged += ComboDevice2_SelectionChanged;
            comboDevice3.SelectionChanged += ComboDevice3_SelectionChanged;

            // Tunnel KeyDown — Space is intercepted before any child button can consume it.
            // KeyUp and fallback OnKeyDown/OnKeyUp are handled via overrides below.
            AddHandler(InputElement.KeyDownEvent, Window_PreviewKeyDown, RoutingStrategies.Tunnel);

            txtDelay1.KeyDown += TxtDelay_KeyDown;
            txtDelay2.KeyDown += TxtDelay_KeyDown;
            txtDelay3.KeyDown += TxtDelay_KeyDown;
            Deactivated += (_, _) => _spacebarDown = false;
            LostFocus += (_, _) => _spacebarDown = false;

            _journal.RecoverIfDirty(SetSystemDefaultAudioDevice, out var recoveredPlayer);
            if (recoveredPlayer != null)
            {
                _ = _mediaPlayerSyncService.RestoreRecoveredPlayerAndResetAsync(
                    recoveredPlayer.Pid,
                    recoveredPlayer.PlayerType,
                    recoveredPlayer.OffsetMs,
                    recoveredPlayer.ViaHttp);
            }
            SwitchToInternalSpeakersOnStartup();
            LoadAudioDevices();

            // Initialize Auto-Sync Services (Milestone 2)
            _mediaPlayerSyncService.OnSyncStatusChanged += OnMediaSyncStatusChanged;
            _mediaPlayerSyncService.OnPlayerSynced += OnMediaPlayerSynced;
            _mediaPlayerSyncService.OnPlayerSyncCleared += OnMediaPlayerSyncCleared;

            _browserSyncServer.Start(48888);
            App.WakeupRequested += OnAppWakeupRequested;

            // Periodic auto-sync timer for desktop media players (VLC, PotPlayer, MPC-HC, MPV)
            _mediaPlayerWatcherTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _mediaPlayerWatcherTimer.Tick += async (_, _) =>
            {
                try
                {
                    if (!_isClosing && isStreaming && globalOffsetMs > 0 && _mediaPlayerSyncService.IsAutoSyncEnabled)
                    {
                        await _mediaPlayerSyncService.TrySyncActivePlayersAsync(globalOffsetMs);
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.LogError("MediaPlayerWatcherTimer", ex);
                }
            };
            // Timer starts only when streaming starts, saving system resources when idle
            // _mediaPlayerWatcherTimer.Start();

            _healthLogTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
            _healthLogTimer.Tick += (_, _) => SafeRun("HealthLogTimer", LogStreamHealthSnapshot);

            // Lock initial window width to 470 so Column 1 (450px) is clipped off-screen until opened
            this.MaxWidth = 470.0;
        }

        protected override void OnOpened(EventArgs e)
        {
            base.OnOpened(e);
            if (Design.IsDesignMode) return;
            HookWndProc();
            ApplyDarkTitleBar();
        }

        private void HookWndProc()
        {
            var handle = this.TryGetPlatformHandle();
            if (handle == null || handle.Handle == IntPtr.Zero) return;

            if (_isSubclassed && _hwnd == handle.Handle) return;
            if (_isSubclassed)
            {
                UnhookWndProc();
            }

            _hwnd = handle.Handle;
            _selfGcHandle = GCHandle.Alloc(this, GCHandleType.Weak);
            if (SetWindowSubclass(_hwnd, s_subclassProc, (UIntPtr)SubclassId, (UIntPtr)(IntPtr)_selfGcHandle))
            {
                _isSubclassed = true;
            }
            else
            {
                if (_selfGcHandle.IsAllocated) _selfGcHandle.Free();
                _selfGcHandle = default;
            }
        }

        private void UnhookWndProc()
        {
            if (_isSubclassed && _hwnd != IntPtr.Zero)
            {
                try { RemoveWindowSubclass(_hwnd, s_subclassProc, (UIntPtr)SubclassId); } catch { }
                _isSubclassed = false;
            }
            _hwnd = IntPtr.Zero;
            if (_selfGcHandle.IsAllocated)
            {
                try { _selfGcHandle.Free(); } catch { }
                _selfGcHandle = default;
            }
        }

        private static IntPtr WndProcSubclassStatic(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, UIntPtr dwRefData)
        {
            try
            {
                MainWindow? window = null;
                if (dwRefData != UIntPtr.Zero)
                {
                    var handle = GCHandle.FromIntPtr((IntPtr)dwRefData);
                    if (handle.IsAllocated)
                    {
                        window = handle.Target as MainWindow;
                    }
                }

                if (uMsg == WM_NCDESTROY)
                {
                    try { RemoveWindowSubclass(hWnd, s_subclassProc, uIdSubclass); } catch { }
                    if (window != null)
                    {
                        window._isSubclassed = false;
                        window._hwnd = IntPtr.Zero;
                        if (window._selfGcHandle.IsAllocated)
                        {
                            try { window._selfGcHandle.Free(); } catch { }
                            window._selfGcHandle = default;
                        }
                    }
                    return DefSubclassProc(hWnd, uMsg, wParam, lParam);
                }

                if (uMsg == WM_DEVICECHANGE && window != null && !window._isClosing)
                {
                    window.ScheduleDeviceChangeRefresh();
                }
                else if (uMsg == WM_POWERBROADCAST && window != null && !window._isClosing)
                {
                    long pw = wParam.ToInt64();
                    ThreadPool.QueueUserWorkItem(static code => AppLogger.Log($"[Power] WM_POWERBROADCAST wParam=0x{(long)code!:X}"), pw);
                }
            }
            catch (Exception ex)
            {
                AppLogger.LogError("WndProcSubclass", ex);
            }
            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        private void ScheduleDeviceChangeRefresh()
        {
            try
            {
                if (_isClosing) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (_isClosing) return;
                    if (debounceTimer == null)
                    {
                        debounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                        debounceTimer.Tick += (s, args) => SafeRun("debounceTimer.Tick", () =>
                        {
                            debounceTimer?.Stop();
                            if (_isClosing) return;
                            if (isStreaming)
                            {
                                _ = HandleDeviceChangeWhileStreamingAsync();
                            }
                            else
                            {
                                LoadAudioDevices();
                            }
                        });
                    }
                    debounceTimer.Stop();
                    debounceTimer.Start();
                });
            }
            catch (Exception ex)
            {
                AppLogger.LogError("ScheduleDeviceChangeRefresh", ex);
            }
        }

        private void ApplyDarkTitleBar()
        {
            try
            {
                if (_hwnd != IntPtr.Zero)
                {
                    int useImmersiveDarkMode = 1;
                    int hr = DwmSetWindowAttribute(_hwnd, 20, ref useImmersiveDarkMode, sizeof(int));
                    if (hr != 0)
                    {
                        DwmSetWindowAttribute(_hwnd, 19, ref useImmersiveDarkMode, sizeof(int));
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.LogError("ApplyDarkTitleBar", ex);
            }
        }

        private void ShowWarning(string message, string title = "Warning")
        {
            AppLogger.Log($"[Warning] {title}: {message}");
            if (_isClosing || _isShowingDialog || !Dispatcher.UIThread.CheckAccess()) return;
            _spacebarDown = false;
            _isShowingDialog = true;
            try
            {
                MessageBoxW(_hwnd, message, title, MB_OK | MB_ICONWARNING);
            }
            catch (Exception ex)
            {
                AppLogger.LogError("ShowWarning", ex);
            }
            finally
            {
                _isShowingDialog = false;
            }
        }

        private void ShowError(string message, string title = "Error")
        {
            AppLogger.Log($"[ErrorDialog] {title}: {message}");
            if (_isClosing || _isShowingDialog || !Dispatcher.UIThread.CheckAccess()) return;
            _spacebarDown = false;
            _isShowingDialog = true;
            try
            {
                MessageBoxW(_hwnd, message, title, MB_OK | MB_ICONERROR);
            }
            catch (Exception ex)
            {
                AppLogger.LogError("ShowError", ex);
            }
            finally
            {
                _isShowingDialog = false;
            }
        }

        private void InitializeTrayIcon()
        {
            try
            {
                _trayIcon = new TrayIcon
                {
                    ToolTipText = "Sound Pair",
                    IsVisible = false
                };

                if (this.Icon != null)
                {
                    _trayIcon.Icon = this.Icon;
                }

                var menu = new NativeMenu();
                var openItem = new NativeMenuItem("Open");
                openItem.Click += (s, e) => SafeRun("TrayOpen", RestoreFromTray);
                var exitItem = new NativeMenuItem("Exit");
                exitItem.Click += (s, e) => SafeRun("TrayExit", () =>
                {
                    if (!_isClosing) Close();
                });

                menu.Items.Add(openItem);
                menu.Items.Add(exitItem);

                _trayIcon.Menu = menu;
                _trayIcon.Clicked += (s, e) => SafeRun("TrayClicked", RestoreFromTray);
            }
            catch (Exception ex)
            {
                AppLogger.LogError("InitializeTrayIcon", ex);
            }
        }

        private void OnAppWakeupRequested() => SafeRun("OnAppWakeupRequested", RestoreFromTray);

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);
            if (_isClosing) return;
            if (change.Property == WindowStateProperty)
            {
                if (WindowState == WindowState.Minimized)
                {
                    _spacebarDown = false;
                    StopDrop();
                    StopCalAudio();
                    if (_isPanelAnimating)
                    {
                        _panelAnimGen++;
                        _isPanelAnimating = false;
                        if (_panelAnimOpening)
                        {
                            this.Width = 920.0;
                            this.MinWidth = 920.0;
                            this.MaxWidth = 920.0;
                            borderSidePanel.Opacity = 1.0;
                            if (borderSidePanel.RenderTransform is TranslateTransform trans) trans.X = 0.0;
                        }
                        else
                        {
                            CloseSidePanel(true);
                        }
                    }
                    this.Hide();
                    if (_trayIcon != null)
                    {
                        _trayIcon.IsVisible = true;
                    }
                }
            }
        }

        private void RestoreFromTray()
        {
            if (_isClosing) return;
            try
            {
                if (!this.IsVisible)
                {
                    this.Show();
                }
                if (this.WindowState == WindowState.Minimized)
                {
                    this.WindowState = WindowState.Normal;
                }
                this.Activate();
                if (_trayIcon != null)
                {
                    _trayIcon.IsVisible = false;
                }
            }
            catch (Exception ex)
            {
                AppLogger.LogError("RestoreFromTray", ex);
            }
        }

        #region Device Profiles (Memory)

        private void SaveDeviceProfile(string deviceName, int latencyMs) => _profileService.SaveDeviceProfile(deviceName, latencyMs);
        private void SaveDeviceDelay(string deviceName, int delayMs) => _profileService.SaveDeviceDelay(deviceName, delayMs);
        private int? GetSavedDeviceDelay(string? rawDeviceName) => _profileService.GetSavedDeviceDelay(rawDeviceName);
        private void ClearDeviceProfile(string deviceName) => _profileService.ClearDeviceProfile(deviceName);
        private int? GetSavedProfileLatency(string? rawDeviceName) => _profileService.GetSavedProfileLatency(rawDeviceName);

        private static string SafeFriendlyName(MMDevice? dev)
        {
            if (dev == null) return "Unknown Device";
            try { return dev.FriendlyName; } catch { return "Disconnected Device"; }
        }

        private void TryAutoLoadProfilesForActiveDevices(bool forceEvenIfStreaming = false)
        {
            if ((isStreaming && !forceEvenIfStreaming) || isInitialLoad || _isDropping) return;

            var dev1 = GetDeviceFromCombo(comboDevice1);
            var dev2 = GetDeviceFromCombo(comboDevice2);
            var dev3 = GetDeviceFromCombo(comboDevice3);

            string? name1 = dev1 != null ? SafeFriendlyName(dev1) : null;
            string? name2 = dev2 != null ? SafeFriendlyName(dev2) : null;
            string? name3 = dev3 != null ? SafeFriendlyName(dev3) : null;

            int? d1 = name1 != null ? GetSavedDeviceDelay(name1) : null;
            int? d2 = name2 != null ? GetSavedDeviceDelay(name2) : null;
            int? d3 = name3 != null ? GetSavedDeviceDelay(name3) : null;

            int? l1 = name1 != null ? GetSavedProfileLatency(name1) : null;
            int? l2 = name2 != null ? GetSavedProfileLatency(name2) : null;
            int? l3 = name3 != null ? GetSavedProfileLatency(name3) : null;

            var valid = new List<int>();
            if (l1.HasValue) valid.Add(l1.Value);
            if (l2.HasValue) valid.Add(l2.Value);
            if (l3.HasValue) valid.Add(l3.Value);

            int profDelay1 = 0, profDelay2 = 0, profDelay3 = 0;
            if (valid.Count >= 2)
            {
                int maxLat = valid.Max();
                profDelay1 = l1.HasValue ? Math.Max(0, maxLat - l1.Value) : 0;
                profDelay2 = l2.HasValue ? Math.Max(0, maxLat - l2.Value) : 0;
                profDelay3 = l3.HasValue ? Math.Max(0, maxLat - l3.Value) : 0;
            }

            if (d1.HasValue || d2.HasValue || d3.HasValue)
            {
                int delay1 = d1 ?? profDelay1;
                int delay2 = d2 ?? profDelay2;
                int delay3 = d3 ?? profDelay3;

                SetSlotDelay(1, delay1, applyIfStreaming: false);
                SetSlotDelay(2, delay2, applyIfStreaming: false);
                SetSlotDelay(3, delay3, applyIfStreaming: false);
                RecalculateGlobalOffsetFromSlots();

                if (lblStatus != null)
                {
                    lblStatus.Text = $"Status: Loaded saved delays (Slot 1: {delay1}ms, Slot 2: {delay2}ms, Slot 3: {delay3}ms)";
                    lblStatus.Foreground = Brushes.LightGreen;
                }
                UpdateCalibrationDisplayForCurrentSlot();
                return;
            }

            if (valid.Count >= 2)
            {
                int maxLat = valid.Max();
                UpdateGlobalOffset(maxLat);

                SetSlotDelay(1, profDelay1, applyIfStreaming: false);
                SetSlotDelay(2, profDelay2, applyIfStreaming: false);
                SetSlotDelay(3, profDelay3, applyIfStreaming: false);

                if (lblStatus != null)
                {
                    lblStatus.Text = $"Status: Balanced delays from saved profiles (Max: {maxLat} ms)";
                    lblStatus.Foreground = Brushes.LightGreen;
                }
            }
            else if (valid.Count == 1)
            {
                int singleLat = valid[0];
                UpdateGlobalOffset(singleLat);

                SetSlotDelay(1, 0, applyIfStreaming: false);
                SetSlotDelay(2, 0, applyIfStreaming: false);
                SetSlotDelay(3, 0, applyIfStreaming: false);

                if (lblStatus != null)
                {
                    lblStatus.Text = $"Status: Loaded saved profile ({singleLat} ms)";
                    lblStatus.Foreground = Brushes.LightGreen;
                }
            }
            else
            {
                UpdateGlobalOffset(0);
                SetSlotDelay(1, 0, applyIfStreaming: false);
                SetSlotDelay(2, 0, applyIfStreaming: false);
                SetSlotDelay(3, 0, applyIfStreaming: false);
            }

            UpdateCalibrationDisplayForCurrentSlot();
        }

        #endregion

        #region Default Device Management

        private static bool IsVbCable(MMDevice? dev)
        {
            if (dev == null) return false;
            string name = dev.FriendlyName;
            return name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase);
        }

        private static MMDevice? FindInternalSpeakersDevice(IEnumerable<MMDevice> devices)
        {
            MMDevice? fallback = null;

            foreach (var dev in devices)
            {
                if (dev == null) continue;
                string name = dev.FriendlyName;

                if (IsVbCable(dev)) continue;
                if (AudioEngineService.IsWirelessDevice(dev)) continue;

                // Priority 1: Built-in laptop speakers
                if (name.Contains("Speaker", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Internal", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Built-in", StringComparison.OrdinalIgnoreCase))
                {
                    return dev;
                }

                // Priority 2: Standard internal audio hardware chipset
                if (fallback == null && (
                    name.Contains("Senary", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Realtek", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("High Definition Audio", StringComparison.OrdinalIgnoreCase)))
                {
                    fallback = dev;
                }
            }

            return fallback;
        }

        private void SwitchToInternalSpeakersOnStartup()
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                using var defaultDev = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                using var endpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);

                if (defaultDev != null && !IsVbCable(defaultDev))
                {
                    originalDefaultDeviceId = defaultDev.ID;
                }

                var endpointList = new List<MMDevice>(endpoints.Count);
                try
                {
                    for (int i = 0; i < endpoints.Count; i++)
                    {
                        endpointList.Add(endpoints[i]);
                    }

                    var speakerDev = FindInternalSpeakersDevice(endpointList);
                    if (speakerDev != null)
                    {
                        if (defaultDev != null && string.Equals(defaultDev.ID, speakerDev.ID, StringComparison.OrdinalIgnoreCase))
                        {
                            didChangeDefaultDevice = false;
                            Debug.WriteLine($"[Default Device] Already set to internal speakers: {speakerDev.FriendlyName}");
                        }
                        else
                        {
                            if (SetSystemDefaultAudioDevice(speakerDev.ID))
                            {
                                didChangeDefaultDevice = true;
                                _journal.RecordDefaultDeviceChange(originalDefaultDeviceId, true);
                                Debug.WriteLine($"[Default Device] Auto-selected internal speakers: {speakerDev.FriendlyName} (will restore on close)");
                            }
                        }
                    }
                }
                finally
                {
                    foreach (var d in endpointList)
                    {
                        try { d.Dispose(); } catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Default Device Switch Error] {ex.Message}");
            }
        }

        public void RestoreOriginalDefaultDevice()
        {
            try
            {
                if (didChangeDefaultDevice && !string.IsNullOrEmpty(originalDefaultDeviceId))
                {
                    SetSystemDefaultAudioDevice(originalDefaultDeviceId);
                    didChangeDefaultDevice = false;
                    Debug.WriteLine($"[Default Device] Restored original system playback device: {originalDefaultDeviceId}");
                }
                _journal.ClearAll();
            }
            catch { }
        }

        public static bool SetSystemDefaultAudioDevice(string deviceId)
        {
            object? rawPolicyConfig = null;
            try
            {
                rawPolicyConfig = new PolicyConfigClient();
                var policyConfig = (IPolicyConfig)rawPolicyConfig;
                policyConfig.SetDefaultEndpoint(deviceId, Role.Multimedia);
                policyConfig.SetDefaultEndpoint(deviceId, Role.Console);
                policyConfig.SetDefaultEndpoint(deviceId, Role.Communications);
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (rawPolicyConfig != null)
                {
                    try { Marshal.ReleaseComObject(rawPolicyConfig); } catch { }
                }
            }
        }

        #endregion

        private (int delayMs, float volFactor, bool isHardwareBound) GetSlotConfig(int slotIndex) => slotIndex switch
        {
            1 => (delay1Ms, (float)(sliderVol1.Value / 100.0), boundDevice1 != null),
            2 => (delay2Ms, (float)(sliderVol2.Value / 100.0), boundDevice2 != null),
            3 => (delay3Ms, (float)(sliderVol3.Value / 100.0), boundDevice3 != null),
            _ => (0, 1.0f, false)
        };

        private void ApplySavedEngineSettings()
        {
            if (_audioEngine == null || _settingsService == null) return;
            _audioEngine.DisableMmcssPriority = _settingsService.DisableMmcssPriority;
            _audioEngine.AutoIsolateStalledWireless = _settingsService.AutoIsolateStalledWireless;

            _isApplyingSavedSettings = true;
            try
            {
                if (chkDisableMmcss != null) chkDisableMmcss.IsChecked = _settingsService.DisableMmcssPriority;
                if (chkAutoIsolateFarHeadset != null) chkAutoIsolateFarHeadset.IsChecked = _settingsService.AutoIsolateStalledWireless;
            }
            finally
            {
                _isApplyingSavedSettings = false;
            }
        }

        private async Task HandleDeviceChangeWhileStreamingAsync(bool resetRecoveryAttempts = true)
        {
            if (_isClosing || !isStreaming) return;

            var targets = new List<AudioEngineService.SlotRecoveryTarget>(3);
            for (int slot = 1; slot <= 3; slot++)
            {
                var cb = slot switch { 1 => comboDevice1, 2 => comboDevice2, _ => comboDevice3 };
                var dev = GetDeviceFromCombo(cb);
                if (dev == null) continue;
                var cfg = GetSlotConfig(slot);
                targets.Add(new AudioEngineService.SlotRecoveryTarget
                {
                    SlotIndex = slot,
                    DeviceId = dev.ID,
                    DeviceName = SafeFriendlyName(dev),
                    DelayMs = cfg.delayMs,
                    VolumeFactor = cfg.volFactor,
                    IsHardwareBound = cfg.isHardwareBound
                });
            }

            if (targets.Count == 0) return;
            await _audioEngine.HandleDeviceChangeWhileStreamingAsync(targets, resetRecoveryAttempts);
        }

        private void BindRestoredDeviceById(int slotIndex, string deviceId)
        {
            if (_isClosing || !isStreaming || string.IsNullOrEmpty(deviceId) || slotIndex < 1 || slotIndex > 3) return;
            MMDevice? dev = null;
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                dev = enumerator.GetDevice(deviceId);
                if (dev != null && dev.State == DeviceState.Active)
                {
                    var activeDev = dev;
                    dev = null;
                    if (slotIndex == 1) BindDevice1(activeDev);
                    else if (slotIndex == 2) BindDevice2(activeDev);
                    else if (slotIndex == 3) BindDevice3(activeDev);
                }
            }
            catch (Exception ex)
            {
                AppLogger.LogError($"BindRestoredDeviceById Slot {slotIndex}", ex);
            }
            finally
            {
                try { dev?.Dispose(); } catch { }
            }
        }

        private void OnEngineSlotAutoPaused(int slotIndex, string deviceName, string reason)
        {
            if (_isClosing || !isStreaming) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (_isClosing || !isStreaming) return;
                UpdateSlotPauseButtonUI(slotIndex, isPaused: true, isAutoPaused: true);
                if (lblStatus != null)
                {
                    lblStatus.Text = $"Status: Slot {slotIndex} auto-paused ({deviceName} {reason}) — near headset protected";
                    lblStatus.Foreground = Brushes.Orange;
                }
            });
        }

        private void OnEngineSlotRestored(int slotIndex, string deviceId, string deviceName, bool isAutoResume)
        {
            if (_isClosing) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (_isClosing || !isStreaming) return;
                BindRestoredDeviceById(slotIndex, deviceId);
                UpdateSlotPauseButtonUI(slotIndex, isPaused: false, isAutoPaused: false);
                if (lblStatus != null)
                {
                    lblStatus.Text = isAutoResume
                        ? $"Status: Slot {slotIndex} auto-resumed on {deviceName}"
                        : $"Status: Slot {slotIndex} reconnected on {deviceName}";
                    lblStatus.Foreground = Brushes.LightGreen;
                }
            });
        }

        private void LogStreamHealthSnapshot()
        {
            if (_isClosing || !isStreaming) return;
            try
            {
                using var proc = Process.GetCurrentProcess();
                proc.Refresh();
                var uptime = DateTime.UtcNow - _streamStartUtc;
                double wsMb = proc.WorkingSet64 / (1024.0 * 1024.0);
                double cpuSec = proc.TotalProcessorTime.TotalSeconds;
                int handles = proc.HandleCount;
                int threads = 0;
                var procThreads = proc.Threads;
                try
                {
                    threads = procThreads.Count;
                }
                finally
                {
                    foreach (ProcessThread pt in procThreads)
                    {
                        try { pt.Dispose(); } catch { }
                    }
                }
                string slots = _audioEngine.GetDiagnosticSummary();
                AppLogger.Log($"[Health] Up={(int)uptime.TotalMinutes}m{uptime.Seconds:D2}s CPU={cpuSec:F1}s WS={wsMb:F0}MB Handles={handles} Threads={threads} NoMmcss={_audioEngine.DisableMmcssPriority} Slots=[{slots}]");
            }
            catch { }
        }

        // --- Hardware Device Binding Methods ---

        private void ReleaseBoundDevice(ref MMDevice? bound, AudioEndpointVolumeNotificationDelegate handler)
        {
            if (bound == null) return;
            var old = bound;
            bound = null;
            try { old.AudioEndpointVolume.OnVolumeNotification -= handler; } catch { }
            if (!_cachedDevices.Contains(old))
            {
                try { old.Dispose(); } catch { }
            }
        }

        private void UnbindAllDevices()
        {
            ReleaseBoundDevice(ref boundDevice1, OnDevice1VolumeChanged);
            ReleaseBoundDevice(ref boundDevice2, OnDevice2VolumeChanged);
            ReleaseBoundDevice(ref boundDevice3, OnDevice3VolumeChanged);
        }

        private void BindDevice1(MMDevice? newDevice)
        {
            if (!ReferenceEquals(boundDevice1, newDevice))
            {
                ReleaseBoundDevice(ref boundDevice1, OnDevice1VolumeChanged);
                boundDevice1 = newDevice;
            }
            if (boundDevice1 != null)
            {
                try
                {
                    _isSyncingVolume1 = true;
                    sliderVol1.Value = boundDevice1.AudioEndpointVolume.MasterVolumeLevelScalar * 100;
                    lblVol1Val.Text = $"{(int)Math.Round(sliderVol1.Value)}%";
                    boundDevice1.AudioEndpointVolume.OnVolumeNotification += OnDevice1VolumeChanged;
                }
                catch { }
                finally { _isSyncingVolume1 = false; }
            }
            if (!_isLoadingDevices)
            {
                TryAutoLoadProfilesForActiveDevices();
                if (isVisualCalibrating) StartCalAudioForCurrentSlot();
            }
        }

        private void BindDevice2(MMDevice? newDevice)
        {
            if (!ReferenceEquals(boundDevice2, newDevice))
            {
                ReleaseBoundDevice(ref boundDevice2, OnDevice2VolumeChanged);
                boundDevice2 = newDevice;
            }
            if (boundDevice2 != null)
            {
                try
                {
                    _isSyncingVolume2 = true;
                    sliderVol2.Value = boundDevice2.AudioEndpointVolume.MasterVolumeLevelScalar * 100;
                    lblVol2Val.Text = $"{(int)Math.Round(sliderVol2.Value)}%";
                    boundDevice2.AudioEndpointVolume.OnVolumeNotification += OnDevice2VolumeChanged;
                }
                catch { }
                finally { _isSyncingVolume2 = false; }
            }
            if (!_isLoadingDevices)
            {
                TryAutoLoadProfilesForActiveDevices();
                if (isVisualCalibrating) StartCalAudioForCurrentSlot();
            }
        }

        private void BindDevice3(MMDevice? newDevice)
        {
            if (!ReferenceEquals(boundDevice3, newDevice))
            {
                ReleaseBoundDevice(ref boundDevice3, OnDevice3VolumeChanged);
                boundDevice3 = newDevice;
            }
            if (boundDevice3 != null)
            {
                try
                {
                    _isSyncingVolume3 = true;
                    sliderVol3.Value = boundDevice3.AudioEndpointVolume.MasterVolumeLevelScalar * 100;
                    lblVol3Val.Text = $"{(int)Math.Round(sliderVol3.Value)}%";
                    boundDevice3.AudioEndpointVolume.OnVolumeNotification += OnDevice3VolumeChanged;
                }
                catch { }
                finally { _isSyncingVolume3 = false; }
            }
            if (!_isLoadingDevices)
            {
                TryAutoLoadProfilesForActiveDevices();
                if (isVisualCalibrating) StartCalAudioForCurrentSlot();
            }
        }

        private void HandleHardwareVolumeNotification(
            AudioVolumeNotificationData data,
            ref long lastUserChangeTsField,
            Slider slider,
            TextBlock label)
        {
            long lastUserChangeTs = Volatile.Read(ref lastUserChangeTsField);
            long elapsedMs = (Stopwatch.GetTimestamp() - lastUserChangeTs) * 1000 / Stopwatch.Frequency;
            if (elapsedMs < 600 || _isClosing) return;

            int slot = slider == sliderVol1 ? 1 : slider == sliderVol2 ? 2 : 3;
            double postedNewVol = data.MasterVolume * 100.0;

            Dispatcher.UIThread.Post(() =>
            {
                if (_isClosing) return;
                long latestUserTs = slot == 1
                    ? Volatile.Read(ref _lastUserVol1ChangeTime)
                    : slot == 2
                        ? Volatile.Read(ref _lastUserVol2ChangeTime)
                        : Volatile.Read(ref _lastUserVol3ChangeTime);
                if ((Stopwatch.GetTimestamp() - latestUserTs) * 1000 / Stopwatch.Frequency < 600) return;

                try
                {
                    if (Math.Abs(slider.Value - postedNewVol) > 0.5)
                    {
                        SetSyncingVolumeFlag(slot, true);
                        try
                        {
                            slider.Value = postedNewVol;
                            label.Text = $"{(int)Math.Round(postedNewVol)}%";
                            ApplySystemAndAppVolumes();
                        }
                        finally { SetSyncingVolumeFlag(slot, false); }
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.LogError($"OnDevice{slot}VolumeChanged", ex);
                }
            });
        }

        private void SetSyncingVolumeFlag(int slot, bool value)
        {
            if (slot == 1) _isSyncingVolume1 = value;
            else if (slot == 2) _isSyncingVolume2 = value;
            else _isSyncingVolume3 = value;
        }

        private void OnDevice1VolumeChanged(AudioVolumeNotificationData data)
            => HandleHardwareVolumeNotification(data, ref _lastUserVol1ChangeTime, sliderVol1, lblVol1Val);

        private void OnDevice2VolumeChanged(AudioVolumeNotificationData data)
            => HandleHardwareVolumeNotification(data, ref _lastUserVol2ChangeTime, sliderVol2, lblVol2Val);

        private void OnDevice3VolumeChanged(AudioVolumeNotificationData data)
            => HandleHardwareVolumeNotification(data, ref _lastUserVol3ChangeTime, sliderVol3, lblVol3Val);

        /// <summary>
        /// Safely executes a UI action, catching and logging any unexpected exception so the app never crashes.
        /// </summary>
        private static void SafeRun(string actionName, Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                AppLogger.LogError(actionName, ex);
            }
        }

        private void RecordSlotComboSelection(int slotIdx, ComboBox cb)
        {
            if (_isLoadingDevices) return;
            var dev = GetDeviceFromCombo(cb);
            if (dev != null)
            {
                try { _slotDesiredDeviceIds[slotIdx] = dev.ID; } catch { _slotDesiredDeviceIds[slotIdx] = null; }
                _slotDesiredDeviceNames[slotIdx] = SafeFriendlyName(dev);
            }
            else
            {
                _slotDesiredDeviceIds[slotIdx] = null;
                _slotDesiredDeviceNames[slotIdx] = null;
            }
        }

        private void ComboDevice1_SelectionChanged(object? sender, SelectionChangedEventArgs e) => SafeRun("ComboDevice1_SelectionChanged", () => { RecordSlotComboSelection(0, comboDevice1); BindDevice1(GetDeviceFromCombo(comboDevice1)); });
        private void ComboDevice2_SelectionChanged(object? sender, SelectionChangedEventArgs e) => SafeRun("ComboDevice2_SelectionChanged", () => { RecordSlotComboSelection(1, comboDevice2); BindDevice2(GetDeviceFromCombo(comboDevice2)); });
        private void ComboDevice3_SelectionChanged(object? sender, SelectionChangedEventArgs e) => SafeRun("ComboDevice3_SelectionChanged", () => { RecordSlotComboSelection(2, comboDevice3); BindDevice3(GetDeviceFromCombo(comboDevice3)); });

        private void LoadAudioDevices()
        {
            if (_isClosing || isStreaming || _isStartStopBusy) return;
            _isLoadingDevices = true;
            bool selectionHandlersAttached = false;
            try
            {
                var curDev1 = GetDeviceFromCombo(comboDevice1);
                var curDev2 = GetDeviceFromCombo(comboDevice2);
                var curDev3 = GetDeviceFromCombo(comboDevice3);

                string? selectedId1 = curDev1 != null ? SafeDeviceId(curDev1) : _slotDesiredDeviceIds[0];
                string? selectedId2 = curDev2 != null ? SafeDeviceId(curDev2) : _slotDesiredDeviceIds[1];
                string? selectedId3 = curDev3 != null ? SafeDeviceId(curDev3) : _slotDesiredDeviceIds[2];

                string? selectedName1 = (curDev1 != null ? SafeFriendlyName(curDev1) : null)
                    ?? DeviceProfileService.GetPureDeviceName(comboDevice1.SelectedItem?.ToString())
                    ?? _slotDesiredDeviceNames[0];
                string? selectedName2 = (curDev2 != null ? SafeFriendlyName(curDev2) : null)
                    ?? DeviceProfileService.GetPureDeviceName(comboDevice2.SelectedItem?.ToString())
                    ?? _slotDesiredDeviceNames[1];
                string? selectedName3 = (curDev3 != null ? SafeFriendlyName(curDev3) : null)
                    ?? DeviceProfileService.GetPureDeviceName(comboDevice3.SelectedItem?.ToString())
                    ?? _slotDesiredDeviceNames[2];

                comboDevice1.SelectionChanged -= ComboDevice1_SelectionChanged;
                comboDevice2.SelectionChanged -= ComboDevice2_SelectionChanged;
                comboDevice3.SelectionChanged -= ComboDevice3_SelectionChanged;

                UnbindAllDevices();

                var items1 = new List<string> { "-- Disabled / Blank --" };
                var items2 = new List<string> { "-- Disabled / Blank --" };
                var items3 = new List<string> { "-- Disabled / Blank --" };

                foreach (var d in _cachedDevices)
                {
                    try { d.Dispose(); } catch { }
                }
                _cachedDevices.Clear();

                using var enumerator = new MMDeviceEnumerator();
                using var endpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);

                for (int i = 0; i < endpoints.Count; i++)
                {
                    var dev = endpoints[i];
                    try
                    {
                        string name = dev.FriendlyName;
                        int idx = _cachedDevices.Count;
                        _cachedDevices.Add(dev);
                        string itemText = $"[{idx}] {name}";
                        items1.Add(itemText);
                        items2.Add(itemText);
                        items3.Add(itemText);
                    }
                    catch
                    {
                        try { dev.Dispose(); } catch { }
                    }
                }

                comboDevice1.ItemsSource = items1;
                comboDevice2.ItemsSource = items2;
                comboDevice3.ItemsSource = items3;

                comboDevice1.SelectionChanged += ComboDevice1_SelectionChanged;
                comboDevice2.SelectionChanged += ComboDevice2_SelectionChanged;
                comboDevice3.SelectionChanged += ComboDevice3_SelectionChanged;
                selectionHandlersAttached = true;

                SelectDeviceByIdOrName(0, comboDevice1, selectedId1, selectedName1, _cachedDevices, isInitialLoad && _cachedDevices.Count > 0 ? 1 : 0);
                SelectDeviceByIdOrName(1, comboDevice2, selectedId2, selectedName2, _cachedDevices, 0);
                SelectDeviceByIdOrName(2, comboDevice3, selectedId3, selectedName3, _cachedDevices, 0);

                isInitialLoad = false;
                _isLoadingDevices = false;
                TryAutoLoadProfilesForActiveDevices();
                if (isVisualCalibrating) StartCalAudioForCurrentSlot();
            }
            catch (Exception ex)
            {
                AppLogger.LogError("LoadAudioDevices", ex);
                if (lblStatus != null)
                {
                    lblStatus.Text = $"Status: Audio device refresh error ({ex.Message})";
                    lblStatus.Foreground = Brushes.Orange;
                }
            }
            finally
            {
                if (!selectionHandlersAttached)
                {
                    comboDevice1.SelectionChanged += ComboDevice1_SelectionChanged;
                    comboDevice2.SelectionChanged += ComboDevice2_SelectionChanged;
                    comboDevice3.SelectionChanged += ComboDevice3_SelectionChanged;
                }
                _isLoadingDevices = false;
            }
        }

        private static string? SafeDeviceId(MMDevice? dev)
        {
            if (dev == null) return null;
            try { return dev.ID; } catch { return null; }
        }

        private void SelectDeviceByIdOrName(int slotIdx, ComboBox cb, string? targetId, string? targetName, List<MMDevice> activeDevices, int defaultIdx)
        {
            if (!string.IsNullOrEmpty(targetId))
            {
                for (int i = 0; i < activeDevices.Count; i++)
                {
                    if (string.Equals(SafeDeviceId(activeDevices[i]), targetId, StringComparison.OrdinalIgnoreCase))
                    {
                        cb.SelectedIndex = i + 1;
                        _slotDesiredDeviceIds[slotIdx] = SafeDeviceId(activeDevices[i]);
                        _slotDesiredDeviceNames[slotIdx] = SafeFriendlyName(activeDevices[i]);
                        return;
                    }
                }
            }

            if (targetName != null)
            {
                for (int i = 0; i < activeDevices.Count; i++)
                {
                    if (SafeFriendlyName(activeDevices[i]) == targetName)
                    {
                        cb.SelectedIndex = i + 1;
                        _slotDesiredDeviceIds[slotIdx] = SafeDeviceId(activeDevices[i]);
                        _slotDesiredDeviceNames[slotIdx] = SafeFriendlyName(activeDevices[i]);
                        return;
                    }
                }
            }

            if (cb.ItemsSource is IList<string> list && list.Count > defaultIdx)
            {
                cb.SelectedIndex = defaultIdx;
                if (defaultIdx > 0 && defaultIdx - 1 < activeDevices.Count)
                {
                    _slotDesiredDeviceIds[slotIdx] = SafeDeviceId(activeDevices[defaultIdx - 1]);
                    _slotDesiredDeviceNames[slotIdx] = SafeFriendlyName(activeDevices[defaultIdx - 1]);
                }
            }
            else
            {
                cb.SelectedIndex = 0;
            }
            // Preserve _slotDesiredDeviceIds[slotIdx] / _slotDesiredDeviceNames[slotIdx] if a device temporarily disappeared so it auto-reselects on reconnect
        }

        private MMDevice? GetDeviceFromCombo(ComboBox cb)
        {
            if (cb.SelectedIndex <= 0 || (cb.SelectedIndex - 1) >= _cachedDevices.Count) return null;
            return _cachedDevices[cb.SelectedIndex - 1];
        }

        #region Visual Calibration Studio (Ball Drop & Spacebar)

        // Master Global Calibration side panel trigger
        private void BtnGlobalCalibrate_Click(object? sender, RoutedEventArgs e) => SafeRun("BtnGlobalCalibrate_Click", () => OpenSidePanelForSlot(0));

        // Per-slot Pause / Resume button handlers
        private void BtnPauseSlot1_Click(object? sender, RoutedEventArgs e) => SafeRun("BtnPauseSlot1_Click", () => ToggleSlotPause(1));
        private void BtnPauseSlot2_Click(object? sender, RoutedEventArgs e) => SafeRun("BtnPauseSlot2_Click", () => ToggleSlotPause(2));
        private void BtnPauseSlot3_Click(object? sender, RoutedEventArgs e) => SafeRun("BtnPauseSlot3_Click", () => ToggleSlotPause(3));

        /// <summary>
        /// Toggles the streaming state of an individual slot between Paused and Active.
        /// When Paused: audio frames to this headset immediately cease, halting Bluetooth packet transmission
        /// and preventing ARQ packet retries from starving the other active headset during a phone call.
        /// When Resumed: residual audio is flushed and exact calibrated sync padding is injected, guaranteeing Zero Drift.
        /// </summary>
        private void ToggleSlotPause(int slotIndex)
        {
            if (_isClosing || !isStreaming || _isStartStopBusy) return;

            if (_audioEngine.IsSlotPaused(slotIndex))
            {
                ResumeSlotWithCalibratedSync(slotIndex);
            }
            else
            {
                ComboBox? cb = slotIndex switch
                {
                    1 => comboDevice1,
                    2 => comboDevice2,
                    3 => comboDevice3,
                    _ => null
                };
                if (cb == null || GetDeviceFromCombo(cb) == null) return;
                PauseSlot(slotIndex);
            }
        }

        private void PauseSlot(int slotIndex)
        {
            _audioEngine.PauseSlot(slotIndex);
            UpdateSlotPauseButtonUI(slotIndex, true);
            Debug.WriteLine($"[User Action] Slot {slotIndex} PAUSED. Hardware stream closed & 100% Bluetooth radio airtime freed.");
        }

        private void ResumeSlotWithCalibratedSync(int slotIndex)
        {
            if (!_audioEngine.HasCapture || !isStreaming) return;

            ComboBox cb = slotIndex switch
            {
                1 => comboDevice1,
                2 => comboDevice2,
                3 => comboDevice3,
                _ => null!
            };
            if (cb == null) return;

            var dev = GetDeviceFromCombo(cb);
            if (dev == null)
            {
                Debug.WriteLine($"[User Action] Slot {slotIndex} cannot resume: device not configured.");
                return;
            }

            var cfg = GetSlotConfig(slotIndex);
            string devName = SafeFriendlyName(dev);
            MMDevice? liveDev = null;
            try
            {
                liveDev = _audioEngine.ResumeSlotWithCalibratedSync(slotIndex, dev, cfg.delayMs, cfg.volFactor, cfg.isHardwareBound);
                if (liveDev == null)
                {
                    Debug.WriteLine($"[User Action] Slot {slotIndex} cannot resume: {devName} not active in Windows yet.");
                    if (lblStatus != null)
                    {
                        lblStatus.Text = $"Status: {devName} is still reconnecting to Windows. Click Play once connected.";
                        lblStatus.Foreground = Brushes.Orange;
                    }
                    return;
                }

                var boundTarget = liveDev;
                liveDev = null;
                if (slotIndex == 1) BindDevice1(boundTarget);
                else if (slotIndex == 2) BindDevice2(boundTarget);
                else if (slotIndex == 3) BindDevice3(boundTarget);

                UpdateSlotPauseButtonUI(slotIndex, false);
                Debug.WriteLine($"[User Action] Slot {slotIndex} RESUMED on reconnected device: {SafeFriendlyName(boundTarget)} (Zero Drift).");
                if (lblStatus != null)
                {
                    lblStatus.Text = "Status: Streaming live audio";
                    lblStatus.Foreground = Brushes.LightGreen;
                }
            }
            finally
            {
                liveDev?.Dispose();
            }
        }

        private void UpdateSlotPauseButtonUI(int slotIndex, bool isPaused, bool isAutoPaused = false)
        {
            if (_isClosing) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (_isClosing || (isPaused && !isStreaming)) return;
                Button? btn = slotIndex switch
                {
                    1 => btnPauseSlot1,
                    2 => btnPauseSlot2,
                    3 => btnPauseSlot3,
                    _ => null
                };
                TextBlock? icon = slotIndex switch
                {
                    1 => iconPauseSlot1,
                    2 => iconPauseSlot2,
                    3 => iconPauseSlot3,
                    _ => null
                };

                if (btn != null && icon != null)
                {
                    if (isPaused && isAutoPaused)
                    {
                        btn.Background = AutoPausedButtonBg;
                        btn.BorderBrush = AutoPausedButtonBorder;
                        icon.Text = "▶";
                        ToolTip.SetTip(btn, $"Slot {slotIndex} auto-paused (out of range / signal stall). Will auto-resume when back, or click to resume now.");
                    }
                    else if (isPaused)
                    {
                        btn.Background = PausedButtonBg;
                        btn.BorderBrush = PausedButtonBorder;
                        icon.Text = "▶";
                        ToolTip.SetTip(btn, $"Resume Slot {slotIndex} (Exact zero-drift sync alignment)");
                    }
                    else
                    {
                        btn.Background = ActiveButtonBg;
                        btn.BorderBrush = ActiveButtonBorder;
                        icon.Text = "⏸";
                        ToolTip.SetTip(btn, $"Pause Slot {slotIndex} (Frees Bluetooth radio for phone calls)");
                    }
                }
            });
        }

        private void OpenSidePanelForSlot(int slotIndex)
        {
            isVisualCalibrating = true;
            SelectCalibrationSlot(slotIndex);

            // If already open and not animating, simply refocus canvas
            if (!_isPanelAnimating && this.Width >= 919)
            {
                Dispatcher.UIThread.Post(() => canvasDropStage?.Focus(), DispatcherPriority.Loaded);
                return;
            }

            StartOpenPanelAnimation();
        }

        private void StartOpenPanelAnimation()
        {
            int animGen = ++_panelAnimGen;
            _isPanelAnimating = true;
            _panelAnimOpening = true;
            _isFirstAnimFrame = true;
            _animStartWidth = this.Width;
            _animTargetWidth = 920.0;

            this.MinWidth = 470.0;
            this.MaxWidth = 920.0;

            var trans = borderSidePanel.RenderTransform as TranslateTransform;
            if (trans != null) trans.X = 20.0;
            borderSidePanel.Opacity = 0.0;

            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null || Design.IsDesignMode)
            {
                this.Width = 920.0;
                this.MinWidth = 920.0;
                this.MaxWidth = 920.0;
                borderSidePanel.Opacity = 1.0;
                if (trans != null) trans.X = 0.0;
                _isPanelAnimating = false;
                Dispatcher.UIThread.Post(() => canvasDropStage?.Focus(), DispatcherPriority.Loaded);
                return;
            }

            topLevel.RequestAnimationFrame(_ => OnPanelAnimationFrame(animGen));
        }

        private void BtnCloseSidePanel_Click(object? sender, RoutedEventArgs e)
        {
            SafeRun("BtnCloseSidePanel_Click", () => CloseSidePanel());
        }

        private void CloseSidePanel(bool immediate = false)
        {
            int animGen = ++_panelAnimGen;
            _autoDropTimer?.Stop();
            _autoDropTimer = null;
            _spacebarDown = false;
            StopDrop();
            StopCalAudio();

            isVisualCalibrating = false;

            if (immediate || Design.IsDesignMode || TopLevel.GetTopLevel(this) == null)
            {
                _isPanelAnimating = false;
                borderSidePanel.Opacity = 0.0;
                var trans = borderSidePanel.RenderTransform as TranslateTransform;
                if (trans != null) trans.X = 20.0;
                this.MinWidth = 470.0;
                this.Width = 470.0;
                this.MaxWidth = 470.0;
                return;
            }

            _isPanelAnimating = true;
            _panelAnimOpening = false;
            _isFirstAnimFrame = true;
            _animStartWidth = this.Width;
            _animTargetWidth = 470.0;
            this.MinWidth = 470.0;

            TopLevel.GetTopLevel(this)?.RequestAnimationFrame(_ => OnPanelAnimationFrame(animGen));
        }

        private void OnPanelAnimationFrame(int animGen)
        {
            if (_isClosing) { _isPanelAnimating = false; return; }
            if (!_isPanelAnimating || animGen != _panelAnimGen) return;

            // Ensure the stopwatch starts on the exact first rendered frame (0ms elapsed),
            // so any layout preparation prior to frame 1 never steals duration from the animation.
            if (_isFirstAnimFrame)
            {
                _isFirstAnimFrame = false;
                _panelAnimStopwatch.Restart();
            }

            double elapsed = _panelAnimStopwatch.Elapsed.TotalMilliseconds;
            double progress = Math.Clamp(elapsed / PanelAnimDurationMs, 0.0, 1.0);
            var trans = borderSidePanel.RenderTransform as TranslateTransform;

            if (_panelAnimOpening)
            {
                // Quartic ease-out: 1 - (1 - progress)^4
                double inv = 1.0 - progress;
                double eased = 1.0 - (inv * inv * inv * inv);
                double currentWidth = _animStartWidth + (_animTargetWidth - _animStartWidth) * eased;

                this.Width = currentWidth;
                borderSidePanel.Opacity = eased;
                if (trans != null) trans.X = 20.0 * (1.0 - eased);

                if (progress >= 1.0)
                {
                    this.Width = 920.0;
                    this.MinWidth = 920.0;
                    this.MaxWidth = 920.0;
                    borderSidePanel.Opacity = 1.0;
                    if (trans != null) trans.X = 0.0;
                    _isPanelAnimating = false;
                    Dispatcher.UIThread.Post(() => canvasDropStage?.Focus(), DispatcherPriority.Loaded);
                }
                else
                {
                    TopLevel.GetTopLevel(this)?.RequestAnimationFrame(_ => OnPanelAnimationFrame(animGen));
                }
            }
            else
            {
                // Quartic ease-in: progress^4
                double eased = progress * progress * progress * progress;
                double currentWidth = _animStartWidth - (_animStartWidth - _animTargetWidth) * eased;

                this.Width = Math.Max(470.0, currentWidth);
                borderSidePanel.Opacity = Math.Max(0.0, 1.0 - eased);
                if (trans != null) trans.X = 20.0 * eased;

                if (progress >= 1.0)
                {
                    this.MinWidth = 470.0;
                    this.Width = 470.0;
                    this.MaxWidth = 470.0;
                    borderSidePanel.Opacity = 0.0;
                    if (trans != null) trans.X = 20.0;
                    _isPanelAnimating = false;
                }
                else
                {
                    TopLevel.GetTopLevel(this)?.RequestAnimationFrame(_ => OnPanelAnimationFrame(animGen));
                }
            }
        }

        private void BtnTabSlot_Click(object? sender, RoutedEventArgs e)
        {
            SafeRun("BtnTabSlot_Click", () =>
            {
                if (sender == btnTabGlobal) SelectCalibrationSlot(0);
                else if (sender == btnTabSlot1) SelectCalibrationSlot(1);
                else if (sender == btnTabSlot2) SelectCalibrationSlot(2);
                else if (sender == btnTabSlot3) SelectCalibrationSlot(3);
            });
        }

        private void SelectCalibrationSlot(int slotIndex)
        {
            _autoDropTimer?.Stop();
            _autoDropTimer = null;
            StopDrop();

            _calActiveSlot = slotIndex;
            _recordedRawTaps.Clear();
            _nudgeOffsetMs = 0; _calSession.MeasuredAdjustMs = 0;
            if (lblFineTuneVal != null) lblFineTuneVal.Text = "0 ms";
            if (btnApplyCal != null)
            {
                btnApplyCal.IsEnabled = slotIndex == 0 ? globalOffsetMs > 0 : false;
                if (lblApplyCalText != null) lblApplyCalText.Text = "Apply";
            }

            if (btnTabGlobal != null) { btnTabGlobal.Background = slotIndex == 0 ? TabActiveBg : TabIdleBg; btnTabGlobal.Foreground = slotIndex == 0 ? HighlightBrush : TabIdleFg; }
            if (btnTabSlot1 != null) { btnTabSlot1.Background = slotIndex == 1 ? TabActiveBg : TabIdleBg; btnTabSlot1.Foreground = slotIndex == 1 ? HighlightBrush : TabIdleFg; }
            if (btnTabSlot2 != null) { btnTabSlot2.Background = slotIndex == 2 ? TabActiveBg : TabIdleBg; btnTabSlot2.Foreground = slotIndex == 2 ? HighlightBrush : TabIdleFg; }
            if (btnTabSlot3 != null) { btnTabSlot3.Background = slotIndex == 3 ? TabActiveBg : TabIdleBg; btnTabSlot3.Foreground = slotIndex == 3 ? HighlightBrush : TabIdleFg; }

            UpdateCalibrationDisplayForCurrentSlot();
            StartCalAudioForCurrentSlot();

            // Always return focus to the canvas stage so Space key events are routed correctly.
            Dispatcher.UIThread.Post(() => canvasDropStage?.Focus(), DispatcherPriority.Loaded);
        }

        private void UpdateCalibrationDisplayForCurrentSlot()
        {
            if (!isVisualCalibrating || borderSidePanel == null) return;

            // Reaction compensation & fine-tune card is active for both Global and Slot modes
            if (borderReactionTuneCard != null) borderReactionTuneCard.IsVisible = true;
            if (_recordedRawTaps.Count == 0 && borderFeedback != null) borderFeedback.IsVisible = false;
            if (lblTriggerDropText != null) lblTriggerDropText.Text = "Start Drop";
            if (lblApplyCalText != null) lblApplyCalText.Text = "Apply";
            if (lblClearSavedText != null) lblClearSavedText.Text = "Clear";

            if (_calActiveSlot == 0)
            {
                // Global section: show PC Speaker Mute, Stability & Auto Video Sync options, hide slot delay sliders
                if (borderGlobalSpeakerCard != null) borderGlobalSpeakerCard.IsVisible = true;
                if (borderGlobalStabilityCard != null) borderGlobalStabilityCard.IsVisible = true;
                if (borderGlobalSyncCard != null) borderGlobalSyncCard.IsVisible = true;
                if (borderSlotDelayReadOnlyCard != null) borderSlotDelayReadOnlyCard.IsVisible = false;
                if (borderSlotDelayCard != null)
                {
                    borderSlotDelayCard.IsVisible = true;
                    if (lblDelayCardHeader != null) lblDelayCardHeader.Text = "⏱ Output Delay Offsets";
                    _isUpdatingDelayText = true;
                    try
                    {
                        if (gridDelaySlot1 != null)
                        {
                            gridDelaySlot1.IsVisible = GetDeviceFromCombo(comboDevice1) != null;
                            if (txtDelay1 != null) txtDelay1.Text = delay1Ms.ToString(CultureInfo.InvariantCulture);
                        }
                        if (gridDelaySlot2 != null)
                        {
                            gridDelaySlot2.IsVisible = GetDeviceFromCombo(comboDevice2) != null;
                            if (txtDelay2 != null) txtDelay2.Text = delay2Ms.ToString(CultureInfo.InvariantCulture);
                        }
                        if (gridDelaySlot3 != null)
                        {
                            gridDelaySlot3.IsVisible = GetDeviceFromCombo(comboDevice3) != null;
                            if (txtDelay3 != null) txtDelay3.Text = delay3Ms.ToString(CultureInfo.InvariantCulture);
                        }
                    }
                    finally
                    {
                        _isUpdatingDelayText = false;
                    }
                }

                if (lblCalModeHeader != null) lblCalModeHeader.Text = "Target: ";
                if (lblCalActiveDevice != null)
                {
                    var names = new[] { GetDeviceFromCombo(comboDevice1), GetDeviceFromCombo(comboDevice2), GetDeviceFromCombo(comboDevice3) }
                        .Where(d => d != null)
                        .Select(d => SafeFriendlyName(d))
                        .ToList();
                    lblCalActiveDevice.Text = names.Count > 0 ? $"🌐 All: {string.Join(" + ", names)}" : "🌐 No active devices selected";
                    lblCalActiveDevice.Foreground = Brushes.White;
                }
                if (lblStagePrompt != null)
                {
                    lblStagePrompt.Text = "Click 'Start Drop' or press [Spacebar] to calibrate all devices!";
                    lblStagePrompt.Foreground = Brushes.White;
                }
                if (btnApplyCal != null)
                {
                    btnApplyCal.IsEnabled = (_recordedRawTaps.Count > 0 || globalOffsetMs > 0);
                }
                if (btnClearSaved != null)
                {
                    ToolTip.SetTip(btnClearSaved, "Clear all saved calibration profiles and reset delays to 0 ms");
                }

                if (_recordedRawTaps.Count > 0 || _calSession.MeasuredAdjustMs != 0 || _nudgeOffsetMs != 0)
                {
                    UpdateTapDisplay();
                }
                else
                {
                    if (globalOffsetMs > 0)
                    {
                        if (lblAvgLatency != null) lblAvgLatency.Text = $"{globalOffsetMs} ms";
                        if (lblTapHistory != null) lblTapHistory.Text = $"Current global sync: {globalOffsetMs} ms";
                    }
                    else
                    {
                        if (lblAvgLatency != null) lblAvgLatency.Text = "-- ms";
                        if (lblTapHistory != null) lblTapHistory.Text = "Press [Spacebar] when sound is heard";
                    }
                }
                return;
            }

            // Hide global PC speaker card, stability card & global sync card in individual slot mode
            if (borderGlobalSpeakerCard != null) borderGlobalSpeakerCard.IsVisible = false;
            if (borderGlobalStabilityCard != null) borderGlobalStabilityCard.IsVisible = false;
            if (borderGlobalSyncCard != null) borderGlobalSyncCard.IsVisible = false;

            if (lblCalModeHeader != null) lblCalModeHeader.Text = $"Slot {_calActiveSlot}: ";
            if (btnClearSaved != null) ToolTip.SetTip(btnClearSaved, $"Clear saved calibration profile for Slot {_calActiveSlot} and reset delay to 0 ms");

            // Individual slot section: hide editable delay controls and show only the read-only calculated delay offset
            if (borderSlotDelayCard != null) borderSlotDelayCard.IsVisible = false;
            if (borderSlotDelayReadOnlyCard != null)
            {
                borderSlotDelayReadOnlyCard.IsVisible = true;
                int slotDelay = _calActiveSlot switch
                {
                    1 => delay1Ms,
                    2 => delay2Ms,
                    3 => delay3Ms,
                    _ => 0
                };
                if (lblSlotReadOnlyDelayTitle != null) lblSlotReadOnlyDelayTitle.Text = $"⏱ Slot {_calActiveSlot} Delay Offset";
                if (lblSlotReadOnlyDelay != null)
                {
                    lblSlotReadOnlyDelay.Text = slotDelay == 0 ? "0 ms (Base Device)" : $"{slotDelay} ms";
                }
            }

            var dev = GetActiveCalDevice();
            if (dev != null)
            {
                if (lblCalActiveDevice != null)
                {
                    lblCalActiveDevice.Text = SafeFriendlyName(dev);
                    lblCalActiveDevice.Foreground = Brushes.White;
                }
                if (lblStagePrompt != null)
                {
                    lblStagePrompt.Text = "Click 'Start Drop' or press [Spacebar] to drop!";
                    lblStagePrompt.Foreground = Brushes.White;
                }

                if (_recordedRawTaps.Count > 0 || _calSession.MeasuredAdjustMs != 0 || _nudgeOffsetMs != 0)
                {
                    UpdateTapDisplay();
                    return;
                }

                int? savedLat = GetSavedProfileLatency(SafeFriendlyName(dev));
                if (savedLat.HasValue)
                {
                    if (lblAvgLatency != null) lblAvgLatency.Text = $"{savedLat.Value} ms";
                    if (lblTapHistory != null) lblTapHistory.Text = $"Loaded from saved profile: {savedLat.Value} ms";
                    if (btnApplyCal != null) btnApplyCal.IsEnabled = true;
                }
                else
                {
                    if (lblAvgLatency != null) lblAvgLatency.Text = "-- ms";
                    if (lblTapHistory != null) lblTapHistory.Text = "Not yet calibrated. Press [Spacebar] when sound is heard.";
                    if (btnApplyCal != null) btnApplyCal.IsEnabled = false;
                }
            }
            else
            {
                if (lblCalActiveDevice != null)
                {
                    lblCalActiveDevice.Text = "[No Device Selected]";
                    lblCalActiveDevice.Foreground = Brushes.Orange;
                }
                if (lblStagePrompt != null)
                {
                    lblStagePrompt.Text = $"Please select an output device for Slot {_calActiveSlot} first.";
                    lblStagePrompt.Foreground = Brushes.Orange;
                }
                if (lblAvgLatency != null) lblAvgLatency.Text = "-- ms";
                if (lblTapHistory != null) lblTapHistory.Text = "Select device in the left dropdown menu.";
                if (btnApplyCal != null) btnApplyCal.IsEnabled = false;
            }
        }

        private MMDevice? GetActiveCalDevice()
        {
            return _calActiveSlot switch
            {
                1 => GetDeviceFromCombo(comboDevice1),
                2 => GetDeviceFromCombo(comboDevice2),
                3 => GetDeviceFromCombo(comboDevice3),
                _ => null
            };
        }

        private void StartCalAudioForCurrentSlot()
        {
            _ = StartCalAudioForCurrentSlotAsync();
        }

        private async Task StartCalAudioForCurrentSlotAsync()
        {
            if (!isVisualCalibrating) return;
            await _audioEngine.StartCalibrationAudioAsync(
                _calActiveSlot,
                GetDeviceFromCombo(comboDevice1),
                GetDeviceFromCombo(comboDevice2),
                GetDeviceFromCombo(comboDevice3),
                GetActiveCalDevice());
        }

        private void StopCalAudio() => _audioEngine.StopCalibrationAudio();

        private void BtnTriggerDrop_Click(object? sender, RoutedEventArgs e)
        {
            SafeRun("BtnTriggerDrop_Click", () =>
            {
                CommitDelayInputsAndFocusStage();
                // Always cancel any pending auto-drop timer when user manually clicks
                _autoDropTimer?.Stop();
                _autoDropTimer = null;

                // If a previous calibration completed (3+ taps recorded), reset for a fresh run
                if (_recordedRawTaps.Count >= 3)
                {
                    _recordedRawTaps.Clear();
                    _nudgeOffsetMs = 0; _calSession.MeasuredAdjustMs = 0;
                    if (lblFineTuneVal != null) lblFineTuneVal.Text = "0 ms";
                    UpdateTapDisplay();
                }
                StartDrop();
            });
        }

        private async void StartDrop()
        {
            if (_isClosing || _isDropping || _isStartingDrop) return;
            _isStartingDrop = true;
            int startGen = ++_dropStartGen;

            try
            {
                int targetCalSlot = _calActiveSlot;
                if (targetCalSlot == 0)
                {
                    var d1 = GetDeviceFromCombo(comboDevice1);
                    var d2 = GetDeviceFromCombo(comboDevice2);
                    var d3 = GetDeviceFromCombo(comboDevice3);
                    if (d1 == null && d2 == null && d3 == null)
                    {
                        ShowWarning("Please select at least one active output device first.");
                        return;
                    }
                    if (!_audioEngine.HasGlobalCalOutputs)
                    {
                        await StartCalAudioForCurrentSlotAsync();
                    }
                }
                else
                {
                    var dev = GetActiveCalDevice();
                    if (dev == null)
                    {
                        ShowWarning($"Please select an active device for Slot {targetCalSlot} first.");
                        return;
                    }

                    if (!_audioEngine.HasSingleCalPlayer)
                    {
                        await StartCalAudioForCurrentSlotAsync();
                    }
                }

                if (_isClosing || !isVisualCalibrating || WindowState == WindowState.Minimized || _calActiveSlot != targetCalSlot || _dropStartGen != startGen) return;

                _isDropping = true;
                _hasImpacted = false;
                _awaitingTap = false;
                _rippleActive = false;

                lblStagePrompt.Text = "Dropping... Watch the ball & listen!";
                lblStagePrompt.Foreground = HighlightBrush;
                borderFeedback.IsVisible = false;

                Canvas.SetTop(ballElement, StartY);
                rippleRing.Opacity = 0;

                int dropAnimGen = ++_dropAnimGen;
                _dropStopwatch.Restart();
                var topLevel = TopLevel.GetTopLevel(this);
                topLevel?.RequestAnimationFrame(_ => OnAnimationFrame(dropAnimGen));
            }
            catch (Exception ex)
            {
                AppLogger.LogError("StartDrop", ex);
                _isDropping = false;
            }
            finally
            {
                _isStartingDrop = false;
            }
        }

        private void OnAnimationFrame(int animGen)
        {
            if (_isClosing) { _isDropping = false; return; }
            if (!_isDropping || animGen != _dropAnimGen) return;

            double elapsed = _dropStopwatch.Elapsed.TotalMilliseconds;
            double progress = Math.Clamp(elapsed / DropDurationMs, 0.0, 1.0);

            // Gravity acceleration curve (Ease-In: progress^1.8)
            double eased = Math.Pow(progress, 1.8);
            double targetTop = TargetY - BallDiameter;
            double currentTop = StartY + (targetTop - StartY) * eased;
            Canvas.SetTop(ballElement, currentTop);

            if (elapsed >= DropDurationMs && !_hasImpacted)
            {
                _hasImpacted = true;
                OnBallImpact();
            }

            if (_rippleActive)
            {
                double rippleElapsed = (double)(Stopwatch.GetTimestamp() - _rippleStartTimestamp) * 1000.0 / Stopwatch.Frequency;
                double rippleProgress = Math.Clamp(rippleElapsed / 260.0, 0.0, 1.0);
                double size = 4.0 + (55.0 - 4.0) * rippleProgress;
                rippleRing.Width = size;
                rippleRing.Height = size;
                Canvas.SetLeft(rippleRing, 210.0 - size / 2.0);
                Canvas.SetTop(rippleRing, TargetY - size / 2.0);
                rippleRing.Opacity = 1.0 - rippleProgress;
                if (rippleProgress >= 1.0)
                {
                    _rippleActive = false;
                    rippleRing.Opacity = 0;
                }
            }

            // After 2.5 seconds without tap, time out this drop
            if (elapsed >= DropDurationMs + 2500.0)
            {
                bool wasAwaiting = _awaitingTap;
                StopDrop();
                if (wasAwaiting && lblStagePrompt != null)
                {
                    lblStagePrompt.Text = "Missed tap! Click 'Start Drop' or press [Spacebar] to try again.";
                    lblStagePrompt.Foreground = Brushes.Orange;
                }
                return;
            }

            var topLevel = TopLevel.GetTopLevel(this);
            topLevel?.RequestAnimationFrame(_ => OnAnimationFrame(animGen));
        }

        private void OnBallImpact()
        {
            _impactTimestamp = Stopwatch.GetTimestamp();
            _awaitingTap = true;

            _audioEngine.TriggerCalibrationImpact(_calActiveSlot, GetActiveCalDevice(), delay1Ms, delay2Ms, delay3Ms);

            TriggerImpactRipple();
            lblStagePrompt.Text = "🔊 SOUND PLAYED! Press [SPACEBAR] NOW!";
            lblStagePrompt.Foreground = Brushes.Orange;
        }

        private void TriggerImpactRipple()
        {
            rippleRing.Width = 4;
            rippleRing.Height = 4;
            Canvas.SetLeft(rippleRing, 210 - 2);
            Canvas.SetTop(rippleRing, TargetY - 2);
            rippleRing.Opacity = 1.0;
            _rippleStartTimestamp = Stopwatch.GetTimestamp();
            _rippleActive = true;
        }

        private void StopDrop()
        {
            _dropStartGen++;
            _dropAnimGen++;
            _autoDropTimer?.Stop();
            _autoDropTimer = null;
            _isDropping = false;
            _hasImpacted = false;
            _awaitingTap = false;
            _rippleActive = false;
            if (rippleRing != null) rippleRing.Opacity = 0;
            Canvas.SetTop(ballElement, StartY);
        }

        private void Window_PreviewKeyDown(object? sender, KeyEventArgs e)
        {
            SafeRun("Window_PreviewKeyDown", () =>
            {
                if (comboDevice1.IsDropDownOpen || comboDevice2.IsDropDownOpen || comboDevice3.IsDropDownOpen) return;
                if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is TextBox) return;

                if (isVisualCalibrating && e.Key == Key.Space)
                {
                    e.Handled = true; // Prevent activating any focused UI button

                    // Suppress OS key-repeat: only act on the first physical key-down event
                    if (_spacebarDown) return;
                    _spacebarDown = true;

                    HandleSpacebarTap();
                }
            });
        }

        // Belt-and-suspenders: OnKeyDown fires even when the Window itself holds focus
        // (no child element focused), which happens when user clicks in the non-focusable side panel.
        protected override void OnKeyDown(KeyEventArgs e)
        {
            try
            {
                if (comboDevice1.IsDropDownOpen || comboDevice2.IsDropDownOpen || comboDevice3.IsDropDownOpen ||
                    TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is TextBox)
                {
                    base.OnKeyDown(e);
                    return;
                }

                if (isVisualCalibrating && e.Key == Key.Space)
                {
                    e.Handled = true;
                    if (!_spacebarDown)
                    {
                        _spacebarDown = true;
                        HandleSpacebarTap();
                    }
                    return; // Don't call base — prevents any residual button activation
                }
            }
            catch (Exception ex)
            {
                AppLogger.LogError("OnKeyDown", ex);
            }
            base.OnKeyDown(e);
        }

        protected override void OnKeyUp(KeyEventArgs e)
        {
            if (e.Key == Key.Space)
                _spacebarDown = false;
            base.OnKeyUp(e);
        }

        private void HandleSpacebarTap()
        {
            if (!_isDropping)
            {
                // Always cancel any pending auto-drop timer on manual spacebar press
                _autoDropTimer?.Stop();
                _autoDropTimer = null;

                // If previous calibration completed (3 taps), reset before starting new run
                if (_recordedRawTaps.Count >= 3)
                {
                    _recordedRawTaps.Clear();
                    _nudgeOffsetMs = 0; _calSession.MeasuredAdjustMs = 0;
                    if (lblFineTuneVal != null) lblFineTuneVal.Text = "0 ms";
                    UpdateTapDisplay();
                }
                StartDrop();
                return;
            }

            if (!_hasImpacted)
            {
                lblStagePrompt.Text = "⚠️ Too early! Wait until you HEAR the sound.";
                lblStagePrompt.Foreground = Brushes.Orange;
                borderFeedback.IsVisible = true;
                lblFeedbackText.Text = "TOO EARLY!";
                lblFeedbackText.Foreground = Brushes.Orange;
                StopDrop();
                return;
            }

            if (_awaitingTap)
            {
                _awaitingTap = false;
                long pressTimestamp = Stopwatch.GetTimestamp();
                double rawDeltaMs = (double)(pressTimestamp - _impactTimestamp) * 1000.0 / Stopwatch.Frequency;
                StopDrop();

                if (rawDeltaMs < 30 || rawDeltaMs > 2500)
                {
                    lblStagePrompt.Text = "Tap out of range. Please try again.";
                    lblStagePrompt.Foreground = Brushes.Orange;
                    return;
                }

                _recordedRawTaps.Add(rawDeltaMs);
                UpdateTapDisplay();

                int currentCalc = CalculateEffectiveLatency();
                borderFeedback.IsVisible = true;
                lblFeedbackText.Text = $"Tap: {rawDeltaMs:F0} ms";
                lblFeedbackText.Foreground = HighlightBrush;

                if (_recordedRawTaps.Count < 3)
                {
                    lblStagePrompt.Text = $"Tap {_recordedRawTaps.Count} recorded! Next drop in 1s...";
                    lblStagePrompt.Foreground = Brushes.LightGreen;

                    _autoDropTimer?.Stop();
                    _autoDropTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1100) };
                    _autoDropTimer.Tick += (s, args) => SafeRun("AutoDropTimer.Tick", () =>
                    {
                        _autoDropTimer?.Stop();
                        _autoDropTimer = null;
                        if (!_isClosing && isVisualCalibrating && _recordedRawTaps.Count > 0 && _recordedRawTaps.Count < 3)
                        {
                            StartDrop();
                        }
                    });
                    _autoDropTimer.Start();
                }
                else
                {
                    lblStagePrompt.Text = $"Calibration complete! Estimated latency: {currentCalc} ms. Click 'Apply'.";
                    lblStagePrompt.Foreground = Brushes.LightGreen;
                }
            }
        }

        private int CalculateEffectiveLatency()
        {
            var dev = GetActiveCalDevice();
            int? saved = dev != null ? GetSavedProfileLatency(SafeFriendlyName(dev)) : null;
            return _calSession.CalculateEffectiveLatency(globalOffsetMs, saved, chkHumanReaction?.IsChecked == true);
        }

        private void UpdateTapDisplay()
        {
            if (lblTapHistory == null || lblAvgLatency == null || btnApplyCal == null) return;

            if (_recordedRawTaps.Count == 0)
            {
                bool hasManualAdjust = _calSession.MeasuredAdjustMs != 0 || _nudgeOffsetMs != 0;
                if (_calActiveSlot == 0)
                {
                    if (globalOffsetMs > 0 || hasManualAdjust)
                    {
                        int effZero = CalculateEffectiveLatency();
                        lblTapHistory.Text = globalOffsetMs > 0
                            ? $"Current global sync: {globalOffsetMs} ms"
                            : "Manual latency adjustment";
                        lblAvgLatency.Text = $"{effZero} ms";
                        btnApplyCal.IsEnabled = true;
                    }
                    else
                    {
                        lblTapHistory.Text = "Press [Spacebar] when sound is heard";
                        lblAvgLatency.Text = "-- ms";
                        btnApplyCal.IsEnabled = false;
                    }
                    if (lblApplyCalText != null) lblApplyCalText.Text = "Apply";
                    return;
                }

                var dev = GetActiveCalDevice();
                int? saved = dev != null ? GetSavedProfileLatency(SafeFriendlyName(dev)) : null;
                if (saved.HasValue || hasManualAdjust)
                {
                    int effZero = CalculateEffectiveLatency();
                    lblTapHistory.Text = saved.HasValue
                        ? $"Loaded from saved profile: {saved.Value} ms"
                        : "Manual latency adjustment";
                    lblAvgLatency.Text = $"{effZero} ms";
                    btnApplyCal.IsEnabled = true;
                }
                else
                {
                    lblTapHistory.Text = "Press [Spacebar] when sound is heard";
                    lblAvgLatency.Text = "-- ms";
                    btnApplyCal.IsEnabled = false;
                }
                if (lblApplyCalText != null) lblApplyCalText.Text = "Apply";
                return;
            }

            lblTapHistory.Text = string.Join(" | ", _recordedRawTaps.Select((t, i) => $"#{i + 1}: {t:F0}ms"));
            int eff = CalculateEffectiveLatency();
            lblAvgLatency.Text = $"{eff} ms";
            btnApplyCal.IsEnabled = true;
            if (lblApplyCalText != null) lblApplyCalText.Text = "Apply";
        }

        private bool HasActiveCalTarget()
        {
            if (_calActiveSlot == 0)
            {
                return GetDeviceFromCombo(comboDevice1) != null
                    || GetDeviceFromCombo(comboDevice2) != null
                    || GetDeviceFromCombo(comboDevice3) != null;
            }
            return GetActiveCalDevice() != null;
        }

        private void CommitDelayInputsAndFocusStage()
        {
            CommitSingleDelayTextBox(txtDelay1, 1);
            CommitSingleDelayTextBox(txtDelay2, 2);
            CommitSingleDelayTextBox(txtDelay3, 3);
            if (isVisualCalibrating)
            {
                canvasDropStage?.Focus();
            }
        }

        private void CommitSingleDelayTextBox(TextBox? tb, int slot)
        {
            if (tb == null) return;
            string text = tb.Text?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(text))
            {
                SetSlotDelay(slot, 0);
            }
            else if (int.TryParse(text, out int parsed))
            {
                SetSlotDelay(slot, Math.Clamp(parsed, 0, 3000));
            }
            else
            {
                int current = slot switch { 1 => delay1Ms, 2 => delay2Ms, 3 => delay3Ms, _ => 0 };
                _isUpdatingDelayText = true;
                try { tb.Text = current.ToString(CultureInfo.InvariantCulture); } finally { _isUpdatingDelayText = false; }
            }
        }

        private void TxtDelay_KeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter || e.Key == Key.Escape)
            {
                e.Handled = true;
                CommitDelayInputsAndFocusStage();
            }
        }

        private void ChkHumanReaction_Changed(object? sender, RoutedEventArgs e)
        {
            SafeRun("ChkHumanReaction_Changed", () =>
            {
                CommitDelayInputsAndFocusStage();
                if (lblTapHistory == null || lblAvgLatency == null || btnApplyCal == null) return;
                UpdateTapDisplay();
            });
        }

        private void BtnResetTaps_Click(object? sender, RoutedEventArgs e)
        {
            SafeRun("BtnResetTaps_Click", () =>
            {
                CommitDelayInputsAndFocusStage();
                StopDrop();
                _recordedRawTaps.Clear();
                _nudgeOffsetMs = 0; _calSession.MeasuredAdjustMs = 0;
                if (lblFineTuneVal != null) lblFineTuneVal.Text = "0 ms";
                if (borderFeedback != null) borderFeedback.IsVisible = false;
                if (lblStagePrompt != null)
                {
                    lblStagePrompt.Text = "Taps reset. Click 'Start Drop' or press [Spacebar]!";
                    lblStagePrompt.Foreground = Brushes.White;
                }
                UpdateTapDisplay();
            });
        }

        private void BtnMeasuredMinus_Click(object? sender, RoutedEventArgs e) => SafeRun("BtnMeasuredMinus_Click", () => { CommitDelayInputsAndFocusStage(); AdjustMeasuredLatency(-5); });
        private void BtnMeasuredPlus_Click(object? sender, RoutedEventArgs e) => SafeRun("BtnMeasuredPlus_Click", () => { CommitDelayInputsAndFocusStage(); AdjustMeasuredLatency(5); });

        private void AdjustMeasuredLatency(int deltaMs)
        {
            if (!HasActiveCalTarget()) return;

            if (deltaMs < 0 && CalculateEffectiveLatency() <= 0) return;
            if (deltaMs > 0 && CalculateEffectiveLatency() >= CalibrationSession.MaxLatencyMs) return;

            _calSession.MeasuredAdjustMs += deltaMs;
            UpdateTapDisplay();
        }

        private void BtnNudgeDown_Click(object? sender, RoutedEventArgs e)
        {
            SafeRun("BtnNudgeDown_Click", () =>
            {
                CommitDelayInputsAndFocusStage();
                if (!HasActiveCalTarget()) return;
                if (CalculateEffectiveLatency() <= 0) return;
                _nudgeOffsetMs -= 5;
                if (lblFineTuneVal != null) lblFineTuneVal.Text = $"{_nudgeOffsetMs:+#;-#;0} ms";
                UpdateTapDisplay();
            });
        }

        private void BtnNudgeUp_Click(object? sender, RoutedEventArgs e)
        {
            SafeRun("BtnNudgeUp_Click", () =>
            {
                CommitDelayInputsAndFocusStage();
                if (!HasActiveCalTarget()) return;
                if (CalculateEffectiveLatency() >= CalibrationSession.MaxLatencyMs) return;
                _nudgeOffsetMs += 5;
                if (lblFineTuneVal != null) lblFineTuneVal.Text = $"{_nudgeOffsetMs:+#;-#;0} ms";
                UpdateTapDisplay();
            });
        }

        private async void BtnApplyCal_Click(object? sender, RoutedEventArgs e)
        {
            if (_isClosing) return;
            CommitDelayInputsAndFocusStage();
            int seq = ++_applyCalSeq;
            try
            {
                if (_calActiveSlot == 0)
                {
                    var d1 = GetDeviceFromCombo(comboDevice1);
                    var d2 = GetDeviceFromCombo(comboDevice2);
                    var d3 = GetDeviceFromCombo(comboDevice3);

                    if (d1 == null && d2 == null && d3 == null)
                    {
                        ShowWarning("Please select at least one active output device first.");
                        return;
                    }

                    int finalLatency = CalculateEffectiveLatency();
                    if (finalLatency <= 0 && _recordedRawTaps.Count == 0 && globalOffsetMs > 0)
                    {
                        finalLatency = globalOffsetMs;
                    }

                    // 1. Set global Media Lip-Sync Offset
                    UpdateGlobalOffset(finalLatency);

                    var activeSlots = new (MMDevice? dev, int delay)[] { (d1, delay1Ms), (d2, delay2Ms), (d3, delay3Ms) }
                        .Where(x => x.dev != null)
                        .ToList();
                    bool hasDifferentiatedMultiDevice = activeSlots.Count >= 2 &&
                        (delay1Ms > 0 || delay2Ms > 0 || delay3Ms > 0 ||
                         activeSlots.Select(x => GetSavedProfileLatency(SafeFriendlyName(x.dev!)))
                                    .Where(v => v.HasValue)
                                    .Distinct()
                                    .Count() > 1);

                    if (hasDifferentiatedMultiDevice)
                    {
                        // Preserve per-slot delay balance while aligning each device's base profile to the new Global offset
                        foreach (var (slotDev, slotDelay) in activeSlots)
                        {
                            string devName = SafeFriendlyName(slotDev!);
                            int updatedBaseProfile = Math.Max(0, finalLatency - slotDelay);
                            SaveDeviceProfile(devName, updatedBaseProfile);
                            if (slotDelay > 0)
                            {
                                SaveDeviceDelay(devName, slotDelay);
                            }
                        }
                    }
                    else
                    {
                        // 2. Calibrate and save all active devices uniformly
                        if (d1 != null) SaveDeviceProfile(SafeFriendlyName(d1), finalLatency);
                        if (d2 != null) SaveDeviceProfile(SafeFriendlyName(d2), finalLatency);
                        if (d3 != null) SaveDeviceProfile(SafeFriendlyName(d3), finalLatency);

                        // 3. Reset delays to 0 since all devices calibrated together uniformly
                        SetSlotDelay(1, 0, applyIfStreaming: false);
                        SetSlotDelay(2, 0, applyIfStreaming: false);
                        SetSlotDelay(3, 0, applyIfStreaming: false);
                    }

                    // 4. Reset transient calibration adjustments so subsequent edits don't double-count
                    _calSession.Reset();
                    if (lblFineTuneVal != null) lblFineTuneVal.Text = "0 ms";

                    // 5. Update audio delays in real-time if streaming
                    if (isStreaming)
                    {
                        ApplyDelays();
                    }
                    UpdateCalibrationDisplayForCurrentSlot();

                    lblStatus.Text = $"Status: Global calibration applied & saved at {finalLatency} ms!";
                    lblStatus.Foreground = Brushes.LightGreen;

                    if (lblApplyCalText != null) lblApplyCalText.Text = "Saved! ✓";
                    await Task.Delay(1500);
                    if (!_isClosing && _applyCalSeq == seq && lblApplyCalText != null) lblApplyCalText.Text = "Apply";
                    return;
                }

                var dev = GetActiveCalDevice();
                if (dev == null) return;

                int slotLatency = CalculateEffectiveLatency();
                string slotDevName = SafeFriendlyName(dev);
                SaveDeviceProfile(slotDevName, slotLatency);

                // Reset transient calibration adjustments before reloading saved profile into display
                _calSession.Reset();
                if (lblFineTuneVal != null) lblFineTuneVal.Text = "0 ms";

                // Automatically recalculate multi-device delays and lip-sync offset
                TryAutoLoadProfilesForActiveDevices(forceEvenIfStreaming: true);
                if (isStreaming)
                {
                    ApplyDelays();
                }

                lblStatus.Text = $"Status: Slot {_calActiveSlot} ({slotDevName}) calibrated & saved at {slotLatency} ms!";
                lblStatus.Foreground = Brushes.LightGreen;

                if (lblApplyCalText != null) lblApplyCalText.Text = "Saved! ✓";
                await Task.Delay(1500);
                if (!_isClosing && _applyCalSeq == seq && lblApplyCalText != null) lblApplyCalText.Text = "Apply";
            }
            catch (Exception ex)
            {
                AppLogger.LogError("BtnApplyCal_Click", ex);
                if (lblApplyCalText != null) lblApplyCalText.Text = "Apply";
            }
        }

        private async void BtnClearSaved_Click(object? sender, RoutedEventArgs e)
        {
            if (_isClosing) return;
            CommitDelayInputsAndFocusStage();
            StopDrop();
            int seq = ++_clearSavedSeq;
            try
            {
                if (_calActiveSlot == 0)
                {
                    var d1 = GetDeviceFromCombo(comboDevice1);
                    var d2 = GetDeviceFromCombo(comboDevice2);
                    var d3 = GetDeviceFromCombo(comboDevice3);

                    if (d1 != null) ClearDeviceProfile(SafeFriendlyName(d1));
                    if (d2 != null) ClearDeviceProfile(SafeFriendlyName(d2));
                    if (d3 != null) ClearDeviceProfile(SafeFriendlyName(d3));

                    SetSlotDelay(1, 0, applyIfStreaming: false);
                    SetSlotDelay(2, 0, applyIfStreaming: false);
                    SetSlotDelay(3, 0, applyIfStreaming: false);
                    UpdateGlobalOffset(0);

                    if (isStreaming)
                    {
                        ApplyDelays();
                    }

                    _recordedRawTaps.Clear();
                    _nudgeOffsetMs = 0; _calSession.MeasuredAdjustMs = 0;
                    if (lblFineTuneVal != null) lblFineTuneVal.Text = "0 ms";

                    UpdateCalibrationDisplayForCurrentSlot();

                    lblStatus.Text = "Status: Cleared all saved profiles & reset delays to 0 ms.";
                    lblStatus.Foreground = Brushes.LightGreen;
                }
                else
                {
                    var dev = GetActiveCalDevice();
                    if (dev != null)
                    {
                        ClearDeviceProfile(SafeFriendlyName(dev));

                        SetSlotDelay(_calActiveSlot, 0, applyIfStreaming: false);

                        _recordedRawTaps.Clear();
                        _nudgeOffsetMs = 0; _calSession.MeasuredAdjustMs = 0;
                        if (lblFineTuneVal != null) lblFineTuneVal.Text = "0 ms";

                        TryAutoLoadProfilesForActiveDevices(forceEvenIfStreaming: true);
                        if (isStreaming)
                        {
                            ApplyDelays();
                        }
                        UpdateCalibrationDisplayForCurrentSlot();

                        lblStatus.Text = $"Status: Cleared saved calibration profile for Slot {_calActiveSlot}.";
                        lblStatus.Foreground = Brushes.LightGreen;
                    }
                    else
                    {
                        SetSlotDelay(_calActiveSlot, 0, applyIfStreaming: false);

                        _recordedRawTaps.Clear();
                        _nudgeOffsetMs = 0; _calSession.MeasuredAdjustMs = 0;
                        if (lblFineTuneVal != null) lblFineTuneVal.Text = "0 ms";
                        UpdateCalibrationDisplayForCurrentSlot();
                    }
                }

                if (lblClearSavedText != null)
                {
                    lblClearSavedText.Text = "Cleared! ✓";
                    await Task.Delay(1500);
                    if (!_isClosing && _clearSavedSeq == seq && lblClearSavedText != null)
                    {
                        lblClearSavedText.Text = "Clear";
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.LogError("BtnClearSaved_Click", ex);
                if (lblClearSavedText != null) lblClearSavedText.Text = "Clear";
            }
        }

        #endregion

        #region Auto Audio-Video Sync (Milestone 2)

        private void UpdateGlobalOffset(int newOffset, bool syncPlayersNow = true)
        {
            globalOffsetMs = Math.Max(0, newOffset);
            if (lblGlobalOffset != null)
            {
                lblGlobalOffset.Text = globalOffsetMs > 0 ? $"-{globalOffsetMs} ms" : "0 ms";
            }
            _browserSyncServer.CurrentOffsetMs = globalOffsetMs;
            if (syncPlayersNow)
            {
                SyncMediaPlayersToCurrentOffset();
            }
        }

        private void SyncMediaPlayersToCurrentOffset()
        {
            if (isStreaming && _mediaPlayerSyncService.IsAutoSyncEnabled)
            {
                if (globalOffsetMs > 0)
                {
                    _ = _mediaPlayerSyncService.TrySyncActivePlayersAsync(globalOffsetMs, waitForLock: true);
                }
                else
                {
                    _ = _mediaPlayerSyncService.ResetSyncedPlayerDelayAsync();
                }
            }
        }

        private void OnEngineSystemVolumeChanged()
        {
            if (!_isClosing) Dispatcher.UIThread.Post(() => { if (!_isClosing) ApplySystemAndAppVolumes(); });
        }

        private void OnEngineSlotRecoveryNeeded(int slotIdx)
        {
            if (_isClosing) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (!_isClosing) _ = HandleDeviceChangeWhileStreamingAsync(resetRecoveryAttempts: false);
            });
        }

        private void OnEngineCaptureRecoveryNeeded()
        {
            if (_isClosing) return;
            Dispatcher.UIThread.Post(async () =>
            {
                if (_isClosing || !isStreaming || _isStartStopBusy) return;
                try
                {
                    AppLogger.Log("[UI] Capture recovery triggered after unexpected RecordingStopped; restarting stream...");
                    BtnStop_Click(null, null);
                    await Task.Delay(350);
                    if (!_isClosing && !isStreaming && !_isStartStopBusy)
                    {
                        BtnStart_Click(null, null);
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.LogError("OnEngineCaptureRecoveryNeeded", ex);
                }
            });
        }

        private void OnMediaSyncStatusChanged(string status)
        {
            if (_isClosing || (!isStreaming && !_isManualSyncRunning)) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (!_isClosing && (isStreaming || _isManualSyncRunning) && lblPlayerSyncStatus != null)
                {
                    lblPlayerSyncStatus.Text = status;
                    lblPlayerSyncStatus.Foreground = status.StartsWith("🟢", StringComparison.Ordinal)
                        ? Brushes.LightGreen
                        : SyncIdleBrush;
                }
            });
        }

        private void OnMediaPlayerSynced(int pid, string playerType, int offsetMs, bool viaHttp)
        {
            if (_isClosing || (!isStreaming && !_isManualSyncRunning)) return;
            _browserSyncServer.ActivePlayerStatus = $"{playerType} (-{offsetMs} ms)";
            if (!_isClosing)
            {
                _journal.RecordSyncedPlayer(pid, playerType, offsetMs, viaHttp);
            }
        }

        private void OnMediaPlayerSyncCleared()
        {
            _browserSyncServer.ActivePlayerStatus = "None";
            if (!_isClosing)
            {
                _journal.ClearSyncedPlayer();
            }
        }

        private async void BtnAutoSyncPlayer_Click(object? sender, RoutedEventArgs e)
        {
            if (_isClosing) return;
            _isManualSyncRunning = true;
            try
            {
                if (btnAutoSyncPlayer != null)
                {
                    btnAutoSyncPlayer.IsEnabled = false;
                    btnAutoSyncPlayer.Content = "Syncing...";
                }

                string result = await _mediaPlayerSyncService.TrySyncActivePlayersAsync(globalOffsetMs, force: true, waitForLock: true);
                if (!_isClosing && lblPlayerSyncStatus != null)
                {
                    lblPlayerSyncStatus.Text = result;
                    lblPlayerSyncStatus.Foreground = result.StartsWith("🟢", StringComparison.Ordinal)
                        ? Brushes.LightGreen
                        : SyncIdleBrush;
                }
            }
            catch (Exception ex)
            {
                AppLogger.LogError("BtnAutoSyncPlayer_Click", ex);
                Debug.WriteLine($"[BtnAutoSyncPlayer Error] {ex.Message}");
            }
            finally
            {
                _isManualSyncRunning = false;
                try
                {
                    await Task.Delay(500);
                    if (!_isClosing && btnAutoSyncPlayer != null)
                    {
                        btnAutoSyncPlayer.IsEnabled = true;
                        btnAutoSyncPlayer.Content = "⚡ Sync Player";
                    }
                }
                catch { }
            }
        }

        private void BtnExtensionHelp_Click(object? sender, RoutedEventArgs e)
        {
            SafeRun("BtnExtensionHelp_Click", () =>
            {
                // Open the official Firefox Add-ons Store page directly for 1-click installation
                using var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = "https://addons.mozilla.org/en-US/firefox/addon/soundpair/",
                    UseShellExecute = true
                });
            });
        }

        private void BtnChromeExt_Click(object? sender, RoutedEventArgs e)
        {
            SafeRun("BtnChromeExt_Click", () =>
            {
                string exeDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
                string targetDir = Path.Combine(exeDir, "SoundPair_Extension");

                // Extract the embedded extension zip so Chrome/Edge/Brave users can load unpacked even from standalone SoundPair.exe
                using var stream = typeof(MainWindow).Assembly.GetManifestResourceStream("SoundPair.browser_extension.zip");
                if (stream != null)
                {
                    Directory.CreateDirectory(targetDir);
                    string fullTargetDir = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    using var archive = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Read);
                    foreach (var entry in archive.Entries)
                    {
                        if (string.IsNullOrEmpty(entry.Name)) continue;
                        string destPath = Path.GetFullPath(Path.Combine(targetDir, entry.FullName));
                        if (!destPath.StartsWith(fullTargetDir, StringComparison.OrdinalIgnoreCase)) continue;
                        string? destParent = Path.GetDirectoryName(destPath);
                        if (!string.IsNullOrEmpty(destParent)) Directory.CreateDirectory(destParent);
                        using var entryStream = entry.Open();
                        using var fileStream = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.Read);
                        entryStream.CopyTo(fileStream);
                    }
                }
                else
                {
                    // Fallback to local browser_extension folder if running from source
                    string localExt = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "browser_extension");
                    if (Directory.Exists(localExt)) targetDir = localExt;
                }

                if (Directory.Exists(targetDir))
                {
                    using var explorerProc = Process.Start(new ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = $"\"{targetDir}\"",
                        UseShellExecute = true
                    });

                    if (!_isClosing && !_isShowingDialog)
                    {
                        _isShowingDialog = true;
                        try
                        {
                            MessageBoxW(
                                _hwnd,
                                $"The extension folder has been extracted and opened:\n{targetDir}\n\n" +
                                "To install in Chrome, Edge, or Brave:\n" +
                                "1. Open chrome://extensions (or edge://extensions)\n" +
                                "2. Turn ON 'Developer mode' (top-right)\n" +
                                "3. Click 'Load unpacked' and select the 'SoundPair_Extension' folder.\n\n" +
                                "Tip: Firefox users can install in 1 click using the 🦊 Firefox button!",
                                "Install SoundPair Extension (Chrome / Edge / Brave)",
                                MB_OK | 0x00000040 /* MB_ICONINFORMATION */);
                        }
                        finally
                        {
                            _isShowingDialog = false;
                        }
                    }
                }
            });
        }

        #endregion

        private async void BtnCopyOffset_Click(object? sender, RoutedEventArgs e)
        {
            int seq = ++_copyOffsetSeq;
            try
            {
                if (_isClosing) return;
                var topLevel = TopLevel.GetTopLevel(this);
                if (topLevel?.Clipboard != null)
                {
                    string offsetText = globalOffsetMs > 0 ? $"-{globalOffsetMs} ms" : "0 ms";
                    await topLevel.Clipboard.SetTextAsync(offsetText);
                }
                if (!_isClosing && btnCopyOffset != null) btnCopyOffset.Content = "Copied! ✓";
                await Task.Delay(1500);
                if (!_isClosing && _copyOffsetSeq == seq && btnCopyOffset != null) btnCopyOffset.Content = "Copy Offset";
            }
            catch (Exception ex)
            {
                AppLogger.LogError("BtnCopyOffset_Click", ex);
            }
        }

        #region Streaming Engine

        private async void BtnStart_Click(object? sender, RoutedEventArgs? e)
        {
            if (_isClosing || isStreaming || _isStartStopBusy) return;
            if (sender != null)
            {
                _audioEngine.ResetCaptureRecoveryCounter();
            }
            _isStartStopBusy = true;
            if (isVisualCalibrating)
            {
                CloseSidePanel(true);
            }

            var dev1 = GetDeviceFromCombo(comboDevice1);
            var dev2 = GetDeviceFromCombo(comboDevice2);
            var dev3 = GetDeviceFromCombo(comboDevice3);

            if (dev1 == null && dev2 == null && dev3 == null)
            {
                _isStartStopBusy = false;
                ShowWarning("Please select at least one active output.");
                return;
            }

            try
            {
                btnStart.IsEnabled = false;
                comboDevice1.IsEnabled = comboDevice2.IsEnabled = comboDevice3.IsEnabled = false;
                if (btnGlobalCalibrate != null) btnGlobalCalibrate.IsEnabled = false;
                lblStatus.Foreground = Brushes.Orange;

                UpdateSlotPauseButtonUI(1, false);
                UpdateSlotPauseButtonUI(2, false);
                UpdateSlotPauseButtonUI(3, false);

                AppLogger.Log("[UI] BtnStart_Click starting stream...");
                _streamStartUtc = DateTime.UtcNow;
                await _audioEngine.StartStreamingAsync(
                    dev1, dev2, dev3,
                    chkMuteDefaultDevice?.IsChecked == true,
                    GetSlotConfig,
                    status =>
                    {
                        if (_isClosing) return;
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (!_isClosing && _audioEngine.IsInitializingStream && lblStatus != null)
                            {
                                lblStatus.Text = status;
                            }
                        });
                    });

                if (_isClosing)
                {
                    return;
                }

                if (!isStreaming)
                {
                    ApplyStoppedUIState();
                    return;
                }

                ApplySystemAndAppVolumes();

                btnStart.IsEnabled = false;
                btnStop.IsEnabled = true;
                btnStop.Background = StopActiveBrush;
                btnStop.Foreground = Brushes.White;
                if (btnGlobalCalibrate != null) btnGlobalCalibrate.IsEnabled = true;

                var waitingSlots = new List<int>(3);
                for (int s = 1; s <= 3; s++)
                {
                    if (_audioEngine.IsSlotAutoPaused(s)) waitingSlots.Add(s);
                }
                if (waitingSlots.Count > 0)
                {
                    lblStatus.Text = $"Status: Streaming live audio (Slot {string.Join("/", waitingSlots)} waiting to auto-resume)";
                    lblStatus.Foreground = Brushes.Orange;
                }
                else
                {
                    lblStatus.Text = "Status: Streaming live audio";
                    lblStatus.Foreground = Brushes.LightGreen;
                }

                // Sync with Browser Extension and active Media Players
                _browserSyncServer.IsStreaming = true;
                _browserSyncServer.CurrentOffsetMs = globalOffsetMs;
                if (globalOffsetMs > 0 && _mediaPlayerSyncService.IsAutoSyncEnabled)
                {
                    _ = _mediaPlayerSyncService.TrySyncActivePlayersAsync(globalOffsetMs, waitForLock: true);
                }
                _mediaPlayerWatcherTimer?.Start();
                _healthLogTimer?.Start();
            }
            catch (Exception ex)
            {
                AppLogger.LogError("BtnStart_Click Stream Failed", ex);
                if (!_isClosing)
                {
                    BtnStop_Click(null, null);
                    ShowError($"Stream failed: {ex.Message}");
                }
            }
            finally
            {
                _isStartStopBusy = false;
            }
        }

        private void OnSystemMuteObserved(bool muted)
        {
            if (_isClosing || !isStreaming || chkMuteDefaultDevice == null) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (_isClosing || !isStreaming) return;
                if (chkMuteDefaultDevice != null && chkMuteDefaultDevice.IsChecked != muted)
                {
                    _isSyncingSpeakerMute = true;
                    try
                    {
                        chkMuteDefaultDevice.IsChecked = muted;
                    }
                    finally
                    {
                        _isSyncingSpeakerMute = false;
                    }
                }
            });
        }

        private void ChkMuteDefaultDevice_Changed(object? sender, RoutedEventArgs e)
        {
            SafeRun("ChkMuteDefaultDevice_Changed", () =>
            {
                if (_isClosing || _isSyncingSpeakerMute) return;
                bool shouldMute = chkMuteDefaultDevice?.IsChecked == true;

                if (isStreaming)
                {
                    _audioEngine.SetDefaultSpeakerMute(shouldMute);
                    if (lblStatus != null)
                    {
                        lblStatus.Text = shouldMute
                            ? "Status: Streaming live audio (PC speaker muted)"
                            : "Status: Streaming live audio (PC speaker unmuted)";
                        lblStatus.Foreground = Brushes.LightGreen;
                    }
                }
            });
        }

        private void ChkAutoIsolateFarHeadset_Changed(object? sender, RoutedEventArgs e)
        {
            SafeRun("ChkAutoIsolateFarHeadset_Changed", () =>
            {
                if (_isClosing || _isApplyingSavedSettings || _audioEngine == null || _settingsService == null) return;
                bool autoIsolate = chkAutoIsolateFarHeadset?.IsChecked == true;
                bool disableMmcss = chkDisableMmcss?.IsChecked == true;
                _audioEngine.AutoIsolateStalledWireless = autoIsolate;
                _settingsService.Update(disableMmcss, autoIsolate);
                if (lblStatus != null)
                {
                    lblStatus.Text = autoIsolate
                        ? "Status: Near-headset auto-protection & auto-resume enabled"
                        : "Status: Near-headset auto-protection disabled";
                    lblStatus.Foreground = Brushes.LightGreen;
                }
            });
        }

        private void ChkDisableMmcss_Changed(object? sender, RoutedEventArgs e)
        {
            SafeRun("ChkDisableMmcss_Changed", () =>
            {
                if (_isClosing || _isApplyingSavedSettings || _audioEngine == null || _settingsService == null) return;
                bool disableMmcss = chkDisableMmcss?.IsChecked == true;
                bool autoIsolate = chkAutoIsolateFarHeadset?.IsChecked == true;
                _audioEngine.DisableMmcssPriority = disableMmcss;
                _settingsService.Update(disableMmcss, autoIsolate);
                if (lblStatus != null)
                {
                    lblStatus.Text = isStreaming
                        ? $"Status: Trackpad Safe Mode {(disableMmcss ? "enabled" : "disabled")} — Stop & Start streaming to apply"
                        : $"Status: Trackpad Safe Mode {(disableMmcss ? "enabled (No MMCSS)" : "disabled (MMCSS active)")}";
                    lblStatus.Foreground = isStreaming ? Brushes.Orange : Brushes.LightGreen;
                }
            });
        }

        private void SliderVol_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
        {
            SafeRun("SliderVol_ValueChanged", () =>
            {
                if (_isClosing || lblVol1Val == null || lblVol2Val == null || lblVol3Val == null) return;

                if (sender == sliderVol1 && !_isSyncingVolume1)
                {
                    Volatile.Write(ref _lastUserVol1ChangeTime, Stopwatch.GetTimestamp());
                    lblVol1Val.Text = $"{(int)Math.Round(sliderVol1.Value)}%";
                    ApplySliderHardwareVolume(sliderVol1.Value, boundDevice1);
                }
                else if (sender == sliderVol2 && !_isSyncingVolume2)
                {
                    Volatile.Write(ref _lastUserVol2ChangeTime, Stopwatch.GetTimestamp());
                    lblVol2Val.Text = $"{(int)Math.Round(sliderVol2.Value)}%";
                    ApplySliderHardwareVolume(sliderVol2.Value, boundDevice2);
                }
                else if (sender == sliderVol3 && !_isSyncingVolume3)
                {
                    Volatile.Write(ref _lastUserVol3ChangeTime, Stopwatch.GetTimestamp());
                    lblVol3Val.Text = $"{(int)Math.Round(sliderVol3.Value)}%";
                    ApplySliderHardwareVolume(sliderVol3.Value, boundDevice3);
                }
            });
        }

        private void ApplySliderHardwareVolume(double sliderVal, MMDevice? boundDev)
        {
            float volFactor = (float)(sliderVal / 100.0);
            ApplySystemAndAppVolumes();

            if (boundDev != null)
            {
                try
                {
                    float clampedVol = Math.Max(0.0f, Math.Min(1.0f, volFactor));
                    if (Math.Abs(boundDev.AudioEndpointVolume.MasterVolumeLevelScalar - clampedVol) > 0.004f)
                        boundDev.AudioEndpointVolume.MasterVolumeLevelScalar = clampedVol;
                }
                catch { }
            }
        }

        private bool _isUpdatingDelayText = false;
        private int _copyOffsetSeq = 0;
        private int _applyCalSeq = 0;
        private int _clearSavedSeq = 0;
        private readonly int[] _delaySaveSeq = new int[4];
        private readonly (object? content, IBrush? bg, IBrush? fg, bool captured)[] _origSaveBtnStyles = new (object?, IBrush?, IBrush?, bool)[4];

        private void BtnDelayDown_Click(object? sender, RoutedEventArgs e)
        {
            SafeRun("BtnDelayDown_Click", () =>
            {
                CommitDelayInputsAndFocusStage();
                if (sender is Button btn && btn.Tag is string tagStr && int.TryParse(tagStr, out int slot) && slot >= 1 && slot <= 3)
                {
                    int current = slot switch { 1 => delay1Ms, 2 => delay2Ms, 3 => delay3Ms, _ => 0 };
                    SetSlotDelay(slot, Math.Max(0, current - 10));
                }
            });
        }

        private void BtnDelayUp_Click(object? sender, RoutedEventArgs e)
        {
            SafeRun("BtnDelayUp_Click", () =>
            {
                CommitDelayInputsAndFocusStage();
                if (sender is Button btn && btn.Tag is string tagStr && int.TryParse(tagStr, out int slot) && slot >= 1 && slot <= 3)
                {
                    int current = slot switch { 1 => delay1Ms, 2 => delay2Ms, 3 => delay3Ms, _ => 0 };
                    SetSlotDelay(slot, current + 10);
                }
            });
        }

        private void BtnDelayReset_Click(object? sender, RoutedEventArgs e)
        {
            SafeRun("BtnDelayReset_Click", () =>
            {
                CommitDelayInputsAndFocusStage();
                if (sender is Button btn && btn.Tag is string tagStr && int.TryParse(tagStr, out int slot) && slot >= 1 && slot <= 3)
                {
                    SetSlotDelay(slot, 0);
                }
            });
        }

        private async void BtnDelaySave_Click(object? sender, RoutedEventArgs e)
        {
            try
            {
                CommitDelayInputsAndFocusStage();
                if (sender is Button btn && btn.Tag is string tagStr && int.TryParse(tagStr, out int slot) && slot >= 1 && slot <= 3)
                {
                    var dev = slot switch
                    {
                        1 => GetDeviceFromCombo(comboDevice1),
                        2 => GetDeviceFromCombo(comboDevice2),
                        3 => GetDeviceFromCombo(comboDevice3),
                        _ => null
                    };

                    if (dev == null)
                    {
                        ShowWarning($"Please select an active output device for Slot {slot} first.");
                        return;
                    }

                    int currentDelay = slot switch
                    {
                        1 => delay1Ms,
                        2 => delay2Ms,
                        3 => delay3Ms,
                        _ => 0
                    };

                    string savedDevName = SafeFriendlyName(dev);
                    SaveDeviceDelay(savedDevName, currentDelay);

                    if (isStreaming)
                    {
                        ApplyDelays();
                    }

                    if (lblStatus != null)
                    {
                        lblStatus.Text = $"Status: Saved {currentDelay} ms delay for Slot {slot} ({savedDevName})!";
                        lblStatus.Foreground = Brushes.LightGreen;
                    }

                    if (!_origSaveBtnStyles[slot].captured)
                    {
                        _origSaveBtnStyles[slot] = (btn.Content, btn.Background, btn.Foreground, true);
                    }

                    int seq = ++_delaySaveSeq[slot];
                    btn.Content = "Saved! ✓";
                    btn.Background = SavedBtnBgBrush;
                    btn.Foreground = SavedBtnFgBrush;
                    await Task.Delay(1500);
                    if (!_isClosing && _delaySaveSeq[slot] == seq)
                    {
                        var orig = _origSaveBtnStyles[slot];
                        btn.Content = orig.content;
                        btn.Background = orig.bg;
                        btn.Foreground = orig.fg;
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.LogError("BtnDelaySave_Click", ex);
            }
        }

        private void TxtDelay_TextChanged(object? sender, TextChangedEventArgs e)
        {
            SafeRun("TxtDelay_TextChanged", () =>
            {
                if (_isUpdatingDelayText) return;
                if (sender is TextBox tb && tb.Tag is string tagStr && int.TryParse(tagStr, out int slot))
                {
                    string text = tb.Text?.Trim() ?? "";
                    if (string.IsNullOrEmpty(text)) return;

                    if (int.TryParse(text, out int parsed))
                    {
                        int clamped = Math.Clamp(parsed, 0, 3000);
                        switch (slot)
                        {
                            case 1: delay1Ms = clamped; break;
                            case 2: delay2Ms = clamped; break;
                            case 3: delay3Ms = clamped; break;
                        }

                        _audioEngine.SetSlotDelayValues(delay1Ms, delay2Ms, delay3Ms);
                        _audioEngine.UpdateMaxBacklogLimits();
                        RecalculateGlobalOffsetFromSlots(syncPlayersNow: !isStreaming);

                        if (isStreaming)
                        {
                            DebounceApplyDelays();
                        }
                    }
                }
            });
        }

        private void TxtDelay_LostFocus(object? sender, RoutedEventArgs e)
        {
            SafeRun("TxtDelay_LostFocus", () =>
            {
                if (sender is TextBox tb && tb.Tag is string tagStr && int.TryParse(tagStr, out int slot))
                {
                    CommitSingleDelayTextBox(tb, slot);
                }
            });
        }

        private void SetSlotDelay(int slotIndex, int newDelayMs, bool applyIfStreaming = true)
        {
            int clamped = Math.Clamp(newDelayMs, 0, 3000);
            _isUpdatingDelayText = true;
            try
            {
                switch (slotIndex)
                {
                    case 1:
                        delay1Ms = clamped;
                        if (txtDelay1 != null && txtDelay1.Text != clamped.ToString(CultureInfo.InvariantCulture))
                            txtDelay1.Text = clamped.ToString(CultureInfo.InvariantCulture);
                        break;
                    case 2:
                        delay2Ms = clamped;
                        if (txtDelay2 != null && txtDelay2.Text != clamped.ToString(CultureInfo.InvariantCulture))
                            txtDelay2.Text = clamped.ToString(CultureInfo.InvariantCulture);
                        break;
                    case 3:
                        delay3Ms = clamped;
                        if (txtDelay3 != null && txtDelay3.Text != clamped.ToString(CultureInfo.InvariantCulture))
                            txtDelay3.Text = clamped.ToString(CultureInfo.InvariantCulture);
                        break;
                }
            }
            finally
            {
                _isUpdatingDelayText = false;
            }

            _audioEngine.SetSlotDelayValues(delay1Ms, delay2Ms, delay3Ms);
            _audioEngine.UpdateMaxBacklogLimits();
            if (applyIfStreaming)
            {
                RecalculateGlobalOffsetFromSlots();
                if (isStreaming)
                {
                    DebounceApplyDelays();
                }
            }
        }

        private void RecalculateGlobalOffsetFromSlots(bool syncPlayersNow = true)
        {
            int EffectiveSlotLatency(ComboBox cb, int slotDelayMs)
            {
                var dev = GetDeviceFromCombo(cb);
                if (dev == null) return 0;
                int baseLat = GetSavedProfileLatency(SafeFriendlyName(dev)) ?? 0;
                return baseLat + slotDelayMs;
            }

            int effectiveMax = Math.Max(
                EffectiveSlotLatency(comboDevice1, delay1Ms),
                Math.Max(
                    EffectiveSlotLatency(comboDevice2, delay2Ms),
                    EffectiveSlotLatency(comboDevice3, delay3Ms)));

            UpdateGlobalOffset(effectiveMax, syncPlayersNow);
        }

        private void DebounceApplyDelays()
        {
            if (_isClosing) return;
            if (_delayDebounceTimer == null)
            {
                _delayDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
                _delayDebounceTimer.Tick += (s, ev) => SafeRun("DelayDebounceTimer.Tick", () =>
                {
                    _delayDebounceTimer?.Stop();
                    if (!_isClosing && isStreaming)
                    {
                        ApplyDelays();
                        SyncMediaPlayersToCurrentOffset();
                    }
                });
            }
            _delayDebounceTimer.Stop();
            _delayDebounceTimer.Start();
        }

        private void ApplySystemAndAppVolumes()
        {
            _audioEngine.ApplySystemAndAppVolumes(
                (float)(sliderVol1.Value / 100.0), boundDevice1 != null,
                (float)(sliderVol2.Value / 100.0), boundDevice2 != null,
                (float)(sliderVol3.Value / 100.0), boundDevice3 != null);
        }

        private void ApplyDelays()
        {
            _audioEngine.ApplyDelays(delay1Ms, delay2Ms, delay3Ms);
        }

        private void ApplyStoppedUIState()
        {
            UpdateSlotPauseButtonUI(1, false);
            UpdateSlotPauseButtonUI(2, false);
            UpdateSlotPauseButtonUI(3, false);

            if (btnStart != null) btnStart.IsEnabled = true;
            if (btnStop != null)
            {
                btnStop.IsEnabled = false;
                btnStop.Background = StopIdleBrush;
                btnStop.Foreground = Brushes.White;
            }

            if (comboDevice1 != null) comboDevice1.IsEnabled = true;
            if (comboDevice2 != null) comboDevice2.IsEnabled = true;
            if (comboDevice3 != null) comboDevice3.IsEnabled = true;
            if (btnGlobalCalibrate != null) btnGlobalCalibrate.IsEnabled = true;
            if (lblStatus != null)
            {
                lblStatus.Text = "Status: Stopped";
                lblStatus.Foreground = TextSecBrush;
            }

            _browserSyncServer.IsStreaming = false;
            _browserSyncServer.ActivePlayerStatus = "None";
            if (lblPlayerSyncStatus != null)
            {
                lblPlayerSyncStatus.Text = "⚡ Auto-Sync: Idle (Ready for PotPlayer / VLC / MPC-HC)";
                lblPlayerSyncStatus.Foreground = SyncIdleBrush;
            }
        }

        private void BtnStop_Click(object? sender, RoutedEventArgs? e)
        {
            SafeRun("BtnStop_Click", () =>
            {
                _mediaPlayerWatcherTimer?.Stop();
                _healthLogTimer?.Stop();
                _delayDebounceTimer?.Stop();
                if (_isClosing)
                {
                    try { _mediaPlayerSyncService.ResetSyncedPlayerDelayAsync().Wait(1200); } catch { }
                }
                else
                {
                    _ = _mediaPlayerSyncService.ResetSyncedPlayerDelayAsync();
                }

                _audioEngine.StopStreaming();

                // Refresh device dropdowns in case headsets connected/disconnected while streaming
                if (!_isClosing)
                {
                    ApplyStoppedUIState();
                    LoadAudioDevices();
                    if (lblStatus != null)
                    {
                        lblStatus.Text = "Status: Stopped";
                        lblStatus.Foreground = TextSecBrush;
                    }
                }
                AppLogger.Log("[UI] BtnStop_Click completed.");
            });
        }

        #endregion

        protected override void OnClosing(WindowClosingEventArgs e)
        {
            _isClosing = true;
            _audioEngine.MarkClosing();
            App.WakeupRequested -= OnAppWakeupRequested;
            try
            {
                _mediaPlayerWatcherTimer?.Stop();
                _mediaPlayerWatcherTimer = null;
                _healthLogTimer?.Stop();
                _healthLogTimer = null;
                _autoDropTimer?.Stop();
                _autoDropTimer = null;
                _browserSyncServer.Stop();

                debounceTimer?.Stop();
                debounceTimer = null;
                _delayDebounceTimer?.Stop();
                _delayDebounceTimer = null;

                UnhookWndProc();
            }
            catch (Exception ex)
            {
                AppLogger.LogError("OnClosing", ex);
            }

            base.OnClosing(e);
        }

        protected override void OnClosed(EventArgs e)
        {
            try
            {
                CloseSidePanel(true);
                UnbindAllDevices();

                if (_trayIcon != null)
                {
                    _trayIcon.IsVisible = false;
                    _trayIcon.Dispose();
                    _trayIcon = null;
                }

                if (isStreaming || _mediaPlayerSyncService.HasSyncedPlayer)
                {
                    _mediaPlayerWatcherTimer?.Stop();
                    _healthLogTimer?.Stop();
                    _delayDebounceTimer?.Stop();
                    try { _mediaPlayerSyncService.ResetSyncedPlayerDelayAsync().Wait(1200); } catch { }
                }

                _audioEngine.SystemVolumeChanged -= OnEngineSystemVolumeChanged;
                _audioEngine.SystemMuteObserved -= OnSystemMuteObserved;
                _audioEngine.SlotRecoveryNeeded -= OnEngineSlotRecoveryNeeded;
                _audioEngine.CaptureRecoveryNeeded -= OnEngineCaptureRecoveryNeeded;
                _audioEngine.SlotAutoPaused -= OnEngineSlotAutoPaused;
                _audioEngine.SlotRestored -= OnEngineSlotRestored;

                comboDevice1.SelectionChanged -= ComboDevice1_SelectionChanged;
                comboDevice2.SelectionChanged -= ComboDevice2_SelectionChanged;
                comboDevice3.SelectionChanged -= ComboDevice3_SelectionChanged;

                _mediaPlayerSyncService.OnSyncStatusChanged -= OnMediaSyncStatusChanged;
                _mediaPlayerSyncService.OnPlayerSynced -= OnMediaPlayerSynced;
                _mediaPlayerSyncService.OnPlayerSyncCleared -= OnMediaPlayerSyncCleared;
                _mediaPlayerSyncService.Dispose();

                _audioEngine.Dispose();
                RestoreOriginalDefaultDevice();

                foreach (var d in _cachedDevices)
                {
                    try { d.Dispose(); } catch { }
                }
                _cachedDevices.Clear();

                _browserSyncServer.Dispose();
            }
            catch (Exception ex)
            {
                AppLogger.LogError("OnClosed", ex);
            }

            base.OnClosed(e);
        }
    }

    [ComImport]
    [Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
    internal class PolicyConfigClient { }

    [ComImport]
    [Guid("F8679F50-850A-41CF-9C72-430F290290C8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IPolicyConfig
    {
        [PreserveSig]
        int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, out IntPtr ppFormat);
        [PreserveSig]
        int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bDefault, out IntPtr ppFormat);
        [PreserveSig]
        int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName);
        [PreserveSig]
        int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr pEndpointFormat, IntPtr mixFormat);
        [PreserveSig]
        int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bDefault, out long pmftDefaultPeriod, out long pmftMinimumPeriod);
        [PreserveSig]
        int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, ref long pmftPeriod);
        [PreserveSig]
        int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, out IntPtr pMode);
        [PreserveSig]
        int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr mode);
        [PreserveSig]
        int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bFxStore, IntPtr key, out IntPtr pv);
        [PreserveSig]
        int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bFxStore, IntPtr key, IntPtr pv);
        [PreserveSig]
        int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, Role eRole);
        [PreserveSig]
        int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bVisible);
    }
}
