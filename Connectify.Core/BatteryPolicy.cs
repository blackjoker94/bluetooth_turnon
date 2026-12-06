using System;

namespace bluetooth_turnon
{
    /// <summary>
    /// Outcome of a battery query attempt.
    /// </summary>
    public enum BatteryQueryOutcome
    {
        Success = 0,
        Unsupported = 1,
        TransientFailure = 2,
        Unknown = 3
    }

    /// <summary>
    /// Thread-safe cache entry tracking battery level, last-good value, query outcome,
    /// and backoff retry timings.
    /// </summary>
    public sealed class BatteryCacheEntry
    {
        private readonly object _lock = new object();

        private ulong _address;
        private string _deviceName;
        private int? _batteryPercent;
        private int? _lastGoodBattery;
        private DateTime? _lastGoodUtc;
        private BatteryQueryOutcome _outcome = BatteryQueryOutcome.Unknown;
        private DateTime _lastCheckedUtc;
        private int _failureCount;
        private DateTime _nextAllowedRetryUtc;
        private bool _isClassicOnly;

        public ulong Address
        {
            get { lock (_lock) { return _address; } }
            set { lock (_lock) { _address = value; } }
        }

        public string DeviceName
        {
            get { lock (_lock) { return _deviceName; } }
            set { lock (_lock) { _deviceName = value; } }
        }

        public int? BatteryPercent
        {
            get { lock (_lock) { return _batteryPercent; } }
            set { lock (_lock) { _batteryPercent = value; } }
        }

        public int? LastGoodBattery
        {
            get { lock (_lock) { return _lastGoodBattery; } }
            set { lock (_lock) { _lastGoodBattery = value; } }
        }

        public DateTime? LastGoodUtc
        {
            get { lock (_lock) { return _lastGoodUtc; } }
            set { lock (_lock) { _lastGoodUtc = value; } }
        }

        public BatteryQueryOutcome Outcome
        {
            get { lock (_lock) { return _outcome; } }
            set { lock (_lock) { _outcome = value; } }
        }

        public DateTime LastCheckedUtc
        {
            get { lock (_lock) { return _lastCheckedUtc; } }
            set { lock (_lock) { _lastCheckedUtc = value; } }
        }

        public int FailureCount
        {
            get { lock (_lock) { return _failureCount; } }
            set { lock (_lock) { _failureCount = value; } }
        }

        public DateTime NextAllowedRetryUtc
        {
            get { lock (_lock) { return _nextAllowedRetryUtc; } }
            set { lock (_lock) { _nextAllowedRetryUtc = value; } }
        }

        public bool IsClassicOnly
        {
            get { lock (_lock) { return _isClassicOnly; } }
            set { lock (_lock) { _isClassicOnly = value; } }
        }

        public int? GetEffectiveBattery()
        {
            lock (_lock)
            {
                if (_outcome == BatteryQueryOutcome.Unsupported) return null;
                if (_batteryPercent.HasValue) return _batteryPercent;
                if (_lastGoodBattery.HasValue && _lastGoodUtc.HasValue &&
                    (DateTime.UtcNow - _lastGoodUtc.Value) < BatteryPolicy.BatteryLastGoodRetentionDuration)
                {
                    return _lastGoodBattery;
                }
                return null;
            }
        }

        public bool ShouldRetry()
        {
            lock (_lock)
            {
                if (_outcome == BatteryQueryOutcome.Success)
                {
                    return DateTime.UtcNow >= _nextAllowedRetryUtc;
                }
                if (_outcome == BatteryQueryOutcome.Unsupported)
                {
                    return DateTime.UtcNow >= _nextAllowedRetryUtc;
                }
                if (_outcome == BatteryQueryOutcome.TransientFailure)
                {
                    if (_failureCount >= BatteryPolicy.MaxBatteryRetries)
                    {
                        return false;
                    }
                    return DateTime.UtcNow >= _nextAllowedRetryUtc;
                }
                if (_outcome == BatteryQueryOutcome.Unknown)
                {
                    return DateTime.UtcNow >= _nextAllowedRetryUtc;
                }
                return false;
            }
        }

        /// <summary>
        /// Checks atomically whether a deferred battery query may be scheduled or should be suppressed.
        /// </summary>
        public bool TryCanScheduleQuery(out string skipReason)
        {
            lock (_lock)
            {
                if (_outcome == BatteryQueryOutcome.Unsupported && DateTime.UtcNow < _nextAllowedRetryUtc)
                {
                    skipReason = "confirmed Unsupported. Leaving alone.";
                    return false;
                }
                if (_outcome == BatteryQueryOutcome.TransientFailure && _failureCount >= BatteryPolicy.MaxBatteryRetries)
                {
                    skipReason = $"exceeded max retries ({_failureCount}/{BatteryPolicy.MaxBatteryRetries}). Suppressing repeated queries until reconnect.";
                    return false;
                }
                if (_outcome == BatteryQueryOutcome.TransientFailure && DateTime.UtcNow < _nextAllowedRetryUtc)
                {
                    skipReason = $"in transient backoff until {_nextAllowedRetryUtc:HH:mm:ss} UTC (failure #{_failureCount}). Skipping.";
                    return false;
                }
                skipReason = null;
                return true;
            }
        }

        /// <summary>
        /// Resets connection-scoped battery state on disconnect or adapter power-off while preserving
        /// LastGoodBattery / LastGoodUtc (for short-term retention) and Unsupported classification.
        /// </summary>
        public void ResetOnDisconnect()
        {
            lock (_lock)
            {
                _failureCount = 0;
                if (_outcome != BatteryQueryOutcome.Unsupported)
                {
                    _batteryPercent = null;
                    _outcome = BatteryQueryOutcome.Unknown;
                    _nextAllowedRetryUtc = DateTime.MinValue;
                }
            }
        }

        public void RecordSuccess(int level, string deviceName)
        {
            lock (_lock)
            {
                _deviceName = deviceName;
                _batteryPercent = level;
                _lastGoodBattery = level;
                _lastGoodUtc = DateTime.UtcNow;
                _outcome = BatteryQueryOutcome.Success;
                _lastCheckedUtc = DateTime.UtcNow;
                _failureCount = 0;
                _nextAllowedRetryUtc = DateTime.UtcNow.AddMinutes(5);
            }
        }

        public void RecordUnsupported(string deviceName, bool isClassicOnly = false)
        {
            lock (_lock)
            {
                _deviceName = deviceName;
                _batteryPercent = null;
                _outcome = BatteryQueryOutcome.Unsupported;
                _lastCheckedUtc = DateTime.UtcNow;
                _isClassicOnly = isClassicOnly;
                _nextAllowedRetryUtc = DateTime.UtcNow.Add(BatteryPolicy.BatteryUnsupportedCacheDuration);
            }
        }

        public void RecordTransientFailure(string deviceName)
        {
            lock (_lock)
            {
                _deviceName = deviceName;
                _outcome = BatteryQueryOutcome.TransientFailure;
                _lastCheckedUtc = DateTime.UtcNow;
                _failureCount++;
                _nextAllowedRetryUtc = DateTime.UtcNow.Add(BatteryPolicy.GetTransientBackoff(_failureCount));

                if (_lastGoodBattery.HasValue && _lastGoodUtc.HasValue &&
                    (DateTime.UtcNow - _lastGoodUtc.Value) < BatteryPolicy.BatteryLastGoodRetentionDuration)
                {
                    _batteryPercent = _lastGoodBattery;
                }
                else
                {
                    _batteryPercent = null;
                }
            }
        }
    }

    public sealed class BatteryQueryResult
    {
        public BatteryQueryOutcome Outcome { get; set; }
        public int? BatteryLevel { get; set; }
        public long ElapsedMs { get; set; }
        public string Details { get; set; }
    }

    /// <summary>
    /// Pure policy and configuration governing battery caching, retry backoffs, and budgets.
    /// </summary>
    public static class BatteryPolicy
    {
        /// <summary>
        /// Timeout budget for fast cached GATT reading (OS-level cache / BLE descriptor).
        /// Default: 2000ms (2 seconds).
        /// </summary>
        public static int BatteryCachedQueryBudgetMs { get; set; } = 2000;

        /// <summary>
        /// Timeout budget for slow uncached background GATT discovery (over-the-air with peripheral).
        /// Default: 10000ms (10 seconds) chosen from slowest measured results.
        /// </summary>
        public static int BatteryUncachedQueryBudgetMs { get; set; } = 10000;

        /// <summary>
        /// Maximum bounded retries while connected before capping at the periodic 5-minute interval.
        /// </summary>
        public static int MaxBatteryRetries { get; set; } = 5;

        /// <summary>
        /// Duration to cache devices confirmed to NOT support GATT Battery Service.
        /// Default: 24 hours (queried once and then left alone).
        /// </summary>
        public static TimeSpan BatteryUnsupportedCacheDuration { get; set; } = TimeSpan.FromHours(24);

        /// <summary>
        /// Duration to retain the last-good battery reading across transient packet drops or timeouts.
        /// Default: 30 minutes (preserves value instead of blanking out to N/A).
        /// </summary>
        public static TimeSpan BatteryLastGoodRetentionDuration { get; set; } = TimeSpan.FromMinutes(30);

        /// <summary>
        /// Exponential backoff schedule for transient battery query failures.
        /// Schedule: 30s -> 2m -> 5m (capped at 5m).
        /// </summary>
        public static TimeSpan GetTransientBackoff(int failureCount)
        {
            switch (failureCount)
            {
                case 1: return TimeSpan.FromSeconds(30);
                case 2: return TimeSpan.FromMinutes(2);
                default: return TimeSpan.FromMinutes(5);
            }
        }

        /// <summary>
        /// Extracts Bluetooth MAC address (ulong) from Windows WinRT BLE DeviceInformation.Id string.
        /// </summary>
        public static ulong TryExtractAddressFromBleDeviceId(string deviceId)
        {
            if (string.IsNullOrWhiteSpace(deviceId)) return 0;
            try
            {
                int idx = deviceId.IndexOf("BluetoothLE", StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    string sub = deviceId.Substring(idx + "BluetoothLE".Length);
                    if (sub.StartsWith("#BluetoothLE", StringComparison.OrdinalIgnoreCase))
                    {
                        sub = sub.Substring("#BluetoothLE".Length);
                    }

                    // Check for standard Windows WinRT format: <adapterMAC>-<deviceMAC>
                    int hyphenIdx = sub.IndexOf('-');
                    if (hyphenIdx > 0)
                    {
                        string beforeHyphen = sub.Substring(0, hyphenIdx).Replace(":", "").Trim();
                        string afterHyphen = sub.Substring(hyphenIdx + 1);
                        int endAfter = afterHyphen.IndexOfAny(new[] { '_', '#' });
                        if (endAfter > 0) afterHyphen = afterHyphen.Substring(0, endAfter);
                        string cleanAfter = afterHyphen.Replace(":", "").Replace("-", "").Trim();
                        if (cleanAfter.Length == 12 && ulong.TryParse(cleanAfter, System.Globalization.NumberStyles.HexNumber, null, out ulong devAddr) && devAddr != 0)
                        {
                            return devAddr;
                        }

                        // Try trimming a trailing hyphenated suffix (e.g., "<adapter>-<deviceMAC>-<serviceSuffix>")
                        int trailingHyphen = afterHyphen.IndexOf('-');
                        if (trailingHyphen > 0)
                        {
                            string devPart = afterHyphen.Substring(0, trailingHyphen).Replace(":", "").Trim();
                            if (devPart.Length == 12 && ulong.TryParse(devPart, System.Globalization.NumberStyles.HexNumber, null, out devAddr) && devAddr != 0)
                            {
                                return devAddr;
                            }
                        }

                        // If the prefix before '-' is already a 12-hex local adapter MAC, NEVER fall through and return the adapter's MAC as the device address.
                        if (beforeHyphen.Length == 12 && ulong.TryParse(beforeHyphen, System.Globalization.NumberStyles.HexNumber, null, out _))
                        {
                            return 0;
                        }
                    }

                    sub = sub.TrimStart('_', '#');
                    int endIdx = sub.IndexOfAny(new[] { '-', '_', '#' });
                    if (endIdx > 0) sub = sub.Substring(0, endIdx);
                    sub = sub.Replace(":", "").Replace("-", "").Trim();
                    if (ulong.TryParse(sub, System.Globalization.NumberStyles.HexNumber, null, out ulong addr) && addr != 0)
                    {
                        return addr;
                    }
                }
            }
            catch { }
            return 0;
        }
    }
}
