using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SoundPair
{
    /// <summary>
    /// MediaPlayerSyncService automatically synchronizes video playback in external desktop
    /// media players with SoundPair's global audio latency offset.
    /// 
    /// Supported Players & Protocols:
    /// 1. PotPlayer: Win32 PostMessage(WM_COMMAND) with native command IDs:
    ///    - 10190: Reset audio delay to 0ms
    ///    - 10191: Audio sync faster (-50ms per step, effectively delaying video)
    /// 2. MPC-HC / MPC-BE: Win32 PostMessage(WM_COMMAND) with native command IDs:
    ///    - 907: Reset audio delay to 0ms
    ///    - 906: Audio delay minus (-10ms per step)
    /// 3. VLC Media Player:
    ///    - Primary: HTTP JSON API on localhost:8080 (audiodelay command)
    ///    - Fallback: Non-blocking Win32 WM_KEYDOWN/WM_KEYUP keystrokes with cached vlcrc hotkey extraction
    /// 4. MPV / MPV.net:
    ///    - Local Windows Named Pipe IPC (\\.\pipe\mpvsocket) sending JSON-RPC: {"command": ["set_property", "audio-delay", offset]}
    /// </summary>
    public class MediaPlayerSyncService : IDisposable
    {
        #region Win32 Imports

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        private const uint WM_COMMAND = 0x0111;
        private const uint WM_KEYDOWN = 0x0100;
        private const uint WM_KEYUP = 0x0101;

        #endregion

        #region Player Command Constants

        // PotPlayer WM_COMMAND IDs
        private const int POTPLAYER_CMD_AUDIO_SYNC_RESET = 10190;
        private const int POTPLAYER_CMD_AUDIO_SYNC_FASTER = 10191; // -0.05s (delays video relative to audio)
        private const int POTPLAYER_CMD_AUDIO_SYNC_SLOWER = 10192; // +0.05s

        // MPC-HC WM_COMMAND IDs
        private const int MPCHC_CMD_AUDIO_DELAY_PLUS = 905;   // +10ms
        private const int MPCHC_CMD_AUDIO_DELAY_MINUS = 906;  // -10ms (delays video relative to audio)
        private const int MPCHC_CMD_AUDIO_DELAY_RESET = 907;  // 0ms

        #endregion

        public event Action<string>? OnSyncStatusChanged;
        public event Action<int, string, int, bool>? OnPlayerSynced;
        public event Action? OnPlayerSyncCleared;

        // Concurrency lock to prevent concurrent sync operations from colliding or freezing
        private readonly SemaphoreSlim _syncLock = new SemaphoreSlim(1, 1);
        private long _syncGeneration = 0;
        private volatile bool _disposed = false;

        // Process & Offset state tracking: Prevents sending redundant messages when offset hasn't changed
        private int _syncedPid = 0;
        private string _syncedPlayerType = string.Empty;
        private int _syncedOffset = 0;
        private bool _syncedViaHttp = false;
        private int _syncedVlcSteps = 0;
        private string _lastEmittedStatus = string.Empty;

        private void EmitStatus(string status)
        {
            if (_disposed || status == _lastEmittedStatus) return;
            _lastEmittedStatus = status;
            OnSyncStatusChanged?.Invoke(status);
        }

        // Cached VLC hotkeys to avoid constant disk I/O on vlcrc configuration file
        private char _cachedVlcDown = 'J';
        private char _cachedVlcUp = 'K';
        private long _lastVlcrcCheckTime = 0;

        private static readonly HttpClient _httpClient = new HttpClient { Timeout = TimeSpan.FromMilliseconds(250) };
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        public bool IsAutoSyncEnabled { get; set; } = true;
        public bool HasSyncedPlayer => _syncedPid > 0;

        /// <summary>
        /// Detects any active desktop media player process and applies the calibrated delay offset.
        /// </summary>
        public async Task<string> TrySyncActivePlayersAsync(int offsetMs, bool force = false, bool waitForLock = false)
        {
            if (_disposed) return "Auto-Sync: Idle";
            if (offsetMs < 0) offsetMs = 0;
            long startGen = Volatile.Read(ref _syncGeneration);

            // Optionally wait briefly (e.g. startup/start after reset) or skip gracefully on periodic ticks
            bool acquired = false;
            try
            {
                acquired = await _syncLock.WaitAsync(waitForLock ? 4000 : 0).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                return "Auto-Sync: Idle";
            }

            if (!acquired)
            {
                return "Syncing in progress...";
            }

            try
            {
                if (_disposed || Volatile.Read(ref _syncGeneration) != startGen)
                {
                    return "Auto-Sync: Idle";
                }

                // Run on background thread to keep UI completely responsive
                return await Task.Run(async () =>
                {
                    if (_disposed || Volatile.Read(ref _syncGeneration) != startGen)
                    {
                        return "Auto-Sync: Idle";
                    }

                    if (!force && _syncedPid > 0 && _syncedOffset == offsetMs)
                    {
                        using var aliveProc = TryGetSyncedPlayerProcess(_syncedPid, _syncedPlayerType);
                        if (aliveProc != null)
                        {
                            string syncedStatus = FormatSyncedStatus(_syncedPlayerType, offsetMs);
                            EmitStatus(syncedStatus);
                            return syncedStatus;
                        }
                        else
                        {
                            ClearInternalTracking();
                            OnPlayerSyncCleared?.Invoke();
                        }
                    }

                    // Find any active media player in a single, memory-safe pass
                    var (proc, playerType) = FindActivePlayerProcess();
                    if (proc == null)
                    {
                        bool wasSynced = _syncedPid > 0;
                        ClearInternalTracking();
                        if (wasSynced)
                        {
                            OnPlayerSyncCleared?.Invoke();
                        }

                        if (_disposed || Volatile.Read(ref _syncGeneration) != startGen)
                        {
                            return "Auto-Sync: Idle";
                        }

                        string idle = offsetMs > 0
                            ? $"Waiting for media player (Offset: -{offsetMs} ms)"
                            : "No offset needed (0 ms)";
                        EmitStatus(idle);
                        return idle;
                    }

                    using (proc)
                    {
                        if (_syncedPid > 0 && proc.Id != _syncedPid && _syncedOffset > 0)
                        {
                            using var prevProc = TryGetSyncedPlayerProcess(_syncedPid, _syncedPlayerType);
                            if (prevProc != null)
                            {
                                await ResetPlayerToZeroAsync(prevProc, _syncedPlayerType, _syncedOffset, _syncedViaHttp, _syncedVlcSteps);
                            }
                            ClearInternalTracking();
                            OnPlayerSyncCleared?.Invoke();
                        }

                        if (_disposed || Volatile.Read(ref _syncGeneration) != startGen)
                        {
                            return "Auto-Sync: Idle";
                        }

                        bool success = false;
                        bool usedHttp = false;
                        int vlcSteps = 0;
                        switch (playerType)
                        {
                            case "PotPlayer":
                                success = await TrySyncPotPlayerAsync(proc, offsetMs, force);
                                break;
                            case "VLC":
                                (success, usedHttp, vlcSteps) = await TrySyncVlcAsync(proc, offsetMs, force);
                                break;
                            case "MPC-HC":
                                success = await TrySyncMpcHcAsync(proc, offsetMs, force);
                                break;
                            case "MPV":
                                success = await TrySyncMpvAsync(proc, offsetMs, force);
                                break;
                        }

                        if (success)
                        {
                            // If a reset/stop started while we were applying delay to the player, immediately
                            // undo that delay and leave internal/journal/UI state clean.
                            if (_disposed || Volatile.Read(ref _syncGeneration) != startGen)
                            {
                                if (offsetMs > 0)
                                {
                                    int stepsToReset = playerType == "VLC" && !usedHttp ? vlcSteps : 0;
                                    try { await ResetPlayerToZeroAsync(proc, playerType, offsetMs, usedHttp, stepsToReset); } catch { }
                                }
                                ClearInternalTracking();
                                _lastEmittedStatus = string.Empty;
                                if (!_disposed) OnPlayerSyncCleared?.Invoke();
                                return "Auto-Sync: Idle";
                            }

                            bool stateChanged = _syncedPid != proc.Id
                                || !string.Equals(_syncedPlayerType, playerType, StringComparison.Ordinal)
                                || _syncedOffset != offsetMs
                                || _syncedViaHttp != usedHttp;

                            _syncedPid = proc.Id;
                            _syncedPlayerType = playerType;
                            _syncedOffset = offsetMs;
                            _syncedViaHttp = usedHttp;
                            _syncedVlcSteps = playerType == "VLC" && !usedHttp ? vlcSteps : 0;

                            if (stateChanged)
                            {
                                AppLogger.Log($"[MediaPlayerSync] Synced {playerType} (pid={proc.Id}, offset=-{offsetMs}ms, viaHttp={usedHttp}, vlcSteps={_syncedVlcSteps})");
                                if (offsetMs > 0)
                                {
                                    OnPlayerSynced?.Invoke(proc.Id, playerType, offsetMs, usedHttp);
                                }
                                else
                                {
                                    OnPlayerSyncCleared?.Invoke();
                                }
                            }

                            string status = FormatSyncedStatus(playerType, offsetMs);
                            EmitStatus(status);
                            return status;
                        }
                    }

                    if (_disposed || Volatile.Read(ref _syncGeneration) != startGen)
                    {
                        return "Auto-Sync: Idle";
                    }

                    string fallbackStatus = offsetMs > 0
                        ? $"Waiting for media player (Offset: -{offsetMs} ms)"
                        : "No offset needed (0 ms)";
                    EmitStatus(fallbackStatus);
                    return fallbackStatus;
                });
            }
            catch (Exception ex)
            {
                AppLogger.LogError("MediaPlayerSync TrySyncActivePlayersAsync", ex);
                Debug.WriteLine($"[MediaPlayerSync] Error: {ex.Message}");
                return "Auto-Sync: Ready";
            }
            finally
            {
                if (acquired)
                {
                    try { _syncLock.Release(); } catch (ObjectDisposedException) { }
                }
            }
        }

        #region Fast Process Enumeration & Disposal

        private static readonly (string ProcessName, string PlayerType)[] TargetPlayers = new[]
        {
            ("PotPlayer64", "PotPlayer"),
            ("PotPlayer", "PotPlayer"),
            ("vlc", "VLC"),
            ("mpc-hc64", "MPC-HC"),
            ("mpc-hc", "MPC-HC"),
            ("mpc-be64", "MPC-HC"),
            ("mpc-be", "MPC-HC"),
            ("mpv", "MPV"),
            ("mpvnet", "MPV")
        };

        private static (Process? proc, string type) FindActivePlayerProcess()
        {
            Process[] allProcs;
            try
            {
                allProcs = Process.GetProcesses();
            }
            catch
            {
                return (null, string.Empty);
            }

            Process? matched = null;
            string matchedType = string.Empty;
            int bestPriority = int.MaxValue;
            bool bestHasWindow = false;

            foreach (var p in allProcs)
            {
                bool keep = false;
                try
                {
                    string name = p.ProcessName;
                    for (int i = 0; i < TargetPlayers.Length && i <= bestPriority; i++)
                    {
                        if (string.Equals(name, TargetPlayers[i].ProcessName, StringComparison.OrdinalIgnoreCase))
                        {
                            bool hasWindow = false;
                            try { hasWindow = p.MainWindowHandle != IntPtr.Zero; } catch { }

                            if (i < bestPriority || (!bestHasWindow && hasWindow))
                            {
                                matched?.Dispose();
                                matched = p;
                                matchedType = TargetPlayers[i].PlayerType;
                                bestPriority = i;
                                bestHasWindow = hasWindow;
                                keep = true;
                            }
                            break;
                        }
                    }
                }
                catch { }

                if (!keep)
                {
                    try { p.Dispose(); } catch { }
                }
            }

            return (matched, matchedType);
        }

        private static Process? TryGetSyncedPlayerProcess(int pid, string playerType)
        {
            if (pid <= 0 || string.IsNullOrWhiteSpace(playerType)) return null;
            try
            {
                var p = Process.GetProcessById(pid);
                if (p.HasExited)
                {
                    p.Dispose();
                    return null;
                }

                string name = p.ProcessName;
                foreach (var entry in TargetPlayers)
                {
                    if (string.Equals(entry.PlayerType, playerType, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(entry.ProcessName, name, StringComparison.OrdinalIgnoreCase))
                    {
                        return p;
                    }
                }

                p.Dispose();
                return null;
            }
            catch
            {
                return null;
            }
        }

        private static string FormatSyncedStatus(string playerType, int offsetMs)
            => offsetMs > 0
                ? $"🟢 Auto-Synced {playerType} (-{offsetMs} ms)"
                : $"🟢 Auto-Synced {playerType} (0 ms)";

        private static bool IsGenericHotkeyChar(string val)
            => val.Length == 1 && char.IsAsciiLetterOrDigit(val[0]);

        private void ClearInternalTracking()
        {
            _syncedPid = 0;
            _syncedPlayerType = string.Empty;
            _syncedOffset = 0;
            _syncedViaHttp = false;
            _syncedVlcSteps = 0;
        }

        public void ResetSyncedTracking()
        {
            Interlocked.Increment(ref _syncGeneration);
            ClearInternalTracking();
            _lastEmittedStatus = string.Empty;
            OnPlayerSyncCleared?.Invoke();
        }

        /// <summary>
        /// Resets any currently synced media player's audio delay back to 0 ms and clears tracking.
        /// Safe to call from Stop or OnClosed; waits cleanly for any in-flight sync operation first.
        /// </summary>
        public Task ResetSyncedPlayerDelayAsync(int lockTimeoutMs = 1500)
        {
            Interlocked.Increment(ref _syncGeneration);
            if (_disposed) return Task.CompletedTask;

            return Task.Run(async () =>
            {
                bool acquired = false;
                try
                {
                    acquired = await _syncLock.WaitAsync(lockTimeoutMs);
                    if (!acquired || _disposed) return;

                    if (_syncedPid > 0 && _syncedOffset > 0 && !string.IsNullOrEmpty(_syncedPlayerType))
                    {
                        using var proc = TryGetSyncedPlayerProcess(_syncedPid, _syncedPlayerType);
                        if (proc != null)
                        {
                            AppLogger.Log($"[MediaPlayerSync] Resetting {_syncedPlayerType} (pid={_syncedPid}, offset=-{_syncedOffset}ms, viaHttp={_syncedViaHttp}, vlcSteps={_syncedVlcSteps})");
                            await ResetPlayerToZeroAsync(proc, _syncedPlayerType, _syncedOffset, _syncedViaHttp, _syncedVlcSteps);
                        }
                    }
                }
                catch (ObjectDisposedException) { }
                catch (Exception ex)
                {
                    AppLogger.LogError("MediaPlayerSync ResetSyncedPlayerDelayAsync", ex);
                    Debug.WriteLine($"[MediaPlayerSync] Reset Error: {ex.Message}");
                }
                finally
                {
                    if (acquired)
                    {
                        ClearInternalTracking();
                        _lastEmittedStatus = string.Empty;
                        if (!_disposed) OnPlayerSyncCleared?.Invoke();
                        try { _syncLock.Release(); } catch (ObjectDisposedException) { }
                    }
                }
            });
        }

        /// <summary>
        /// Resets a media player left delayed by an unclean previous SoundPair exit before new sync ticks run.
        /// </summary>
        public Task RestoreRecoveredPlayerAndResetAsync(int pid, string playerType, int offsetMs, bool viaHttp)
        {
            if (pid <= 0 || offsetMs <= 0 || string.IsNullOrWhiteSpace(playerType))
            {
                return Task.CompletedTask;
            }

            return Task.Run(async () =>
            {
                bool acquired = false;
                try
                {
                    if (_disposed) return;
                    await _syncLock.WaitAsync();
                    acquired = true;
                    if (_disposed) return;

                    using var proc = TryGetSyncedPlayerProcess(pid, playerType);
                    if (proc != null)
                    {
                        AppLogger.Log($"[MediaPlayerSync] Recovering/resetting leftover {playerType} (pid={pid}, offset=-{offsetMs}ms, viaHttp={viaHttp})");
                        int steps = playerType == "VLC" && !viaHttp ? (int)Math.Round(offsetMs / 50.0) : 0;
                        await ResetPlayerToZeroAsync(proc, playerType, offsetMs, viaHttp, steps);
                    }
                }
                catch (ObjectDisposedException) { }
                catch (Exception ex)
                {
                    AppLogger.LogError("MediaPlayerSync RestoreRecoveredPlayerAndResetAsync", ex);
                    Debug.WriteLine($"[MediaPlayerSync] Recovery Reset Error: {ex.Message}");
                }
                finally
                {
                    if (acquired)
                    {
                        try { _syncLock.Release(); } catch (ObjectDisposedException) { }
                    }
                }
            });
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Interlocked.Increment(ref _syncGeneration);
            // Leave _syncLock without calling Dispose() so an in-flight Reset/Restore task finishing
            // slightly late never races SemaphoreSlim.Release(); managed SemaphoreSlim without AvailableWaitHandle uses 0 OS handles.
        }

        private async Task ResetPlayerToZeroAsync(Process proc, string playerType, int offsetMs, bool viaHttp, int vlcSteps)
        {
            try
            {
                switch (playerType)
                {
                    case "PotPlayer":
                        {
                            IntPtr hwnd = proc.MainWindowHandle;
                            if (hwnd == IntPtr.Zero) hwnd = FindWindow("PotPlayer64", null);
                            if (hwnd == IntPtr.Zero) hwnd = FindWindow("PotPlayer", null);
                            if (hwnd != IntPtr.Zero)
                            {
                                PostMessage(hwnd, WM_COMMAND, (IntPtr)POTPLAYER_CMD_AUDIO_SYNC_RESET, IntPtr.Zero);
                                await Task.Delay(25);
                            }
                            break;
                        }
                    case "MPC-HC":
                        {
                            IntPtr hwnd = proc.MainWindowHandle;
                            if (hwnd == IntPtr.Zero) hwnd = FindWindow("MediaPlayerClassicW", null);
                            if (hwnd != IntPtr.Zero)
                            {
                                PostMessage(hwnd, WM_COMMAND, (IntPtr)MPCHC_CMD_AUDIO_DELAY_RESET, IntPtr.Zero);
                                await Task.Delay(20);
                            }
                            break;
                        }
                    case "MPV":
                        {
                            string[] possiblePipes = { "mpvsocket", "mpv", "mpv-pipe" };
                            foreach (var pipeName in possiblePipes)
                            {
                                try
                                {
                                    using var pipeClient = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
                                    await pipeClient.ConnectAsync(80);
                                    using var writer = new StreamWriter(pipeClient, Utf8NoBom) { AutoFlush = true };
                                    await writer.WriteAsync("{\"command\": [\"set_property\", \"audio-delay\", 0.000]}\n");
                                    break;
                                }
                                catch { }
                            }
                            break;
                        }
                    case "VLC":
                        {
                            if (viaHttp)
                            {
                                try
                                {
                                    using var response = await _httpClient.GetAsync("http://127.0.0.1:8080/requests/status.json?command=audiodelay&val=0.000");
                                    if (response.IsSuccessStatusCode) return;
                                }
                                catch { }
                            }

                            IntPtr vlcHwnd = proc.MainWindowHandle;
                            if (vlcHwnd != IntPtr.Zero)
                            {
                                int stepsToReverse = vlcSteps > 0 ? vlcSteps : (int)Math.Round(offsetMs / 50.0);
                                var (_, upKey) = GetVlcHotkeysCached();
                                for (int i = 0; i < stepsToReverse; i++)
                                {
                                    PostMessage(vlcHwnd, WM_KEYDOWN, (IntPtr)upKey, IntPtr.Zero);
                                    await Task.Delay(15);
                                    PostMessage(vlcHwnd, WM_KEYUP, (IntPtr)upKey, IntPtr.Zero);
                                    await Task.Delay(10);
                                }
                            }
                            break;
                        }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MediaPlayerSync] ResetPlayerToZeroAsync Error: {ex.Message}");
            }
        }

        #endregion

        #region VLC Implementation

        private async Task<(bool success, bool viaHttp, int vlcSteps)> TrySyncVlcAsync(Process vlcProc, int offsetMs, bool force)
        {
            int pid;
            IntPtr vlcHwnd = IntPtr.Zero;
            try
            {
                pid = vlcProc.Id;
                vlcHwnd = vlcProc.MainWindowHandle;
            }
            catch { return (false, false, 0); }

            if (!force && _syncedPid == pid && _syncedOffset == offsetMs)
            {
                return (true, _syncedViaHttp, _syncedVlcSteps);
            }

            double offsetSeconds = offsetMs == 0 ? 0.0 : -(offsetMs / 1000.0);
            string offsetSecondsInvariant = offsetSeconds.ToString("F3", CultureInfo.InvariantCulture);

            // Attempt 1: VLC HTTP Web Interface
            try
            {
                string url = $"http://127.0.0.1:8080/requests/status.json?command=audiodelay&val={offsetSecondsInvariant}";
                using var response = await _httpClient.GetAsync(url);
                if (response.IsSuccessStatusCode)
                {
                    return (true, true, 0);
                }
            }
            catch { }

            // Attempt 2: Keystroke automation via Windows messages (non-blocking)
            if (vlcHwnd != IntPtr.Zero)
            {
                var (downKey, upKey) = GetVlcHotkeysCached();
                int targetSteps = (int)Math.Round(offsetMs / 50.0);

                if (_syncedPid != pid)
                {
                    for (int i = 0; i < targetSteps; i++)
                    {
                        PostMessage(vlcHwnd, WM_KEYDOWN, (IntPtr)downKey, IntPtr.Zero);
                        await Task.Delay(15);
                        PostMessage(vlcHwnd, WM_KEYUP, (IntPtr)downKey, IntPtr.Zero);
                        await Task.Delay(10);
                    }
                }
                else
                {
                    int prevSteps = _syncedViaHttp
                        ? (int)Math.Round(_syncedOffset / 50.0)
                        : (_syncedVlcSteps > 0 ? _syncedVlcSteps : (int)Math.Round(_syncedOffset / 50.0));

                    if (force)
                    {
                        // Reverse previously applied steps (even if originally set via HTTP) before re-applying from 0
                        for (int i = 0; i < prevSteps; i++)
                        {
                            PostMessage(vlcHwnd, WM_KEYDOWN, (IntPtr)upKey, IntPtr.Zero);
                            await Task.Delay(15);
                            PostMessage(vlcHwnd, WM_KEYUP, (IntPtr)upKey, IntPtr.Zero);
                            await Task.Delay(10);
                        }

                        for (int i = 0; i < targetSteps; i++)
                        {
                            PostMessage(vlcHwnd, WM_KEYDOWN, (IntPtr)downKey, IntPtr.Zero);
                            await Task.Delay(15);
                            PostMessage(vlcHwnd, WM_KEYUP, (IntPtr)downKey, IntPtr.Zero);
                            await Task.Delay(10);
                        }
                    }
                    else
                    {
                        int deltaSteps = targetSteps - prevSteps;

                        if (deltaSteps > 0)
                        {
                            for (int i = 0; i < deltaSteps; i++)
                            {
                                PostMessage(vlcHwnd, WM_KEYDOWN, (IntPtr)downKey, IntPtr.Zero);
                                await Task.Delay(15);
                                PostMessage(vlcHwnd, WM_KEYUP, (IntPtr)downKey, IntPtr.Zero);
                                await Task.Delay(10);
                            }
                        }
                        else if (deltaSteps < 0)
                        {
                            for (int i = 0; i < -deltaSteps; i++)
                            {
                                PostMessage(vlcHwnd, WM_KEYDOWN, (IntPtr)upKey, IntPtr.Zero);
                                await Task.Delay(15);
                                PostMessage(vlcHwnd, WM_KEYUP, (IntPtr)upKey, IntPtr.Zero);
                                await Task.Delay(10);
                            }
                        }
                    }
                }

                return (true, false, targetSteps);
            }

            return (false, false, 0);
        }

        private (char downKey, char upKey) GetVlcHotkeysCached()
        {
            long now = Stopwatch.GetTimestamp();
            if (_lastVlcrcCheckTime != 0 && (now - _lastVlcrcCheckTime) * 1000 / Stopwatch.Frequency < 30000)
            {
                return (_cachedVlcDown, _cachedVlcUp);
            }

            _lastVlcrcCheckTime = now;
            char down = 'J';
            char up = 'K';

            try
            {
                string vlcrcPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "vlc", "vlcrc");

                if (File.Exists(vlcrcPath))
                {
                    using var stream = new FileStream(vlcrcPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var reader = new StreamReader(stream, Encoding.UTF8);
                    string? line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        string trimmed = line.Trim();
                        if (trimmed.StartsWith("key-audiodelay-down="))
                        {
                            string val = trimmed.Substring("key-audiodelay-down=".Length).Trim();
                            if (IsGenericHotkeyChar(val)) down = char.ToUpperInvariant(val[0]);
                        }
                        else if (trimmed.StartsWith("key-audiodelay-up="))
                        {
                            string val = trimmed.Substring("key-audiodelay-up=".Length).Trim();
                            if (IsGenericHotkeyChar(val)) up = char.ToUpperInvariant(val[0]);
                        }
                    }
                }
            }
            catch { }

            _cachedVlcDown = down;
            _cachedVlcUp = up;
            return (down, up);
        }

        #endregion

        #region PotPlayer Implementation

        private async Task<bool> TrySyncPotPlayerAsync(Process potProc, int offsetMs, bool force)
        {
            int pid;
            IntPtr potHwnd = IntPtr.Zero;
            try
            {
                pid = potProc.Id;
                potHwnd = potProc.MainWindowHandle;
                if (potHwnd == IntPtr.Zero)
                {
                    potHwnd = FindWindow("PotPlayer64", null);
                    if (potHwnd == IntPtr.Zero) potHwnd = FindWindow("PotPlayer", null);
                }
            }
            catch { return false; }

            if (potHwnd == IntPtr.Zero) return false;

            if (!force && _syncedPid == pid && _syncedOffset == offsetMs)
            {
                return true;
            }

            // Step 1: Reset audio delay to 0 ms
            PostMessage(potHwnd, WM_COMMAND, (IntPtr)POTPLAYER_CMD_AUDIO_SYNC_RESET, IntPtr.Zero);
            await Task.Delay(25);

            // Step 2: Step audio faster (-0.05s / -50ms per step)
            int steps = (int)Math.Round(offsetMs / 50.0);
            for (int i = 0; i < steps; i++)
            {
                PostMessage(potHwnd, WM_COMMAND, (IntPtr)POTPLAYER_CMD_AUDIO_SYNC_FASTER, IntPtr.Zero);
                await Task.Delay(8);
            }

            return true;
        }

        #endregion

        #region MPC-HC / MPC-BE Implementation

        private async Task<bool> TrySyncMpcHcAsync(Process mpcProc, int offsetMs, bool force)
        {
            int pid;
            IntPtr mpcHwnd = IntPtr.Zero;
            try
            {
                pid = mpcProc.Id;
                mpcHwnd = mpcProc.MainWindowHandle;
                if (mpcHwnd == IntPtr.Zero)
                {
                    mpcHwnd = FindWindow("MediaPlayerClassicW", null);
                }
            }
            catch { return false; }

            if (mpcHwnd == IntPtr.Zero) return false;

            if (!force && _syncedPid == pid && _syncedOffset == offsetMs)
            {
                return true;
            }

            // Reset delay to 0
            PostMessage(mpcHwnd, WM_COMMAND, (IntPtr)MPCHC_CMD_AUDIO_DELAY_RESET, IntPtr.Zero);
            await Task.Delay(20);

            // 10ms steps for MPC-HC
            int steps = (int)Math.Round(offsetMs / 10.0);
            for (int i = 0; i < steps; i++)
            {
                PostMessage(mpcHwnd, WM_COMMAND, (IntPtr)MPCHC_CMD_AUDIO_DELAY_MINUS, IntPtr.Zero);
                await Task.Delay(4);
            }

            return true;
        }

        #endregion

        #region MPV Implementation

        private async Task<bool> TrySyncMpvAsync(Process mpvProc, int offsetMs, bool force)
        {
            int pid;
            try { pid = mpvProc.Id; } catch { return false; }

            if (!force && _syncedPid == pid && _syncedOffset == offsetMs)
            {
                return true;
            }

            string[] possiblePipes = { "mpvsocket", "mpv", "mpv-pipe" };
            double offsetSeconds = offsetMs == 0 ? 0.0 : -(offsetMs / 1000.0);
            string offsetSecondsInvariant = offsetSeconds.ToString("F3", CultureInfo.InvariantCulture);

            foreach (var pipeName in possiblePipes)
            {
                try
                {
                    using var pipeClient = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
                    await pipeClient.ConnectAsync(80);
                    using var writer = new StreamWriter(pipeClient, Utf8NoBom) { AutoFlush = true };
                    string jsonCmd = $"{{\"command\": [\"set_property\", \"audio-delay\", {offsetSecondsInvariant}]}}\n";
                    await writer.WriteAsync(jsonCmd);

                    return true;
                }
                catch { }
            }

            return false;
        }

        #endregion
    }
}
