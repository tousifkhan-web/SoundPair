using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Net.Http;
using System.Net.Http.Headers;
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
    /// 1. PotPlayer: Win32 PostMessage(WM_COMMAND)
    /// 2. MPC-HC / MPC-BE: Win32 PostMessage(WM_COMMAND) with tracked step delta/reset:
    ///    - 905: Audio delay +10ms per step
    ///    - 906: Audio delay -10ms per step
    /// 3. VLC Media Player:
    ///    - Primary: HTTP JSON API on localhost (with vlcrc port & Basic auth password support)
    ///    - Fallback: Non-blocking Win32 WM_KEYDOWN/WM_KEYUP keystrokes with cached vlcrc hotkey extraction
    /// 4. MPV / MPV.net:
    ///    - Asynchronous Windows Named Pipe IPC (\\.\pipe\mpvsocket) sending JSON-RPC: {"command": ["set_property", "audio-delay", offset]}
    /// </summary>
    public sealed class MediaPlayerSyncService : IDisposable
    {
        #region Win32 Imports

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLengthW(IntPtr hWnd);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, char[] lpExeName, ref int lpdwSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool Process32FirstW(IntPtr hSnapshot, [In, Out] byte[] lppe);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool Process32NextW(IntPtr hSnapshot, [In, Out] byte[] lppe);

        private const uint GW_OWNER = 4;
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        private const uint TH32CS_SNAPPROCESS = 0x00000002;
        private static readonly IntPtr InvalidHandleValue = new(-1);

        private const uint WM_COMMAND = 0x0111;
        private const uint WM_KEYDOWN = 0x0100;
        private const uint WM_KEYUP = 0x0101;
        private static readonly IntPtr KeyDownLParam = (IntPtr)0x00000001;
        private static readonly IntPtr KeyUpLParam = (IntPtr)unchecked((int)0xC0000001);

        #endregion

        #region Player Command Constants

        // PotPlayer WM_COMMAND IDs
        private const int POTPLAYER_CMD_AUDIO_SYNC_RESET = 10190;
        private const int POTPLAYER_CMD_AUDIO_SYNC_FASTER = 10191; // -0.05s (delays video relative to audio)
        private const int POTPLAYER_CMD_AUDIO_SYNC_SLOWER = 10192; // +0.05s

        // MPC-HC WM_COMMAND IDs (Note: 907 is ID_VOLUME_UP in MPC-HC, NOT audio delay reset!)
        private const int MPCHC_CMD_AUDIO_DELAY_PLUS = 905;   // +10ms
        private const int MPCHC_CMD_AUDIO_DELAY_MINUS = 906;  // -10ms (delays video relative to audio)

        #endregion

        public event Action<string>? OnSyncStatusChanged;
        public event Action<int, string, int, bool>? OnPlayerSynced;
        public event Action? OnPlayerSyncCleared;

        // Concurrency lock to prevent concurrent sync operations from colliding or freezing
        private readonly SemaphoreSlim _syncLock = new SemaphoreSlim(1, 1);
        private readonly object _stateLock = new object();
        private readonly object _resetQueueLock = new object();
        private readonly object _scanScratchLock = new object();
        private Task _pendingResetTask = Task.CompletedTask;
        private long _syncGeneration = 0;
        private volatile bool _disposed = false;

        // Reusable Win32 scan buffers so idle 2-second streaming checks allocate zero Process[]/string objects
        private readonly char[] _exePathScratch = new char[512];
        private readonly byte[] _procEntryScratch = new byte[IntPtr.Size == 8 ? 568 : 556];
        private readonly HashSet<uint> _nonPlayerPidsScratch = new();
        private readonly Dictionary<uint, (int priority, string playerType, bool hasVisibleWindow, IntPtr hwnd, int score)> _matchedPidsScratch = new();
        private int _noWindowScanCounter = 0;

        // Process & Offset state tracking: Prevents sending redundant messages when offset hasn't changed
        private int _syncedPid = 0;
        private string _syncedPlayerType = string.Empty;
        private int _syncedOffset = 0;
        private bool _syncedViaHttp = false;
        private int _syncedVlcSteps = 0;
        private int _syncedMpcSteps = 0;
        private string _lastEmittedStatus = string.Empty;

        private void EmitStatus(string status)
        {
            if (_disposed) return;
            lock (_stateLock)
            {
                if (status == _lastEmittedStatus) return;
                _lastEmittedStatus = status;
            }
            OnSyncStatusChanged?.Invoke(status);
        }

        // Cached VLC configuration to avoid constant disk I/O on vlcrc configuration file
        private char _cachedVlcDown = 'J';
        private char _cachedVlcUp = 'K';
        private int _cachedVlcHttpPort = 8080;
        private string _cachedVlcHttpPassword = string.Empty;
        private long _lastVlcrcCheckTime = 0;

        private static readonly HttpClient _httpClient = new HttpClient { Timeout = TimeSpan.FromMilliseconds(250) };
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        public bool IsAutoSyncEnabled { get; set; } = true;
        public bool HasSyncedPlayer => Volatile.Read(ref _syncedPid) > 0;

        /// <summary>
        /// Detects any active desktop media player process and applies the calibrated delay offset.
        /// </summary>
        public async Task<string> TrySyncActivePlayersAsync(int offsetMs, bool force = false, bool waitForLock = false)
        {
            if (_disposed) return "Auto-Sync: Idle";
            if (offsetMs < 0) offsetMs = 0;
            long startGen = Volatile.Read(ref _syncGeneration);

            // Ensure any queued Stop-reset finishes before a Start/slider sync runs so rapid Stop -> Start never races or wipes delay
            Task pendingReset;
            lock (_resetQueueLock)
            {
                pendingReset = _pendingResetTask;
            }
            if (!pendingReset.IsCompleted)
            {
                if (!waitForLock)
                {
                    return "Resetting...";
                }
                try { await pendingReset.ConfigureAwait(false); } catch { }
                if (_disposed || Volatile.Read(ref _syncGeneration) != startGen)
                {
                    return "Auto-Sync: Idle";
                }
            }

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

                // Run on background thread with ConfigureAwait(false) so _syncLock.Release() never marshals to UI SynchronizationContext
                return await Task.Run(async () =>
                {
                    if (_disposed || Volatile.Read(ref _syncGeneration) != startGen)
                    {
                        return "Auto-Sync: Idle";
                    }

                    int curPid, curOffset, curVlcSteps, curMpcSteps;
                    string curType;
                    bool curViaHttp;
                    lock (_stateLock)
                    {
                        curPid = _syncedPid;
                        curType = _syncedPlayerType;
                        curOffset = _syncedOffset;
                        curViaHttp = _syncedViaHttp;
                        curVlcSteps = _syncedVlcSteps;
                        curMpcSteps = _syncedMpcSteps;
                    }

                    if (!force && curPid > 0 && curOffset == offsetMs)
                    {
                        using var aliveProc = TryGetSyncedPlayerProcess(curPid, curType);
                        if (aliveProc != null)
                        {
                            string syncedStatus = FormatSyncedStatus(curType, offsetMs);
                            EmitStatus(syncedStatus);
                            return syncedStatus;
                        }
                        else
                        {
                            ClearInternalTracking();
                            OnPlayerSyncCleared?.Invoke();
                            curPid = 0;
                        }
                    }

                    // Find any active media player cleanly without Process.GetProcesses() heap churn
                    var (proc, playerType, knownHwnd) = FindActivePlayerProcess(includeHeadlessFallback: force);
                    if (proc == null)
                    {
                        bool wasSynced = Volatile.Read(ref _syncedPid) > 0;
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
                        if (curPid > 0 && proc.Id != curPid && curOffset > 0)
                        {
                            using var prevProc = TryGetSyncedPlayerProcess(curPid, curType);
                            if (prevProc != null)
                            {
                                await ResetPlayerToZeroAsync(prevProc, curType, curOffset, curViaHttp, curVlcSteps, curMpcSteps).ConfigureAwait(false);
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
                        int mpcSteps = 0;
                        switch (playerType)
                        {
                            case "PotPlayer":
                                success = await TrySyncPotPlayerAsync(proc, knownHwnd, offsetMs, force, startGen).ConfigureAwait(false);
                                break;
                            case "VLC":
                                (success, usedHttp, vlcSteps) = await TrySyncVlcAsync(proc, knownHwnd, offsetMs, force, startGen).ConfigureAwait(false);
                                break;
                            case "MPC-HC":
                                (success, mpcSteps) = await TrySyncMpcHcAsync(proc, knownHwnd, offsetMs, force, startGen).ConfigureAwait(false);
                                break;
                            case "MPV":
                                success = await TrySyncMpvAsync(proc, offsetMs, force).ConfigureAwait(false);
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
                                    int mpcToReset = playerType == "MPC-HC" ? mpcSteps : 0;
                                    try { await ResetPlayerToZeroAsync(proc, playerType, offsetMs, usedHttp, stepsToReset, mpcToReset).ConfigureAwait(false); } catch { }
                                }
                                ClearInternalTracking();
                                if (!_disposed) OnPlayerSyncCleared?.Invoke();
                                return "Auto-Sync: Idle";
                            }

                            bool stateChanged;
                            lock (_stateLock)
                            {
                                stateChanged = _syncedPid != proc.Id
                                    || !string.Equals(_syncedPlayerType, playerType, StringComparison.Ordinal)
                                    || _syncedOffset != offsetMs
                                    || _syncedViaHttp != usedHttp;

                                Volatile.Write(ref _syncedPid, proc.Id);
                                _syncedPlayerType = playerType;
                                _syncedOffset = offsetMs;
                                _syncedViaHttp = usedHttp;
                                _syncedVlcSteps = playerType == "VLC" && !usedHttp ? vlcSteps : 0;
                                _syncedMpcSteps = playerType == "MPC-HC" ? mpcSteps : 0;
                            }

                            if (stateChanged && Volatile.Read(ref _syncGeneration) == startGen && !_disposed)
                            {
                                AppLogger.Log($"[MediaPlayerSync] Synced {playerType} (pid={proc.Id}, offset=-{offsetMs}ms, viaHttp={usedHttp}, vlcSteps={vlcSteps}, mpcSteps={mpcSteps})");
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
                }).ConfigureAwait(false);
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
            ("PotPlayerMini64", "PotPlayer"),
            ("PotPlayer", "PotPlayer"),
            ("PotPlayerMini", "PotPlayer"),
            ("vlc", "VLC"),
            ("mpc-hc64", "MPC-HC"),
            ("mpc-hc", "MPC-HC"),
            ("mpc-be64", "MPC-HC"),
            ("mpc-be", "MPC-HC"),
            ("mpv", "MPV"),
            ("mpvnet", "MPV")
        };

        private (Process? proc, string type, IntPtr hwnd) FindActivePlayerProcess(bool includeHeadlessFallback)
        {
            uint bestPid = 0;
            int bestPriority = int.MaxValue;
            bool bestHasVisible = false;
            IntPtr bestHwnd = IntPtr.Zero;

            lock (_scanScratchLock)
            {
                _nonPlayerPidsScratch.Clear();
                _matchedPidsScratch.Clear();

                try
                {
                    EnumWindows((hWnd, _) =>
                    {
                        GetWindowThreadProcessId(hWnd, out uint pid);
                        if (pid == 0 || _nonPlayerPidsScratch.Contains(pid))
                        {
                            return true;
                        }

                        bool isVisible = IsWindowVisible(hWnd);
                        int score = (isVisible ? 4 : 0)
                            + (GetWindow(hWnd, GW_OWNER) == IntPtr.Zero ? 2 : 0)
                            + (GetWindowTextLengthW(hWnd) > 0 ? 1 : 0);

                        if (_matchedPidsScratch.TryGetValue(pid, out var existing))
                        {
                            if (score > existing.score)
                            {
                                _matchedPidsScratch[pid] = (existing.priority, existing.playerType, existing.hasVisibleWindow || isVisible, hWnd, score);
                            }
                            return true;
                        }

                        if (TryQueryExecutableStem(pid, out ReadOnlySpan<char> exeStem))
                        {
                            int matchIdx = MatchTargetPlayerIndex(exeStem);
                            if (matchIdx >= 0)
                            {
                                _matchedPidsScratch[pid] = (matchIdx, TargetPlayers[matchIdx].PlayerType, isVisible, hWnd, score);
                                return true;
                            }
                        }

                        _nonPlayerPidsScratch.Add(pid);
                        return true;
                    }, IntPtr.Zero);
                }
                catch { }

                foreach (var kvp in _matchedPidsScratch)
                {
                    var cand = kvp.Value;
                    if ((cand.hasVisibleWindow && !bestHasVisible) ||
                        (cand.hasVisibleWindow == bestHasVisible && cand.priority < bestPriority))
                    {
                        bestPid = kvp.Key;
                        bestPriority = cand.priority;
                        bestHasVisible = cand.hasVisibleWindow;
                        bestHwnd = cand.hwnd;
                    }
                }

                if (bestPid != 0)
                {
                    _noWindowScanCounter = 0;
                    var proc = TryOpenTargetProcessById(bestPid, bestPriority);
                    if (proc != null)
                    {
                        return (proc, TargetPlayers[bestPriority].PlayerType, bestHwnd);
                    }
                }

                // Cover rare windowless players (e.g. mpv --no-video) without Process.GetProcesses() heap churn
                bool checkSnapshot = includeHeadlessFallback || (_noWindowScanCounter++ % 3 == 0);
                if (checkSnapshot && TryFindPlayerInProcessSnapshot(out uint snapPid, out int snapPriority))
                {
                    var proc = TryOpenTargetProcessById(snapPid, snapPriority);
                    if (proc != null)
                    {
                        return (proc, TargetPlayers[snapPriority].PlayerType, IntPtr.Zero);
                    }
                }
            }

            return (null, string.Empty, IntPtr.Zero);
        }

        private bool TryQueryExecutableStem(uint pid, out ReadOnlySpan<char> stem)
        {
            stem = ReadOnlySpan<char>.Empty;
            IntPtr hProc = IntPtr.Zero;
            try
            {
                hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (hProc == IntPtr.Zero) return false;

                int len = _exePathScratch.Length;
                if (!QueryFullProcessImageNameW(hProc, 0, _exePathScratch, ref len) || len <= 0)
                {
                    return false;
                }

                stem = Path.GetFileNameWithoutExtension(_exePathScratch.AsSpan(0, len));
                return !stem.IsEmpty;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (hProc != IntPtr.Zero)
                {
                    CloseHandle(hProc);
                }
            }
        }

        private bool TryFindPlayerInProcessSnapshot(out uint bestPid, out int bestPriority)
        {
            bestPid = 0;
            bestPriority = int.MaxValue;

            IntPtr snap = IntPtr.Zero;
            try
            {
                snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
                if (snap == IntPtr.Zero || snap == InvalidHandleValue)
                {
                    return false;
                }

                int entrySize = _procEntryScratch.Length;
                int nameOffset = IntPtr.Size == 8 ? 44 : 36;
                BinaryPrimitives.WriteUInt32LittleEndian(_procEntryScratch.AsSpan(0, 4), (uint)entrySize);

                if (!Process32FirstW(snap, _procEntryScratch))
                {
                    return false;
                }

                do
                {
                    uint pid = BinaryPrimitives.ReadUInt32LittleEndian(_procEntryScratch.AsSpan(8, 4));
                    if (pid == 0) continue;

                    ReadOnlySpan<char> rawName = MemoryMarshal.Cast<byte, char>(_procEntryScratch.AsSpan(nameOffset, 260 * sizeof(char)));
                    int nullIdx = rawName.IndexOf('\0');
                    ReadOnlySpan<char> exeFile = nullIdx >= 0 ? rawName.Slice(0, nullIdx) : rawName;
                    ReadOnlySpan<char> stem = Path.GetFileNameWithoutExtension(exeFile);

                    int matchIdx = MatchTargetPlayerIndex(stem);
                    if (matchIdx >= 0 && matchIdx < bestPriority)
                    {
                        bestPid = pid;
                        bestPriority = matchIdx;
                    }
                }
                while (Process32NextW(snap, _procEntryScratch));

                return bestPid != 0;
            }
            catch
            {
                bestPid = 0;
                bestPriority = int.MaxValue;
                return false;
            }
            finally
            {
                if (snap != IntPtr.Zero && snap != InvalidHandleValue)
                {
                    CloseHandle(snap);
                }
            }
        }

        private static int MatchTargetPlayerIndex(ReadOnlySpan<char> exeStem)
        {
            if (exeStem.IsEmpty) return -1;
            for (int i = 0; i < TargetPlayers.Length; i++)
            {
                if (exeStem.Equals(TargetPlayers[i].ProcessName.AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
            return -1;
        }

        private static Process? TryOpenTargetProcessById(uint pid, int priorityIndex)
        {
            if (pid == 0 || priorityIndex < 0 || priorityIndex >= TargetPlayers.Length) return null;
            Process? p = null;
            try
            {
                p = Process.GetProcessById((int)pid);
                if (p.HasExited) return null;

                string expectedName = TargetPlayers[priorityIndex].ProcessName;
                if (!string.Equals(p.ProcessName, expectedName, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                var result = p;
                p = null;
                return result;
            }
            catch
            {
                return null;
            }
            finally
            {
                p?.Dispose();
            }
        }

        internal bool TryQueryExecutableStemForTest(uint pid, out string stem)
        {
            lock (_scanScratchLock)
            {
                if (TryQueryExecutableStem(pid, out ReadOnlySpan<char> span))
                {
                    stem = span.ToString();
                    return true;
                }
                stem = string.Empty;
                return false;
            }
        }

        internal bool TryFindProcessInSnapshotForTest(uint targetPid, out string stem)
        {
            stem = string.Empty;
            lock (_scanScratchLock)
            {
                IntPtr snap = IntPtr.Zero;
                try
                {
                    snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
                    if (snap == IntPtr.Zero || snap == InvalidHandleValue) return false;

                    int entrySize = _procEntryScratch.Length;
                    int nameOffset = IntPtr.Size == 8 ? 44 : 36;
                    BinaryPrimitives.WriteUInt32LittleEndian(_procEntryScratch.AsSpan(0, 4), (uint)entrySize);
                    if (!Process32FirstW(snap, _procEntryScratch)) return false;

                    do
                    {
                        uint pid = BinaryPrimitives.ReadUInt32LittleEndian(_procEntryScratch.AsSpan(8, 4));
                        if (pid != targetPid) continue;

                        ReadOnlySpan<char> rawName = MemoryMarshal.Cast<byte, char>(_procEntryScratch.AsSpan(nameOffset, 260 * sizeof(char)));
                        int nullIdx = rawName.IndexOf('\0');
                        ReadOnlySpan<char> exeFile = nullIdx >= 0 ? rawName.Slice(0, nullIdx) : rawName;
                        stem = Path.GetFileNameWithoutExtension(exeFile).ToString();
                        return !string.IsNullOrEmpty(stem);
                    }
                    while (Process32NextW(snap, _procEntryScratch));

                    return false;
                }
                finally
                {
                    if (snap != IntPtr.Zero && snap != InvalidHandleValue)
                    {
                        CloseHandle(snap);
                    }
                }
            }
        }

        internal bool HasSyncedTrackingForTest => Volatile.Read(ref _syncedPid) > 0;

        internal void SeedSyncedStateForTest(int pid, string playerType, int offsetMs, bool viaHttp)
        {
            lock (_stateLock)
            {
                Volatile.Write(ref _syncedPid, pid);
                _syncedPlayerType = playerType;
                _syncedOffset = offsetMs;
                _syncedViaHttp = viaHttp;
                _syncedVlcSteps = 0;
                _syncedMpcSteps = 0;
            }
        }

        internal Task<bool> AcquireSyncLockForTestAsync(int timeoutMs) => _syncLock.WaitAsync(timeoutMs);

        internal void ReleaseSyncLockForTest() => _syncLock.Release();

        private static Process? TryGetSyncedPlayerProcess(int pid, string playerType)
        {
            if (pid <= 0 || string.IsNullOrWhiteSpace(playerType)) return null;
            Process? p = null;
            try
            {
                p = Process.GetProcessById(pid);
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
                try { p?.Dispose(); } catch { }
                return null;
            }
        }

        private static IntPtr FindWindowForProcess(Process proc, params string[] fallbackClasses)
            => FindWindowForProcess(proc, IntPtr.Zero, fallbackClasses);

        private static IntPtr FindWindowForProcess(Process proc, IntPtr preferredHwnd, params string[] fallbackClasses)
        {
            IntPtr hwnd = IntPtr.Zero;
            try { hwnd = proc.MainWindowHandle; } catch { }
            if (hwnd != IntPtr.Zero) return hwnd;

            if (preferredHwnd != IntPtr.Zero && IsWindow(preferredHwnd))
            {
                return preferredHwnd;
            }

            int targetPid;
            try { targetPid = proc.Id; } catch { return IntPtr.Zero; }

            IntPtr foundByPid = IntPtr.Zero;
            try
            {
                EnumWindows((h, _) =>
                {
                    GetWindowThreadProcessId(h, out uint pid);
                    if (pid == (uint)targetPid && IsWindowVisible(h))
                    {
                        foundByPid = h;
                        return false;
                    }
                    return true;
                }, IntPtr.Zero);
            }
            catch { }

            if (foundByPid != IntPtr.Zero) return foundByPid;

            foreach (string cls in fallbackClasses)
            {
                hwnd = FindWindow(cls, null);
                if (hwnd != IntPtr.Zero) return hwnd;
            }
            return IntPtr.Zero;
        }

        private static string FormatSyncedStatus(string playerType, int offsetMs)
            => offsetMs > 0
                ? $"🟢 Auto-Synced {playerType} (-{offsetMs} ms)"
                : $"🟢 Auto-Synced {playerType} (0 ms)";

        private static bool IsGenericHotkeyChar(string val)
            => val.Length == 1 && char.IsAsciiLetterOrDigit(val[0]);

        private void ClearInternalTracking()
        {
            lock (_stateLock)
            {
                Volatile.Write(ref _syncedPid, 0);
                _syncedPlayerType = string.Empty;
                _syncedOffset = 0;
                _syncedViaHttp = false;
                _syncedVlcSteps = 0;
                _syncedMpcSteps = 0;
                _lastEmittedStatus = string.Empty;
            }
        }

        public void ResetSyncedTracking()
        {
            Interlocked.Increment(ref _syncGeneration);
            ClearInternalTracking();
            OnPlayerSyncCleared?.Invoke();
        }

        /// <summary>
        /// Resets any currently synced media player's audio delay back to 0 ms and clears tracking.
        /// Serializes behind any in-flight reset and preserves tracking on lock timeout so rapid
        /// Stop -> Start never races or loses track of a delayed player.
        /// </summary>
        public Task ResetSyncedPlayerDelayAsync(int lockTimeoutMs = 1500)
        {
            Interlocked.Increment(ref _syncGeneration);
            if (_disposed) return Task.CompletedTask;

            lock (_resetQueueLock)
            {
                Task prevReset = _pendingResetTask;
                Task resetTask = Task.Run(() => ResetSyncedPlayerDelayCoreAsync(prevReset, lockTimeoutMs));
                _pendingResetTask = resetTask;
                return resetTask;
            }
        }

        private async Task ResetSyncedPlayerDelayCoreAsync(Task prevReset, int lockTimeoutMs)
        {
            bool acquired = false;
            bool shouldClearState = false;
            try
            {
                try { await prevReset.ConfigureAwait(false); } catch { }
                if (_disposed) return;

                acquired = await _syncLock.WaitAsync(lockTimeoutMs).ConfigureAwait(false);
                if (!acquired)
                {
                    AppLogger.Log($"[MediaPlayerSync] ResetSyncedPlayerDelayAsync timed out after {lockTimeoutMs}ms waiting for lock; keeping tracked state intact.");
                    return;
                }
                if (_disposed) return;

                int curPid, curOffset, curVlcSteps, curMpcSteps;
                string curType;
                bool curViaHttp;
                lock (_stateLock)
                {
                    curPid = _syncedPid;
                    curType = _syncedPlayerType;
                    curOffset = _syncedOffset;
                    curViaHttp = _syncedViaHttp;
                    curVlcSteps = _syncedVlcSteps;
                    curMpcSteps = _syncedMpcSteps;
                }

                if (curPid > 0 && curOffset > 0 && !string.IsNullOrEmpty(curType))
                {
                    using var proc = TryGetSyncedPlayerProcess(curPid, curType);
                    if (proc != null)
                    {
                        AppLogger.Log($"[MediaPlayerSync] Resetting {curType} (pid={curPid}, offset=-{curOffset}ms, viaHttp={curViaHttp}, vlcSteps={curVlcSteps}, mpcSteps={curMpcSteps})");
                        await ResetPlayerToZeroAsync(proc, curType, curOffset, curViaHttp, curVlcSteps, curMpcSteps).ConfigureAwait(false);
                    }
                }

                shouldClearState = true;
            }
            catch (ObjectDisposedException) { }
            catch (Exception ex)
            {
                AppLogger.LogError("MediaPlayerSync ResetSyncedPlayerDelayAsync", ex);
                Debug.WriteLine($"[MediaPlayerSync] Reset Error: {ex.Message}");
            }
            finally
            {
                if (shouldClearState)
                {
                    ClearInternalTracking();
                    if (!_disposed) OnPlayerSyncCleared?.Invoke();
                }
                if (acquired)
                {
                    try { _syncLock.Release(); } catch (ObjectDisposedException) { }
                }
            }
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
                    await _syncLock.WaitAsync().ConfigureAwait(false);
                    acquired = true;
                    if (_disposed) return;

                    using var proc = TryGetSyncedPlayerProcess(pid, playerType);
                    if (proc != null)
                    {
                        AppLogger.Log($"[MediaPlayerSync] Recovering/resetting leftover {playerType} (pid={pid}, offset=-{offsetMs}ms, viaHttp={viaHttp})");
                        int vlcSteps = playerType == "VLC" && !viaHttp ? (int)Math.Round(offsetMs / 50.0) : 0;
                        int mpcSteps = playerType == "MPC-HC" ? (int)Math.Round(offsetMs / 10.0) : 0;
                        await ResetPlayerToZeroAsync(proc, playerType, offsetMs, viaHttp, vlcSteps, mpcSteps).ConfigureAwait(false);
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
            try
            {
                if (_syncLock.Wait(300))
                {
                    _syncLock.Dispose();
                }
            }
            catch { }
        }

        private async Task ResetPlayerToZeroAsync(Process proc, string playerType, int offsetMs, bool viaHttp, int vlcSteps, int mpcSteps)
        {
            try
            {
                switch (playerType)
                {
                    case "PotPlayer":
                        {
                            IntPtr hwnd = FindWindowForProcess(proc, "PotPlayer64", "PotPlayerMini64", "PotPlayer", "PotPlayerMini");
                            if (hwnd != IntPtr.Zero)
                            {
                                PostMessage(hwnd, WM_COMMAND, (IntPtr)POTPLAYER_CMD_AUDIO_SYNC_RESET, IntPtr.Zero);
                                await Task.Delay(25).ConfigureAwait(false);
                            }
                            break;
                        }
                    case "MPC-HC":
                        {
                            IntPtr hwnd = FindWindowForProcess(proc, "MediaPlayerClassicW");
                            if (hwnd != IntPtr.Zero)
                            {
                                int stepsToReverse = mpcSteps > 0 ? mpcSteps : (int)Math.Round(offsetMs / 10.0);
                                for (int i = 0; i < stepsToReverse; i++)
                                {
                                    PostMessage(hwnd, WM_COMMAND, (IntPtr)MPCHC_CMD_AUDIO_DELAY_PLUS, IntPtr.Zero);
                                    await Task.Delay(4).ConfigureAwait(false);
                                }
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
                                    using var pipeClient = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                                    await pipeClient.ConnectAsync(50).ConfigureAwait(false);
                                    using var writer = new StreamWriter(pipeClient, Utf8NoBom, leaveOpen: true) { AutoFlush = true };
                                    await writer.WriteAsync("{\"command\": [\"set_property\", \"audio-delay\", 0.000]}\n").ConfigureAwait(false);
                                    await writer.FlushAsync().ConfigureAwait(false);
                                    break;
                                }
                                catch { }
                            }
                            break;
                        }
                    case "VLC":
                        {
                            var vlcCfg = GetVlcConfigCached();
                            if (viaHttp)
                            {
                                try
                                {
                                    using var req = BuildVlcHttpRequest(vlcCfg.httpPort, vlcCfg.httpPassword, "0.000");
                                    using var response = await _httpClient.SendAsync(req).ConfigureAwait(false);
                                    if (response.IsSuccessStatusCode) return;
                                }
                                catch { }
                            }

                            IntPtr vlcHwnd = FindWindowForProcess(proc);
                            if (vlcHwnd != IntPtr.Zero)
                            {
                                int stepsToReverse = vlcSteps > 0 ? vlcSteps : (int)Math.Round(offsetMs / 50.0);
                                for (int i = 0; i < stepsToReverse; i++)
                                {
                                    PostMessage(vlcHwnd, WM_KEYDOWN, (IntPtr)vlcCfg.upKey, KeyDownLParam);
                                    await Task.Delay(15).ConfigureAwait(false);
                                    PostMessage(vlcHwnd, WM_KEYUP, (IntPtr)vlcCfg.upKey, KeyUpLParam);
                                    await Task.Delay(10).ConfigureAwait(false);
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

        private static HttpRequestMessage BuildVlcHttpRequest(int port, string password, string offsetSecondsInvariant)
        {
            string url = $"http://127.0.0.1:{port}/requests/status.json?command=audiodelay&val={offsetSecondsInvariant}";
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrEmpty(password))
            {
                string credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($":{password}"));
                req.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            }
            return req;
        }

        #endregion

        #region VLC Implementation

        private async Task<(bool success, bool viaHttp, int vlcSteps)> TrySyncVlcAsync(Process vlcProc, IntPtr knownHwnd, int offsetMs, bool force, long startGen)
        {
            int pid;
            try
            {
                pid = vlcProc.Id;
            }
            catch { return (false, false, 0); }

            int syncedPid, syncedOffset, syncedVlcSteps;
            bool syncedViaHttp;
            lock (_stateLock)
            {
                syncedPid = _syncedPid;
                syncedOffset = _syncedOffset;
                syncedViaHttp = _syncedViaHttp;
                syncedVlcSteps = _syncedVlcSteps;
            }

            if (!force && syncedPid == pid && syncedOffset == offsetMs)
            {
                return (true, syncedViaHttp, syncedVlcSteps);
            }

            var vlcCfg = GetVlcConfigCached();
            double offsetSeconds = offsetMs == 0 ? 0.0 : -(offsetMs / 1000.0);
            string offsetSecondsInvariant = offsetSeconds.ToString("F3", CultureInfo.InvariantCulture);

            // Attempt 1: VLC HTTP Web Interface (with Basic Auth & port from vlcrc)
            try
            {
                using var req = BuildVlcHttpRequest(vlcCfg.httpPort, vlcCfg.httpPassword, offsetSecondsInvariant);
                using var response = await _httpClient.SendAsync(req).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    return (true, true, 0);
                }
            }
            catch { }

            // Attempt 2: Keystroke automation via Windows messages (non-blocking)
            IntPtr vlcHwnd = FindWindowForProcess(vlcProc, knownHwnd);
            if (vlcHwnd != IntPtr.Zero)
            {
                int targetSteps = (int)Math.Round(offsetMs / 50.0);

                if (syncedPid != pid)
                {
                    for (int i = 0; i < targetSteps; i++)
                    {
                        if (_disposed || Volatile.Read(ref _syncGeneration) != startGen) return (true, false, i);
                        PostMessage(vlcHwnd, WM_KEYDOWN, (IntPtr)vlcCfg.downKey, KeyDownLParam);
                        await Task.Delay(15).ConfigureAwait(false);
                        PostMessage(vlcHwnd, WM_KEYUP, (IntPtr)vlcCfg.downKey, KeyUpLParam);
                        await Task.Delay(10).ConfigureAwait(false);
                    }
                }
                else
                {
                    int prevSteps = syncedViaHttp
                        ? (int)Math.Round(syncedOffset / 50.0)
                        : (syncedVlcSteps > 0 ? syncedVlcSteps : (int)Math.Round(syncedOffset / 50.0));

                    if (force)
                    {
                        // In keystroke mode there is no absolute reset command; step by delta if already synced,
                        // or apply full targetSteps if VLC had 0 previous steps.
                        int deltaSteps = targetSteps - prevSteps;
                        if (deltaSteps > 0)
                        {
                            for (int i = 0; i < deltaSteps; i++)
                            {
                                if (_disposed || Volatile.Read(ref _syncGeneration) != startGen) return (true, false, prevSteps + i);
                                PostMessage(vlcHwnd, WM_KEYDOWN, (IntPtr)vlcCfg.downKey, KeyDownLParam);
                                await Task.Delay(15).ConfigureAwait(false);
                                PostMessage(vlcHwnd, WM_KEYUP, (IntPtr)vlcCfg.downKey, KeyUpLParam);
                                await Task.Delay(10).ConfigureAwait(false);
                            }
                        }
                        else if (deltaSteps < 0)
                        {
                            for (int i = 0; i < -deltaSteps; i++)
                            {
                                if (_disposed || Volatile.Read(ref _syncGeneration) != startGen) return (true, false, prevSteps - i);
                                PostMessage(vlcHwnd, WM_KEYDOWN, (IntPtr)vlcCfg.upKey, KeyDownLParam);
                                await Task.Delay(15).ConfigureAwait(false);
                                PostMessage(vlcHwnd, WM_KEYUP, (IntPtr)vlcCfg.upKey, KeyUpLParam);
                                await Task.Delay(10).ConfigureAwait(false);
                            }
                        }
                    }
                    else
                    {
                        int deltaSteps = targetSteps - prevSteps;

                        if (deltaSteps > 0)
                        {
                            for (int i = 0; i < deltaSteps; i++)
                            {
                                if (_disposed || Volatile.Read(ref _syncGeneration) != startGen) return (true, false, prevSteps + i);
                                PostMessage(vlcHwnd, WM_KEYDOWN, (IntPtr)vlcCfg.downKey, KeyDownLParam);
                                await Task.Delay(15).ConfigureAwait(false);
                                PostMessage(vlcHwnd, WM_KEYUP, (IntPtr)vlcCfg.downKey, KeyUpLParam);
                                await Task.Delay(10).ConfigureAwait(false);
                            }
                        }
                        else if (deltaSteps < 0)
                        {
                            for (int i = 0; i < -deltaSteps; i++)
                            {
                                if (_disposed || Volatile.Read(ref _syncGeneration) != startGen) return (true, false, prevSteps - i);
                                PostMessage(vlcHwnd, WM_KEYDOWN, (IntPtr)vlcCfg.upKey, KeyDownLParam);
                                await Task.Delay(15).ConfigureAwait(false);
                                PostMessage(vlcHwnd, WM_KEYUP, (IntPtr)vlcCfg.upKey, KeyUpLParam);
                                await Task.Delay(10).ConfigureAwait(false);
                            }
                        }
                    }
                }

                return (true, false, targetSteps);
            }

            return (false, false, 0);
        }

        private (char downKey, char upKey, int httpPort, string httpPassword) GetVlcConfigCached()
        {
            long now = Stopwatch.GetTimestamp();
            if (_lastVlcrcCheckTime != 0 && (now - _lastVlcrcCheckTime) * 1000 / Stopwatch.Frequency < 30000)
            {
                return (_cachedVlcDown, _cachedVlcUp, _cachedVlcHttpPort, _cachedVlcHttpPassword);
            }

            _lastVlcrcCheckTime = now;
            char down = 'J';
            char up = 'K';
            int httpPort = 8080;
            string httpPassword = string.Empty;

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
                        if (trimmed.StartsWith("key-audiodelay-down=", StringComparison.Ordinal))
                        {
                            string val = trimmed.Substring("key-audiodelay-down=".Length).Trim();
                            if (IsGenericHotkeyChar(val)) down = char.ToUpperInvariant(val[0]);
                        }
                        else if (trimmed.StartsWith("key-audiodelay-up=", StringComparison.Ordinal))
                        {
                            string val = trimmed.Substring("key-audiodelay-up=".Length).Trim();
                            if (IsGenericHotkeyChar(val)) up = char.ToUpperInvariant(val[0]);
                        }
                        else if (trimmed.StartsWith("http-port=", StringComparison.Ordinal))
                        {
                            string val = trimmed.Substring("http-port=".Length).Trim();
                            if (int.TryParse(val, out int parsedPort) && parsedPort > 0 && parsedPort <= 65535)
                            {
                                httpPort = parsedPort;
                            }
                        }
                        else if (trimmed.StartsWith("http-password=", StringComparison.Ordinal))
                        {
                            httpPassword = trimmed.Substring("http-password=".Length).Trim();
                        }
                    }
                }
            }
            catch { }

            _cachedVlcDown = down;
            _cachedVlcUp = up;
            _cachedVlcHttpPort = httpPort;
            _cachedVlcHttpPassword = httpPassword;
            return (down, up, httpPort, httpPassword);
        }

        #endregion

        #region PotPlayer Implementation

        private async Task<bool> TrySyncPotPlayerAsync(Process potProc, IntPtr knownHwnd, int offsetMs, bool force, long startGen)
        {
            int pid;
            try
            {
                pid = potProc.Id;
            }
            catch { return false; }

            IntPtr potHwnd = FindWindowForProcess(potProc, knownHwnd, "PotPlayer64", "PotPlayerMini64", "PotPlayer", "PotPlayerMini");
            if (potHwnd == IntPtr.Zero) return false;

            int syncedPid, syncedOffset;
            lock (_stateLock)
            {
                syncedPid = _syncedPid;
                syncedOffset = _syncedOffset;
            }

            if (!force && syncedPid == pid && syncedOffset == offsetMs)
            {
                return true;
            }

            // Step 1: Reset audio delay to 0 ms
            PostMessage(potHwnd, WM_COMMAND, (IntPtr)POTPLAYER_CMD_AUDIO_SYNC_RESET, IntPtr.Zero);
            await Task.Delay(25).ConfigureAwait(false);

            // Step 2: Step audio faster (-0.05s / -50ms per step)
            int steps = (int)Math.Round(offsetMs / 50.0);
            for (int i = 0; i < steps; i++)
            {
                if (_disposed || Volatile.Read(ref _syncGeneration) != startGen) return true;
                PostMessage(potHwnd, WM_COMMAND, (IntPtr)POTPLAYER_CMD_AUDIO_SYNC_FASTER, IntPtr.Zero);
                await Task.Delay(8).ConfigureAwait(false);
            }

            return true;
        }

        #endregion

        #region MPC-HC / MPC-BE Implementation

        private async Task<(bool success, int mpcSteps)> TrySyncMpcHcAsync(Process mpcProc, IntPtr knownHwnd, int offsetMs, bool force, long startGen)
        {
            int pid;
            try
            {
                pid = mpcProc.Id;
            }
            catch { return (false, 0); }

            IntPtr mpcHwnd = FindWindowForProcess(mpcProc, knownHwnd, "MediaPlayerClassicW");
            if (mpcHwnd == IntPtr.Zero) return (false, 0);

            int syncedPid, syncedOffset, prevSteps;
            lock (_stateLock)
            {
                syncedPid = _syncedPid;
                syncedOffset = _syncedOffset;
                prevSteps = _syncedMpcSteps;
            }

            if (!force && syncedPid == pid && syncedOffset == offsetMs)
            {
                return (true, prevSteps);
            }

            int targetSteps = (int)Math.Round(offsetMs / 10.0);
            int currentSteps = syncedPid == pid ? prevSteps : 0;
            int deltaSteps = targetSteps - currentSteps;

            if (deltaSteps > 0)
            {
                for (int i = 0; i < deltaSteps; i++)
                {
                    if (_disposed || Volatile.Read(ref _syncGeneration) != startGen) return (true, currentSteps + i);
                    PostMessage(mpcHwnd, WM_COMMAND, (IntPtr)MPCHC_CMD_AUDIO_DELAY_MINUS, IntPtr.Zero);
                    await Task.Delay(4).ConfigureAwait(false);
                }
            }
            else if (deltaSteps < 0)
            {
                for (int i = 0; i < -deltaSteps; i++)
                {
                    if (_disposed || Volatile.Read(ref _syncGeneration) != startGen) return (true, currentSteps - i);
                    PostMessage(mpcHwnd, WM_COMMAND, (IntPtr)MPCHC_CMD_AUDIO_DELAY_PLUS, IntPtr.Zero);
                    await Task.Delay(4).ConfigureAwait(false);
                }
            }

            return (true, targetSteps);
        }

        #endregion

        #region MPV Implementation

        private async Task<bool> TrySyncMpvAsync(Process mpvProc, int offsetMs, bool force)
        {
            int pid;
            try { pid = mpvProc.Id; } catch { return false; }

            int syncedPid, syncedOffset;
            lock (_stateLock)
            {
                syncedPid = _syncedPid;
                syncedOffset = _syncedOffset;
            }

            if (!force && syncedPid == pid && syncedOffset == offsetMs)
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
                    using var pipeClient = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                    await pipeClient.ConnectAsync(50).ConfigureAwait(false);
                    using var writer = new StreamWriter(pipeClient, Utf8NoBom, leaveOpen: true) { AutoFlush = true };
                    string jsonCmd = $"{{\"command\": [\"set_property\", \"audio-delay\", {offsetSecondsInvariant}]}}\n";
                    await writer.WriteAsync(jsonCmd).ConfigureAwait(false);
                    await writer.FlushAsync().ConfigureAwait(false);

                    return true;
                }
                catch { }
            }

            return false;
        }

        #endregion
    }
}
