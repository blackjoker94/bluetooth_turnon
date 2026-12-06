using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace bluetooth_turnon
{
    public sealed class TrayDeviceSummary
    {
        public string Name { get; }
        public bool IsConnected { get; }
        public int? BatteryPercent { get; }

        public TrayDeviceSummary(string name, bool isConnected, int? batteryPercent)
        {
            Name = name;
            IsConnected = isConnected;
            BatteryPercent = batteryPercent;
        }
    }

    public enum TrayAdapterMode
    {
        NoAdapter,
        Disabled,
        Enabled,
        TurningOn,
        TurningOff,
        Reconnecting
    }

    /// <summary>
    /// Formats NotifyIcon tooltip text (strictly capped at 63 chars for WinForms NotifyIcon)
    /// and selects the lowest connected device battery for tray badge rendering.
    /// </summary>
    public static class TrayStatusFormatter
    {
        public const int MaxNotifyIconTextLength = 63;

        public static int? GetLowestConnectedBattery(IEnumerable<TrayDeviceSummary> devices)
        {
            if (devices == null) return null;

            int? lowest = null;
            foreach (var d in devices)
            {
                if (d == null || !d.IsConnected || !d.BatteryPercent.HasValue) continue;
                int clamped = Math.Max(0, Math.Min(100, d.BatteryPercent.Value));
                if (!lowest.HasValue || clamped < lowest.Value)
                {
                    lowest = clamped;
                }
            }
            return lowest;
        }

        public static string BuildTooltipText(TrayAdapterMode mode, IEnumerable<TrayDeviceSummary> devices)
        {
            string result;
            switch (mode)
            {
                case TrayAdapterMode.NoAdapter:
                    result = "Connectify — No Bluetooth adapter";
                    break;
                case TrayAdapterMode.Disabled:
                    result = "Connectify — Bluetooth Off";
                    break;
                case TrayAdapterMode.TurningOn:
                    result = "Connectify — Turning On...";
                    break;
                case TrayAdapterMode.TurningOff:
                    result = "Connectify — Turning Off...";
                    break;
                case TrayAdapterMode.Reconnecting:
                    result = "Connectify — Reconnecting...";
                    break;
                case TrayAdapterMode.Enabled:
                default:
                    result = BuildEnabledTooltip(devices);
                    break;
            }

            if (result.Length > MaxNotifyIconTextLength)
            {
                result = result.Substring(0, MaxNotifyIconTextLength - 3) + "...";
            }
            return result;
        }

        private static string BuildEnabledTooltip(IEnumerable<TrayDeviceSummary> devices)
        {
            var connected = devices?
                .Where(d => d != null && d.IsConnected)
                .ToList();

            if (connected == null || connected.Count == 0)
            {
                return "Connectify — Bluetooth On";
            }

            const string header = "Connectify\n";

            if (connected.Count == 1)
            {
                var d = connected[0];
                string rawName = SanitizeDeviceName(d.Name, "Bluetooth Device");
                string suffix = d.BatteryPercent.HasValue
                    ? $": {Math.Max(0, Math.Min(100, d.BatteryPercent.Value))}%"
                    : " (Connected)";

                int maxNameLen = MaxNotifyIconTextLength - header.Length - suffix.Length;
                string name = Truncate(rawName, Math.Max(4, maxNameLen));
                return header + name + suffix;
            }

            var sb = new StringBuilder(header);
            int included = 0;

            for (int i = 0; i < connected.Count; i++)
            {
                var d = connected[i];
                string rawName = SanitizeDeviceName(d.Name, "Device");
                string shortName = Truncate(rawName, 16);
                string entry = d.BatteryPercent.HasValue
                    ? $"{shortName} {Math.Max(0, Math.Min(100, d.BatteryPercent.Value))}%"
                    : shortName;

                string separator = included == 0 ? "" : ", ";
                int remainingAfterThis = connected.Count - (i + 1);
                string overflowSuffix = remainingAfterThis > 0 ? $" +{remainingAfterThis}" : "";

                if (sb.Length + separator.Length + entry.Length + overflowSuffix.Length <= MaxNotifyIconTextLength)
                {
                    sb.Append(separator);
                    sb.Append(entry);
                    included++;
                }
                else
                {
                    int remaining = connected.Count - included;
                    string plusText = $" +{remaining}";
                    if (included > 0 && sb.Length + plusText.Length <= MaxNotifyIconTextLength)
                    {
                        sb.Append(plusText);
                    }
                    else if (included == 0)
                    {
                        sb.Append(Truncate(entry, MaxNotifyIconTextLength - header.Length));
                    }
                    break;
                }
            }

            return sb.ToString();
        }

        private static string SanitizeDeviceName(string raw, string fallback)
        {
            if (string.IsNullOrWhiteSpace(raw)) return fallback;
            string cleaned = raw.Replace("\0", string.Empty)
                                .Replace('\r', ' ')
                                .Replace('\n', ' ')
                                .Replace('\t', ' ')
                                .Trim();
            return string.IsNullOrEmpty(cleaned) ? fallback : cleaned;
        }

        private static string Truncate(string text, int maxLen)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= maxLen) return text;
            if (maxLen <= 3) return text.Substring(0, maxLen);
            return text.Substring(0, maxLen - 3) + "...";
        }
    }
}
