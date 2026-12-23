using System;
using System.IO;
using System.Text.Json;
using NAudio.CoreAudioApi;

namespace SoundPair;

/// <summary>
/// Persists the user's original Windows default audio device and speaker mute state to disk
/// while SoundPair is active, so an unexpected crash or Task Manager termination is cleanly
/// recovered on the next launch.
/// </summary>
internal sealed record RecoveredPlayerSync(int Pid, string PlayerType, int OffsetMs, bool ViaHttp);

internal sealed class EndpointVolumeJournal
{
    private sealed class JournalEntry
    {
        public string? OriginalDefaultDeviceId { get; set; }
        public bool DidChangeDefaultDevice { get; set; }
        public string? DefaultSpeakerId { get; set; }
        public bool? OriginalMuteState { get; set; }
        public int SyncedPlayerPid { get; set; }
        public string? SyncedPlayerType { get; set; }
        public int SyncedPlayerOffsetMs { get; set; }
        public bool SyncedViaHttp { get; set; }
        public DateTime TimestampUtc { get; set; }
    }

    private readonly string _journalPath;
    private readonly object _lock = new();
    private JournalEntry _current = new();

    public EndpointVolumeJournal(string? baseDirectory = null)
    {
        string dir = baseDirectory
            ?? Path.GetDirectoryName(Environment.ProcessPath)
            ?? AppContext.BaseDirectory;
        _journalPath = Path.Combine(dir, "endpoint_journal.json");
    }

    /// <summary>
    /// Checks for a leftover journal from an unclean shutdown and restores the recorded
    /// default device and mute state before SoundPair modifies any endpoints.
    /// </summary>
    public void RecoverIfDirty(Func<string, bool> setDefaultDevice, out RecoveredPlayerSync? recoveredPlayer)
    {
        recoveredPlayer = null;
        lock (_lock)
        {
            if (!File.Exists(_journalPath)) return;

            bool shouldDelete = true;
            try
            {
                string json = File.ReadAllText(_journalPath);
                var entry = JsonSerializer.Deserialize<JournalEntry>(json);
                if (entry != null)
                {
                    if (entry.SyncedPlayerPid > 0 && !string.IsNullOrWhiteSpace(entry.SyncedPlayerType) && entry.SyncedPlayerOffsetMs > 0)
                    {
                        recoveredPlayer = new RecoveredPlayerSync(
                            entry.SyncedPlayerPid,
                            entry.SyncedPlayerType,
                            entry.SyncedPlayerOffsetMs,
                            entry.SyncedViaHttp);
                    }
                    if (!string.IsNullOrEmpty(entry.DefaultSpeakerId) && entry.OriginalMuteState.HasValue)
                    {
                        try
                        {
                            using var enumerator = new MMDeviceEnumerator();
                            using var dev = enumerator.GetDevice(entry.DefaultSpeakerId);
                            if (dev != null && dev.State == DeviceState.Active)
                            {
                                dev.AudioEndpointVolume.Mute = entry.OriginalMuteState.Value;
                                AppLogger.Log($"[Journal Recovery] Restored speaker mute={entry.OriginalMuteState.Value} on '{dev.FriendlyName}'.");
                            }
                        }
                        catch (Exception ex)
                        {
                            AppLogger.LogError("Journal Recovery Mute", ex);
                        }
                    }

                    if (entry.DidChangeDefaultDevice && !string.IsNullOrEmpty(entry.OriginalDefaultDeviceId))
                    {
                        if (setDefaultDevice(entry.OriginalDefaultDeviceId))
                        {
                            AppLogger.Log($"[Journal Recovery] Restored original default endpoint '{entry.OriginalDefaultDeviceId}'.");
                        }
                        else
                        {
                            AppLogger.Log($"[Journal Recovery] Warning: Could not restore original default endpoint '{entry.OriginalDefaultDeviceId}' (device may be disconnected).");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.LogError("Journal Recovery Read", ex);
            }
            finally
            {
                if (shouldDelete)
                {
                    DeleteJournalFileNoThrow();
                }
            }
        }
    }

    public void RecordDefaultDeviceChange(string? originalDefaultDeviceId, bool didChange)
    {
        lock (_lock)
        {
            _current.OriginalDefaultDeviceId = originalDefaultDeviceId;
            _current.DidChangeDefaultDevice = didChange;
            _current.TimestampUtc = DateTime.UtcNow;
            PersistNoThrow();
        }
    }

    public void RecordSpeakerMute(string? speakerId, bool originalMuteState)
    {
        lock (_lock)
        {
            _current.DefaultSpeakerId = speakerId;
            _current.OriginalMuteState = originalMuteState;
            _current.TimestampUtc = DateTime.UtcNow;
            PersistNoThrow();
        }
    }

    public void ClearSpeakerMute()
    {
        lock (_lock)
        {
            _current.DefaultSpeakerId = null;
            _current.OriginalMuteState = null;
            if (!_current.DidChangeDefaultDevice && _current.SyncedPlayerPid <= 0)
            {
                DeleteJournalFileNoThrow();
            }
            else
            {
                PersistNoThrow();
            }
        }
    }

    public void RecordSyncedPlayer(int pid, string playerType, int offsetMs, bool viaHttp)
    {
        lock (_lock)
        {
            _current.SyncedPlayerPid = pid;
            _current.SyncedPlayerType = playerType;
            _current.SyncedPlayerOffsetMs = offsetMs;
            _current.SyncedViaHttp = viaHttp;
            _current.TimestampUtc = DateTime.UtcNow;
            PersistNoThrow();
        }
    }

    public void ClearSyncedPlayer()
    {
        lock (_lock)
        {
            _current.SyncedPlayerPid = 0;
            _current.SyncedPlayerType = null;
            _current.SyncedPlayerOffsetMs = 0;
            _current.SyncedViaHttp = false;
            if (!_current.DidChangeDefaultDevice && string.IsNullOrEmpty(_current.DefaultSpeakerId))
            {
                DeleteJournalFileNoThrow();
            }
            else
            {
                PersistNoThrow();
            }
        }
    }

    public void ClearAll()
    {
        lock (_lock)
        {
            _current = new JournalEntry();
            DeleteJournalFileNoThrow();
        }
    }

    private void PersistNoThrow()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_journalPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string json = JsonSerializer.Serialize(_current);
            string tmpPath = _journalPath + ".tmp";
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, _journalPath, overwrite: true);
        }
        catch (Exception ex)
        {
            AppLogger.LogError("EndpointVolumeJournal.Persist", ex);
        }
    }

    private void DeleteJournalFileNoThrow()
    {
        try
        {
            if (File.Exists(_journalPath))
            {
                File.Delete(_journalPath);
            }
        }
        catch (Exception ex)
        {
            AppLogger.LogError("EndpointVolumeJournal.Delete", ex);
        }
    }
}
