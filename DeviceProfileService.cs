using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace SoundPair;

/// <summary>
/// Manages persistent per-device latency profiles and slot delay settings in device_profiles.json.
/// </summary>
internal sealed class DeviceProfileService
{
    private static readonly JsonSerializerOptions s_jsonWriteOptions = new() { WriteIndented = true };
    private readonly object _lock = new();
    private readonly string _profilesFilePath;
    private Dictionary<string, int> _profiles = new(StringComparer.OrdinalIgnoreCase);

    public DeviceProfileService(string? baseDirectory = null)
    {
        string exeDir = baseDirectory
            ?? Path.GetDirectoryName(Environment.ProcessPath)
            ?? AppContext.BaseDirectory;
        _profilesFilePath = Path.Combine(exeDir, "device_profiles.json");

        MigrateLegacyProfile();
        Load();
    }

    private void MigrateLegacyProfile()
    {
        try
        {
            if (!File.Exists(_profilesFilePath))
            {
                string legacyPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "SoundPair",
                    "device_profiles.json");
                if (File.Exists(legacyPath))
                {
                    File.Copy(legacyPath, _profilesFilePath, overwrite: false);
                }
            }
        }
        catch { }
    }

    public static string? GetPureDeviceName(string? comboItemText)
    {
        if (string.IsNullOrEmpty(comboItemText) || comboItemText.StartsWith("--"))
            return null;

        int idx = comboItemText.IndexOf(']');
        if (idx >= 0 && idx + 1 < comboItemText.Length)
        {
            return comboItemText.Substring(idx + 1).TrimStart();
        }
        return comboItemText.Trim();
    }

    public void Load()
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(_profilesFilePath))
                {
                    string json = File.ReadAllText(_profilesFilePath);
                    var dict = JsonSerializer.Deserialize<Dictionary<string, int>>(json);
                    if (dict != null)
                    {
                        _profiles = new Dictionary<string, int>(dict, StringComparer.OrdinalIgnoreCase);
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.LogError("DeviceProfileService.Load", ex);
            }
        }
    }

    public void SaveDeviceProfile(string deviceName, int latencyMs)
    {
        lock (_lock)
        {
            try
            {
                string pureName = GetPureDeviceName(deviceName) ?? deviceName;
                _profiles[pureName] = latencyMs;
                _profiles[deviceName] = latencyMs;

                // Clear any stale manual delay override so the newly calibrated profile takes effect immediately
                _profiles.Remove($"delay_{pureName}");
                _profiles.Remove($"delay_{deviceName}");
                var staleDelays = _profiles.Keys.Where(k =>
                {
                    if (!k.StartsWith("delay_", StringComparison.OrdinalIgnoreCase)) return false;
                    string keyDev = k.Substring(6);
                    return IsFuzzyDeviceMatch(keyDev, pureName);
                }).ToList();
                foreach (var key in staleDelays)
                {
                    _profiles.Remove(key);
                }

                SaveFile();
            }
            catch (Exception ex)
            {
                AppLogger.LogError("DeviceProfileService.SaveDeviceProfile", ex);
            }
        }
    }

    public void SaveDeviceDelay(string deviceName, int delayMs)
    {
        lock (_lock)
        {
            try
            {
                string pureName = GetPureDeviceName(deviceName) ?? deviceName;
                _profiles[$"delay_{pureName}"] = delayMs;
                _profiles[$"delay_{deviceName}"] = delayMs;
                SaveFile();
            }
            catch (Exception ex)
            {
                AppLogger.LogError("DeviceProfileService.SaveDeviceDelay", ex);
            }
        }
    }

    public int? GetSavedDeviceDelay(string? rawDeviceName)
    {
        if (string.IsNullOrEmpty(rawDeviceName) || rawDeviceName.StartsWith("--")) return null;
        string pure = GetPureDeviceName(rawDeviceName) ?? rawDeviceName;

        lock (_lock)
        {
            if (_profiles.TryGetValue($"delay_{pure}", out int d1)) return d1;
            if (_profiles.TryGetValue($"delay_{rawDeviceName}", out int d2)) return d2;

            foreach (var kvp in _profiles)
            {
                if (kvp.Key.StartsWith("delay_", StringComparison.OrdinalIgnoreCase))
                {
                    string keyName = kvp.Key.Substring(6);
                    if (IsFuzzyDeviceMatch(keyName, pure))
                    {
                        return kvp.Value;
                    }
                }
            }
            return null;
        }
    }

    public int? GetSavedProfileLatency(string? rawDeviceName)
    {
        if (string.IsNullOrEmpty(rawDeviceName) || rawDeviceName.StartsWith("--")) return null;
        string pure = GetPureDeviceName(rawDeviceName) ?? rawDeviceName;

        lock (_lock)
        {
            if (_profiles.TryGetValue(pure, out int lat1)) return lat1;
            if (_profiles.TryGetValue(rawDeviceName, out int lat2)) return lat2;

            foreach (var kvp in _profiles)
            {
                if (kvp.Key.StartsWith("delay_", StringComparison.OrdinalIgnoreCase)) continue;
                if (IsFuzzyDeviceMatch(kvp.Key, pure))
                {
                    return kvp.Value;
                }
            }
            return null;
        }
    }

    public void ClearDeviceProfile(string deviceName)
    {
        lock (_lock)
        {
            try
            {
                string pure = GetPureDeviceName(deviceName) ?? deviceName;
                _profiles.Remove(pure);
                _profiles.Remove(deviceName);
                _profiles.Remove($"delay_{pure}");
                _profiles.Remove($"delay_{deviceName}");

                var toRemove = _profiles.Keys.Where(k =>
                {
                    if (k.Equals(pure, StringComparison.OrdinalIgnoreCase) ||
                        k.Equals(deviceName, StringComparison.OrdinalIgnoreCase) ||
                        k.Equals($"delay_{pure}", StringComparison.OrdinalIgnoreCase) ||
                        k.Equals($"delay_{deviceName}", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    string keyDev = k.StartsWith("delay_", StringComparison.OrdinalIgnoreCase)
                        ? k.Substring(6)
                        : k;
                    return IsFuzzyDeviceMatch(keyDev, pure);
                }).ToList();

                foreach (var key in toRemove)
                {
                    _profiles.Remove(key);
                }

                SaveFile();
            }
            catch (Exception ex)
            {
                AppLogger.LogError("DeviceProfileService.ClearDeviceProfile", ex);
            }
        }
    }

    private static bool IsGenericDeviceWord(string name)
        => name.Equals("Speakers", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Headphones", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Headset", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Digital Audio", StringComparison.OrdinalIgnoreCase);

    private static bool IsFuzzyDeviceMatch(string candidate, string target)
    {
        if (candidate.Length < 6 || target.Length < 6) return false;
        if (IsGenericDeviceWord(candidate) || IsGenericDeviceWord(target)) return false;
        return target.Contains(candidate, StringComparison.OrdinalIgnoreCase)
            || candidate.Contains(target, StringComparison.OrdinalIgnoreCase);
    }

    private void SaveFile()
    {
        try
        {
            string json = JsonSerializer.Serialize(_profiles, s_jsonWriteOptions);
            string tmpPath = _profilesFilePath + ".tmp";
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, _profilesFilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            AppLogger.LogError("DeviceProfileService.SaveFile", ex);
        }
    }
}
