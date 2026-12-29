using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Melodium.Services;

public class Preferences
{
    private static readonly Lazy<Preferences> _default = new(() => new Preferences());
    public static Preferences Default => _default.Value;

    private readonly string _settingsFilePath;
    private readonly ConcurrentDictionary<string, object> _settings = new();
    private readonly object _lock = new();

    public Preferences()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var dir = Path.Combine(appData, "Melodium");
        Directory.CreateDirectory(dir);
        _settingsFilePath = Path.Combine(dir, "settings.json");
        Load();
    }

    private void Load()
    {
        try
        {
            if (File.Exists(_settingsFilePath))
            {
                var json = File.ReadAllText(_settingsFilePath);
                var dict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json);
                if (dict != null)
                {
                    foreach (var kv in dict)
                    {
                        _settings[kv.Key] = kv.Value;
                    }
                }
            }
        }
        catch { }
    }

    private void Save()
    {
        lock (_lock)
        {
            try
            {
                var json = JsonSerializer.Serialize(_settings, new JsonSerializerOptions { WriteIndented = true });
                string tempPath = _settingsFilePath + ".tmp";
                File.WriteAllText(tempPath, json, Encoding.UTF8);
                File.Move(tempPath, _settingsFilePath, overwrite: true);
            }
            catch { }
        }
    }

    public T Get<T>(string key, T defaultValue)
    {
        if (_settings.TryGetValue(key, out var val))
        {
            if (val is JsonElement elem)
            {
                try
                {
                    if (typeof(T) == typeof(string)) return (T)(object)elem.GetString()!;
                    if (typeof(T) == typeof(bool)) return (T)(object)elem.GetBoolean();
                    if (typeof(T) == typeof(int)) return (T)(object)elem.GetInt32();
                    if (typeof(T) == typeof(double)) return (T)(object)elem.GetDouble();
                    if (typeof(T) == typeof(float)) return (T)(object)(float)elem.GetDouble();
                    return JsonSerializer.Deserialize<T>(elem.GetRawText()) ?? defaultValue;
                }
                catch
                {
                    return defaultValue;
                }
            }
            if (val is T typed) return typed;
        }
        return defaultValue;
    }

    public void Set<T>(string key, T value)
    {
        if (value == null)
        {
            _settings.TryRemove(key, out _);
        }
        else
        {
            _settings[key] = value;
        }
        Save();
    }
}

/// <summary>
/// Šifrované úložiště citlivých údajů (Google cookies, Lounge tokeny) využívající Windows DPAPI
/// (CryptProtectData v kontextu přihlášeného uživatele Windows, odděleně od běžného settings.json).
/// Zajišťuje automatickou bezvýpadkovou migraci ze starších verzí, které ukládaly klíče do settings.json.
/// </summary>
public static class SecureStorage
{
    public static class Default
    {
        private const string DpapiPrefix = "dpapi-v1:";
        private static readonly byte[] AppEntropy = Encoding.UTF8.GetBytes("Melodium.SecureStorage.DPAPI.v1");
        private static readonly object _lock = new();
        private static readonly string _secretsFilePath;
        private static Dictionary<string, string>? _cache;

        static Default()
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var dir = Path.Combine(appData, "Melodium");
            Directory.CreateDirectory(dir);
            _secretsFilePath = Path.Combine(dir, "secrets.dat");
        }

        public static Task<string?> GetAsync(string key)
        {
            if (string.IsNullOrWhiteSpace(key))
                return Task.FromResult<string?>(null);

            lock (_lock)
            {
                EnsureLoadedUnlocked();
                if (_cache!.TryGetValue(key, out var stored) && !string.IsNullOrEmpty(stored))
                {
                    string? decrypted = UnprotectString(stored);
                    if (!string.IsNullOrEmpty(decrypted))
                    {
                        return Task.FromResult<string?>(decrypted);
                    }
                }
            }

            // Bezvýpadková migrace ze starší verze (plain-text v settings.json -> šifrované secrets.dat)
            var legacyVal = Preferences.Default.Get<string>(key, string.Empty);
            if (!string.IsNullOrEmpty(legacyVal))
            {
                try
                {
                    SetInternal(key, legacyVal);
                    Preferences.Default.Set<string?>(key, null);
                }
                catch { }
                return Task.FromResult<string?>(legacyVal);
            }

            return Task.FromResult<string?>(null);
        }

        public static Task SetAsync(string key, string value)
        {
            if (string.IsNullOrWhiteSpace(key))
                return Task.CompletedTask;

            if (string.IsNullOrEmpty(value))
            {
                Remove(key);
                return Task.CompletedTask;
            }

            SetInternal(key, value);
            // Zajistit, že v nešifrovaném settings.json nezůstane žádná stará kopie
            Preferences.Default.Set<string?>(key, null);
            return Task.CompletedTask;
        }

        public static bool Remove(string key)
        {
            if (string.IsNullOrWhiteSpace(key)) return false;

            bool removed;
            lock (_lock)
            {
                EnsureLoadedUnlocked();
                removed = _cache!.Remove(key);
                if (removed)
                {
                    SaveUnlocked();
                }
            }

            Preferences.Default.Set<string?>(key, null);
            return removed;
        }

        public static void RemoveAll()
        {
            lock (_lock)
            {
                _cache = new Dictionary<string, string>(StringComparer.Ordinal);
                try
                {
                    if (File.Exists(_secretsFilePath))
                    {
                        File.Delete(_secretsFilePath);
                    }
                }
                catch { }
            }
        }

        private static void SetInternal(string key, string plaintext)
        {
            string protectedValue = ProtectString(plaintext);
            lock (_lock)
            {
                EnsureLoadedUnlocked();
                _cache![key] = protectedValue;
                SaveUnlocked();
            }
        }

        private static void EnsureLoadedUnlocked()
        {
            if (_cache != null) return;
            _cache = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                if (File.Exists(_secretsFilePath))
                {
                    string json = File.ReadAllText(_secretsFilePath, Encoding.UTF8);
                    var loaded = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
                    if (loaded != null)
                    {
                        _cache = loaded;
                    }
                }
            }
            catch
            {
                _cache = new Dictionary<string, string>(StringComparer.Ordinal);
            }
        }

        private static void SaveUnlocked()
        {
            try
            {
                string json = JsonSerializer.Serialize(_cache, new JsonSerializerOptions { WriteIndented = false });
                string tempPath = _secretsFilePath + ".tmp";
                File.WriteAllText(tempPath, json, Encoding.UTF8);
                File.Move(tempPath, _secretsFilePath, overwrite: true);
            }
            catch { }
        }

        private static string ProtectString(string plaintext)
        {
            byte[] plainBytes = Encoding.UTF8.GetBytes(plaintext);
            byte[] protectedBytes = DpapiProtect(plainBytes, AppEntropy);
            return DpapiPrefix + Convert.ToBase64String(protectedBytes);
        }

        private static string? UnprotectString(string stored)
        {
            try
            {
                if (!stored.StartsWith(DpapiPrefix, StringComparison.Ordinal))
                    return null;

                byte[] protectedBytes = Convert.FromBase64String(stored.Substring(DpapiPrefix.Length));
                byte[] plainBytes = DpapiUnprotect(protectedBytes, AppEntropy);
                return Encoding.UTF8.GetString(plainBytes);
            }
            catch
            {
                return null;
            }
        }

        #region Windows DPAPI (crypt32.dll)

        private const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DATA_BLOB
        {
            public int cbData;
            public IntPtr pbData;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(
            ref DATA_BLOB pDataIn,
            string? szDataDescr,
            ref DATA_BLOB pOptionalEntropy,
            IntPtr pvReserved,
            IntPtr pPromptStruct,
            int dwFlags,
            out DATA_BLOB pDataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptUnprotectData(
            ref DATA_BLOB pDataIn,
            IntPtr ppszDataDescr,
            ref DATA_BLOB pOptionalEntropy,
            IntPtr pvReserved,
            IntPtr pPromptStruct,
            int dwFlags,
            out DATA_BLOB pDataOut);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr LocalFree(IntPtr hMem);

        private static byte[] DpapiProtect(byte[] data, byte[] entropy)
        {
            DATA_BLOB dataIn = default;
            DATA_BLOB entropyBlob = default;
            DATA_BLOB dataOut = default;

            try
            {
                dataIn = AllocBlob(data);
                entropyBlob = AllocBlob(entropy);

                if (!CryptProtectData(ref dataIn, "MelodiumSecret", ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out dataOut))
                {
                    throw new InvalidOperationException($"DPAPI CryptProtectData failed (Win32={Marshal.GetLastWin32Error()}).");
                }

                byte[] result = new byte[dataOut.cbData];
                Marshal.Copy(dataOut.pbData, result, 0, dataOut.cbData);
                return result;
            }
            finally
            {
                FreeHGlobalBlob(ref dataIn);
                FreeHGlobalBlob(ref entropyBlob);
                if (dataOut.pbData != IntPtr.Zero) LocalFree(dataOut.pbData);
            }
        }

        private static byte[] DpapiUnprotect(byte[] protectedData, byte[] entropy)
        {
            DATA_BLOB dataIn = default;
            DATA_BLOB entropyBlob = default;
            DATA_BLOB dataOut = default;

            try
            {
                dataIn = AllocBlob(protectedData);
                entropyBlob = AllocBlob(entropy);

                if (!CryptUnprotectData(ref dataIn, IntPtr.Zero, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out dataOut))
                {
                    throw new InvalidOperationException($"DPAPI CryptUnprotectData failed (Win32={Marshal.GetLastWin32Error()}).");
                }

                byte[] result = new byte[dataOut.cbData];
                Marshal.Copy(dataOut.pbData, result, 0, dataOut.cbData);
                return result;
            }
            finally
            {
                FreeHGlobalBlob(ref dataIn);
                FreeHGlobalBlob(ref entropyBlob);
                if (dataOut.pbData != IntPtr.Zero) LocalFree(dataOut.pbData);
            }
        }

        private static DATA_BLOB AllocBlob(byte[] bytes)
        {
            if (bytes.Length == 0) return default;
            IntPtr ptr = Marshal.AllocHGlobal(bytes.Length);
            Marshal.Copy(bytes, 0, ptr, bytes.Length);
            return new DATA_BLOB { cbData = bytes.Length, pbData = ptr };
        }

        private static void FreeHGlobalBlob(ref DATA_BLOB blob)
        {
            if (blob.pbData != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(blob.pbData);
                blob.pbData = IntPtr.Zero;
                blob.cbData = 0;
            }
        }

        #endregion
    }
}
