using System;
using System.Collections.Generic;

namespace bluetooth_turnon
{
    public sealed class LowBatteryAlertEvent
    {
        public ulong Address { get; }
        public string DeviceName { get; }
        public int BatteryPercent { get; }

        public LowBatteryAlertEvent(ulong address, string deviceName, int batteryPercent)
        {
            Address = address;
            DeviceName = deviceName;
            BatteryPercent = batteryPercent;
        }
    }

    /// <summary>
    /// Pure hysteresis + cooldown policy for low-battery notifications.
    /// Prevents alert spam during noisy battery readings or rapid reconnects.
    /// </summary>
    public sealed class LowBatteryAlertPolicy
    {
        public const int DefaultThreshold = 20;
        public const int HysteresisMargin = 5;
        public static readonly TimeSpan MinAlertCooldown = TimeSpan.FromMinutes(30);

        private sealed class DeviceAlertState
        {
            public bool AlertedInCurrentCycle;
            public bool WasDisconnected;
            public DateTime LastAlertUtc = DateTime.MinValue;
        }

        private readonly object _lock = new object();
        private readonly Dictionary<ulong, DeviceAlertState> _states = new Dictionary<ulong, DeviceAlertState>();

        public IReadOnlyList<LowBatteryAlertEvent> Evaluate(
            IEnumerable<(ulong Address, string Name, bool IsConnected, int? BatteryPercent)> devices,
            bool alertsEnabled,
            int thresholdPercent,
            DateTime utcNow)
        {
            if (thresholdPercent < 5) thresholdPercent = 5;
            if (thresholdPercent > 50) thresholdPercent = 50;

            if (!alertsEnabled || devices == null)
            {
                return Array.Empty<LowBatteryAlertEvent>();
            }

            var alerts = new List<LowBatteryAlertEvent>();
            var seenConnected = new HashSet<ulong>();

            lock (_lock)
            {
                foreach (var d in devices)
                {
                    if (d.Address == 0) continue;

                    if (!_states.TryGetValue(d.Address, out var state))
                    {
                        state = new DeviceAlertState();
                        _states[d.Address] = state;
                    }

                    if (!d.IsConnected)
                    {
                        state.WasDisconnected = true;
                        continue;
                    }

                    seenConnected.Add(d.Address);

                    if (d.BatteryPercent.HasValue)
                    {
                        int lvl = d.BatteryPercent.Value;
                        if (lvl >= thresholdPercent + HysteresisMargin)
                        {
                            state.AlertedInCurrentCycle = false;
                        }
                        else if (lvl <= thresholdPercent)
                        {
                            bool cycleAllows = !state.AlertedInCurrentCycle || state.WasDisconnected;
                            bool cooldownElapsed = state.LastAlertUtc == DateTime.MinValue ||
                                                   (utcNow - state.LastAlertUtc) >= MinAlertCooldown;

                            if (cycleAllows && cooldownElapsed)
                            {
                                state.AlertedInCurrentCycle = true;
                                state.LastAlertUtc = utcNow;
                                alerts.Add(new LowBatteryAlertEvent(
                                    d.Address,
                                    string.IsNullOrWhiteSpace(d.Name) ? "Bluetooth Device" : d.Name,
                                    lvl));
                            }
                        }

                        state.WasDisconnected = false;
                    }
                }

                foreach (var kvp in _states)
                {
                    if (!seenConnected.Contains(kvp.Key))
                    {
                        kvp.Value.WasDisconnected = true;
                    }
                }
            }

            return alerts;
        }

        public void MarkAllDisconnected()
        {
            lock (_lock)
            {
                foreach (var kvp in _states)
                {
                    kvp.Value.WasDisconnected = true;
                }
            }
        }

        public void ClearDevice(ulong address)
        {
            if (address == 0) return;
            lock (_lock)
            {
                _states.Remove(address);
            }
        }

        public void Reset()
        {
            lock (_lock)
            {
                _states.Clear();
            }
        }
    }
}
