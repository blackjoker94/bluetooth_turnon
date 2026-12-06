using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.Win32;

namespace bluetooth_turnon.Services
{
    /// <summary>
    /// Thread-safe HKCU user preferences store for tray alerts, badge, hotkey, and per-device auto-connect.
    /// </summary>
    internal sealed class UserPreferencesStore
    {
        private const string SettingsRegistryPath = @"SOFTWARE\Connectify\Settings";
        private const string LowBatteryAlertsValueName = "LowBatteryAlertsEnabled";
        private const string LowBatteryThresholdValueName = "LowBatteryThreshold";
        private const string GlobalHotkeyEnabledValueName = "GlobalHotkeyEnabled";
        private const string TrayBatteryBadgeEnabledValueName = "TrayBatteryBadgeEnabled";
        private const string AutoConnectDevicesValueName = "AutoConnectDevices";

        private readonly object _lock = new object();
        private bool _lowBatteryAlertsEnabled = true;
        private int _lowBatteryThreshold = LowBatteryAlertPolicy.DefaultThreshold;
        private bool _globalHotkeyEnabled = true;
        private bool _trayBatteryBadgeEnabled = true;
        private HashSet<ulong> _autoConnectAddresses = new HashSet<ulong>();

        public UserPreferencesStore()
        {
            LoadFromRegistry();
        }

        public bool LowBatteryAlertsEnabled
        {
            get { lock (_lock) { return _lowBatteryAlertsEnabled; } }
            set
            {
                lock (_lock) { _lowBatteryAlertsEnabled = value; }
                WriteDword(LowBatteryAlertsValueName, value ? 1 : 0);
            }
        }

        public int LowBatteryThreshold
        {
            get { lock (_lock) { return _lowBatteryThreshold; } }
            set
            {
                int clamped = Math.Max(5, Math.Min(50, value));
                lock (_lock) { _lowBatteryThreshold = clamped; }
                WriteDword(LowBatteryThresholdValueName, clamped);
            }
        }

        public bool GlobalHotkeyEnabled
        {
            get { lock (_lock) { return _globalHotkeyEnabled; } }
            set
            {
                lock (_lock) { _globalHotkeyEnabled = value; }
                WriteDword(GlobalHotkeyEnabledValueName, value ? 1 : 0);
            }
        }

        public bool TrayBatteryBadgeEnabled
        {
            get { lock (_lock) { return _trayBatteryBadgeEnabled; } }
            set
            {
                lock (_lock) { _trayBatteryBadgeEnabled = value; }
                WriteDword(TrayBatteryBadgeEnabledValueName, value ? 1 : 0);
            }
        }

        public bool IsAutoConnectEnabled(ulong address)
        {
            if (address == 0) return false;
            lock (_lock)
            {
                return _autoConnectAddresses.Contains(address);
            }
        }

        public void SetAutoConnectEnabled(ulong address, bool enabled)
        {
            if (address == 0) return;

            string serialized;
            lock (_lock)
            {
                bool changed = enabled
                    ? _autoConnectAddresses.Add(address)
                    : _autoConnectAddresses.Remove(address);
                if (!changed) return;
                serialized = FormatAddressList(_autoConnectAddresses);
            }

            WriteString(AutoConnectDevicesValueName, serialized);
        }

        public IReadOnlyCollection<ulong> GetAutoConnectAddresses()
        {
            lock (_lock)
            {
                return _autoConnectAddresses.OrderBy(a => a).ToArray();
            }
        }

        internal static HashSet<ulong> ParseAddressList(string raw)
        {
            var result = new HashSet<ulong>();
            if (string.IsNullOrWhiteSpace(raw)) return result;

            var parts = raw.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var part in parts)
            {
                string clean = part.Replace(":", "").Replace("-", "").Trim();
                if (clean.Length == 12 &&
                    ulong.TryParse(clean, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong addr) &&
                    addr != 0)
                {
                    result.Add(addr);
                }
            }
            return result;
        }

        internal static string FormatAddressList(IEnumerable<ulong> addresses)
        {
            if (addresses == null) return string.Empty;
            return string.Join(",", addresses
                .Where(a => a != 0)
                .Distinct()
                .OrderBy(a => a)
                .Select(a => a.ToString("X12", CultureInfo.InvariantCulture)));
        }

        private void LoadFromRegistry()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(SettingsRegistryPath, false))
                {
                    if (key == null) return;

                    lock (_lock)
                    {
                        if (key.GetValue(LowBatteryAlertsValueName) is int alertsVal)
                        {
                            _lowBatteryAlertsEnabled = (alertsVal != 0);
                        }

                        if (key.GetValue(LowBatteryThresholdValueName) is int threshVal)
                        {
                            _lowBatteryThreshold = Math.Max(5, Math.Min(50, threshVal));
                        }

                        if (key.GetValue(GlobalHotkeyEnabledValueName) is int hotkeyVal)
                        {
                            _globalHotkeyEnabled = (hotkeyVal != 0);
                        }

                        if (key.GetValue(TrayBatteryBadgeEnabledValueName) is int badgeVal)
                        {
                            _trayBatteryBadgeEnabled = (badgeVal != 0);
                        }

                        if (key.GetValue(AutoConnectDevicesValueName) is string autoRaw)
                        {
                            _autoConnectAddresses = ParseAddressList(autoRaw);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Warning, $"UserPreferencesStore load exception: {ex.Message}");
            }
        }

        private static void WriteDword(string valueName, int value)
        {
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(SettingsRegistryPath))
                {
                    key?.SetValue(valueName, value, RegistryValueKind.DWord);
                }
            }
            catch (Exception ex)
            {
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Warning, $"UserPreferencesStore save '{valueName}' exception: {ex.Message}");
            }
        }

        private static void WriteString(string valueName, string value)
        {
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(SettingsRegistryPath))
                {
                    key?.SetValue(valueName, value ?? string.Empty, RegistryValueKind.String);
                }
            }
            catch (Exception ex)
            {
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Warning, $"UserPreferencesStore save '{valueName}' exception: {ex.Message}");
            }
        }
    }
}
