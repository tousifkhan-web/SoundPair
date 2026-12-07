using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace SoundPair;

/// <summary>
/// Core audio branching orchestrator for SoundPair (equivalent to AudioBranchingOrchestrator).
/// Owns WASAPI process-loopback capture, per-slot ring buffers, SampleDelayLine, SampleChannel,
/// WasapiPlayer render clients, calibration audio playback, Bluetooth wake handshake, and recovery.
/// </summary>
internal sealed class AudioEngineService : IDisposable
{
    internal sealed class CalibrationClickProvider : ISampleProvider
    {
        private readonly WaveFormat _format;
        private readonly float[] _clickSamples;
        private int _position;
        private int _delayRemaining;
        private readonly int _sampleRate;
        private readonly int _channels;
        private readonly object _lock = new();

        public CalibrationClickProvider(int sampleRate, int channels = 2)
        {
            _sampleRate = sampleRate;
            _channels = Math.Max(1, channels);
            _format = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, _channels);
            int length = (int)(sampleRate * 0.045);
            _clickSamples = new float[length * _channels];
            for (int i = 0; i < length; i++)
            {
                double t = (double)i / sampleRate;
                double env = i < sampleRate * 0.002
                    ? (double)i / (sampleRate * 0.002)
                    : Math.Exp(-90.0 * (t - 0.002));
                double val = (Math.Sin(2 * Math.PI * 1200 * t) * 0.7 + Math.Sin(2 * Math.PI * 2400 * t) * 0.3) * env * 0.95;
                float sVal = (float)val;
                for (int ch = 0; ch < _channels; ch++)
                {
                    _clickSamples[i * _channels + ch] = sVal;
                }
            }
            _position = _clickSamples.Length;
            _delayRemaining = 0;
        }

        public WaveFormat WaveFormat => _format;

        public void Trigger(int delayMs = 0)
        {
            lock (_lock)
            {
                _delayRemaining = Math.Max(0, (int)((long)_sampleRate * delayMs / 1000) * _channels);
                _position = 0;
            }
        }

        public int Read(Span<float> buffer)
        {
            buffer.Clear();
            lock (_lock)
            {
                int offset = 0;
                if (_delayRemaining > 0)
                {
                    int delayChunk = Math.Min(buffer.Length, _delayRemaining);
                    _delayRemaining -= delayChunk;
                    offset = delayChunk;
                }

                if (offset < buffer.Length && _position < _clickSamples.Length)
                {
                    int toCopy = Math.Min(buffer.Length - offset, _clickSamples.Length - _position);
                    _clickSamples.AsSpan(_position, toCopy).CopyTo(buffer.Slice(offset));
                    _position += toCopy;
                }
            }
            return buffer.Length;
        }

        public int Read(float[] buffer, int offset, int count)
        {
            return Read(buffer.AsSpan(offset, count));
        }
    }

    private sealed class SlotConsumeTracker : ISampleProvider
    {
        private readonly ISampleProvider _inner;
        private readonly AudioEngineService _engine;
        private readonly int _slotIdx;

        public SlotConsumeTracker(ISampleProvider inner, AudioEngineService engine, int slotIdx)
        {
            _inner = inner;
            _engine = engine;
            _slotIdx = slotIdx;
        }

        public WaveFormat WaveFormat => _inner.WaveFormat;

        public int Read(Span<float> buffer)
        {
            int read = _inner.Read(buffer);
            if (read > 0)
            {
                _engine.RecordSlotConsumed(_slotIdx, read);
            }
            return read;
        }

        public int Read(float[] buffer, int offset, int count)
        {
            return Read(buffer.AsSpan(offset, count));
        }
    }

    internal sealed class SlotRecoveryTarget
    {
        public int SlotIndex { get; init; }
        public string? DeviceId { get; init; }
        public string? DeviceName { get; init; }
        public int DelayMs { get; init; }
        public float VolumeFactor { get; init; }
        public bool IsHardwareBound { get; init; }
    }

    private const int SlotCount = 3;
    private static readonly byte[] SilenceChunk = new byte[16384];

    private readonly object _bufferLock = new();
    private readonly object _defaultDeviceLock = new();
    private readonly EndpointVolumeJournal _journal;

    private WasapiRecorder? _capture;
    private CaptureDataAvailableHandler? _captureDataHandler;
    private MMDevice? _defaultRenderDevice;
    private float _cachedSysVol = 1.0f;
    private bool _originalSpeakerMuteState;

    private readonly BufferedWaveProvider?[] _buffers = new BufferedWaveProvider?[SlotCount];
    private readonly SampleChannel?[] _sampleChannels = new SampleChannel?[SlotCount];
    private readonly SampleDelayLine?[] _delayLines = new SampleDelayLine?[SlotCount];
    private readonly WasapiPlayer?[] _outputs = new WasapiPlayer?[SlotCount];
    private readonly MMDevice?[] _slotOutputDevices = new MMDevice?[SlotCount];
    private readonly EventHandler<StoppedEventArgs>?[] _playbackStoppedHandlers = new EventHandler<StoppedEventArgs>?[SlotCount];
    private readonly string?[] _activeIds = new string?[SlotCount];
    private readonly bool[] _isWireless = new bool[SlotCount];
    private readonly int[] _delayMs = new int[SlotCount];
    private readonly int[] _targetBacklogBytes = new int[SlotCount];
    private readonly int[] _softMaxBacklogBytes = new int[SlotCount];
    private readonly int[] _maxBacklogBytes = { int.MaxValue, int.MaxValue, int.MaxValue };
    private readonly int[] _softDriftTicks = new int[SlotCount];
    private readonly bool[] _softDriftActive = new bool[SlotCount];
    private readonly long[] _trimGraceUntil = new long[SlotCount];
    private readonly long[] _lastDriftLogTs = new long[SlotCount];
    private readonly byte[] _trimScratchBuffer = new byte[16384];
    private readonly int[] _recoveryAttempts = new int[SlotCount];
    private const int MaxRecoveryAttempts = 4;
    private const int WirelessTargetQueueMs = 25;
    private const int WiredTargetQueueMs = 15;
    private const int SoftDriftToleranceMs = 20;
    private const int WiredHardBacklogMarginMs = 85;
    private const int WirelessHardBacklogMarginMs = 165;
    private const int StartupTrimGraceMs = 350;
    private const int StallDetectArmMs = 4000;
    private const int ProbationDurationMs = 5000;
    private const int StallSilentThresholdMs = 2200;
    private const int ProbationStallSilentThresholdMs = 1600;
    private const int HardTrimWindowMs = 12000;
    private const int AutoPauseHardTrimThreshold = 3;
    private static readonly int[] AutoResumeBackoffMs = { 12000, 20000, 30000, 45000 };

    private readonly string?[] _configuredDeviceIds = new string?[SlotCount];
    private readonly string?[] _configuredDeviceNames = new string?[SlotCount];
    private readonly float[] _slotVolFactors = { 1.0f, 1.0f, 1.0f };
    private readonly bool[] _slotHardwareBound = new bool[SlotCount];
    private readonly int[] _slotAutoPaused = new int[SlotCount];
    private readonly int[] _autoPauseWorkQueued = new int[SlotCount];
    private readonly long[] _lastConsumedTs = new long[SlotCount];
    private readonly long[] _consumedSamples = new long[SlotCount];
    private readonly long[] _windowStartConsumedSamples = new long[SlotCount];
    private readonly int[] _outputSamplesPerSec = new int[SlotCount];
    private readonly long[] _stallDetectArmedUntil = new long[SlotCount];
    private readonly long[] _inProbationUntil = new long[SlotCount];
    private readonly long[] _hardTrimWindowStartTs = new long[SlotCount];
    private readonly int[] _hardTrimCountInWindow = new int[SlotCount];
    private readonly long[] _lastHardTrimTs = new long[SlotCount];
    private readonly long[] _lastStopTs = new long[SlotCount];
    private readonly long[] _lastAutoPauseTs = new long[SlotCount];
    private readonly int[] _autoResumeFailures = new int[SlotCount];
    private readonly long[] _nextAutoResumeTs = new long[SlotCount];
    private readonly SemaphoreSlim _autoResumeSignal = new(0, int.MaxValue);
    private readonly object _autoResumeLock = new();
    private CancellationTokenSource? _autoResumeCts;
    private Task? _autoResumeTask;
    private long _nextStallEvalTs;

    private MMDeviceEnumerator? _notifEnumerator;
    private MMDeviceNotificationClient? _notifClient;
    private EventHandler<DeviceStateChangedEventArgs>? _deviceStateChangedHandler;
    private EventHandler<DeviceNotificationEventArgs>? _deviceAddedHandler;

    private int _isHandlingDeviceChange;
    private readonly object _cleanupLock = new();
    private Task _cleanupTask = Task.CompletedTask;

    public bool DisableMmcssPriority { get; set; }
    public bool AutoIsolateStalledWireless { get; set; } = true;

    // Unified Calibration Studio WASAPI playback state
    private WasapiPlayer? _calPlayer;
    private MMDevice? _calPlayerDevice;
    private CalibrationClickProvider? _calClickProvider;
    private readonly List<(WasapiPlayer player, MMDevice device, CalibrationClickProvider provider, int slotIndex, bool isWireless)> _globalCalOutputs = new();
    private readonly SemaphoreSlim _calAudioLock = new(1, 1);
    private readonly object _calCtsLock = new();
    private CancellationTokenSource? _calAudioCts;

    private volatile bool _slot1Stalled;
    private volatile bool _slot2Stalled;
    private volatile bool _slot3Stalled;
    private volatile bool _isSlot1UserPaused;
    private volatile bool _isSlot2UserPaused;
    private volatile bool _isSlot3UserPaused;
    private volatile bool _isStreaming;
    private volatile bool _isInitializingStream;
    private volatile bool _stopRequested;
    private volatile bool _isClosing;
    private long _streamGeneration;
    private Task? _initTask;

    public bool IsStreaming => _isStreaming;
    public bool IsInitializingStream => _isInitializingStream;
    public bool HasCapture => _capture != null;
    public float CachedSystemVolume => _cachedSysVol;
    public bool HasGlobalCalOutputs { get { lock (_globalCalOutputs) return _globalCalOutputs.Count > 0; } }
    public bool HasSingleCalPlayer => _calPlayer != null;

    public event Action<bool>? SystemMuteObserved;
    public event Action? SystemVolumeChanged;
    public event Action<int>? SlotRecoveryNeeded;
    public event Action<int, string, string>? SlotAutoPaused;
    public event Action<int, string, string, bool>? SlotRestored;

    public AudioEngineService(EndpointVolumeJournal journal)
    {
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
    }

    public void MarkClosing()
    {
        _isClosing = true;
        StopCalibrationAudio();
    }

    public static int GetBasePaddingMs(bool isWireless) => isWireless ? 200 : 70;

    private static int GetTargetQueueMs(bool isWireless) => isWireless ? WirelessTargetQueueMs : WiredTargetQueueMs;

    private static int GetWasapiLatencyMs(bool isWireless) => isWireless ? 150 : 50;

    public static WaveFormat GetDeviceMixFormat(MMDevice dev)
    {
        using var client = dev.CreateAudioClient();
        return client.MixFormat;
    }

    public static bool IsWirelessDevice(MMDevice device)
    {
        try
        {
            var instanceId = device.Properties.Contains(PropertyKeys.PKEY_Device_InstanceId)
                ? device.Properties[PropertyKeys.PKEY_Device_InstanceId].Value?.ToString() ?? ""
                : "";
            var controllerId = device.Properties.Contains(PropertyKeys.PKEY_Device_ControllerDeviceId)
                ? device.Properties[PropertyKeys.PKEY_Device_ControllerDeviceId].Value?.ToString() ?? ""
                : "";

            if (instanceId.Contains("BTHENUM", StringComparison.OrdinalIgnoreCase) ||
                instanceId.Contains("BTHHFENUM", StringComparison.OrdinalIgnoreCase) ||
                controllerId.Contains("BTHENUM", StringComparison.OrdinalIgnoreCase) ||
                controllerId.Contains("BTHHFENUM", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        catch { }

        try
        {
            string name = device.FriendlyName;
            return name.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("AirPods", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("Buds", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("WH-", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("WF-", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("QuietComfort", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("Aeropex", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("OpenRun", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public bool IsSlotUserPaused(int slotIndex) => slotIndex switch
    {
        1 => _isSlot1UserPaused,
        2 => _isSlot2UserPaused,
        3 => _isSlot3UserPaused,
        _ => false
    };

    public bool IsSlotAutoPaused(int slotIndex)
        => slotIndex >= 1 && slotIndex <= SlotCount && Volatile.Read(ref _slotAutoPaused[slotIndex - 1]) != 0;

    public bool IsSlotPaused(int slotIndex)
        => IsSlotUserPaused(slotIndex) || IsSlotAutoPaused(slotIndex);

    private void RecordSlotConsumed(int slotIdx, int samplesRead)
    {
        Volatile.Write(ref _lastConsumedTs[slotIdx], Stopwatch.GetTimestamp());
        Interlocked.Add(ref _consumedSamples[slotIdx], samplesRead);
    }

    private static long ElapsedMs(long startTs, long endTs)
        => startTs <= 0 ? 0 : Math.Max(0, (endTs - startTs) * 1000 / Stopwatch.Frequency);

    public string GetDiagnosticSummary()
    {
        long nowTs = Stopwatch.GetTimestamp();
        lock (_bufferLock)
        {
            var parts = new string[SlotCount];
            for (int i = 0; i < SlotCount; i++)
            {
                bool userPaused = IsSlotUserPaused(i + 1);
                bool autoPaused = Volatile.Read(ref _slotAutoPaused[i]) != 0;
                if (userPaused)
                {
                    parts[i] = $"S{i + 1}:Paused";
                    continue;
                }
                if (autoPaused)
                {
                    parts[i] = $"S{i + 1}:AutoPaused(fail={_autoResumeFailures[i]})";
                    continue;
                }
                var buf = _buffers[i];
                if (_outputs[i] == null || buf == null)
                {
                    parts[i] = string.IsNullOrEmpty(_configuredDeviceIds[i]) ? $"S{i + 1}:Off" : $"S{i + 1}:Idle";
                    continue;
                }
                int bps = Math.Max(1, buf.WaveFormat.AverageBytesPerSecond);
                int qMs = (int)Math.Round(buf.BufferedBytes * 1000.0 / bps);
                long silentMs = ElapsedMs(Volatile.Read(ref _lastConsumedTs[i]), nowTs);
                string tag = _isWireless[i] ? "BT" : "Wired";
                parts[i] = $"S{i + 1}:{tag}({qMs}ms,trims={_hardTrimCountInWindow[i]},silent={silentMs}ms)";
            }
            return string.Join(", ", parts);
        }
    }

    public bool IsSlotStalledOrNull(int slotIndex)
    {
        if (slotIndex < 1 || slotIndex > SlotCount) return false;
        bool stalled = slotIndex switch
        {
            1 => _slot1Stalled,
            2 => _slot2Stalled,
            3 => _slot3Stalled,
            _ => false
        };
        return stalled || _outputs[slotIndex - 1] == null;
    }

    public string? GetActiveDeviceId(int slotIndex)
    {
        if (slotIndex < 1 || slotIndex > SlotCount) return null;
        return _activeIds[slotIndex - 1];
    }

    public void SetSlotDelayValues(int d1, int d2, int d3)
    {
        _delayMs[0] = d1;
        _delayMs[1] = d2;
        _delayMs[2] = d3;
    }

    private void EnqueueCleanup(Action cleanupAction)
    {
        lock (_cleanupLock)
        {
            _cleanupTask = _cleanupTask.ContinueWith(
                _ => cleanupAction(),
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);
        }
    }

    private static void DisposePlayerCleanly(WasapiPlayer? player)
    {
        if (player == null) return;
        try
        {
            // Do NOT call Stop() before DisposeAsync(): WasapiPlayer.DisposeAsync() only joins
            // PlayThread before tearing down AudioClient/events while playbackState != Stopped.
            if (!player.DisposeAsync().AsTask().Wait(1200))
            {
                try { player.Stop(); } catch { }
                try { player.Dispose(); } catch { }
            }
        }
        catch
        {
            try { player.Stop(); } catch { }
            try { player.Dispose(); } catch { }
        }
    }

    private async Task WaitForPendingCleanupAsync(int timeoutMs = 2500)
    {
        Task pending;
        lock (_cleanupLock)
        {
            pending = _cleanupTask;
        }

        if (pending.IsCompleted) return;

        try
        {
            await pending.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            AppLogger.Log("[AudioEngine] Previous WASAPI cleanup timed out; continuing stream startup.");
        }
        catch (Exception ex)
        {
            AppLogger.LogError("AudioEngine WaitForPendingCleanupAsync", ex);
        }
    }

    private static MMDevice? OpenFreshActiveDevice(string? deviceId)
    {
        if (string.IsNullOrEmpty(deviceId)) return null;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var dev = enumerator.GetDevice(deviceId);
            if (dev != null && dev.State == DeviceState.Active)
            {
                return dev;
            }
            dev?.Dispose();
        }
        catch { }
        return null;
    }

    public async Task StartStreamingAsync(
        MMDevice? dev1, MMDevice? dev2, MMDevice? dev3,
        bool muteDefaultSpeaker,
        Func<int, (int delayMs, float volFactor, bool isHardwareBound)> getSlotConfig,
        Action<string>? onStatus = null)
    {
        AppLogger.Log("[AudioEngine] StartStreamingAsync requested.");

        // Wait for any active calibration WASAPI players to finish closing before opening streaming outputs
        await StopCalibrationAudioAsync();

        // Snapshot device IDs and configs up-front so concurrent UI refreshes cannot dispose COM pointers across awaits
        string? id1 = dev1?.ID;
        string? id2 = dev2?.ID;
        string? id3 = dev3?.ID;
        string? name1 = dev1 != null ? SafeFriendlyName(dev1) : null;
        string? name2 = dev2 != null ? SafeFriendlyName(dev2) : null;
        string? name3 = dev3 != null ? SafeFriendlyName(dev3) : null;
        var cfg1 = dev1 != null ? getSlotConfig(1) : default;
        var cfg2 = dev2 != null ? getSlotConfig(2) : default;
        var cfg3 = dev3 != null ? getSlotConfig(3) : default;
        bool w1 = dev1 != null && IsWirelessDevice(dev1);
        bool w2 = dev2 != null && IsWirelessDevice(dev2);
        bool w3 = dev3 != null && IsWirelessDevice(dev3);
        var wirelessIds = new[] { dev1, dev2, dev3 }
            .Where(d => d != null && IsWirelessDevice(d))
            .Select(d => d!.ID)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        _stopRequested = false;
        _isInitializingStream = true;
        long currentGen = Interlocked.Increment(ref _streamGeneration);
        ResetStreamTelemetry(id1, id2, id3, name1, name2, name3, w1, w2, w3, cfg1, cfg2, cfg3);
        _isStreaming = true;

        try
        {
            onStatus?.Invoke("Status: Preparing audio engine...");
            await WaitForPendingCleanupAsync();
            if (_isClosing || _stopRequested) { StopStreaming(); return; }

            // 1. Mute default PC speaker to prevent local room echo (journaled for crash recovery)
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                var defaultDev = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                lock (_defaultDeviceLock)
                {
                    if (_isClosing || _stopRequested)
                    {
                        try { defaultDev?.Dispose(); } catch { }
                        return;
                    }
                    try { _defaultRenderDevice?.Dispose(); } catch { }
                    _defaultRenderDevice = defaultDev;
                    if (_defaultRenderDevice != null)
                    {
                        _originalSpeakerMuteState = _defaultRenderDevice.AudioEndpointVolume.Mute;
                        _cachedSysVol = _defaultRenderDevice.AudioEndpointVolume.MasterVolumeLevelScalar;
                        _journal.RecordSpeakerMute(_defaultRenderDevice.ID, _originalSpeakerMuteState);
                        _defaultRenderDevice.AudioEndpointVolume.Mute = muteDefaultSpeaker;
                        _defaultRenderDevice.AudioEndpointVolume.OnVolumeNotification += OnSystemVolumeNotification;
                    }
                }
            }
            catch
            {
                _cachedSysVol = 1.0f;
            }

            if (wirelessIds.Length > 0)
            {
                onStatus?.Invoke("Status: Waking up Bluetooth radios...");
            }

            // Initialize handshake, WASAPI capture, and output players consistently inside the MTA thread pool
            // so AudioClient/MMDevice COM objects are never bound to the UI STA SynchronizationContext.
            var initTask = Task.Run(async () =>
            {
                await ExecuteBluetoothHardwareHandshakeAsync(wirelessIds);
                if (_isClosing || _stopRequested) return;

                onStatus?.Invoke("Status: Initializing native streams...");
                _activeIds[0] = id1;
                _activeIds[1] = id2;
                _activeIds[2] = id3;
                InitializeEndpointNotificationClient();

                // 2. Native Windows 11 Process Loopback (fallback to standard loopback on older Windows)
                uint currentPid = (uint)Environment.ProcessId;
                try
                {
                    _capture = await new WasapiRecorderBuilder()
                        .WithProcessLoopback(currentPid, ProcessLoopbackMode.ExcludeTargetProcessTree)
                        .WithFormat(WaveFormat.CreateIeeeFloatWaveFormat(48000, 2))
                        .BuildAsync();
                }
                catch
                {
                    _capture = new WasapiRecorderBuilder()
                        .WithLoopbackCapture()
                        .WithFormat(WaveFormat.CreateIeeeFloatWaveFormat(48000, 2))
                        .Build();
                }

                if (_isClosing || _stopRequested) return;

                _isSlot1UserPaused = _isSlot2UserPaused = _isSlot3UserPaused = false;

                bool s1Started = !string.IsNullOrEmpty(id1) && StartSlotPlaybackById(1, id1, cfg1.delayMs, cfg1.volFactor, cfg1.isHardwareBound, startPlayback: false);
                bool s2Started = !string.IsNullOrEmpty(id2) && StartSlotPlaybackById(2, id2, cfg2.delayMs, cfg2.volFactor, cfg2.isHardwareBound, startPlayback: false);
                bool s3Started = !string.IsNullOrEmpty(id3) && StartSlotPlaybackById(3, id3, cfg3.delayMs, cfg3.volFactor, cfg3.isHardwareBound, startPlayback: false);
                bool anyStarted = s1Started || s2Started || s3Started;

                if (!anyStarted)
                {
                    if (_isClosing || _stopRequested) return;
                    throw new InvalidOperationException("Failed to initialize playback on any selected audio output device.");
                }

                if (AutoIsolateStalledWireless)
                {
                    if (!string.IsNullOrEmpty(id1) && !s1Started && w1) TriggerAsyncAutoPause(1, "offline at stream start", bumpFailureBackoff: false);
                    if (!string.IsNullOrEmpty(id2) && !s2Started && w2) TriggerAsyncAutoPause(2, "offline at stream start", bumpFailureBackoff: false);
                    if (!string.IsNullOrEmpty(id3) && !s3Started && w3) TriggerAsyncAutoPause(3, "offline at stream start", bumpFailureBackoff: false);
                }

                byte[] transferBuffer = new byte[8192];
                UpdateMaxBacklogLimits();

                _captureDataHandler = (buffer, flags, devicePosition, qpcPosition) =>
                {
                    try
                    {
                        if (_stopRequested || !_isStreaming || buffer.Length <= 0) return;

                        if (transferBuffer.Length < buffer.Length)
                        {
                            transferBuffer = new byte[buffer.Length];
                        }

                        if ((flags & AudioClientBufferFlags.Silent) != 0)
                        {
                            Array.Clear(transferBuffer, 0, buffer.Length);
                        }
                        else
                        {
                            buffer.CopyTo(transferBuffer);
                        }

                        int autoPauseSlot = 0;
                        string? autoPauseReason = null;
                        lock (_bufferLock)
                        {
                            if (!FeedSlot(0, _slot1Stalled, _isSlot1UserPaused, transferBuffer, buffer.Length)) _slot1Stalled = true;
                            if (!FeedSlot(1, _slot2Stalled, _isSlot2UserPaused, transferBuffer, buffer.Length)) _slot2Stalled = true;
                            if (!FeedSlot(2, _slot3Stalled, _isSlot3UserPaused, transferBuffer, buffer.Length)) _slot3Stalled = true;
                            EvaluateStallIsolationLocked(out autoPauseSlot, out autoPauseReason);
                        }
                        if (autoPauseSlot > 0)
                        {
                            TriggerAsyncAutoPause(autoPauseSlot, autoPauseReason ?? "wireless render stalled", bumpFailureBackoff: true);
                        }
                    }
                    catch (Exception ex)
                    {
                        AppLogger.LogError("AudioCapture DataAvailable", ex);
                        Debug.WriteLine($"[AudioCapture Error] {ex.Message}");
                    }
                };
                _capture.DataAvailable += _captureDataHandler;

                if (_isClosing || _stopRequested) return;

                // Start capture and launch all prepared WASAPI players simultaneously so all endpoints lock phase
                WasapiPlayer?[] readyPlayers = new WasapiPlayer?[SlotCount];
                lock (_bufferLock)
                {
                    long graceEnd = Stopwatch.GetTimestamp() + (long)(StartupTrimGraceMs * (Stopwatch.Frequency / 1000.0));
                    for (int i = 0; i < SlotCount; i++)
                    {
                        readyPlayers[i] = _outputs[i];
                        if (readyPlayers[i] != null)
                        {
                            _trimGraceUntil[i] = graceEnd;
                        }
                    }
                }

                _capture.StartRecording();
                for (int i = 0; i < SlotCount; i++)
                {
                    var p = readyPlayers[i];
                    if (p != null && !_isClosing && !_stopRequested)
                    {
                        p.Play();
                        long playTs = Stopwatch.GetTimestamp();
                        Volatile.Write(ref _lastConsumedTs[i], playTs);
                        lock (_bufferLock)
                        {
                            if (ReferenceEquals(_outputs[i], p))
                            {
                                _trimGraceUntil[i] = playTs + (long)(StartupTrimGraceMs * (Stopwatch.Frequency / 1000.0));
                                _stallDetectArmedUntil[i] = playTs + (long)(StallDetectArmMs * (Stopwatch.Frequency / 1000.0));
                            }
                        }
                    }
                }
                AppLogger.Log($"[AudioEngine] Capture and synchronized playback started (Gen={currentGen}, DisableMmcss={DisableMmcssPriority}, AutoIsolate={AutoIsolateStalledWireless}).");
            });
            Volatile.Write(ref _initTask, initTask);
            try
            {
                await initTask;
            }
            finally
            {
                _ = Interlocked.CompareExchange(ref _initTask, null, initTask);
            }

            if (_isClosing || _stopRequested)
            {
                StopStreaming();
            }
        }
        catch
        {
            StopStreaming();
            throw;
        }
        finally
        {
            _isInitializingStream = false;
        }
    }

    private bool FeedSlot(int idx, bool stalled, bool userPaused, byte[] data, int length)
    {
        var buf = _buffers[idx];
        if (buf == null || stalled || userPaused)
        {
            _softDriftTicks[idx] = 0;
            return true;
        }

        try
        {
            buf.AddSamples(data, 0, length);
        }
        catch (Exception ex)
        {
            AppLogger.LogError($"Slot {idx + 1} AddSamples", ex);
            return false;
        }

        int targetBytes = _targetBacklogBytes[idx];
        if (targetBytes <= 0 || targetBytes == int.MaxValue) return true;

        int buffered = buf.BufferedBytes;
        int blockAlign = buf.WaveFormat.BlockAlign;
        int bps = buf.WaveFormat.AverageBytesPerSecond;
        long nowTs = Stopwatch.GetTimestamp();

        // Allow WasapiPlayer PlayThread to consume its initial AudioClient buffer before strict watermark enforcement
        if (nowTs < _trimGraceUntil[idx])
        {
            int startupCap = _maxBacklogBytes[idx] + (GetWasapiLatencyMs(_isWireless[idx]) * bps / 1000) + (150 * bps / 1000);
            if (buffered > startupCap && blockAlign > 0)
            {
                int startupTarget = targetBytes + (GetWasapiLatencyMs(_isWireless[idx]) * bps / 1000);
                int discard = buffered - startupTarget;
                discard -= discard % blockAlign;
                DiscardOldestBytesLocked(buf, discard);
            }
            return true;
        }

        int hardMax = _maxBacklogBytes[idx];
        int softMax = _softMaxBacklogBytes[idx];

        if (buffered > hardMax && blockAlign > 0)
        {
            // BT ARQ stall or A2DP interruption caused backlog buildup: snap back cleanly to target watermark
            int trimBytes = buffered - targetBytes;
            trimBytes -= trimBytes % blockAlign;
            int drained = DiscardOldestBytesLocked(buf, trimBytes);
            _softDriftTicks[idx] = 0;
            _softDriftActive[idx] = false;
            RecordHardTrimLocked(idx, nowTs);

            if (drained > 0)
            {
                long sinceLastLogMs = (nowTs - _lastDriftLogTs[idx]) * 1000 / Stopwatch.Frequency;
                if (sinceLastLogMs >= 2000)
                {
                    _lastDriftLogTs[idx] = nowTs;
                    int drainedMs = (int)Math.Round(drained * 1000.0 / bps);
                    int targetMs = (int)Math.Round(targetBytes * 1000.0 / bps);
                    ThreadPool.QueueUserWorkItem(static msg => AppLogger.Log((string)msg!), $"[Slot {idx + 1}] Corrected +{drainedMs} ms buffer/BT drift (reset queue to {targetMs} ms).");
                }
            }
        }
        else if (blockAlign > 0 && (_softDriftActive[idx] ? buffered > targetBytes : buffered > softMax))
        {
            _softDriftTicks[idx]++;
            if (!_softDriftActive[idx])
            {
                if (_softDriftTicks[idx] >= 35)
                {
                    _softDriftActive[idx] = true;
                }
            }

            if (_softDriftActive[idx])
            {
                if (IsQuietFloatFrame(data, length))
                {
                    int step = Math.Min(length, buffered - targetBytes);
                    step -= step % blockAlign;
                    DiscardOldestBytesLocked(buf, step);
                    _softDriftTicks[idx] = 20;
                }
                else if (_softDriftTicks[idx] >= 49)
                {
                    int excessMs = (int)((buffered - targetBytes) * 1000L / Math.Max(1, bps));
                    int stepMs = excessMs > 75 ? 6 : 4;
                    int microStep = (int)((long)stepMs * bps / 1000);
                    microStep = Math.Min(microStep, buffered - targetBytes);
                    microStep -= microStep % blockAlign;
                    DiscardOldestBytesLocked(buf, microStep);
                    _softDriftTicks[idx] = 35;
                }

                if (buf.BufferedBytes <= targetBytes)
                {
                    _softDriftTicks[idx] = 0;
                    _softDriftActive[idx] = false;
                }
            }
        }
        else
        {
            _softDriftTicks[idx] = 0;
            _softDriftActive[idx] = false;
        }

        // Clear post-auto-resume probation once the restored link survives stably past ProbationDurationMs
        long probUntil = Volatile.Read(ref _inProbationUntil[idx]);
        if (probUntil > 0 && nowTs > probUntil)
        {
            Volatile.Write(ref _inProbationUntil[idx], 0);
            Volatile.Write(ref _autoResumeFailures[idx], 0);
        }

        return true;
    }

    private void RecordHardTrimLocked(int idx, long nowTs)
    {
        _lastHardTrimTs[idx] = nowTs;
        long windowMs = ElapsedMs(_hardTrimWindowStartTs[idx], nowTs);
        if (_hardTrimWindowStartTs[idx] == 0 || windowMs > HardTrimWindowMs)
        {
            _hardTrimWindowStartTs[idx] = nowTs;
            _hardTrimCountInWindow[idx] = 1;
            _windowStartConsumedSamples[idx] = Volatile.Read(ref _consumedSamples[idx]);
        }
        else
        {
            _hardTrimCountInWindow[idx]++;
        }
    }

    private void EvaluateStallIsolationLocked(out int autoPauseSlot, out string? reason)
    {
        autoPauseSlot = 0;
        reason = null;
        if (!AutoIsolateStalledWireless) return;

        long nowTs = Stopwatch.GetTimestamp();
        if (nowTs < _nextStallEvalTs) return;
        _nextStallEvalTs = nowTs + (long)(250 * (Stopwatch.Frequency / 1000.0));

        int activeCount = 0;
        Span<bool> isActive = stackalloc bool[SlotCount];
        Span<long> stallMs = stackalloc long[SlotCount];
        Span<double> windowConsumedMs = stackalloc double[SlotCount];

        for (int i = 0; i < SlotCount; i++)
        {
            bool stalled = i == 0 ? _slot1Stalled : i == 1 ? _slot2Stalled : _slot3Stalled;
            bool userPaused = i == 0 ? _isSlot1UserPaused : i == 1 ? _isSlot2UserPaused : _isSlot3UserPaused;
            bool autoPaused = Volatile.Read(ref _slotAutoPaused[i]) != 0;
            if (!stalled && !userPaused && !autoPaused && _outputs[i] != null)
            {
                isActive[i] = true;
                activeCount++;
                stallMs[i] = ElapsedMs(Volatile.Read(ref _lastConsumedTs[i]), nowTs);
                long sr = Math.Max(1, _outputSamplesPerSec[i]);
                windowConsumedMs[i] = (Volatile.Read(ref _consumedSamples[i]) - _windowStartConsumedSamples[i]) * 1000.0 / sr;
            }
        }

        int bestIdx = -1;
        long bestScore = 0;
        string? bestReason = null;

        for (int i = 0; i < SlotCount; i++)
        {
            if (!isActive[i] || !_isWireless[i]) continue;

            long probUntil = Volatile.Read(ref _inProbationUntil[i]);
            bool inProbation = probUntil > 0 && nowTs <= probUntil;
            bool probArmed = nowTs >= _trimGraceUntil[i] + (long)(1000 * (Stopwatch.Frequency / 1000.0));

            // Fail-fast if a recently auto-resumed headset is still unstable / out of range
            if (inProbation && probArmed)
            {
                if (stallMs[i] >= ProbationStallSilentThresholdMs || _hardTrimCountInWindow[i] >= 2)
                {
                    autoPauseSlot = i + 1;
                    reason = $"still out of range (silent {stallMs[i]} ms, overflows={_hardTrimCountInWindow[i]})";
                    MarkAutoPausedLocked(i);
                    return;
                }
                continue;
            }

            if (activeCount < 2 || nowTs < _stallDetectArmedUntil[i]) continue;

            bool anyHealthySibling = false;
            long minSiblingStallMs = long.MaxValue;
            int minSiblingTrims = int.MaxValue;
            double maxSiblingConsumedMs = double.MinValue;

            for (int j = 0; j < SlotCount; j++)
            {
                if (j == i || !isActive[j]) continue;
                if (stallMs[j] <= 750) anyHealthySibling = true;
                if (stallMs[j] < minSiblingStallMs) minSiblingStallMs = stallMs[j];
                if (_hardTrimCountInWindow[j] < minSiblingTrims) minSiblingTrims = _hardTrimCountInWindow[j];
                if (windowConsumedMs[j] > maxSiblingConsumedMs) maxSiblingConsumedMs = windowConsumedMs[j];
            }

            long score = 0;
            string? candReason = null;

            if (stallMs[i] >= StallSilentThresholdMs && anyHealthySibling)
            {
                score = stallMs[i] + 10000;
                candReason = $"Bluetooth render stalled ({stallMs[i]} ms)";
            }
            else if (_hardTrimCountInWindow[i] >= AutoPauseHardTrimThreshold &&
                     (_hardTrimCountInWindow[i] >= minSiblingTrims + 2 ||
                      (stallMs[i] > minSiblingStallMs + 300 && _hardTrimCountInWindow[i] > minSiblingTrims) ||
                      (maxSiblingConsumedMs - windowConsumedMs[i] >= 350 && _hardTrimCountInWindow[i] >= minSiblingTrims)))
            {
                score = (_hardTrimCountInWindow[i] * 1000L) + stallMs[i];
                candReason = $"repeated BT overflow ({_hardTrimCountInWindow[i]} drops / 12s)";
            }

            if (score > bestScore && candReason != null)
            {
                bestScore = score;
                bestIdx = i;
                bestReason = candReason;
            }
        }

        if (bestIdx >= 0 && bestReason != null)
        {
            MarkAutoPausedLocked(bestIdx);
            autoPauseSlot = bestIdx + 1;
            reason = bestReason;
        }
    }

    private void MarkAutoPausedLocked(int idx)
    {
        Volatile.Write(ref _slotAutoPaused[idx], 1);
        Volatile.Write(ref _inProbationUntil[idx], 0);
        Volatile.Write(ref _lastAutoPauseTs[idx], Stopwatch.GetTimestamp());
        if (idx == 0) _slot1Stalled = true;
        else if (idx == 1) _slot2Stalled = true;
        else _slot3Stalled = true;
    }

    private void ResetStreamTelemetry(
        string? id1, string? id2, string? id3,
        string? name1, string? name2, string? name3,
        bool w1, bool w2, bool w3,
        (int delayMs, float volFactor, bool isHardwareBound) cfg1,
        (int delayMs, float volFactor, bool isHardwareBound) cfg2,
        (int delayMs, float volFactor, bool isHardwareBound) cfg3)
    {
        Array.Clear(_recoveryAttempts, 0, _recoveryAttempts.Length);
        Array.Clear(_slotAutoPaused, 0, _slotAutoPaused.Length);
        Array.Clear(_autoPauseWorkQueued, 0, _autoPauseWorkQueued.Length);
        Array.Clear(_autoResumeFailures, 0, _autoResumeFailures.Length);
        Array.Clear(_nextAutoResumeTs, 0, _nextAutoResumeTs.Length);
        Array.Clear(_lastAutoPauseTs, 0, _lastAutoPauseTs.Length);
        Array.Clear(_inProbationUntil, 0, _inProbationUntil.Length);
        Array.Clear(_hardTrimCountInWindow, 0, _hardTrimCountInWindow.Length);
        Array.Clear(_hardTrimWindowStartTs, 0, _hardTrimWindowStartTs.Length);
        Array.Clear(_lastHardTrimTs, 0, _lastHardTrimTs.Length);
        Array.Clear(_lastStopTs, 0, _lastStopTs.Length);
        Array.Clear(_lastConsumedTs, 0, _lastConsumedTs.Length);
        Array.Clear(_consumedSamples, 0, _consumedSamples.Length);
        Array.Clear(_windowStartConsumedSamples, 0, _windowStartConsumedSamples.Length);
        Array.Clear(_outputSamplesPerSec, 0, _outputSamplesPerSec.Length);
        Array.Clear(_stallDetectArmedUntil, 0, _stallDetectArmedUntil.Length);
        _nextStallEvalTs = 0;

        _configuredDeviceIds[0] = id1;
        _configuredDeviceIds[1] = id2;
        _configuredDeviceIds[2] = id3;
        _configuredDeviceNames[0] = name1;
        _configuredDeviceNames[1] = name2;
        _configuredDeviceNames[2] = name3;
        _isWireless[0] = w1;
        _isWireless[1] = w2;
        _isWireless[2] = w3;
        _slotVolFactors[0] = id1 != null ? cfg1.volFactor : 1.0f;
        _slotVolFactors[1] = id2 != null ? cfg2.volFactor : 1.0f;
        _slotVolFactors[2] = id3 != null ? cfg3.volFactor : 1.0f;
        _slotHardwareBound[0] = id1 != null && cfg1.isHardwareBound;
        _slotHardwareBound[1] = id2 != null && cfg2.isHardwareBound;
        _slotHardwareBound[2] = id3 != null && cfg3.isHardwareBound;
    }

    private int DiscardOldestBytesLocked(BufferedWaveProvider buf, int bytesToDiscard)
    {
        if (bytesToDiscard <= 0) return 0;
        int blockAlign = Math.Max(1, buf.WaveFormat.BlockAlign);
        int remaining = bytesToDiscard - (bytesToDiscard % blockAlign);
        int totalDiscarded = 0;

        while (remaining > 0 && buf.BufferedBytes >= blockAlign)
        {
            int available = buf.BufferedBytes;
            int chunk = Math.Min(remaining, Math.Min(_trimScratchBuffer.Length, available));
            chunk -= chunk % blockAlign;
            if (chunk <= 0) break;

            int read = buf.Read(_trimScratchBuffer.AsSpan(0, chunk));
            if (read <= 0) break;
            totalDiscarded += read;
            remaining -= read;
        }

        return totalDiscarded;
    }

    private static bool IsQuietFloatFrame(byte[] data, int length)
    {
        int floatCount = length / sizeof(float);
        if (floatCount <= 0) return true;
        var floats = MemoryMarshal.Cast<byte, float>(data.AsSpan(0, floatCount * sizeof(float)));
        int stride = Math.Max(1, floats.Length / 32);
        for (int i = 0; i < floats.Length; i += stride)
        {
            if (Math.Abs(floats[i]) > 0.004f)
            {
                return false;
            }
        }
        return true;
    }

    public void StopStreaming()
    {
        AppLogger.Log("[AudioEngine] StopStreaming requested.");
        _stopRequested = true;
        _isStreaming = false;
        Interlocked.Increment(ref _streamGeneration);

        MMDevice? oldDefaultDev;
        bool origMute;
        lock (_defaultDeviceLock)
        {
            oldDefaultDev = _defaultRenderDevice;
            origMute = _originalSpeakerMuteState;
            _defaultRenderDevice = null;
        }
        if (oldDefaultDev != null)
        {
            try { oldDefaultDev.AudioEndpointVolume.OnVolumeNotification -= OnSystemVolumeNotification; } catch { }
            try { oldDefaultDev.AudioEndpointVolume.Mute = origMute; } catch { }
            try { oldDefaultDev.Dispose(); } catch { }
        }
        _journal.ClearSpeakerMute();

        var cap = _capture;
        var capHandler = _captureDataHandler;
        _capture = null;
        _captureDataHandler = null;
        if (cap != null && capHandler != null)
        {
            try { cap.DataAvailable -= capHandler; } catch { }
        }

        var playersToDispose = new WasapiPlayer?[SlotCount];
        var devicesToDispose = new MMDevice?[SlotCount];
        lock (_bufferLock)
        {
            for (int i = 0; i < SlotCount; i++)
            {
                var p = _outputs[i];
                var handler = _playbackStoppedHandlers[i];
                if (p != null && handler != null)
                {
                    try { p.PlaybackStopped -= handler; } catch { }
                }

                playersToDispose[i] = p;
                devicesToDispose[i] = _slotOutputDevices[i];
                _outputs[i] = null;
                _slotOutputDevices[i] = null;
                _playbackStoppedHandlers[i] = null;
                _buffers[i] = null;
                _sampleChannels[i] = null;
                _delayLines[i] = null;
                _activeIds[i] = null;
                _targetBacklogBytes[i] = 0;
                _softMaxBacklogBytes[i] = int.MaxValue;
                _maxBacklogBytes[i] = int.MaxValue;
                _softDriftTicks[i] = 0;
                _softDriftActive[i] = false;
                _trimGraceUntil[i] = 0;
            }
        }

        _slot1Stalled = _slot2Stalled = _slot3Stalled = false;
        _isSlot1UserPaused = _isSlot2UserPaused = _isSlot3UserPaused = false;
        Array.Clear(_slotAutoPaused, 0, _slotAutoPaused.Length);
        Array.Clear(_autoPauseWorkQueued, 0, _autoPauseWorkQueued.Length);
        Array.Clear(_autoResumeFailures, 0, _autoResumeFailures.Length);
        Array.Clear(_nextAutoResumeTs, 0, _nextAutoResumeTs.Length);
        Array.Clear(_inProbationUntil, 0, _inProbationUntil.Length);
        Array.Clear(_configuredDeviceIds, 0, _configuredDeviceIds.Length);
        Array.Clear(_configuredDeviceNames, 0, _configuredDeviceNames.Length);
        Array.Clear(_recoveryAttempts, 0, _recoveryAttempts.Length);
        CancelAutoResumeLoop();

        var oldNotifClient = _notifClient;
        var oldNotifEnum = _notifEnumerator;
        var stateHandler = _deviceStateChangedHandler;
        var addedHandler = _deviceAddedHandler;
        _notifClient = null;
        _notifEnumerator = null;
        _deviceStateChangedHandler = null;
        _deviceAddedHandler = null;
        if (oldNotifClient != null)
        {
            if (stateHandler != null) { try { oldNotifClient.DeviceStateChanged -= stateHandler; } catch { } }
            if (addedHandler != null) { try { oldNotifClient.DeviceAdded -= addedHandler; } catch { } }
        }

        // Offload Stop/Dispose sequentially so COM/WASAPI teardown completes cleanly before any restart
        EnqueueCleanup(() =>
        {
            if (oldNotifClient != null)
            {
                try { oldNotifClient.Dispose(); } catch { }
            }
            if (oldNotifEnum != null)
            {
                try { oldNotifEnum.Dispose(); } catch { }
            }
            if (cap != null)
            {
                try { cap.StopRecording(); } catch { }
                try { cap.Dispose(); } catch { }
            }
            for (int i = 0; i < SlotCount; i++)
            {
                DisposePlayerCleanly(playersToDispose[i]);
                var ownedDev = devicesToDispose[i];
                if (ownedDev != null)
                {
                    try { ownedDev.Dispose(); } catch { }
                }
            }
            AppLogger.Log("[AudioEngine] StopStreaming background cleanup completed.");
        });
    }

    public bool StartSlotPlayback(int slotIndex, MMDevice dev, int delayMs, float volumeFactor, bool isHardwareBound)
    {
        if (dev == null) return false;
        return StartSlotPlaybackById(slotIndex, dev.ID, delayMs, volumeFactor, isHardwareBound);
    }

    private bool StartSlotPlaybackById(int slotIndex, string deviceId, int delayMs, float volumeFactor, bool isHardwareBound, bool startPlayback = true)
    {
        var cap = _capture;
        var capFormat = cap?.WaveFormat;
        if (capFormat == null || _isClosing || !_isStreaming || _stopRequested || slotIndex < 1 || slotIndex > SlotCount) return false;

        int idx = slotIndex - 1;
        bool wasAutoPaused = Volatile.Read(ref _slotAutoPaused[idx]) != 0;
        MMDevice? ownedDev = null;
        WasapiPlayer? player = null;
        EventHandler<StoppedEventArgs>? stoppedHandler = null;
        try
        {
            KillStreamSlot(slotIndex);
            if (_isClosing || !_isStreaming || _stopRequested) return false;

            ownedDev = OpenFreshActiveDevice(deviceId);
            if (ownedDev == null)
            {
                AppLogger.Log($"[Slot {slotIndex}] Device '{deviceId}' is not active.");
                return false;
            }

            var newBuf = new BufferedWaveProvider(capFormat, TimeSpan.FromSeconds(2))
            {
                DiscardOnBufferOverflow = true
            };

            bool isWireless = IsWirelessDevice(ownedDev);
            _isWireless[idx] = isWireless;
            _delayMs[idx] = Math.Max(0, delayMs);
            _configuredDeviceIds[idx] = ownedDev.ID;
            _configuredDeviceNames[idx] = SafeFriendlyName(ownedDev);
            _slotVolFactors[idx] = volumeFactor;
            _slotHardwareBound[idx] = isHardwareBound;

            int latency = GetWasapiLatencyMs(isWireless);
            int targetQueueMs = startPlayback
                ? GetAlignedTargetQueueMs(idx, isWireless)
                : GetTargetQueueMs(isWireless);
            int initialPrefillMs = latency + targetQueueMs;

            long prefillBytes = (long)initialPrefillMs * capFormat.AverageBytesPerSecond / 1000;
            prefillBytes -= (prefillBytes % capFormat.BlockAlign);
            if (prefillBytes > 0)
            {
                WriteSilencePadding(newBuf, prefillBytes);
            }

            var sampleChannel = new SampleChannel(newBuf, true)
            {
                Volume = _cachedSysVol * (isHardwareBound ? 1.0f : volumeFactor)
            };

            var delayLine = new SampleDelayLine(sampleChannel, Math.Max(0, delayMs));

            ISampleProvider prov = delayLine;
            int targetRate = GetDeviceMixFormat(ownedDev).SampleRate;
            if (prov.WaveFormat.SampleRate != targetRate)
            {
                prov = new WdlResamplingSampleProvider(prov, targetRate);
            }

            _outputSamplesPerSec[idx] = Math.Max(1, prov.WaveFormat.SampleRate * prov.WaveFormat.Channels);
            prov = new SlotConsumeTracker(prov, this, idx);

            player = CreateWasapiPlayer(ownedDev, prov, latency, isWireless, startPlayback: false);

            stoppedHandler = (s, e) =>
            {
                if (_isClosing || _stopRequested || !_isStreaming || !ReferenceEquals(_outputs[idx], player)) return;

                if (slotIndex == 1) _slot1Stalled = true;
                else if (slotIndex == 2) _slot2Stalled = true;
                else _slot3Stalled = true;

                AppLogger.Log(e.Exception != null
                    ? $"[Slot {slotIndex}] PlaybackStopped with error: {e.Exception.Message}"
                    : $"[Slot {slotIndex}] PlaybackStopped unexpectedly (scheduling recovery).");
                if (e.Exception != null)
                {
                    AppLogger.LogError($"Slot {slotIndex} PlaybackStopped", e.Exception);
                }

                if (isWireless && AutoIsolateStalledWireless)
                {
                    long nowStop = Stopwatch.GetTimestamp();
                    long prevStop = Interlocked.Exchange(ref _lastStopTs[idx], nowStop);
                    bool inProb = nowStop <= Volatile.Read(ref _inProbationUntil[idx]);
                    if (inProb || (prevStop > 0 && ElapsedMs(prevStop, nowStop) <= 25000))
                    {
                        string reason = e.Exception != null
                            ? $"Bluetooth error ({e.Exception.Message})"
                            : "Bluetooth link lost";
                        TriggerAsyncAutoPause(slotIndex, reason, bumpFailureBackoff: true);
                        return;
                    }
                }

                ScheduleSlotRecovery(slotIndex);
            };
            player.PlaybackStopped += stoppedHandler;

            UpdateSlotBacklogLimits(idx, capFormat);

            lock (_bufferLock)
            {
                if (_isClosing || !_isStreaming || _stopRequested)
                {
                    // Stream was stopped while opening this device; abort cleanly so nothing leaks
                    throw new OperationCanceledException("Stream stopped while opening output slot.");
                }
                long openTs = Stopwatch.GetTimestamp();
                _buffers[idx] = newBuf;
                _sampleChannels[idx] = sampleChannel;
                _delayLines[idx] = delayLine;
                _outputs[idx] = player;
                _slotOutputDevices[idx] = ownedDev;
                _playbackStoppedHandlers[idx] = stoppedHandler;
                _activeIds[idx] = ownedDev.ID;
                _softDriftTicks[idx] = 0;
                _softDriftActive[idx] = false;
                _hardTrimWindowStartTs[idx] = openTs;
                _hardTrimCountInWindow[idx] = 0;
                _windowStartConsumedSamples[idx] = Volatile.Read(ref _consumedSamples[idx]);
                Volatile.Write(ref _lastConsumedTs[idx], openTs);
                Volatile.Write(ref _slotAutoPaused[idx], 0);
                Volatile.Write(ref _autoPauseWorkQueued[idx], 0);
                _trimGraceUntil[idx] = startPlayback
                    ? openTs + (long)(StartupTrimGraceMs * (Stopwatch.Frequency / 1000.0))
                    : long.MaxValue;
                _stallDetectArmedUntil[idx] = startPlayback
                    ? openTs + (long)(StallDetectArmMs * (Stopwatch.Frequency / 1000.0))
                    : long.MaxValue;

                if (slotIndex == 1) { _slot1Stalled = false; _isSlot1UserPaused = false; }
                else if (slotIndex == 2) { _slot2Stalled = false; _isSlot2UserPaused = false; }
                else { _slot3Stalled = false; _isSlot3UserPaused = false; }
            }

            if (startPlayback)
            {
                player.Play();
                long playTs = Stopwatch.GetTimestamp();
                Volatile.Write(ref _lastConsumedTs[idx], playTs);
            }

            AppLogger.Log($"[Slot {slotIndex}] Started playback on '{SafeFriendlyName(ownedDev)}' (Wireless={isWireless}, TargetRate={targetRate}Hz, Latency={latency}ms, Prefill={initialPrefillMs}ms, Delay={delayMs}ms)");
            return true;
        }
        catch (Exception ex)
        {
            if (player != null && stoppedHandler != null)
            {
                try { player.PlaybackStopped -= stoppedHandler; } catch { }
            }
            lock (_bufferLock)
            {
                if (ReferenceEquals(_outputs[idx], player))
                {
                    if (slotIndex == 1) _slot1Stalled = true;
                    else if (slotIndex == 2) _slot2Stalled = true;
                    else _slot3Stalled = true;

                    _outputs[idx] = null;
                    _slotOutputDevices[idx] = null;
                    _playbackStoppedHandlers[idx] = null;
                    _buffers[idx] = null;
                    _sampleChannels[idx] = null;
                    _delayLines[idx] = null;
                    _activeIds[idx] = null;
                }
            }
            DisposePlayerCleanly(player);
            try { ownedDev?.Dispose(); } catch { }
            if (wasAutoPaused && !_isClosing && !_stopRequested && _isStreaming && !IsSlotUserPaused(slotIndex))
            {
                Volatile.Write(ref _slotAutoPaused[idx], 1);
            }
            AppLogger.LogError($"StartSlotPlayback Slot {slotIndex}", ex);
            Debug.WriteLine($"[StartSlotPlayback Error Slot {slotIndex}] {ex.Message}");
            return false;
        }
    }

    private int GetActiveSiblingBufferedMs(int excludeIdx)
    {
        lock (_bufferLock)
        {
            int sumMs = 0;
            int count = 0;
            for (int i = 0; i < SlotCount; i++)
            {
                if (i == excludeIdx) continue;
                bool stalled = i == 0 ? _slot1Stalled : i == 1 ? _slot2Stalled : _slot3Stalled;
                bool paused = i == 0 ? _isSlot1UserPaused : i == 1 ? _isSlot2UserPaused : _isSlot3UserPaused;
                bool autoPaused = Volatile.Read(ref _slotAutoPaused[i]) != 0;
                var buf = _buffers[i];
                if (!stalled && !paused && !autoPaused && buf != null && buf.WaveFormat.AverageBytesPerSecond > 0)
                {
                    int ms = (int)Math.Round(buf.BufferedBytes * 1000.0 / buf.WaveFormat.AverageBytesPerSecond);
                    sumMs += ms;
                    count++;
                }
            }
            return count > 0 ? sumMs / count : -1;
        }
    }

    private int GetAlignedTargetQueueMs(int idx, bool isWireless)
    {
        int defaultTarget = GetTargetQueueMs(isWireless);
        int siblingMs = GetActiveSiblingBufferedMs(idx);
        if (siblingMs < 0) return defaultTarget;
        return Math.Clamp(siblingMs, 15, defaultTarget + SoftDriftToleranceMs);
    }

    public void KillStreamSlot(int slotIndex)
    {
        if (slotIndex < 1 || slotIndex > SlotCount) return;
        int idx = slotIndex - 1;
        WasapiPlayer? oldPlayer;
        MMDevice? oldDevice;

        lock (_bufferLock)
        {
            if (slotIndex == 1) _slot1Stalled = true;
            else if (slotIndex == 2) _slot2Stalled = true;
            else _slot3Stalled = true;

            oldPlayer = _outputs[idx];
            oldDevice = _slotOutputDevices[idx];
            var handler = _playbackStoppedHandlers[idx];
            if (oldPlayer != null && handler != null)
            {
                try { oldPlayer.PlaybackStopped -= handler; } catch { }
            }

            _outputs[idx] = null;
            _slotOutputDevices[idx] = null;
            _playbackStoppedHandlers[idx] = null;
            _buffers[idx] = null;
            _sampleChannels[idx] = null;
            _delayLines[idx] = null;
            _activeIds[idx] = null;
        }

        if (oldPlayer != null || oldDevice != null)
        {
            // Offload Stop/Dispose off the UI thread so a hung Bluetooth driver cannot freeze the window
            EnqueueCleanup(() =>
            {
                DisposePlayerCleanly(oldPlayer);
                if (oldDevice != null)
                {
                    try { oldDevice.Dispose(); } catch { }
                }
            });
        }
    }

    public void PauseSlot(int slotIndex)
    {
        if (slotIndex < 1 || slotIndex > SlotCount) return;
        int idx = slotIndex - 1;

        if (slotIndex == 1) _isSlot1UserPaused = true;
        else if (slotIndex == 2) _isSlot2UserPaused = true;
        else if (slotIndex == 3) _isSlot3UserPaused = true;

        Volatile.Write(ref _slotAutoPaused[idx], 0);
        Volatile.Write(ref _autoPauseWorkQueued[idx], 0);
        Volatile.Write(ref _inProbationUntil[idx], 0);
        Volatile.Write(ref _autoResumeFailures[idx], 0);

        KillStreamSlot(slotIndex);
        ReanchorHealthySiblings(slotIndex, "sibling pause");
        AppLogger.Log($"[User Action] Slot {slotIndex} PAUSED.");
    }

    private void ReanchorHealthySiblings(int excludedSlotIndex, string reasonTag)
    {
        // Immediately trim any sibling slot that accumulated BT ARQ stall backlog
        List<(int slot, int trimmedMs)>? trimmedLogs = null;
        lock (_bufferLock)
        {
            long nowTs = Stopwatch.GetTimestamp();
            for (int i = 0; i < SlotCount; i++)
            {
                if (i == excludedSlotIndex - 1) continue;
                bool stalled = i == 0 ? _slot1Stalled : i == 1 ? _slot2Stalled : _slot3Stalled;
                bool paused = i == 0 ? _isSlot1UserPaused : i == 1 ? _isSlot2UserPaused : _isSlot3UserPaused;
                bool autoPaused = Volatile.Read(ref _slotAutoPaused[i]) != 0;
                var buf = _buffers[i];
                int target = _targetBacklogBytes[i];
                if (!stalled && !paused && !autoPaused && buf != null && target > 0 && nowTs >= _trimGraceUntil[i])
                {
                    int bps = buf.WaveFormat.AverageBytesPerSecond;
                    int slack = (int)((long)15 * bps / 1000);
                    if (buf.BufferedBytes > target + slack)
                    {
                        int trimBytes = buf.BufferedBytes - target;
                        int trimmed = DiscardOldestBytesLocked(buf, trimBytes);
                        _softDriftTicks[i] = 0;
                        _softDriftActive[i] = false;
                        if (trimmed > 0)
                        {
                            trimmedLogs ??= new List<(int, int)>();
                            trimmedLogs.Add((i + 1, (int)Math.Round(trimmed * 1000.0 / bps)));
                        }
                    }
                }
            }
        }

        if (trimmedLogs != null)
        {
            foreach (var (slot, ms) in trimmedLogs)
            {
                AppLogger.Log($"[Slot {slot}] Re-anchored queue on {reasonTag} (-{ms} ms drift removed).");
            }
        }
    }

    public MMDevice? ResumeSlotWithCalibratedSync(
        int slotIndex, MMDevice? configuredDev,
        int delayMs, float volumeFactor, bool isHardwareBound)
    {
        if (_isClosing || _stopRequested || _capture == null || !_isStreaming || configuredDev == null) return null;

        int idx = slotIndex - 1;
        string preferredId = !string.IsNullOrEmpty(_configuredDeviceIds[idx])
            ? _configuredDeviceIds[idx]!
            : configuredDev.ID;

        MMDevice? liveDev = null;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var candidate = enumerator.GetDevice(preferredId);
            if (candidate != null && candidate.State == DeviceState.Active)
            {
                liveDev = candidate;
            }
            else
            {
                candidate?.Dispose();
            }
        }
        catch { }

        if (liveDev == null)
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                using var activeEndpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
                for (int i = 0; i < activeEndpoints.Count; i++)
                {
                    var ep = activeEndpoints[i];
                    bool matched = false;
                    try
                    {
                        matched = liveDev == null &&
                            (string.Equals(ep.ID, preferredId, StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(ep.ID, configuredDev.ID, StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(ep.FriendlyName, configuredDev.FriendlyName, StringComparison.OrdinalIgnoreCase));
                    }
                    catch { }

                    if (matched)
                    {
                        liveDev = ep;
                    }
                    else
                    {
                        try { ep.Dispose(); } catch { }
                    }
                }
            }
            catch { }
        }

        if (liveDev == null)
        {
            AppLogger.Log($"[User Action] Slot {slotIndex} cannot resume: '{SafeFriendlyName(configuredDev)}' is currently offline/disconnected.");
            return null;
        }

        if (!StartSlotPlayback(slotIndex, liveDev, delayMs, volumeFactor, isHardwareBound))
        {
            try { liveDev.Dispose(); } catch { }
            return null;
        }

        _recoveryAttempts[idx] = 0;
        Volatile.Write(ref _inProbationUntil[idx], 0);
        Volatile.Write(ref _autoResumeFailures[idx], 0);
        AppLogger.Log($"[User Action] Slot {slotIndex} RESUMED with zero-drift calibrated sync on '{SafeFriendlyName(liveDev)}'.");
        return liveDev;
    }

    private static string SafeFriendlyName(MMDevice? dev)
    {
        if (dev == null) return "Unknown Device";
        try { return dev.FriendlyName; } catch { return "Disconnected Device"; }
    }

    /// <summary>
    /// Smoothly updates per-slot delay via SampleDelayLine without flushing BufferedWaveProvider.
    /// </summary>
    public void ApplyDelays(int delay1Ms, int delay2Ms, int delay3Ms)
    {
        _delayMs[0] = Math.Max(0, delay1Ms);
        _delayMs[1] = Math.Max(0, delay2Ms);
        _delayMs[2] = Math.Max(0, delay3Ms);

        lock (_bufferLock)
        {
            if (!_isSlot1UserPaused && _delayLines[0] != null) _delayLines[0]!.DelayMs = _delayMs[0];
            if (!_isSlot2UserPaused && _delayLines[1] != null) _delayLines[1]!.DelayMs = _delayMs[1];
            if (!_isSlot3UserPaused && _delayLines[2] != null) _delayLines[2]!.DelayMs = _delayMs[2];
        }

        UpdateMaxBacklogLimits();
    }

    public void UpdateMaxBacklogLimits()
    {
        var capFormat = _capture?.WaveFormat;
        if (capFormat == null) return;
        for (int i = 0; i < SlotCount; i++)
        {
            UpdateSlotBacklogLimits(i, capFormat);
        }
    }

    private void UpdateSlotBacklogLimits(int idx, WaveFormat capFormat)
    {
        int bps = capFormat.AverageBytesPerSecond;
        int blockAlign = Math.Max(1, capFormat.BlockAlign);
        int targetMs = GetTargetQueueMs(_isWireless[idx]);
        int hardMarginMs = _isWireless[idx] ? WirelessHardBacklogMarginMs : WiredHardBacklogMarginMs;

        int Align(int bytes) => bytes - (bytes % blockAlign);

        _targetBacklogBytes[idx] = Align((int)((long)targetMs * bps / 1000));
        _softMaxBacklogBytes[idx] = Align((int)((long)(targetMs + SoftDriftToleranceMs) * bps / 1000));
        _maxBacklogBytes[idx] = Align((int)((long)(targetMs + hardMarginMs) * bps / 1000));
    }

    public void ApplySystemAndAppVolumes(float vol1, bool bound1, float vol2, bool bound2, float vol3, bool bound3)
    {
        _slotVolFactors[0] = vol1; _slotHardwareBound[0] = bound1;
        _slotVolFactors[1] = vol2; _slotHardwareBound[1] = bound2;
        _slotVolFactors[2] = vol3; _slotHardwareBound[2] = bound3;

        lock (_bufferLock)
        {
            if (_sampleChannels[0] != null) _sampleChannels[0]!.Volume = _cachedSysVol * (bound1 ? 1.0f : vol1);
            if (_sampleChannels[1] != null) _sampleChannels[1]!.Volume = _cachedSysVol * (bound2 ? 1.0f : vol2);
            if (_sampleChannels[2] != null) _sampleChannels[2]!.Volume = _cachedSysVol * (bound3 ? 1.0f : vol3);
        }
    }

    public void SetDefaultSpeakerMute(bool shouldMute)
    {
        lock (_defaultDeviceLock)
        {
            if (_isStreaming && !_isClosing && _defaultRenderDevice != null)
            {
                try
                {
                    _defaultRenderDevice.AudioEndpointVolume.Mute = shouldMute;
                }
                catch { }
            }
        }
    }

    /// <summary>
    /// Runs endpoint enumeration and WASAPI recovery on an MTA thread pool thread so COM calls never stall the UI thread.
    /// </summary>
    public async Task HandleDeviceChangeWhileStreamingAsync(
        IReadOnlyList<SlotRecoveryTarget> targets,
        bool resetRecoveryAttempts = false)
    {
        if (_isClosing || !_isStreaming || _isInitializingStream || _stopRequested || _capture == null) return;
        if (Interlocked.Exchange(ref _isHandlingDeviceChange, 1) == 1) return;

        if (resetRecoveryAttempts)
        {
            Array.Clear(_recoveryAttempts, 0, _recoveryAttempts.Length);
        }

        try
        {
            await Task.Run(() =>
            {
                if (_isClosing || !_isStreaming || _isInitializingStream || _stopRequested || _capture == null) return;

                var activeMap = new Dictionary<string, MMDevice>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    using var enumerator = new MMDeviceEnumerator();
                    using var activeEndpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);

                    for (int i = 0; i < activeEndpoints.Count; i++)
                    {
                        var d = activeEndpoints[i];
                        try
                        {
                            if (!activeMap.TryAdd(d.ID, d))
                            {
                                try { d.Dispose(); } catch { }
                            }
                        }
                        catch
                        {
                            try { d.Dispose(); } catch { }
                        }
                    }

                    foreach (var t in targets)
                    {
                        if (_isClosing || !_isStreaming || _stopRequested) break;
                        CheckAndRestoreSlot(t, activeMap, resetRecoveryAttempts);
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.LogError("HandleDeviceChangeWhileStreamingAsync", ex);
                    Debug.WriteLine($"[DeviceChange Handler Error] {ex.Message}");
                }
                finally
                {
                    foreach (var d in activeMap.Values)
                    {
                        try { d.Dispose(); } catch { }
                    }
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref _isHandlingDeviceChange, 0);
        }
    }

    private void CheckAndRestoreSlot(
        SlotRecoveryTarget target,
        Dictionary<string, MMDevice> activeMap,
        bool allowAutoPausedWake = false)
    {
        int slotIndex = target.SlotIndex;
        if (slotIndex < 1 || slotIndex > SlotCount || string.IsNullOrEmpty(target.DeviceId)) return;
        int idx = slotIndex - 1;

        if (string.IsNullOrEmpty(_configuredDeviceIds[idx]))
        {
            _configuredDeviceIds[idx] = target.DeviceId;
        }
        string lookupId = _configuredDeviceIds[idx] ?? target.DeviceId;
        if (!string.IsNullOrEmpty(target.DeviceName)) _configuredDeviceNames[idx] = target.DeviceName;
        _delayMs[idx] = Math.Max(0, target.DelayMs);
        _slotVolFactors[idx] = target.VolumeFactor;
        _slotHardwareBound[idx] = target.IsHardwareBound;

        if (IsSlotAutoPaused(slotIndex) && !IsSlotUserPaused(slotIndex))
        {
            if (allowAutoPausedWake && AutoIsolateStalledWireless)
            {
                long sinceAutoPauseMs = ElapsedMs(Volatile.Read(ref _lastAutoPauseTs[idx]), Stopwatch.GetTimestamp());
                if (sinceAutoPauseMs >= 4000)
                {
                    MMDevice? wakeDev = FindMatchingActiveEndpoint(activeMap, lookupId, target.DeviceName);
                    if (wakeDev != null)
                    {
                        long targetTs = Stopwatch.GetTimestamp() + (long)(1200 * (Stopwatch.Frequency / 1000.0));
                        if (Volatile.Read(ref _nextAutoResumeTs[idx]) > targetTs)
                        {
                            Volatile.Write(ref _nextAutoResumeTs[idx], targetTs);
                            EnsureAutoResumeLoopRunning(Volatile.Read(ref _streamGeneration));
                            ReleaseAutoResumeSignal();
                        }
                    }
                }
            }
            return;
        }

        if (!IsSlotPaused(slotIndex) && IsSlotStalledOrNull(slotIndex))
        {
            MMDevice? aliveDev = FindMatchingActiveEndpoint(activeMap, lookupId, target.DeviceName);
            if (aliveDev != null)
            {
                Debug.WriteLine($"[Auto-Reconnect] Slot {slotIndex} ({SafeFriendlyName(aliveDev)}) restored!");
                if (StartSlotPlaybackById(slotIndex, aliveDev.ID, target.DelayMs, target.VolumeFactor, target.IsHardwareBound))
                {
                    SlotRestored?.Invoke(slotIndex, aliveDev.ID, SafeFriendlyName(aliveDev), false);
                }
            }
            else if (_isWireless[idx] && AutoIsolateStalledWireless)
            {
                TriggerAsyncAutoPause(slotIndex, "Bluetooth device offline", bumpFailureBackoff: false);
            }
        }
        else if (!IsSlotPaused(slotIndex))
        {
            string? activeId = GetActiveDeviceId(slotIndex);
            if (activeId != null && !activeMap.ContainsKey(activeId))
            {
                if (_isWireless[idx] && AutoIsolateStalledWireless)
                {
                    TriggerAsyncAutoPause(slotIndex, "Bluetooth device disconnected", bumpFailureBackoff: false);
                }
                else
                {
                    KillStreamSlot(slotIndex);
                }
            }
        }
    }

    private static MMDevice? FindMatchingActiveEndpoint(
        Dictionary<string, MMDevice> activeMap,
        string? targetId,
        string? targetName)
    {
        if (!string.IsNullOrEmpty(targetId) && activeMap.TryGetValue(targetId, out var byId))
        {
            return byId;
        }
        if (string.IsNullOrEmpty(targetName)) return null;
        return activeMap.Values.FirstOrDefault(d =>
            string.Equals(SafeFriendlyName(d), targetName, StringComparison.OrdinalIgnoreCase));
    }

    private void ScheduleSlotRecovery(int slotIndex)
    {
        if (_isClosing || !_isStreaming || _isInitializingStream || _stopRequested || slotIndex < 1 || slotIndex > SlotCount) return;
        int idx = slotIndex - 1;
        int attempt = Interlocked.Increment(ref _recoveryAttempts[idx]);
        if (attempt > MaxRecoveryAttempts)
        {
            if (_isWireless[idx] && AutoIsolateStalledWireless)
            {
                TriggerAsyncAutoPause(slotIndex, "Bluetooth recovery limit reached", bumpFailureBackoff: true);
            }
            else
            {
                AppLogger.Log($"[Slot {slotIndex}] Auto-recovery paused after {MaxRecoveryAttempts} consecutive stops (waiting for WM_DEVICECHANGE or manual resume).");
            }
            return;
        }

        int delayMs = (_isWireless[idx] && AutoIsolateStalledWireless) ? 1200 : 750 * (1 << (attempt - 1));
        long gen = Volatile.Read(ref _streamGeneration);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs).ConfigureAwait(false);
                if (gen != Volatile.Read(ref _streamGeneration) || _isClosing || !_isStreaming || _isInitializingStream || _stopRequested) return;
                if (IsSlotPaused(slotIndex) || !IsSlotStalledOrNull(slotIndex)) return;

                if (_isWireless[idx] && AutoIsolateStalledWireless)
                {
                    using var dev = OpenFreshActiveDevice(_configuredDeviceIds[idx]);
                    if (dev == null)
                    {
                        TriggerAsyncAutoPause(slotIndex, "Bluetooth headset out of range", bumpFailureBackoff: false);
                        return;
                    }
                }

                SlotRecoveryNeeded?.Invoke(slotIndex);
            }
            catch (Exception ex)
            {
                AppLogger.LogError($"Slot {slotIndex} Recovery", ex);
            }
        });
    }

    private void TriggerAsyncAutoPause(int slotIndex, string reason, bool bumpFailureBackoff)
    {
        if (_isClosing || !_isStreaming || _stopRequested || slotIndex < 1 || slotIndex > SlotCount) return;
        int idx = slotIndex - 1;
        if (IsSlotUserPaused(slotIndex)) return;
        if (Interlocked.CompareExchange(ref _autoPauseWorkQueued[idx], 1, 0) != 0) return;

        Volatile.Write(ref _slotAutoPaused[idx], 1);
        Volatile.Write(ref _inProbationUntil[idx], 0);
        Volatile.Write(ref _lastAutoPauseTs[idx], Stopwatch.GetTimestamp());
        if (idx == 0) _slot1Stalled = true;
        else if (idx == 1) _slot2Stalled = true;
        else _slot3Stalled = true;

        long gen = Volatile.Read(ref _streamGeneration);
        _ = Task.Run(() =>
        {
            try
            {
                if (gen != Volatile.Read(ref _streamGeneration) || _isClosing || !_isStreaming || _stopRequested || IsSlotUserPaused(slotIndex))
                {
                    return;
                }

                int failures = bumpFailureBackoff
                    ? Interlocked.Increment(ref _autoResumeFailures[idx]) - 1
                    : Math.Max(0, Volatile.Read(ref _autoResumeFailures[idx]));
                int backoffMs = AutoResumeBackoffMs[Math.Clamp(failures, 0, AutoResumeBackoffMs.Length - 1)];
                Volatile.Write(ref _nextAutoResumeTs[idx], Stopwatch.GetTimestamp() + (long)(backoffMs * (Stopwatch.Frequency / 1000.0)));

                string devName = _configuredDeviceNames[idx] ?? $"Slot {slotIndex}";
                KillStreamSlot(slotIndex);
                ReanchorHealthySiblings(slotIndex, "auto-pause");

                AppLogger.Log($"[Slot {slotIndex}] AUTO-PAUSED '{devName}' ({reason}). Next auto-resume check in {backoffMs / 1000}s.");
                SlotAutoPaused?.Invoke(slotIndex, devName, reason);

                EnsureAutoResumeLoopRunning(gen);
                ReleaseAutoResumeSignal();
            }
            catch (Exception ex)
            {
                AppLogger.LogError($"TriggerAsyncAutoPause Slot {slotIndex}", ex);
            }
            finally
            {
                Volatile.Write(ref _autoPauseWorkQueued[idx], 0);
            }
        });
    }

    private void InitializeEndpointNotificationClient()
    {
        try
        {
            var oldClient = _notifClient;
            var oldEnum = _notifEnumerator;
            var oldStateHandler = _deviceStateChangedHandler;
            var oldAddedHandler = _deviceAddedHandler;
            _notifClient = null;
            _notifEnumerator = null;
            _deviceStateChangedHandler = null;
            _deviceAddedHandler = null;
            if (oldClient != null)
            {
                if (oldStateHandler != null) { try { oldClient.DeviceStateChanged -= oldStateHandler; } catch { } }
                if (oldAddedHandler != null) { try { oldClient.DeviceAdded -= oldAddedHandler; } catch { } }
                try { oldClient.Dispose(); } catch { }
            }
            try { oldEnum?.Dispose(); } catch { }

            var enumerator = new MMDeviceEnumerator();
            var client = enumerator.CreateNotificationClient(useSynchronizationContext: false);
            _deviceStateChangedHandler = (_, e) => OnEndpointNotification(e.DeviceId, e.NewState, isStateChange: true);
            _deviceAddedHandler = (_, e) => OnEndpointNotification(e.DeviceId, DeviceState.Active, isStateChange: false);
            client.DeviceStateChanged += _deviceStateChangedHandler;
            client.DeviceAdded += _deviceAddedHandler;

            _notifEnumerator = enumerator;
            _notifClient = client;
        }
        catch (Exception ex)
        {
            AppLogger.LogError("InitializeEndpointNotificationClient", ex);
        }
    }

    private void OnEndpointNotification(string? deviceId, DeviceState newState, bool isStateChange)
    {
        if (_isClosing || !_isStreaming || _stopRequested || string.IsNullOrEmpty(deviceId)) return;

        try
        {
            if (isStateChange && newState != DeviceState.Active && AutoIsolateStalledWireless)
            {
                for (int i = 0; i < SlotCount; i++)
                {
                    if (!IsSlotPaused(i + 1) && _isWireless[i] &&
                        (string.Equals(_activeIds[i], deviceId, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(_configuredDeviceIds[i], deviceId, StringComparison.OrdinalIgnoreCase)))
                    {
                        TriggerAsyncAutoPause(i + 1, $"Bluetooth endpoint state -> {newState}", bumpFailureBackoff: false);
                        return;
                    }
                }
                return;
            }

            if (newState == DeviceState.Active && AutoIsolateStalledWireless)
            {
                string? activeName = null;
                for (int i = 0; i < SlotCount; i++)
                {
                    if (Volatile.Read(ref _slotAutoPaused[i]) == 0 || IsSlotUserPaused(i + 1)) continue;

                    bool match = string.Equals(_configuredDeviceIds[i], deviceId, StringComparison.OrdinalIgnoreCase);
                    if (!match && !string.IsNullOrEmpty(_configuredDeviceNames[i]))
                    {
                        activeName ??= TryGetDeviceFriendlyName(deviceId);
                        match = string.Equals(_configuredDeviceNames[i], activeName, StringComparison.OrdinalIgnoreCase);
                    }

                    if (match)
                    {
                        Volatile.Write(ref _autoResumeFailures[i], 0);
                        Volatile.Write(ref _nextAutoResumeTs[i], Stopwatch.GetTimestamp() + (long)(1200 * (Stopwatch.Frequency / 1000.0)));
                        AppLogger.Log($"[Slot {i + 1}] Detected Bluetooth endpoint '{_configuredDeviceNames[i] ?? deviceId}' back Active; scheduling auto-resume.");
                        EnsureAutoResumeLoopRunning(Volatile.Read(ref _streamGeneration));
                        ReleaseAutoResumeSignal();
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.LogError("OnEndpointNotification", ex);
        }
    }

    private static string? TryGetDeviceFriendlyName(string deviceId)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var dev = enumerator.GetDevice(deviceId);
            return dev?.FriendlyName;
        }
        catch
        {
            return null;
        }
    }

    private void ReleaseAutoResumeSignal()
    {
        try { _autoResumeSignal.Release(); } catch { }
    }

    private void CancelAutoResumeLoop(bool waitBriefly = false)
    {
        CancellationTokenSource? oldCts;
        Task? oldTask;
        lock (_autoResumeLock)
        {
            oldCts = _autoResumeCts;
            oldTask = _autoResumeTask;
            _autoResumeCts = null;
            _autoResumeTask = null;
        }
        if (oldCts != null)
        {
            try { oldCts.Cancel(); } catch { }
        }
        if (waitBriefly && oldTask != null)
        {
            try { oldTask.Wait(350); } catch { }
        }
        if (oldCts != null)
        {
            try { oldCts.Dispose(); } catch { }
        }
    }

    private void EnsureAutoResumeLoopRunning(long generation)
    {
        lock (_autoResumeLock)
        {
            if (_isClosing || !_isStreaming || _stopRequested || generation != Volatile.Read(ref _streamGeneration)) return;
            if (_autoResumeTask != null && !_autoResumeTask.IsCompleted) return;

            try { _autoResumeCts?.Cancel(); } catch { }
            try { _autoResumeCts?.Dispose(); } catch { }
            _autoResumeCts = new CancellationTokenSource();
            var ct = _autoResumeCts.Token;
            _autoResumeTask = Task.Run(() => RunAutoResumeLoopAsync(generation, ct));
        }
    }

    private async Task RunAutoResumeLoopAsync(long generation, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && !_isClosing && _isStreaming && !_stopRequested &&
                   generation == Volatile.Read(ref _streamGeneration))
            {
                long nowTs = Stopwatch.GetTimestamp();
                long earliestWaitMs = long.MaxValue;
                bool anyAutoPaused = false;

                for (int i = 0; i < SlotCount; i++)
                {
                    if (Volatile.Read(ref _slotAutoPaused[i]) == 0 || IsSlotUserPaused(i + 1)) continue;
                    anyAutoPaused = true;

                    long dueTs = Volatile.Read(ref _nextAutoResumeTs[i]);
                    if (nowTs >= dueTs)
                    {
                        TryAutoResumeSlot(i + 1, generation);
                        nowTs = Stopwatch.GetTimestamp();
                        dueTs = Volatile.Read(ref _nextAutoResumeTs[i]);
                    }

                    if (Volatile.Read(ref _slotAutoPaused[i]) != 0)
                    {
                        long waitMs = Math.Max(250, ElapsedMs(nowTs, dueTs));
                        if (waitMs < earliestWaitMs) earliestWaitMs = waitMs;
                    }
                }

                if (!anyAutoPaused)
                {
                    break;
                }

                int sleepMs = (int)Math.Clamp(earliestWaitMs, 250, 5000);
                try
                {
                    await _autoResumeSignal.WaitAsync(sleepMs, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.LogError("RunAutoResumeLoopAsync", ex);
        }
    }

    private void TryAutoResumeSlot(int slotIndex, long generation)
    {
        if (generation != Volatile.Read(ref _streamGeneration) || _isClosing || !_isStreaming || _stopRequested || _capture == null) return;
        int idx = slotIndex - 1;
        if (Volatile.Read(ref _slotAutoPaused[idx]) == 0 || IsSlotUserPaused(slotIndex)) return;

        // Defer briefly if a healthy sibling just experienced a BT hard trim
        long nowTs = Stopwatch.GetTimestamp();
        for (int j = 0; j < SlotCount; j++)
        {
            if (j == idx || _outputs[j] == null || IsSlotPaused(j + 1)) continue;
            if (_lastHardTrimTs[j] > 0 && ElapsedMs(_lastHardTrimTs[j], nowTs) < 2000)
            {
                Volatile.Write(ref _nextAutoResumeTs[idx], nowTs + (long)(3000 * (Stopwatch.Frequency / 1000.0)));
                return;
            }
        }

        string? targetId = _configuredDeviceIds[idx];
        string? targetName = _configuredDeviceNames[idx];
        if (string.IsNullOrEmpty(targetId) && string.IsNullOrEmpty(targetName)) return;

        MMDevice? liveDev = OpenFreshActiveDevice(targetId);
        if (liveDev == null && !string.IsNullOrEmpty(targetName))
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                using var endpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
                for (int i = 0; i < endpoints.Count; i++)
                {
                    var ep = endpoints[i];
                    if (liveDev == null && string.Equals(SafeFriendlyName(ep), targetName, StringComparison.OrdinalIgnoreCase))
                    {
                        liveDev = ep;
                    }
                    else
                    {
                        try { ep.Dispose(); } catch { }
                    }
                }
            }
            catch { }
        }

        if (liveDev == null)
        {
            int failures = Math.Max(0, Volatile.Read(ref _autoResumeFailures[idx]));
            int offlineWaitMs = Math.Min(15000, AutoResumeBackoffMs[Math.Clamp(failures, 0, AutoResumeBackoffMs.Length - 1)]);
            Volatile.Write(ref _nextAutoResumeTs[idx], Stopwatch.GetTimestamp() + (long)(offlineWaitMs * (Stopwatch.Frequency / 1000.0)));
            return;
        }

        string liveId;
        string liveName = SafeFriendlyName(liveDev);
        try
        {
            liveId = liveDev.ID;
        }
        finally
        {
            try { liveDev.Dispose(); } catch { }
        }

        Volatile.Write(ref _inProbationUntil[idx], Stopwatch.GetTimestamp() + (long)(ProbationDurationMs * (Stopwatch.Frequency / 1000.0)));
        if (StartSlotPlaybackById(slotIndex, liveId, _delayMs[idx], _slotVolFactors[idx], _slotHardwareBound[idx], startPlayback: true))
        {
            AppLogger.Log($"[Slot {slotIndex}] AUTO-RESUMED on '{liveName}' (Zero-Drift sync, 5s signal probation active).");
            SlotRestored?.Invoke(slotIndex, liveId, liveName, true);
        }
        else
        {
            Volatile.Write(ref _inProbationUntil[idx], 0);
            int failures = Interlocked.Increment(ref _autoResumeFailures[idx]) - 1;
            int backoffMs = AutoResumeBackoffMs[Math.Clamp(failures, 0, AutoResumeBackoffMs.Length - 1)];
            Volatile.Write(ref _nextAutoResumeTs[idx], Stopwatch.GetTimestamp() + (long)(backoffMs * (Stopwatch.Frequency / 1000.0)));
        }
    }

    private void OnSystemVolumeNotification(AudioVolumeNotificationData data)
    {
        _cachedSysVol = data.MasterVolume;
        SystemVolumeChanged?.Invoke();
        SystemMuteObserved?.Invoke(data.Muted);
    }

    private static async Task ExecuteBluetoothHardwareHandshakeAsync(string[] wirelessDeviceIds)
    {
        if (wirelessDeviceIds.Length == 0) return;

        var players = new List<(WasapiPlayer player, MMDevice device)>();
        try
        {
            foreach (var deviceId in wirelessDeviceIds)
            {
                var dev = OpenFreshActiveDevice(deviceId);
                if (dev == null) continue;

                WasapiPlayer? player = null;
                try
                {
                    var mixFormat = GetDeviceMixFormat(dev);
                    var dummyProv = new BufferedWaveProvider(mixFormat) { DiscardOnBufferOverflow = true };
                    long bytesNeeded = mixFormat.AverageBytesPerSecond;
                    bytesNeeded -= bytesNeeded % mixFormat.BlockAlign;
                    WriteSilencePadding(dummyProv, bytesNeeded);

                    player = new WasapiPlayerBuilder().WithDevice(dev).Build();
                    player.Init(dummyProv);
                    player.Play();
                    players.Add((player, dev));
                }
                catch
                {
                    DisposePlayerCleanly(player);
                    try { dev.Dispose(); } catch { }
                }
            }

            if (players.Count > 0)
            {
                await Task.Delay(350).ConfigureAwait(false);
            }
        }
        finally
        {
            foreach (var (p, dev) in players)
            {
                DisposePlayerCleanly(p);
                try { dev.Dispose(); } catch { }
            }
        }
    }

    private static void WriteSilencePadding(BufferedWaveProvider buf, long totalBytes)
    {
        long remaining = totalBytes;
        while (remaining > 0)
        {
            int chunk = (int)Math.Min(remaining, SilenceChunk.Length);
            buf.AddSamples(SilenceChunk, 0, chunk);
            remaining -= chunk;
        }
    }

    private WasapiPlayer CreateWasapiPlayer(MMDevice dev, ISampleProvider source, int latencyMs, bool isWireless, bool startPlayback)
    {
        var builder = new WasapiPlayerBuilder()
            .WithDevice(dev)
            .WithLatency(latencyMs);

        if (!DisableMmcssPriority)
        {
            builder = builder.WithMmcssThreadPriority(isWireless ? "Audio" : "Pro Audio");
        }

        var player = builder.Build();
        player.Init(source);
        if (startPlayback)
        {
            player.Play();
        }
        return player;
    }

    private CancellationToken ReplaceCalCts()
    {
        var cts = new CancellationTokenSource();
        CancellationTokenSource? old;
        lock (_calCtsLock)
        {
            old = _calAudioCts;
            _calAudioCts = cts;
        }
        if (old != null)
        {
            try { old.Cancel(); } catch { }
            try { old.Dispose(); } catch { }
        }
        return cts.Token;
    }

    private void CancelCalCts()
    {
        CancellationTokenSource? old;
        lock (_calCtsLock)
        {
            old = _calAudioCts;
            _calAudioCts = null;
        }
        if (old != null)
        {
            try { old.Cancel(); } catch { }
            try { old.Dispose(); } catch { }
        }
    }

    public async Task StartCalibrationAudioAsync(int slot, MMDevice? dev1, MMDevice? dev2, MMDevice? dev3, MMDevice? singleDev)
    {
        var token = ReplaceCalCts();

        string? id1 = dev1?.ID;
        string? id2 = dev2?.ID;
        string? id3 = dev3?.ID;
        string? singleId = singleDev?.ID;

        await _calAudioLock.WaitAsync();
        try
        {
            await Task.Run(() =>
            {
                StopCalibrationAudioInternal();
                if (token.IsCancellationRequested) return;

                if (slot == 0)
                {
                    var activeIds = new (string? id, int slot)[] { (id1, 1), (id2, 2), (id3, 3) };
                    foreach (var (id, slotIndex) in activeIds)
                    {
                        if (token.IsCancellationRequested) break;
                        var dev = OpenFreshActiveDevice(id);
                        if (dev == null) continue;
                        WasapiPlayer? player = null;
                        try
                        {
                            bool isWireless = IsWirelessDevice(dev);
                            int latency = isWireless ? 100 : 50;
                            var mixFormat = GetDeviceMixFormat(dev);
                            var provider = new CalibrationClickProvider(mixFormat.SampleRate, mixFormat.Channels);
                            player = CreateWasapiPlayer(dev, provider, latency, isWireless, startPlayback: true);

                            lock (_globalCalOutputs)
                            {
                                _globalCalOutputs.Add((player, dev, provider, slotIndex, isWireless));
                            }
                        }
                        catch (Exception ex)
                        {
                            DisposePlayerCleanly(player);
                            try { dev.Dispose(); } catch { }
                            AppLogger.LogError($"GlobalCalAudio Slot {slotIndex}", ex);
                        }
                    }
                    return;
                }

                if (string.IsNullOrEmpty(singleId) || token.IsCancellationRequested) return;
                var singleOwned = OpenFreshActiveDevice(singleId);
                if (singleOwned == null) return;
                WasapiPlayer? singlePlayer = null;
                try
                {
                    bool isWireless = IsWirelessDevice(singleOwned);
                    int latency = isWireless ? 100 : 50;
                    var mixFormat = GetDeviceMixFormat(singleOwned);
                    var provider = new CalibrationClickProvider(mixFormat.SampleRate, mixFormat.Channels);
                    singlePlayer = CreateWasapiPlayer(singleOwned, provider, latency, isWireless, startPlayback: true);

                    _calClickProvider = provider;
                    _calPlayer = singlePlayer;
                    _calPlayerDevice = singleOwned;
                }
                catch (Exception ex)
                {
                    DisposePlayerCleanly(singlePlayer);
                    try { singleOwned.Dispose(); } catch { }
                    AppLogger.LogError($"CalAudio Slot {slot}", ex);
                }
            });
        }
        catch (Exception ex)
        {
            AppLogger.LogError("StartCalibrationAudioAsync", ex);
        }
        finally
        {
            _calAudioLock.Release();
        }
    }

    public void StopCalibrationAudio()
    {
        _ = StopCalibrationAudioAsync();
    }

    private async Task StopCalibrationAudioAsync()
    {
        CancelCalCts();

        await Task.Run(async () =>
        {
            await _calAudioLock.WaitAsync().ConfigureAwait(false);
            try
            {
                StopCalibrationAudioInternal();
            }
            catch (Exception ex)
            {
                AppLogger.LogError("StopCalibrationAudioInternal", ex);
            }
            finally
            {
                _calAudioLock.Release();
            }
        }).ConfigureAwait(false);
    }

    private void StopCalibrationAudioInternal()
    {
        lock (_globalCalOutputs)
        {
            foreach (var (player, device, _, _, _) in _globalCalOutputs)
            {
                DisposePlayerCleanly(player);
                try { device.Dispose(); } catch { }
            }
            _globalCalOutputs.Clear();
        }

        DisposePlayerCleanly(_calPlayer);
        try { _calPlayerDevice?.Dispose(); } catch { }
        _calPlayer = null;
        _calPlayerDevice = null;
        _calClickProvider = null;
    }

    public void TriggerCalibrationImpact(int activeSlot, MMDevice? activeCalDev, int delay1Ms, int delay2Ms, int delay3Ms)
    {
        if (activeSlot == 0)
        {
            lock (_globalCalOutputs)
            {
                foreach (var (_, _, provider, slot, isWireless) in _globalCalOutputs)
                {
                    int delay = slot switch
                    {
                        1 => delay1Ms,
                        2 => delay2Ms,
                        3 => delay3Ms,
                        _ => 0
                    };
                    provider.Trigger(GetBasePaddingMs(isWireless) + delay);
                }
            }
        }
        else
        {
            bool isWireless = activeCalDev != null && IsWirelessDevice(activeCalDev);
            _calClickProvider?.Trigger(GetBasePaddingMs(isWireless));
        }
    }

    public void Dispose()
    {
        MarkClosing();
        StopStreaming();
        var pendingInit = Volatile.Read(ref _initTask);
        if (pendingInit != null && !pendingInit.IsCompleted)
        {
            try { pendingInit.Wait(1200); } catch { }
            StopStreaming();
        }
        try { StopCalibrationAudioAsync().Wait(1000); } catch { }
        try { WaitForPendingCleanupAsync(1500).GetAwaiter().GetResult(); } catch { }
        CancelCalCts();
        CancelAutoResumeLoop(waitBriefly: true);
        try { _autoResumeSignal.Dispose(); } catch { }
    }
}
