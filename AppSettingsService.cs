using System;
using System.IO;
using System.Text.Json;

namespace SoundPair;

/// <summary>
/// Manages persistent SoundPair application settings in soundpair_settings.json next to the executable.
/// </summary>
internal sealed class AppSettingsService
{
    private static readonly JsonSerializerOptions s_jsonWriteOptions = new() { WriteIndented = true };
    private readonly object _lock = new();
    private readonly string _settingsFilePath;

    public bool DisableMmcssPriority { get; private set; }
    public bool AutoIsolateStalledWireless { get; private set; } = true;

    private sealed class SettingsDto
    {
        public bool DisableMmcssPriority { get; set; }
        public bool AutoIsolateStalledWireless { get; set; } = true;
    }

    public AppSettingsService(string? baseDirectory = null)
    {
        string exeDir = baseDirectory
            ?? Path.GetDirectoryName(Environment.ProcessPath)
            ?? AppContext.BaseDirectory;
        _settingsFilePath = Path.Combine(exeDir, "soundpair_settings.json");
        Load();
    }

    public void Load()
    {
        lock (_lock)
        {
            try
            {
                if (!File.Exists(_settingsFilePath)) return;
                string json = File.ReadAllText(_settingsFilePath);
                var dto = JsonSerializer.Deserialize<SettingsDto>(json);
                if (dto != null)
                {
                    DisableMmcssPriority = dto.DisableMmcssPriority;
                    AutoIsolateStalledWireless = dto.AutoIsolateStalledWireless;
                }
            }
            catch (Exception ex)
            {
                AppLogger.LogError("AppSettingsService.Load", ex);
            }
        }
    }

    public void Update(bool disableMmcssPriority, bool autoIsolateStalledWireless)
    {
        lock (_lock)
        {
            DisableMmcssPriority = disableMmcssPriority;
            AutoIsolateStalledWireless = autoIsolateStalledWireless;
            try
            {
                string json = JsonSerializer.Serialize(new SettingsDto
                {
                    DisableMmcssPriority = disableMmcssPriority,
                    AutoIsolateStalledWireless = autoIsolateStalledWireless
                }, s_jsonWriteOptions);
                string tmpPath = _settingsFilePath + ".tmp";
                File.WriteAllText(tmpPath, json);
                File.Move(tmpPath, _settingsFilePath, overwrite: true);
            }
            catch (Exception ex)
            {
                AppLogger.LogError("AppSettingsService.Update", ex);
            }
        }
    }
}
