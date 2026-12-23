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

        if (baseDirectory == null)
        {
            MigrateLegacyProfile();
        }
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
                    string? dir = Path.GetDirectoryName(_profilesFilePath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.Copy(legacyPath, _profilesFilePath, overwrite: false);
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.LogError("DeviceProfileService.MigrateLegacyProfile", ex);
        }
    }

    public static string? GetPureDeviceName(string? comboItemText)
    {
        if (string.IsNullOrEmpty(comboItemText) || comboItemText.StartsWith("--", StringComparison.Ordinal))
            return null;

        // Only strip leading "[<index>] " combo prefix so device names containing '[' / ']' are preserved intact.
        if (comboItemText[0] == '[')
        {
            int closeIdx = comboItemText.IndexOf(']');
            if (closeIdx > 1 && closeIdx + 1 < comboItemText.Length)
            {
                bool allDigits = true;
                for (int i = 1; i < closeIdx; i++)
                {
                    if (!char.IsAsciiDigit(comboItemText[i]))
                    {
                        allDigits = false;
                        break;
                    }
                }
                if (allDigits)
                {
                    return comboItemText.Substring(closeIdx + 1).TrimStart();
                }
            }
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
                        var normalized = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                        foreach (var kvp in dict)
                        {
                            if (!string.IsNullOrWhiteSpace(kvp.Key))
                            {
                                normalized[kvp.Key] = kvp.Value;
                            }
                        }
                        _profiles = normalized;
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
        if (string.IsNullOrWhiteSpace(deviceName)) return;
        lock (_lock)
        {
            try
            {
                string pureName = GetPureDeviceName(deviceName) ?? deviceName.Trim();
                _profiles[pureName] = latencyMs;
                if (!string.Equals(deviceName, pureName, StringComparison.OrdinalIgnoreCase))
                {
                    _profiles[deviceName] = latencyMs;
                }

                // Clear any stale manual delay override for this device (and Windows USB port-prefix alias)
                _profiles.Remove($"delay_{pureName}");
                _profiles.Remove($"delay_{deviceName}");
                var staleDelays = _profiles.Keys.Where(k =>
                {
                    if (!k.StartsWith("delay_", StringComparison.OrdinalIgnoreCase)) return false;
                    string keyDev = k.Substring(6);
                    return IsEquivalentDeviceAlias(keyDev, pureName);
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
        if (string.IsNullOrWhiteSpace(deviceName)) return;
        lock (_lock)
        {
            try
            {
                string pureName = GetPureDeviceName(deviceName) ?? deviceName.Trim();
                var staleDelays = _profiles.Keys.Where(k =>
                {
                    if (!k.StartsWith("delay_", StringComparison.OrdinalIgnoreCase)) return false;
                    string keyDev = k.Substring(6);
                    return IsEquivalentDeviceAlias(keyDev, pureName);
                }).ToList();
                foreach (var key in staleDelays)
                {
                    _profiles.Remove(key);
                }

                _profiles[$"delay_{pureName}"] = delayMs;
                if (!string.Equals(deviceName, pureName, StringComparison.OrdinalIgnoreCase))
                {
                    _profiles[$"delay_{deviceName}"] = delayMs;
                }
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
        if (string.IsNullOrEmpty(rawDeviceName) || rawDeviceName.StartsWith("--", StringComparison.Ordinal)) return null;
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
                    if (IsEquivalentDeviceAlias(keyName, pure))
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
        if (string.IsNullOrEmpty(rawDeviceName) || rawDeviceName.StartsWith("--", StringComparison.Ordinal)) return null;
        string pure = GetPureDeviceName(rawDeviceName) ?? rawDeviceName;

        lock (_lock)
        {
            if (_profiles.TryGetValue(pure, out int lat1)) return lat1;
            if (_profiles.TryGetValue(rawDeviceName, out int lat2)) return lat2;

            foreach (var kvp in _profiles)
            {
                if (kvp.Key.StartsWith("delay_", StringComparison.OrdinalIgnoreCase)) continue;
                if (IsEquivalentDeviceAlias(kvp.Key, pure))
                {
                    return kvp.Value;
                }
            }
            return null;
        }
    }

    public void ClearDeviceProfile(string deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName)) return;
        lock (_lock)
        {
            try
            {
                string pure = GetPureDeviceName(deviceName) ?? deviceName.Trim();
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
                    return IsEquivalentDeviceAlias(keyDev, pure);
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

    /// <summary>
    /// Matches identical devices even when Windows prepends a USB port enumeration index (e.g. "2- Headset"),
    /// without colliding distinct devices that share a substring (e.g. "USB Audio" vs "USB Audio 2").
    /// </summary>
    private static bool IsEquivalentDeviceAlias(string candidate, string target)
    {
        string normA = StripPortPrefix(GetPureDeviceName(candidate) ?? candidate);
        string normB = StripPortPrefix(GetPureDeviceName(target) ?? target);
        if (normA.Length < 4 || normB.Length < 4) return false;
        return string.Equals(normA, normB, StringComparison.OrdinalIgnoreCase);
    }

    private static string StripPortPrefix(string name)
    {
        string trimmed = name.Trim();
        int dashIdx = trimmed.IndexOf("- ", StringComparison.Ordinal);
        if (dashIdx > 0 && dashIdx <= 3)
        {
            bool allDigits = true;
            for (int i = 0; i < dashIdx; i++)
            {
                if (!char.IsAsciiDigit(trimmed[i]))
                {
                    allDigits = false;
                    break;
                }
            }
            if (allDigits && dashIdx + 2 < trimmed.Length)
            {
                return trimmed.Substring(dashIdx + 2).Trim();
            }
        }
        return trimmed;
    }

    private void SaveFile()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_profilesFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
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
