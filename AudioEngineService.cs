using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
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

    private const int SlotCount = 3;
    private static readonly byte[] SilenceChunk = new byte[16384];

    private readonly object _bufferLock = new();
    private readonly EndpointVolumeJournal _journal;

    private WasapiRecorder? _capture;
    private MMDevice? _defaultRenderDevice;
    private float _cachedSysVol = 1.0f;
    private bool _originalSpeakerMuteState;

    private readonly BufferedWaveProvider?[] _buffers = new BufferedWaveProvider?[SlotCount];
    private readonly SampleChannel?[] _sampleChannels = new SampleChannel?[SlotCount];
    private readonly SampleDelayLine?[] _delayLines = new SampleDelayLine?[SlotCount];
    private readonly WasapiPlayer?[] _outputs = new WasapiPlayer?[SlotCount];
    private readonly string?[] _activeIds = new string?[SlotCount];
    private readonly bool[] _isWireless = new bool[SlotCount];
    private readonly int[] _delayMs = new int[SlotCount];
    private readonly int[] _maxBacklogBytes = { int.MaxValue, int.MaxValue, int.MaxValue };

    // Unified Calibration Studio WASAPI playback state
    private WasapiPlayer? _calPlayer;
    private CalibrationClickProvider? _calClickProvider;
    private readonly List<(WasapiPlayer player, CalibrationClickProvider provider, int slotIndex, bool isWireless)> _globalCalOutputs = new();
    private readonly SemaphoreSlim _calAudioLock = new(1, 1);
    private CancellationTokenSource? _calAudioCts;

    private volatile bool _slot1Stalled;
    private volatile bool _slot2Stalled;
    private volatile bool _slot3Stalled;
    private volatile bool _isSlot1UserPaused;
    private volatile bool _isSlot2UserPaused;
    private volatile bool _isSlot3UserPaused;
    private volatile bool _isStreaming;
    private volatile bool _stopRequested;
    private volatile bool _isClosing;

    public bool IsStreaming => _isStreaming;
    public bool HasCapture => _capture != null;
    public float CachedSystemVolume => _cachedSysVol;
    public bool HasGlobalCalOutputs { get { lock (_globalCalOutputs) return _globalCalOutputs.Count > 0; } }
    public bool HasSingleCalPlayer => _calPlayer != null;

    public event Action<bool>? SystemMuteObserved;
    public event Action? SystemVolumeChanged;
    public event Action<int>? SlotRecoveryNeeded;

    public AudioEngineService(EndpointVolumeJournal journal)
    {
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
    }

    public void MarkClosing() => _isClosing = true;

    public static int GetBasePaddingMs(bool isWireless) => isWireless ? 200 : 70;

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

    public bool IsSlotUserPaused(int slotIndex) => slotIndex switch
    {
        1 => _isSlot1UserPaused,
        2 => _isSlot2UserPaused,
        3 => _isSlot3UserPaused,
        _ => false
    };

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

    public async Task StartStreamingAsync(
        MMDevice? dev1, MMDevice? dev2, MMDevice? dev3,
        bool muteDefaultSpeaker,
        Func<int, (int delayMs, float volFactor, bool isHardwareBound)> getSlotConfig,
        Action<string>? onStatus = null)
    {
        // Ensure any active calibration WASAPI players are stopped before opening streaming outputs
        StopCalibrationAudio();

        _stopRequested = false;
        _isStreaming = true;

        // 1. Mute default PC speaker to prevent local room echo (journaled for crash recovery)
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            _defaultRenderDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            if (_defaultRenderDevice != null)
            {
                _originalSpeakerMuteState = _defaultRenderDevice.AudioEndpointVolume.Mute;
                _cachedSysVol = _defaultRenderDevice.AudioEndpointVolume.MasterVolumeLevelScalar;
                _journal.RecordSpeakerMute(_defaultRenderDevice.ID, _originalSpeakerMuteState);
                _defaultRenderDevice.AudioEndpointVolume.Mute = muteDefaultSpeaker;
                _defaultRenderDevice.AudioEndpointVolume.OnVolumeNotification += OnSystemVolumeNotification;
            }
        }
        catch
        {
            _cachedSysVol = 1.0f;
        }

        onStatus?.Invoke("Status: Waking up Bluetooth radios...");
        await ExecuteBluetoothHardwareHandshake(dev1, dev2, dev3);
        if (_isClosing || _stopRequested) { StopStreaming(); return; }

        onStatus?.Invoke("Status: Initializing native streams...");
        _activeIds[0] = dev1?.ID;
        _activeIds[1] = dev2?.ID;
        _activeIds[2] = dev3?.ID;

        // 2. Native Windows 11 Process Loopback (fallback to standard loopback on older Windows)
        uint currentPid = (uint)Process.GetCurrentProcess().Id;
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

        if (_isClosing || _stopRequested) { StopStreaming(); return; }

        _isSlot1UserPaused = _isSlot2UserPaused = _isSlot3UserPaused = false;

        if (dev1 != null) { var c = getSlotConfig(1); StartSlotPlayback(1, dev1, c.delayMs, c.volFactor, c.isHardwareBound); }
        if (dev2 != null) { var c = getSlotConfig(2); StartSlotPlayback(2, dev2, c.delayMs, c.volFactor, c.isHardwareBound); }
        if (dev3 != null) { var c = getSlotConfig(3); StartSlotPlayback(3, dev3, c.delayMs, c.volFactor, c.isHardwareBound); }

        byte[] transferBuffer = new byte[8192];
        UpdateMaxBacklogLimits();

        _capture.DataAvailable += (buffer, flags, devicePosition, qpcPosition) =>
        {
            try
            {
                if (buffer.Length <= 0) return;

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

                lock (_bufferLock)
                {
                    if (!FeedSlot(0, _slot1Stalled, _isSlot1UserPaused, transferBuffer, buffer.Length)) _slot1Stalled = true;
                    if (!FeedSlot(1, _slot2Stalled, _isSlot2UserPaused, transferBuffer, buffer.Length)) _slot2Stalled = true;
                    if (!FeedSlot(2, _slot3Stalled, _isSlot3UserPaused, transferBuffer, buffer.Length)) _slot3Stalled = true;
                }
            }
            catch (Exception ex)
            {
                AppLogger.LogError("AudioCapture DataAvailable", ex);
                Debug.WriteLine($"[AudioCapture Error] {ex.Message}");
            }
        };

        _capture.StartRecording();
    }

    private bool FeedSlot(int idx, bool stalled, bool userPaused, byte[] data, int length)
    {
        var buf = _buffers[idx];
        if (buf != null && !stalled && !userPaused && buf.BufferedBytes <= _maxBacklogBytes[idx])
        {
            try
            {
                buf.AddSamples(data, 0, length);
            }
            catch (Exception ex)
            {
                AppLogger.LogError($"Slot {idx + 1} AddSamples", ex);
                return false;
            }
        }
        return true;
    }

    public void StopStreaming()
    {
        _stopRequested = true;
        if (_defaultRenderDevice != null)
        {
            try { _defaultRenderDevice.AudioEndpointVolume.OnVolumeNotification -= OnSystemVolumeNotification; } catch { }
            try { _defaultRenderDevice.AudioEndpointVolume.Mute = _originalSpeakerMuteState; } catch { }
            try { _defaultRenderDevice.Dispose(); } catch { }
            _defaultRenderDevice = null;
        }
        _journal.ClearSpeakerMute();

        try { _capture?.StopRecording(); } catch { }
        for (int i = 0; i < SlotCount; i++)
        {
            try { _outputs[i]?.Stop(); } catch { }
        }

        try { _capture?.Dispose(); } catch { }
        _capture = null;

        for (int i = 0; i < SlotCount; i++)
        {
            try { _outputs[i]?.Dispose(); } catch { }
            _outputs[i] = null;
        }

        lock (_bufferLock)
        {
            for (int i = 0; i < SlotCount; i++)
            {
                _buffers[i] = null;
                _sampleChannels[i] = null;
                _delayLines[i] = null;
                _activeIds[i] = null;
                _maxBacklogBytes[i] = int.MaxValue;
            }
        }

        _slot1Stalled = _slot2Stalled = _slot3Stalled = false;
        _isSlot1UserPaused = _isSlot2UserPaused = _isSlot3UserPaused = false;
        _isStreaming = false;
    }

    public void StartSlotPlayback(int slotIndex, MMDevice dev, int delayMs, float volumeFactor, bool isHardwareBound)
    {
        if (_capture == null || !_isStreaming || slotIndex < 1 || slotIndex > SlotCount) return;

        int idx = slotIndex - 1;
        try
        {
            KillStreamSlot(slotIndex);

            var newBuf = new BufferedWaveProvider(_capture.WaveFormat)
            {
                DiscardOnBufferOverflow = true
            };

            bool isWireless = IsWirelessDevice(dev);
            _isWireless[idx] = isWireless;
            _delayMs[idx] = Math.Max(0, delayMs);

            // Pre-fill base RF/wired buffer padding; user delay is handled smoothly by SampleDelayLine
            int basePadding = GetBasePaddingMs(isWireless);
            long prefillBytes = (long)basePadding * _capture.WaveFormat.AverageBytesPerSecond / 1000;
            prefillBytes -= (prefillBytes % _capture.WaveFormat.BlockAlign);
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
            int targetRate = GetDeviceMixFormat(dev).SampleRate;
            if (prov.WaveFormat.SampleRate != targetRate)
            {
                prov = new WdlResamplingSampleProvider(prov, targetRate);
            }

            int latency = isWireless ? 150 : 50;
            var player = CreateAndPlayWasapiPlayer(dev, prov, latency, isWireless);

            lock (_bufferLock)
            {
                _buffers[idx] = newBuf;
                _sampleChannels[idx] = sampleChannel;
                _delayLines[idx] = delayLine;
                _outputs[idx] = player;
                _activeIds[idx] = dev.ID;

                if (slotIndex == 1) { _slot1Stalled = false; _isSlot1UserPaused = false; }
                else if (slotIndex == 2) { _slot2Stalled = false; _isSlot2UserPaused = false; }
                else { _slot3Stalled = false; _isSlot3UserPaused = false; }

                player.PlaybackStopped += (s, e) =>
                {
                    if (slotIndex == 1) _slot1Stalled = true;
                    else if (slotIndex == 2) _slot2Stalled = true;
                    else _slot3Stalled = true;

                    if (e.Exception != null)
                    {
                        AppLogger.LogError($"Slot {slotIndex} PlaybackStopped", e.Exception);
                    }
                    ScheduleSlotRecovery(slotIndex);
                };
            }

            UpdateMaxBacklogLimits();
            AppLogger.Log($"[Slot {slotIndex}] Started playback on '{dev.FriendlyName}' (Wireless={isWireless}, TargetRate={targetRate}Hz, Latency={latency}ms, Delay={delayMs}ms)");
        }
        catch (Exception ex)
        {
            AppLogger.LogError($"StartSlotPlayback Slot {slotIndex}", ex);
            Debug.WriteLine($"[StartSlotPlayback Error Slot {slotIndex}] {ex.Message}");
        }
    }

    public void KillStreamSlot(int slotIndex)
    {
        if (slotIndex < 1 || slotIndex > SlotCount) return;
        int idx = slotIndex - 1;
        WasapiPlayer? oldPlayer;

        lock (_bufferLock)
        {
            if (slotIndex == 1) _slot1Stalled = true;
            else if (slotIndex == 2) _slot2Stalled = true;
            else _slot3Stalled = true;

            oldPlayer = _outputs[idx];
            _outputs[idx] = null;
            _buffers[idx] = null;
            _sampleChannels[idx] = null;
            _delayLines[idx] = null;
            _activeIds[idx] = null;
        }

        if (oldPlayer != null)
        {
            try { oldPlayer.Stop(); } catch { }
            try { oldPlayer.Dispose(); } catch { }
        }
    }

    public void PauseSlot(int slotIndex)
    {
        if (slotIndex == 1) _isSlot1UserPaused = true;
        else if (slotIndex == 2) _isSlot2UserPaused = true;
        else if (slotIndex == 3) _isSlot3UserPaused = true;

        KillStreamSlot(slotIndex);
        AppLogger.Log($"[User Action] Slot {slotIndex} PAUSED.");
    }

    public MMDevice? ResumeSlotWithCalibratedSync(
        int slotIndex, MMDevice? configuredDev,
        int delayMs, float volumeFactor, bool isHardwareBound)
    {
        if (_capture == null || !_isStreaming || configuredDev == null) return null;

        MMDevice? liveDev = null;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var candidate = enumerator.GetDevice(configuredDev.ID);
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
                    if (liveDev == null &&
                        (string.Equals(ep.ID, configuredDev.ID, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(ep.FriendlyName, configuredDev.FriendlyName, StringComparison.OrdinalIgnoreCase)))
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
            AppLogger.Log($"[User Action] Slot {slotIndex} cannot resume: '{configuredDev.FriendlyName}' is currently offline/disconnected.");
            return null;
        }

        if (slotIndex == 1) _isSlot1UserPaused = false;
        else if (slotIndex == 2) _isSlot2UserPaused = false;
        else if (slotIndex == 3) _isSlot3UserPaused = false;

        StartSlotPlayback(slotIndex, liveDev, delayMs, volumeFactor, isHardwareBound);
        AppLogger.Log($"[User Action] Slot {slotIndex} RESUMED with zero-drift calibrated sync on '{liveDev.FriendlyName}'.");
        return liveDev;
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
        var cap = _capture;
        if (cap == null) return;
        int bps = cap.WaveFormat.AverageBytesPerSecond;
        const int extraMs = 1500;

        for (int i = 0; i < SlotCount; i++)
        {
            int target = (int)((long)(GetBasePaddingMs(_isWireless[i]) + Math.Max(0, _delayMs[i])) * bps / 1000);
            _maxBacklogBytes[i] = target + (int)((long)extraMs * bps / 1000);
        }
    }

    public void ApplySystemAndAppVolumes(float vol1, bool bound1, float vol2, bool bound2, float vol3, bool bound3)
    {
        lock (_bufferLock)
        {
            if (_sampleChannels[0] != null) _sampleChannels[0]!.Volume = _cachedSysVol * (bound1 ? 1.0f : vol1);
            if (_sampleChannels[1] != null) _sampleChannels[1]!.Volume = _cachedSysVol * (bound2 ? 1.0f : vol2);
            if (_sampleChannels[2] != null) _sampleChannels[2]!.Volume = _cachedSysVol * (bound3 ? 1.0f : vol3);
        }
    }

    public void SetDefaultSpeakerMute(bool shouldMute)
    {
        var dev = _defaultRenderDevice;
        if (_isStreaming && dev != null)
        {
            try
            {
                dev.AudioEndpointVolume.Mute = shouldMute;
            }
            catch { }
        }
    }

    public void HandleDeviceChangeWhileStreaming(
        MMDevice? dev1, MMDevice? dev2, MMDevice? dev3,
        Func<int, (int delayMs, float volFactor, bool isHardwareBound)> getSlotConfig,
        Action<int, MMDevice> onSlotRestored)
    {
        if (!_isStreaming) return;

        var activeMap = new Dictionary<string, MMDevice>(StringComparer.OrdinalIgnoreCase);
        var boundRefs = new HashSet<MMDevice>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var activeEndpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);

            for (int i = 0; i < activeEndpoints.Count; i++)
            {
                var d = activeEndpoints[i];
                activeMap[d.ID] = d;
            }

            CheckAndRestoreSlot(1, dev1, activeMap, boundRefs, getSlotConfig, onSlotRestored);
            CheckAndRestoreSlot(2, dev2, activeMap, boundRefs, getSlotConfig, onSlotRestored);
            CheckAndRestoreSlot(3, dev3, activeMap, boundRefs, getSlotConfig, onSlotRestored);
        }
        catch (Exception ex)
        {
            AppLogger.LogError("HandleDeviceChangeWhileStreaming", ex);
            Debug.WriteLine($"[DeviceChange Handler Error] {ex.Message}");
        }
        finally
        {
            foreach (var d in activeMap.Values)
            {
                if (!boundRefs.Contains(d))
                {
                    try { d.Dispose(); } catch { }
                }
            }
        }
    }

    private void CheckAndRestoreSlot(
        int slotIndex, MMDevice? configuredDev,
        Dictionary<string, MMDevice> activeMap, HashSet<MMDevice> boundRefs,
        Func<int, (int delayMs, float volFactor, bool isHardwareBound)> getSlotConfig,
        Action<int, MMDevice> onSlotRestored)
    {
        if (configuredDev == null) return;

        if (!IsSlotUserPaused(slotIndex) && IsSlotStalledOrNull(slotIndex))
        {
            if (activeMap.TryGetValue(configuredDev.ID, out var aliveDev))
            {
                Debug.WriteLine($"[Auto-Reconnect] Slot {slotIndex} ({configuredDev.FriendlyName}) restored!");
                var cfg = getSlotConfig(slotIndex);
                StartSlotPlayback(slotIndex, aliveDev, cfg.delayMs, cfg.volFactor, cfg.isHardwareBound);
                onSlotRestored(slotIndex, aliveDev);
                boundRefs.Add(aliveDev);
            }
        }
        else
        {
            string? activeId = GetActiveDeviceId(slotIndex);
            if (activeId != null && !activeMap.ContainsKey(activeId))
            {
                KillStreamSlot(slotIndex);
            }
        }
    }

    private void ScheduleSlotRecovery(int slotIndex)
    {
        if (_isClosing || !_isStreaming) return;
        Dispatcher.UIThread.Post(async () =>
        {
            await Task.Delay(750);
            if (_isClosing || !_isStreaming) return;
            if (!IsSlotUserPaused(slotIndex) && IsSlotStalledOrNull(slotIndex))
            {
                SlotRecoveryNeeded?.Invoke(slotIndex);
            }
        });
    }

    private void OnSystemVolumeNotification(AudioVolumeNotificationData data)
    {
        _cachedSysVol = data.MasterVolume;
        SystemVolumeChanged?.Invoke();
        SystemMuteObserved?.Invoke(data.Muted);
    }

    private static async Task ExecuteBluetoothHardwareHandshake(MMDevice? dev1, MMDevice? dev2, MMDevice? dev3)
    {
        var devicesToWake = new[] { dev1, dev2, dev3 }
            .Where(d => d != null && IsWirelessDevice(d))
            .DistinctBy(d => d!.ID)
            .ToList();
        if (devicesToWake.Count == 0) return;

        var players = new List<WasapiPlayer>();
        try
        {
            foreach (var dev in devicesToWake)
            {
                if (dev == null) continue;
                try
                {
                    var mixFormat = GetDeviceMixFormat(dev);
                    var dummyProv = new BufferedWaveProvider(mixFormat) { DiscardOnBufferOverflow = true };
                    long bytesNeeded = mixFormat.AverageBytesPerSecond;
                    bytesNeeded -= bytesNeeded % mixFormat.BlockAlign;
                    WriteSilencePadding(dummyProv, bytesNeeded);

                    var player = new WasapiPlayerBuilder().WithDevice(dev).Build();
                    player.Init(dummyProv);
                    player.Play();
                    players.Add(player);
                }
                catch { }
            }

            if (players.Count > 0)
            {
                await Task.Delay(350);
            }
        }
        finally
        {
            foreach (var p in players)
            {
                try { p.Stop(); } catch { }
                try { p.Dispose(); } catch { }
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

    private static WasapiPlayer CreateAndPlayWasapiPlayer(MMDevice dev, ISampleProvider source, int latencyMs, bool isWireless)
    {
        var player = new WasapiPlayerBuilder()
            .WithDevice(dev)
            .WithLatency(latencyMs)
            .WithMmcssThreadPriority(isWireless ? "Audio" : "Pro Audio")
            .Build();
        player.Init(source);
        player.Play();
        return player;
    }

    public async Task StartCalibrationAudioAsync(int slot, MMDevice? dev1, MMDevice? dev2, MMDevice? dev3, MMDevice? singleDev)
    {
        try
        {
            _calAudioCts?.Cancel();
        }
        catch { }

        var cts = new CancellationTokenSource();
        _calAudioCts = cts;
        var token = cts.Token;

        await _calAudioLock.WaitAsync();
        try
        {
            await Task.Run(() =>
            {
                StopCalibrationAudioInternal();
                if (token.IsCancellationRequested) return;

                if (slot == 0)
                {
                    var activeDevs = new (MMDevice? dev, int slot)[] { (dev1, 1), (dev2, 2), (dev3, 3) };
                    foreach (var (dev, slotIndex) in activeDevs)
                    {
                        if (token.IsCancellationRequested) break;
                        if (dev == null) continue;
                        try
                        {
                            bool isWireless = IsWirelessDevice(dev);
                            int latency = isWireless ? 100 : 50;
                            var mixFormat = GetDeviceMixFormat(dev);
                            var provider = new CalibrationClickProvider(mixFormat.SampleRate, mixFormat.Channels);
                            var player = CreateAndPlayWasapiPlayer(dev, provider, latency, isWireless);

                            lock (_globalCalOutputs)
                            {
                                _globalCalOutputs.Add((player, provider, slotIndex, isWireless));
                            }
                        }
                        catch (Exception ex)
                        {
                            AppLogger.LogError($"GlobalCalAudio Slot {slotIndex}", ex);
                        }
                    }
                    return;
                }

                if (singleDev == null || token.IsCancellationRequested) return;
                try
                {
                    bool isWireless = IsWirelessDevice(singleDev);
                    int latency = isWireless ? 100 : 50;
                    var mixFormat = GetDeviceMixFormat(singleDev);
                    var provider = new CalibrationClickProvider(mixFormat.SampleRate, mixFormat.Channels);
                    var player = CreateAndPlayWasapiPlayer(singleDev, provider, latency, isWireless);

                    _calClickProvider = provider;
                    _calPlayer = player;
                }
                catch (Exception ex)
                {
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
        try
        {
            _calAudioCts?.Cancel();
        }
        catch { }

        _ = Task.Run(async () =>
        {
            await _calAudioLock.WaitAsync();
            try
            {
                StopCalibrationAudioInternal();
            }
            finally
            {
                _calAudioLock.Release();
            }
        });
    }

    private void StopCalibrationAudioInternal()
    {
        lock (_globalCalOutputs)
        {
            foreach (var (player, _, _, _) in _globalCalOutputs)
            {
                try { player.Stop(); } catch { }
                try { player.Dispose(); } catch { }
            }
            _globalCalOutputs.Clear();
        }

        try { _calPlayer?.Stop(); } catch { }
        try { _calPlayer?.Dispose(); } catch { }
        _calPlayer = null;
        _calClickProvider = null;
    }

    public void TriggerCalibrationImpact(int activeSlot, MMDevice? activeCalDev, int delay1Ms, int delay2Ms, int delay3Ms)
    {
        if (activeSlot == 0)
        {
            lock (_globalCalOutputs)
            {
                foreach (var (_, provider, slot, isWireless) in _globalCalOutputs)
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
        StopCalibrationAudio();
        StopStreaming();
    }
}
