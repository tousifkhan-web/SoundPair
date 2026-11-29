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
internal sealed class EndpointVolumeJournal
{
    private sealed class JournalEntry
    {
        public string? OriginalDefaultDeviceId { get; set; }
        public bool DidChangeDefaultDevice { get; set; }
        public string? DefaultSpeakerId { get; set; }
        public bool? OriginalMuteState { get; set; }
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
    public void RecoverIfDirty(Func<string, bool> setDefaultDevice)
    {
        lock (_lock)
        {
            if (!File.Exists(_journalPath)) return;

            try
            {
                string json = File.ReadAllText(_journalPath);
                var entry = JsonSerializer.Deserialize<JournalEntry>(json);
                if (entry != null)
                {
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
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.LogError("Journal Recovery Read", ex);
            }
            finally
            {
                DeleteJournalFileNoThrow();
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
            if (!_current.DidChangeDefaultDevice)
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
            string json = JsonSerializer.Serialize(_current);
            File.WriteAllText(_journalPath, json);
        }
        catch { }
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
        catch { }
    }
}
