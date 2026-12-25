using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using InTheHand.Net.Bluetooth;
using InTheHand.Net.Sockets;
using Microsoft.Win32;
using Windows.Devices.Bluetooth;
using Windows.Devices.Radios;

namespace bluetooth_turnon.Services
{
    public sealed class ClassicAudioConnectionStrategy : IConnectionStrategy
    {
        private const string PendingProfilesRegistryPath = @"SOFTWARE\Connectify\PendingProfileRestores";

        private static readonly Guid KSPROPSETID_BtAudio = new Guid("7FA06C40-B8F6-4C7E-8556-E8C33A12E54D");
        private const uint KSPROPERTY_TYPE_GET = 0x00000001;
        private const uint KSPROPERTY_ONESHOT_RECONNECT = 0;
        private const uint KSPROPERTY_ONESHOT_DISCONNECT = 1;
        private const int EDataFlow_eAll = 2;
        private const uint DEVICE_STATE_ACTIVE = 0x00000001;
        private const uint DEVICE_STATE_UNPLUGGED = 0x00000008;
        private const uint DEVICE_STATEMASK_ALL = 0x0000000F;
        private const uint STGM_READ = 0x00000000;
        private const uint CLSCTX_ALL = 23;

        internal enum BtAudioEndpointState
        {
            NoConnectableEndpoints = 0,
            UnpluggedOnly = 1,
            Active = 2
        }

        #region Core Audio Watchdog & Circuit Breaker Settings
        public static int CoreAudioWatchdogTimeoutMs = 5000;
        private static int _coreAudioConsecutiveTimeouts = 0;
        private static readonly object _circuitBreakerLock = new object();
        private static bool _coreAudioCircuitBreakerOpen = false;
        private static DateTime _circuitBreakerTripUtc = DateTime.MinValue;
        private const int CoreAudioMaxConsecutiveTimeouts = 3;

        public static bool CoreAudioCircuitBreakerOpen
        {
            get
            {
                bool cooldownElapsed = false;
                bool isOpen;
                lock (_circuitBreakerLock)
                {
                    if (_coreAudioCircuitBreakerOpen &&
                        _circuitBreakerTripUtc != DateTime.MinValue &&
                        (DateTime.UtcNow - _circuitBreakerTripUtc).TotalSeconds >= 60)
                    {
                        _coreAudioCircuitBreakerOpen = false;
                        _circuitBreakerTripUtc = DateTime.MinValue;
                        cooldownElapsed = true;
                    }
                    isOpen = _coreAudioCircuitBreakerOpen;
                }
                if (cooldownElapsed)
                {
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, "  CoreAudio: Circuit breaker cooldown (60s) elapsed. Transitioning to half-open trial.");
                }
                return isOpen;
            }
            set
            {
                lock (_circuitBreakerLock)
                {
                    _coreAudioCircuitBreakerOpen = value;
                    if (value)
                    {
                        _circuitBreakerTripUtc = DateTime.UtcNow;
                    }
                    else
                    {
                        _circuitBreakerTripUtc = DateTime.MinValue;
                        Interlocked.Exchange(ref _coreAudioConsecutiveTimeouts, 0);
                    }
                }
            }
        }
        public static int CoreAudioConsecutiveTimeouts => Thread.VolatileRead(ref _coreAudioConsecutiveTimeouts);
        internal static Func<IKsControl, KSIDENTIFIER, int> KsPropertyInvoker { get; set; }
        #endregion

        private readonly IRadioService _radioService;
        private readonly IBatteryService _batteryService;
        private Func<ulong, CancellationToken, Task<(bool hasPeripherals, string name, BluetoothDeviceType type)>> _asyncPeripheralsChecker;
        private readonly Action<ulong, string> _progressNotifier;

        public ClassicAudioConnectionStrategy(
            IRadioService radioService,
            IBatteryService batteryService,
            Func<ulong, (bool hasPeripherals, string name, BluetoothDeviceType type)> peripheralsChecker = null,
            Action<ulong, string> progressNotifier = null)
        {
            _radioService = radioService ?? throw new ArgumentNullException(nameof(radioService));
            _batteryService = batteryService;
            if (peripheralsChecker != null)
            {
                _asyncPeripheralsChecker = (addr, _) => Task.FromResult(peripheralsChecker(addr));
            }
            _progressNotifier = progressNotifier;
        }

        internal void SetAsyncPeripheralsChecker(
            Func<ulong, CancellationToken, Task<(bool hasPeripherals, string name, BluetoothDeviceType type)>> asyncPeripheralsChecker)
        {
            _asyncPeripheralsChecker = asyncPeripheralsChecker;
        }

        public bool CanHandle(ConnectionRoute route) => route == ConnectionRoute.ClassicWithAudio;

        public static void RecordPendingProfileRestore(ulong address, Guid profile)
        {
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(PendingProfilesRegistryPath))
                {
                    key?.SetValue($"{address:X12}_{profile}", 1, RegistryValueKind.DWord);
                }
            }
            catch { }
        }

        public static void ClearPendingProfileRestore(ulong address, Guid profile)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(PendingProfilesRegistryPath, true))
                {
                    key?.DeleteValue($"{address:X12}_{profile}", false);
                }
            }
            catch { }
        }

        private static bool IsRadioCurrentlyOn(IRadioService radioService)
        {
            if (radioService != null)
            {
                if (radioService.UserRequestedAdapterOff) return false;
                var radio = radioService.BluetoothRadio;
                var state = RadioService.TryGetRadioState(radio);
                if (radio != null && state != RadioState.Unknown)
                {
                    return state == RadioState.On;
                }
            }

            try
            {
                var primary = BluetoothRadio.Default;
                return primary != null && primary.Mode != RadioMode.PowerOff;
            }
            catch
            {
                return radioService != null && !radioService.UserRequestedAdapterOff;
            }
        }

        private static bool TryVerifyAndRestoreProfile(
            BluetoothDeviceInfo device,
            ulong address,
            Guid profile,
            string deviceName,
            IRadioService radioService)
        {
            if (device == null) return false;

            if (!IsRadioCurrentlyOn(radioService))
            {
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Warning, $"  SetServiceState({profile}, true) skipped while Bluetooth radio is OFF (keeping pending restore marker for '{deviceName}').");
                return false;
            }

            try
            {
                device.SetServiceState(profile, true);
                if (!IsRadioCurrentlyOn(radioService))
                {
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Warning, $"  Bluetooth radio turned OFF during SetServiceState({profile}, true) restore (keeping pending restore marker for '{deviceName}').");
                    return false;
                }

                try { device.Refresh(); } catch { }
                var installed = device.InstalledServices;
                bool isEnabled = installed != null && installed.Contains(profile);
                if (isEnabled)
                {
                    ClearPendingProfileRestore(address, profile);
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  SetServiceState({profile}, true) restored and verified for '{deviceName}'");
                    return true;
                }

                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Warning, $"  SetServiceState({profile}, true) completed for '{deviceName}', but profile is not yet in InstalledServices (keeping pending restore marker).");
                return false;
            }
            catch (Exception ex)
            {
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Warning, $"  SetServiceState({profile}, true) cleanup note (keeping pending restore marker): {ex.Message}");
                return false;
            }
        }

        public static void RecoverPendingProfileRestores(IRadioService radioService = null, ulong? filterAddress = null)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(PendingProfilesRegistryPath, true))
                {
                    if (key == null) return;
                    string[] names = key.GetValueNames();
                    if (names == null || names.Length == 0) return;

                    if (!IsRadioCurrentlyOn(radioService))
                    {
                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"RecoverPendingProfileRestores: {names.Length} marker(s) waiting for Bluetooth radio ON.");
                        return;
                    }

                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"Recovery: Checking {names.Length} pending profile restore marker(s)...");
                    using (var client = new BluetoothClient())
                    {
                        var paired = client.PairedDevices;
                        if (paired == null) return;
                        foreach (string name in names)
                        {
                            bool shouldDelete = false;
                            try
                            {
                                var parts = name.Split('_');
                                if (parts.Length == 2 &&
                                    ulong.TryParse(parts[0], System.Globalization.NumberStyles.HexNumber, null, out ulong addr) &&
                                    Guid.TryParse(parts[1], out Guid profile))
                                {
                                    if (filterAddress.HasValue && addr != filterAddress.Value)
                                    {
                                        continue;
                                    }

                                    var dev = paired?.FirstOrDefault(d => d.DeviceAddress.ToUInt64() == addr);
                                    if (dev != null)
                                    {
                                        if (!IsRadioCurrentlyOn(radioService))
                                        {
                                            break;
                                        }

                                        try { dev.Refresh(); } catch { }
                                        var installedBefore = dev.InstalledServices;
                                        if (installedBefore != null && installedBefore.Contains(profile))
                                        {
                                            shouldDelete = true;
                                            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  Recovery: service {profile} already active on '{dev.DeviceName}' ({addr:X12}).");
                                        }
                                        else
                                        {
                                            dev.SetServiceState(profile, true);
                                            if (IsRadioCurrentlyOn(radioService))
                                            {
                                                try { dev.Refresh(); } catch { }
                                                var installedAfter = dev.InstalledServices;
                                                if (installedAfter != null && installedAfter.Contains(profile))
                                                {
                                                    shouldDelete = true;
                                                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"  Recovery: Restored service {profile} on device '{dev.DeviceName}' ({addr:X12})");
                                                }
                                            }
                                        }
                                    }
                                    else
                                    {
                                        shouldDelete = true;
                                    }
                                }
                                else
                                {
                                    shouldDelete = true;
                                }
                            }
                            catch (Exception ex)
                            {
                                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Warning, $"  Recovery exception for {name}: {ex.Message}");
                            }
                            finally
                            {
                                if (shouldDelete)
                                {
                                    try { key.DeleteValue(name, false); } catch { }
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Error, $"RecoverPendingProfileRestores exception: {ex.Message}");
            }
        }

        public static async Task WakeBasebandLinkAsync(ulong address, CancellationToken ct)
        {
            BluetoothDevice winRtDevice = null;
            try
            {
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"  Waking baseband link for {address:X12} via WinRT uncached RFCOMM discovery...");
                using (var timeoutCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(4500)))
                using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token))
                {
                    winRtDevice = await BluetoothDevice.FromBluetoothAddressAsync(address)
                        .AsTask(linkedCts.Token).ConfigureAwait(false);

                    if (winRtDevice != null)
                    {
                        var rfcommResult = await winRtDevice.GetRfcommServicesAsync(BluetoothCacheMode.Uncached)
                            .AsTask(linkedCts.Token).ConfigureAwait(false);
                        try
                        {
                            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  WinRT RFCOMM wake completed. Found {rfcommResult?.Services?.Count ?? 0} service(s), Error={rfcommResult?.Error}");
                        }
                        finally
                        {
                            if (rfcommResult?.Services != null)
                            {
                                foreach (var svc in rfcommResult.Services)
                                {
                                    try { svc.Dispose(); } catch { }
                                }
                            }
                        }
                    }
                    else
                    {
                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  WinRT BluetoothDevice was null for address {address:X12}.");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, "  WinRT baseband link wake timed out (4.5s) or was cancelled; proceeding with connection.");
            }
            catch (Exception ex)
            {
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  WinRT baseband link wake exception: {ex.Message}; proceeding with connection.");
            }
            finally
            {
                try { winRtDevice?.Dispose(); } catch { }
            }
        }

        private static IConnector AsConnector(object obj)
        {
            if (obj == null) return null;
            if (obj is IConnector conn) return conn;

            IntPtr pUnk = IntPtr.Zero;
            IntPtr pConn = IntPtr.Zero;
            try
            {
                pUnk = Marshal.GetIUnknownForObject(obj);
                Guid iid = typeof(IConnector).GUID;
                if (Marshal.QueryInterface(pUnk, ref iid, out pConn) == 0 && pConn != IntPtr.Zero)
                {
                    return (IConnector)Marshal.GetObjectForIUnknown(pConn);
                }
            }
            catch { }
            finally
            {
                if (pConn != IntPtr.Zero) Marshal.Release(pConn);
                if (pUnk != IntPtr.Zero) Marshal.Release(pUnk);
            }
            return null;
        }

        private static IPart AsPart(object obj)
        {
            if (obj == null) return null;
            if (obj is IPart part) return part;

            IntPtr pUnk = IntPtr.Zero;
            IntPtr pPart = IntPtr.Zero;
            try
            {
                pUnk = Marshal.GetIUnknownForObject(obj);
                Guid iid = typeof(IPart).GUID;
                if (Marshal.QueryInterface(pUnk, ref iid, out pPart) == 0 && pPart != IntPtr.Zero)
                {
                    return (IPart)Marshal.GetObjectForIUnknown(pPart);
                }
            }
            catch { }
            finally
            {
                if (pPart != IntPtr.Zero) Marshal.Release(pPart);
                if (pUnk != IntPtr.Zero) Marshal.Release(pUnk);
            }
            return null;
        }

        private static readonly HashSet<string> _knownBtAudioEndpointSuffixTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "stereo", "hands", "free", "ag", "audio", "a2dp", "hfp", "hsp", "headset", "headphones", "avrcp", "transport", "le", "mono"
        };

        private static readonly Regex _embeddedBtMacRegex = new Regex(@"(?:&|dev_)([0-9A-Fa-f]{12})(?:_|#|\\|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        internal static bool IsFriendlyNameMatch(string friendlyName, string deviceName)
        {
            if (string.IsNullOrWhiteSpace(friendlyName) || string.IsNullOrWhiteSpace(deviceName))
                return false;

            if (string.Equals(friendlyName, deviceName, StringComparison.OrdinalIgnoreCase))
                return true;

            int searchStart = 0;
            while (searchStart < friendlyName.Length)
            {
                int idx = friendlyName.IndexOf(deviceName, searchStart, StringComparison.OrdinalIgnoreCase);
                if (idx < 0)
                    break;

                bool validPrefix = idx == 0 ||
                                   friendlyName[idx - 1] == '(' ||
                                   (idx >= 2 && friendlyName[idx - 2] == '-' && friendlyName[idx - 1] == ' ');

                if (validPrefix)
                {
                    int end = idx + deviceName.Length;
                    if (end == friendlyName.Length || friendlyName[end] == ')')
                    {
                        return true;
                    }

                    if (friendlyName[end] == ' ')
                    {
                        int closeParen = friendlyName.IndexOf(')', end + 1);
                        string suffix = closeParen >= 0
                            ? friendlyName.Substring(end + 1, closeParen - (end + 1))
                            : friendlyName.Substring(end + 1);

                        var tokens = suffix.Split(new[] { ' ', '-' }, StringSplitOptions.RemoveEmptyEntries);
                        if (tokens.Length > 0 && tokens.All(t => _knownBtAudioEndpointSuffixTokens.Contains(t)))
                        {
                            return true;
                        }
                    }
                }

                searchStart = idx + 1;
            }

            return false;
        }

        internal static bool IsBluetoothAdapterForAddress(string adapterDeviceId, string addrHex12)
        {
            if (string.IsNullOrWhiteSpace(adapterDeviceId))
                return false;

            if (!string.IsNullOrWhiteSpace(addrHex12) &&
                adapterDeviceId.IndexOf(addrHex12, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            var matches = _embeddedBtMacRegex.Matches(adapterDeviceId);
            if (matches.Count > 0)
            {
                for (int i = 0; i < matches.Count; i++)
                {
                    if (string.Equals(matches[i].Groups[1].Value, addrHex12, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                return false;
            }

            return adapterDeviceId.IndexOf("BTH", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   adapterDeviceId.IndexOf("BLUETOOTH", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool TryMatchBluetoothAudioEndpoint(
            IMMDevice endpoint,
            string addrHex12,
            string deviceName,
            out string endpointId,
            out bool matchedByAddress,
            out bool matchedByName)
        {
            endpointId = null;
            matchedByAddress = false;
            matchedByName = false;

            if (endpoint.GetId(out endpointId) == 0 && !string.IsNullOrEmpty(endpointId))
            {
                string idUpper = endpointId.ToUpperInvariant();
                if (idUpper.Contains(addrHex12))
                {
                    matchedByAddress = true;
                }
            }

            IPropertyStore propStore = null;
            try
            {
                if (endpoint.OpenPropertyStore(STGM_READ, out propStore) == 0 && propStore != null)
                {
                    var keyBtAddr = new PROPERTYKEY(new Guid("2BD67D8B-8BEB-48D5-87E0-6CDA3428040A"), 1);
                    PROPVARIANT pv;
                    if (propStore.GetValue(ref keyBtAddr, out pv) == 0)
                    {
                        try
                        {
                            if (pv.vt == 31 && pv.pwszVal != IntPtr.Zero)
                            {
                                string btAddrProp = Marshal.PtrToStringUni(pv.pwszVal);
                                if (!string.IsNullOrEmpty(btAddrProp))
                                {
                                    string clean = btAddrProp.Replace(":", "").Replace("-", "").ToUpperInvariant();
                                    if (clean.Contains(addrHex12))
                                    {
                                        matchedByAddress = true;
                                    }
                                }
                            }
                        }
                        finally
                        {
                            NativeMethods.PropVariantClear(ref pv);
                        }
                    }

                    if (!matchedByAddress && !string.IsNullOrWhiteSpace(deviceName))
                    {
                        var keyFriendlyName = new PROPERTYKEY(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);
                        if (propStore.GetValue(ref keyFriendlyName, out pv) == 0)
                        {
                            try
                            {
                                if (pv.vt == 31 && pv.pwszVal != IntPtr.Zero)
                                {
                                    string fn = Marshal.PtrToStringUni(pv.pwszVal);
                                    if (IsFriendlyNameMatch(fn, deviceName))
                                    {
                                        matchedByName = true;
                                    }
                                }
                            }
                            finally
                            {
                                NativeMethods.PropVariantClear(ref pv);
                            }
                        }
                    }
                }
            }
            finally
            {
                if (propStore != null) Marshal.ReleaseComObject(propStore);
            }

            return matchedByAddress || matchedByName;
        }

        private static bool InspectBluetoothAudioAdapter(
            IMMDevice endpoint,
            string endpointId,
            string addrHex12,
            bool logDiagnostics,
            Action<IPart, string> onBluetoothAdapter)
        {
            Guid iidTopology = typeof(IDeviceTopology).GUID;
            object topologyObj = null;
            int hrTopology = endpoint.Activate(ref iidTopology, CLSCTX_ALL, IntPtr.Zero, out topologyObj);
            if (logDiagnostics)
            {
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  CoreAudio: endpoint.Activate(IDeviceTopology) returned hr=0x{hrTopology:X8}");
            }
            if (hrTopology != 0 || topologyObj == null)
            {
                return false;
            }

            IDeviceTopology endpointTopology = topologyObj as IDeviceTopology;
            if (endpointTopology == null)
            {
                Marshal.ReleaseComObject(topologyObj);
                return false;
            }

            try
            {
                uint connectorCount = 0;
                int hrConnCount = endpointTopology.GetConnectorCount(out connectorCount);
                if (logDiagnostics)
                {
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  CoreAudio: endpointTopology.GetConnectorCount returned hr=0x{hrConnCount:X8}, count={connectorCount}");
                }
                if (hrConnCount != 0 || connectorCount == 0)
                {
                    if (logDiagnostics)
                    {
                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  CoreAudio: Endpoint '{endpointId}' has 0 connectors; skipping.");
                    }
                    return false;
                }

                object endpointConnectorObj = null;
                int hrGetConn = endpointTopology.GetConnector(0, out endpointConnectorObj);
                if (logDiagnostics)
                {
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  CoreAudio: endpointTopology.GetConnector(0) returned hr=0x{hrGetConn:X8}");
                }
                if (hrGetConn != 0 || endpointConnectorObj == null)
                {
                    if (logDiagnostics)
                    {
                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  CoreAudio: Endpoint '{endpointId}' GetConnector(0) failed; skipping.");
                    }
                    return false;
                }

                try
                {
                    IConnector endpointConnector = AsConnector(endpointConnectorObj);
                    if (endpointConnector == null)
                    {
                        if (logDiagnostics)
                        {
                            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  CoreAudio: Endpoint '{endpointId}' connector 0 does not implement IConnector; skipping.");
                        }
                        return false;
                    }

                    object adapterConnectorObj = null;
                    int hrGetConnectedTo = endpointConnector.GetConnectedTo(out adapterConnectorObj);
                    if (logDiagnostics)
                    {
                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  CoreAudio: endpointConnector.GetConnectedTo returned hr=0x{hrGetConnectedTo:X8}");
                    }
                    if (hrGetConnectedTo != 0 || adapterConnectorObj == null)
                    {
                        if (logDiagnostics)
                        {
                            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  CoreAudio: Endpoint '{endpointId}' connector is not connected to an adapter; skipping.");
                        }
                        return false;
                    }

                    try
                    {
                        IPart adapterPart = AsPart(adapterConnectorObj);
                        if (adapterPart == null)
                        {
                            if (logDiagnostics)
                            {
                                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, "  CoreAudio: Connected adapter object does not implement IPart; skipping.");
                            }
                            return false;
                        }

                        IDeviceTopology adapterTopology = null;
                        int hrAdapterTopo = adapterPart.GetTopologyObject(out adapterTopology);
                        if (logDiagnostics)
                        {
                            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  CoreAudio: adapterPart.GetTopologyObject returned hr=0x{hrAdapterTopo:X8}");
                        }
                        if (hrAdapterTopo != 0 || adapterTopology == null)
                        {
                            if (logDiagnostics)
                            {
                                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, "  CoreAudio: GetTopologyObject failed on adapter part; skipping.");
                            }
                            return false;
                        }

                        try
                        {
                            string adapterDeviceId = null;
                            int hrDeviceId = adapterTopology.GetDeviceId(out adapterDeviceId);
                            if (logDiagnostics)
                            {
                                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  CoreAudio: adapterTopology.GetDeviceId returned hr=0x{hrDeviceId:X8}, adapterDeviceId='{adapterDeviceId}'");
                            }
                            if (hrDeviceId != 0 || string.IsNullOrEmpty(adapterDeviceId))
                            {
                                return false;
                            }

                            bool isBtAdapter = IsBluetoothAdapterForAddress(adapterDeviceId, addrHex12);
                            if (!isBtAdapter)
                            {
                                if (logDiagnostics)
                                {
                                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  CoreAudio: Skipping non-Bluetooth adapter '{adapterDeviceId}' for endpoint '{endpointId}'");
                                }
                                return false;
                            }

                            onBluetoothAdapter?.Invoke(adapterPart, adapterDeviceId);
                            return true;
                        }
                        finally
                        {
                            if (adapterTopology != null) Marshal.ReleaseComObject(adapterTopology);
                        }
                    }
                    finally
                    {
                        if (adapterConnectorObj != null) Marshal.ReleaseComObject(adapterConnectorObj);
                    }
                }
                finally
                {
                    if (endpointConnectorObj != null) Marshal.ReleaseComObject(endpointConnectorObj);
                }
            }
            finally
            {
                if (endpointTopology != null) Marshal.ReleaseComObject(endpointTopology);
            }
        }

        internal static BtAudioEndpointState GetBluetoothAudioEndpointState(ulong address, string deviceName)
        {
            if (address == 0) return BtAudioEndpointState.NoConnectableEndpoints;

            IMMDeviceEnumerator enumerator = null;
            IMMDeviceCollection collection = null;
            try
            {
                enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
                if (enumerator == null) return BtAudioEndpointState.NoConnectableEndpoints;

                int hr = enumerator.EnumAudioEndpoints(EDataFlow_eAll, DEVICE_STATEMASK_ALL, out collection);
                if (hr != 0 || collection == null) return BtAudioEndpointState.NoConnectableEndpoints;

                uint count = 0;
                collection.GetCount(out count);
                string addrHex12 = address.ToString("X12").ToUpperInvariant();
                bool hasUnplugged = false;

                for (uint i = 0; i < count; i++)
                {
                    IMMDevice endpoint = null;
                    try
                    {
                        if (collection.Item(i, out endpoint) != 0 || endpoint == null) continue;

                        if (!TryMatchBluetoothAudioEndpoint(endpoint, addrHex12, deviceName, out string endpointId, out bool matchedByAddress, out _))
                        {
                            continue;
                        }

                        uint state = 0;
                        if (endpoint.GetState(out state) != 0) continue;
                        if (state != DEVICE_STATE_ACTIVE && state != DEVICE_STATE_UNPLUGGED) continue;

                        bool isBt = matchedByAddress || InspectBluetoothAudioAdapter(endpoint, endpointId, addrHex12, logDiagnostics: false, onBluetoothAdapter: null);
                        if (!isBt) continue;

                        if (state == DEVICE_STATE_ACTIVE)
                        {
                            return BtAudioEndpointState.Active;
                        }

                        hasUnplugged = true;
                    }
                    catch
                    {
                    }
                    finally
                    {
                        if (endpoint != null) Marshal.ReleaseComObject(endpoint);
                    }
                }

                return hasUnplugged ? BtAudioEndpointState.UnpluggedOnly : BtAudioEndpointState.NoConnectableEndpoints;
            }
            catch
            {
                return BtAudioEndpointState.NoConnectableEndpoints;
            }
            finally
            {
                if (collection != null) { try { Marshal.ReleaseComObject(collection); } catch { } }
                if (enumerator != null) { try { Marshal.ReleaseComObject(enumerator); } catch { } }
            }
        }

        public static bool TrySendCoreAudioBtCommand(ulong address, string deviceName, bool connect)
        {
            if (address == 0) return false;

            if (CoreAudioCircuitBreakerOpen)
            {
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Warning, "  CoreAudio: Circuit breaker is OPEN (skipping Core Audio for this session due to repeated timeouts).");
                return false;
            }

            IMMDeviceEnumerator enumerator = null;
            IMMDeviceCollection collection = null;
            try
            {
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"  CoreAudio: Attempting {(connect ? "reconnect" : "disconnect")} via IKsControl for {address:X12} ('{deviceName}')...");
                enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
                if (enumerator == null) return false;

                int hr = enumerator.EnumAudioEndpoints(EDataFlow_eAll, DEVICE_STATEMASK_ALL, out collection);
                if (hr != 0 || collection == null)
                {
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Warning, $"  CoreAudio: EnumAudioEndpoints failed with hr=0x{hr:X8}");
                    return false;
                }

                uint count = 0;
                collection.GetCount(out count);
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  CoreAudio: Found {count} audio endpoint(s)");

                string addrHex12 = address.ToString("X12").ToUpperInvariant();
                bool anyTriggered = false;
                var attemptedAdapters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                for (uint i = 0; i < count; i++)
                {
                    if (CoreAudioCircuitBreakerOpen)
                    {
                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Warning, "  CoreAudio: Circuit breaker opened during endpoint enumeration; stopping remaining endpoints.");
                        break;
                    }

                    IMMDevice endpoint = null;
                    try
                    {
                        int hrItem = collection.Item(i, out endpoint);
                        if (hrItem != 0 || endpoint == null) continue;

                        if (!TryMatchBluetoothAudioEndpoint(endpoint, addrHex12, deviceName, out string endpointId, out bool matchedByAddress, out bool matchedByName))
                        {
                            continue;
                        }

                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"  CoreAudio: Endpoint matched: '{endpointId}' (byAddress={matchedByAddress}, byName={matchedByName})");

                        InspectBluetoothAudioAdapter(endpoint, endpointId, addrHex12, logDiagnostics: true, (adapterPart, adapterDeviceId) =>
                        {
                            if (!attemptedAdapters.Add(adapterDeviceId))
                            {
                                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  CoreAudio: Skipping already attempted adapter '{adapterDeviceId}' for endpoint '{endpointId}'");
                                return;
                            }

                            Guid iidKsControl = typeof(IKsControl).GUID;
                            object ksControlObj = null;
                            IKsControl ksControl = null;

                            int hrPartActivate = adapterPart.Activate(CLSCTX_ALL, ref iidKsControl, out ksControlObj);
                            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  CoreAudio: adapterPart.Activate(IKsControl) returned hr=0x{hrPartActivate:X8}");
                            if (hrPartActivate == 0 && ksControlObj != null)
                            {
                                ksControl = ksControlObj as IKsControl;
                                if (ksControl == null)
                                {
                                    Marshal.ReleaseComObject(ksControlObj);
                                    ksControlObj = null;
                                }
                            }

                            IMMDevice adapterDevice = null;
                            try
                            {
                                if (ksControl == null)
                                {
                                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  CoreAudio: Attempting optional GetDevice('{adapterDeviceId}')...");
                                    int hrGetDevice = enumerator.GetDevice(adapterDeviceId, out adapterDevice);
                                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  CoreAudio: enumerator.GetDevice('{adapterDeviceId}') returned hr=0x{hrGetDevice:X8}");
                                    if (hrGetDevice == 0 && adapterDevice != null)
                                    {
                                        int hrDeviceActivate = adapterDevice.Activate(ref iidKsControl, CLSCTX_ALL, IntPtr.Zero, out ksControlObj);
                                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  CoreAudio: adapterDevice.Activate(IKsControl) returned hr=0x{hrDeviceActivate:X8}");
                                        if (hrDeviceActivate == 0 && ksControlObj != null)
                                        {
                                            ksControl = ksControlObj as IKsControl;
                                            if (ksControl == null)
                                            {
                                                Marshal.ReleaseComObject(ksControlObj);
                                                ksControlObj = null;
                                            }
                                        }
                                    }
                                }

                                if (ksControl != null)
                                {
                                    if (ExecuteKsPropertyWithWatchdog(ksControl, connect, adapterDeviceId))
                                    {
                                        anyTriggered = true;
                                    }
                                }
                            }
                            finally
                            {
                                if (adapterDevice != null)
                                {
                                    try { Marshal.ReleaseComObject(adapterDevice); } catch { }
                                }
                            }
                        });
                    }
                    catch (Exception ex)
                    {
                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Error, $"  CoreAudio endpoint loop exception: {ex.Message}");
                    }
                    finally
                    {
                        if (endpoint != null) Marshal.ReleaseComObject(endpoint);
                    }
                }

                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"  CoreAudio: Completed. anyTriggered={anyTriggered}");
                return anyTriggered;
            }
            catch (Exception ex)
            {
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Error, $"  CoreAudio outer exception: {ex.Message}");
                return false;
            }
            finally
            {
                if (collection != null) { try { Marshal.ReleaseComObject(collection); } catch { } }
                if (enumerator != null) { try { Marshal.ReleaseComObject(enumerator); } catch { } }
            }
        }

        internal static bool ExecuteKsPropertyWithWatchdog(IKsControl ksControl, bool connect, string adapterDeviceId)
        {
            if (CoreAudioCircuitBreakerOpen)
            {
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Warning, $"  CoreAudio: Circuit breaker is OPEN. Skipping KsProperty({(connect ? "RECONNECT" : "DISCONNECT")}) on adapter '{adapterDeviceId}'.");
                if (ksControl != null)
                {
                    try { Marshal.ReleaseComObject(ksControl); } catch { }
                }
                return false;
            }

            var ksProp = new KSIDENTIFIER
            {
                Set = KSPROPSETID_BtAudio,
                Id = connect ? KSPROPERTY_ONESHOT_RECONNECT : KSPROPERTY_ONESHOT_DISCONNECT,
                Flags = KSPROPERTY_TYPE_GET
            };

            int ksHr = -1;
            var doneEvent = new ManualResetEventSlim(false);
            var eventLock = new object();
            bool eventDisposed = false;

            var workerThread = new Thread(() =>
            {
                try
                {
                    if (KsPropertyInvoker != null)
                    {
                        ksHr = KsPropertyInvoker(ksControl, ksProp);
                    }
                    else if (ksControl != null)
                    {
                        uint bytesRet = 0;
                        ksHr = ksControl.KsProperty(ref ksProp, (uint)Marshal.SizeOf(ksProp), IntPtr.Zero, 0, out bytesRet);
                    }
                }
                catch (Exception ex)
                {
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Error, $"  CoreAudio: KsProperty thread exception: {ex.Message}");
                }
                finally
                {
                    try
                    {
                        if (ksControl != null)
                        {
                            Marshal.ReleaseComObject(ksControl);
                        }
                    }
                    catch { }
                    lock (eventLock)
                    {
                        if (!eventDisposed)
                        {
                            doneEvent.Set();
                        }
                    }
                }
            })
            {
                IsBackground = true,
                Name = "CoreAudio-KsProperty-Watchdog"
            };

            workerThread.Start();
            bool timedOut;
            try
            {
                timedOut = !doneEvent.Wait(CoreAudioWatchdogTimeoutMs);
            }
            finally
            {
                lock (eventLock)
                {
                    if (!eventDisposed)
                    {
                        eventDisposed = true;
                        try { doneEvent.Dispose(); } catch { }
                    }
                }
            }

            if (timedOut)
            {
                int timeouts = Interlocked.Increment(ref _coreAudioConsecutiveTimeouts);
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Warning, $"  CoreAudio: KsProperty({(connect ? "RECONNECT" : "DISCONNECT")}) on adapter '{adapterDeviceId}' TIMED OUT after {CoreAudioWatchdogTimeoutMs}ms. Abandoning thread (consecutive={timeouts}).");
                if (timeouts >= CoreAudioMaxConsecutiveTimeouts)
                {
                    lock (_circuitBreakerLock)
                    {
                        _coreAudioCircuitBreakerOpen = true;
                        _circuitBreakerTripUtc = DateTime.UtcNow;
                    }
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Warning, $"  CoreAudio: Circuit breaker TRIPPED OPEN after {timeouts} consecutive timeouts.");
                }
                return false;
            }
            else
            {
                Interlocked.Exchange(ref _coreAudioConsecutiveTimeouts, 0);
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  CoreAudio: KsProperty({(connect ? "RECONNECT" : "DISCONNECT")}) on adapter '{adapterDeviceId}' returned hr=0x{ksHr:X8}");
                return ksHr >= 0;
            }
        }

        private static BluetoothDeviceInfo FindPairedClassicDevice(ulong address)
        {
            using (var client = new BluetoothClient())
            {
                return client.PairedDevices?.FirstOrDefault(d => d.DeviceAddress.ToUInt64() == address);
            }
        }

        internal static bool IsAudioConnectionEstablished(
            BluetoothDeviceInfo device,
            ulong address,
            string targetDeviceName,
            out BtAudioEndpointState audioState)
        {
            device.Refresh();
            audioState = GetBluetoothAudioEndpointState(address, targetDeviceName);
            if (audioState == BtAudioEndpointState.Active)
            {
                return true;
            }
            return device.Connected && audioState != BtAudioEndpointState.UnpluggedOnly;
        }

        private async Task<bool> CycleSingleProfileAndVerifyAsync(
            BluetoothDeviceInfo device,
            ulong address,
            string targetDeviceName,
            Guid profile,
            CancellationToken ct)
        {
            if (ct.IsCancellationRequested || !IsRadioCurrentlyOn(_radioService))
            {
                return false;
            }

            bool disabledProfile = false;
            try
            {
                try
                {
                    RecordPendingProfileRestore(address, profile);
                    device.SetServiceState(profile, false);
                    disabledProfile = true;
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  SetServiceState({profile}, false) succeeded for '{targetDeviceName}'");
                }
                catch (Exception ex)
                {
                    ClearPendingProfileRestore(address, profile);
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  SetServiceState({profile}, false) note: {ex.Message}");
                    return false;
                }

                await Task.Delay(200, ct).ConfigureAwait(false);
            }
            finally
            {
                if (disabledProfile)
                {
                    TryVerifyAndRestoreProfile(device, address, profile, targetDeviceName, _radioService);
                }
            }

            ct.ThrowIfCancellationRequested();

            await Task.Delay(300, ct).ConfigureAwait(false);

            for (int attempt = 1; attempt <= 5; attempt++)
            {
                try
                {
                    if (attempt > 1) await Task.Delay(500, ct).ConfigureAwait(false);
                    bool cycleConnected = IsAudioConnectionEstablished(device, address, targetDeviceName, out var cycleAudioState);
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  Connection verify attempt {attempt}/5 (profile={profile}): Connected={device.Connected}, AudioEndpointState={cycleAudioState}");
                    if (cycleConnected)
                    {
                        return true;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  Connection verify attempt {attempt} exception: {ex.Message}");
                }
            }

            return false;
        }

        public async Task<DeviceOperationResult> ConnectAsync(ulong address, string name, CancellationToken ct)
        {
            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"  ClassicAudioConnectionStrategy.ConnectAsync called for {address:X12}");
            if (ct.IsCancellationRequested) return DeviceOperationResult.Cancelled();

            return await Task.Run(async () =>
            {
                try
                {
                    ct.ThrowIfCancellationRequested();

                    RecoverPendingProfileRestores(_radioService, address);

                    var device = FindPairedClassicDevice(address);
                    if (device == null)
                    {
                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Warning, $"  ClassicAudio: device {address:X12} not found in PairedDevices.");
                        return DeviceOperationResult.DeviceNotFound($"Classic device {address:X12} not found in PairedDevices.");
                    }

                    string targetDeviceName = device.DeviceName ?? (name ?? "Audio Device");
                    device.Refresh();
                    if (IsAudioConnectionEstablished(device, address, targetDeviceName, out _))
                    {
                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"  ClassicAudio: '{targetDeviceName}' is already connected.");
                        return DeviceOperationResult.AlreadyConnected($"'{targetDeviceName}' is already connected.");
                    }

                    // Step 2: Wake baseband link
                    if (BluetoothManager.EnableStepWake)
                    {
                        var swWake = Stopwatch.StartNew();
                        await WakeBasebandLinkAsync(address, ct).ConfigureAwait(false);
                        swWake.Stop();
                        ct.ThrowIfCancellationRequested();

                        bool wakeConnected = IsAudioConnectionEstablished(device, address, targetDeviceName, out var wakeAudioState);
                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  [Step 2: Wake] elapsed={swWake.ElapsedMilliseconds}ms, Connected={device.Connected}, AudioEndpointState={wakeAudioState}");
                        if (wakeConnected)
                        {
                            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"  '{targetDeviceName}' connected after baseband wake in {swWake.ElapsedMilliseconds}ms.");
                            await ConnectionService.SchedulePostConnectBatteryQueryAsync(address, targetDeviceName, _batteryService, ct).ConfigureAwait(false);
                            return DeviceOperationResult.Succeeded($"'{targetDeviceName}' connected after baseband wake in {swWake.ElapsedMilliseconds}ms.");
                        }
                        if (device.Connected && wakeAudioState == BtAudioEndpointState.UnpluggedOnly)
                        {
                            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"  [Step 2: Wake] Baseband ACL link opened for '{targetDeviceName}', but audio endpoints remain unplugged; proceeding to CoreAudio reconnect.");
                        }
                    }

                    // Step 3: Best-effort Windows Core Audio (IKsControl)
                    if (BluetoothManager.EnableStepCoreAudio)
                    {
                        ct.ThrowIfCancellationRequested();
                        var swCore = Stopwatch.StartNew();
                        bool coreAudioTriggered = TrySendCoreAudioBtCommand(address, targetDeviceName, connect: true);
                        swCore.Stop();
                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  [Step 3: CoreAudio] triggered={coreAudioTriggered}, elapsed={swCore.ElapsedMilliseconds}ms");

                        if (coreAudioTriggered)
                        {
                            bool retriggeredAfterAclWake = false;
                            for (int caAttempt = 1; caAttempt <= 6; caAttempt++)
                            {
                                await Task.Delay(500, ct).ConfigureAwait(false);
                                try
                                {
                                    bool caConnected = IsAudioConnectionEstablished(device, address, targetDeviceName, out var caAudioState);
                                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  CoreAudio reconnect verify attempt {caAttempt}/6: Connected={device.Connected}, AudioEndpointState={caAudioState}");
                                    if (caConnected)
                                    {
                                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"  '{targetDeviceName}' reconnected successfully via CoreAudio in {swCore.ElapsedMilliseconds}ms (attempt {caAttempt}/6).");
                                        await ConnectionService.SchedulePostConnectBatteryQueryAsync(address, targetDeviceName, _batteryService, ct).ConfigureAwait(false);
                                        return DeviceOperationResult.Succeeded($"'{targetDeviceName}' reconnected successfully via CoreAudio in {swCore.ElapsedMilliseconds}ms.");
                                    }

                                    if (device.Connected && caAudioState == BtAudioEndpointState.UnpluggedOnly && !retriggeredAfterAclWake)
                                    {
                                        retriggeredAfterAclWake = true;
                                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  CoreAudio: Baseband ACL became connected for '{targetDeviceName}'; re-sending KSPROPERTY_ONESHOT_RECONNECT.");
                                        TrySendCoreAudioBtCommand(address, targetDeviceName, connect: true);
                                    }
                                    else if (caAttempt >= 3 && !device.Connected)
                                    {
                                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  CoreAudio: No baseband link after 1.5s (AudioEndpointState={caAudioState}); falling through to ServiceCycle.");
                                        break;
                                    }
                                }
                                catch (OperationCanceledException) { throw; }
                                catch (Exception ex)
                                {
                                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  CoreAudio verify attempt {caAttempt} exception: {ex.Message}");
                                }
                            }
                        }
                    }

                    // Step 4: Sequential single-profile service state cycle (cycle A2DP first without disturbing HFP)
                    if (BluetoothManager.EnableStepServiceCycle && IsRadioCurrentlyOn(_radioService))
                    {
                        ct.ThrowIfCancellationRequested();
                        var swCycle = Stopwatch.StartNew();

                        var installedSet = new HashSet<Guid>();
                        try
                        {
                            var installed = device.InstalledServices;
                            if (installed != null)
                            {
                                foreach (var svc in installed) installedSet.Add(svc);
                            }
                        }
                        catch { }

                        var primaryProfiles = new List<Guid>();
                        if (installedSet.Contains(BluetoothService.AudioSink) || installedSet.Count == 0)
                        {
                            primaryProfiles.Add(BluetoothService.AudioSink);
                        }
                        else if (installedSet.Contains(BluetoothService.Handsfree))
                        {
                            primaryProfiles.Add(BluetoothService.Handsfree);
                        }
                        else if (installedSet.Contains(BluetoothService.Headset))
                        {
                            primaryProfiles.Add(BluetoothService.Headset);
                        }
                        else
                        {
                            primaryProfiles.Add(BluetoothService.AudioSink);
                        }

                        bool connected = false;
                        foreach (var profile in primaryProfiles)
                        {
                            if (ct.IsCancellationRequested || !IsRadioCurrentlyOn(_radioService))
                            {
                                break;
                            }

                            connected = await CycleSingleProfileAndVerifyAsync(device, address, targetDeviceName, profile, ct).ConfigureAwait(false);
                            if (connected)
                            {
                                break;
                            }
                        }

                        swCycle.Stop();
                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  [Step 4: ServiceCycle] elapsed={swCycle.ElapsedMilliseconds}ms, Connected={connected}");

                        if (connected)
                        {
                            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"  '{targetDeviceName}' connected successfully via service state cycle in {swCycle.ElapsedMilliseconds}ms.");
                            await ConnectionService.SchedulePostConnectBatteryQueryAsync(address, targetDeviceName, _batteryService, ct).ConfigureAwait(false);
                            return DeviceOperationResult.Succeeded($"'{targetDeviceName}' connected successfully via service state cycle in {swCycle.ElapsedMilliseconds}ms.");
                        }
                    }

                    // Step 6: Controlled Radio Bounce
                    if (ct.IsCancellationRequested || _radioService.UserRequestedAdapterOff)
                    {
                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, "  ConnectAsync: User requested adapter OFF or cancelled. Skipping Step 6 (Radio Bounce).");
                        return DeviceOperationResult.Cancelled("User requested adapter OFF or cancelled.");
                    }

                    if (!RadioService.AllowAutomaticRadioBounce)
                    {
                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, "  ConnectAsync: Automatic radio bounce is disabled by default. Skipping Step 6 (Radio Bounce).");
                        return DeviceOperationResult.Failed("Automatic radio bounce is disabled by default.");
                    }

                    if (_asyncPeripheralsChecker != null)
                    {
                        var periph = await _asyncPeripheralsChecker(address, ct).ConfigureAwait(false);
                        if (periph.hasPeripherals)
                        {
                            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"  ConnectAsync: Connected input peripheral '{periph.name}' ({periph.type}) detected. Skipping Step 6 (Radio Bounce).");
                            return DeviceOperationResult.PeripheralProtected($"Connected input peripheral '{periph.name}' ({periph.type}) detected. Skipping radio bounce.");
                        }
                    }

                    if (!BluetoothManager.EnableStepBounce)
                    {
                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, "  ConnectAsync: Step 6 (Radio Bounce) SKIPPED via diagnostic switch.");
                        return DeviceOperationResult.Failed("Step 6 (Radio Bounce) skipped via diagnostic switch.");
                    }

                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"  Steps 1-4 failed to connect '{targetDeviceName}'. Initiating Step 6: Controlled Radio Bounce...");
                    _progressNotifier?.Invoke(address, "Reconnecting Bluetooth...");

                    bool resetOk = await _radioService.ManualResetBluetoothAsync(ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested || _radioService.UserRequestedAdapterOff)
                    {
                        return DeviceOperationResult.Cancelled("User requested adapter OFF or cancelled during radio bounce.");
                    }
                    if (!resetOk) return DeviceOperationResult.Failed("Bluetooth radio reset failed.");

                    await Task.Delay(1500, ct).ConfigureAwait(false);

                    for (int attempt = 1; attempt <= 8; attempt++)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (_radioService.UserRequestedAdapterOff) return DeviceOperationResult.Cancelled("User requested adapter OFF during radio bounce.");
                        await Task.Delay(1000, ct).ConfigureAwait(false);

                        var bounceDevice = FindPairedClassicDevice(address);
                        if (bounceDevice != null)
                        {
                            string bounceName = bounceDevice.DeviceName ?? targetDeviceName;
                            bool bounceConnected = IsAudioConnectionEstablished(bounceDevice, address, bounceName, out var bounceAudioState);
                            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  Radio bounce verify attempt {attempt}/8: Connected={bounceDevice.Connected}, AudioEndpointState={bounceAudioState}");
                            if (bounceConnected)
                            {
                                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"  '{bounceName}' connected successfully after radio bounce on attempt {attempt}/8.");
                                await ConnectionService.SchedulePostConnectBatteryQueryAsync(address, bounceName, _batteryService, ct).ConfigureAwait(false);
                                return DeviceOperationResult.Succeeded($"'{bounceName}' connected successfully after radio bounce on attempt {attempt}/8.");
                            }
                        }
                    }

                    return DeviceOperationResult.TimedOut($"Connection timed out after radio bounce for '{targetDeviceName}'.");
                }
                catch (OperationCanceledException)
                {
                    return DeviceOperationResult.Cancelled();
                }
                catch (Exception ex)
                {
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Error, $"  ClassicAudioConnectionStrategy.ConnectAsync exception: {ex.Message}");
                    return DeviceOperationResult.Failed(ex.Message);
                }
            }).ConfigureAwait(false);
        }

        public async Task<DeviceOperationResult> DisconnectAsync(ulong address, string name, CancellationToken ct)
        {
            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"  ClassicAudioConnectionStrategy.DisconnectAsync called for {address:X12}");
            if (ct.IsCancellationRequested) return DeviceOperationResult.Cancelled();

            return await Task.Run(async () =>
            {
                try
                {
                    ct.ThrowIfCancellationRequested();
                    var device = FindPairedClassicDevice(address);
                    if (device == null)
                    {
                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Warning, $"  ClassicAudio: device {address:X12} not found in PairedDevices.");
                        return DeviceOperationResult.DeviceNotFound($"Classic device {address:X12} not found in PairedDevices.");
                    }

                    string targetName = device.DeviceName ?? (name ?? "Audio Device");
                    device.Refresh();
                    bool initiallyActiveAudio = GetBluetoothAudioEndpointState(address, targetName) == BtAudioEndpointState.Active;
                    if (!device.Connected && !initiallyActiveAudio && !await ConnectionService.IsWinRtClassicConnectedAsync(address, ct).ConfigureAwait(false))
                    {
                        _batteryService?.HandleDeviceDisconnected(address);
                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"  ClassicAudio: '{targetName}' is already disconnected.");
                        return DeviceOperationResult.AlreadyDisconnected($"'{targetName}' is already disconnected.");
                    }

                    // Step 2: Core Audio disconnect
                    if (BluetoothManager.EnableDisconnectCoreAudio)
                    {
                        try
                        {
                            var swCad = Stopwatch.StartNew();
                            bool coreAudioTriggered = TrySendCoreAudioBtCommand(address, targetName, connect: false);
                            swCad.Stop();
                            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  [Disconnect Step 2: CoreAudio] triggered={coreAudioTriggered}, elapsed={swCad.ElapsedMilliseconds}ms");
                        }
                        catch (Exception ex)
                        {
                            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  CoreAudio disconnect note: {ex.Message}");
                        }
                    }

                    // Step 3: IOCTL disconnect
                    if (BluetoothManager.EnableDisconnectIoctl)
                    {
                        try
                        {
                            var swIoctl = Stopwatch.StartNew();
                            bool ioctlSuccess = NativeMethods.DisconnectDeviceViaIoctl(address);
                            swIoctl.Stop();
                            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  [Disconnect Step 3: IOCTL] result={ioctlSuccess}, elapsed={swIoctl.ElapsedMilliseconds}ms");
                        }
                        catch (Exception ex)
                        {
                            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  Native IOCTL disconnect note: {ex.Message}");
                        }
                    }

                    // Step 4: Polling window
                    bool disconnected = false;
                    for (int attempt = 1; attempt <= 5; attempt++)
                    {
                        await Task.Delay(800, ct).ConfigureAwait(false);
                        try
                        {
                            device.Refresh();
                            bool activeAudio = GetBluetoothAudioEndpointState(address, targetName) == BtAudioEndpointState.Active;
                            bool winRtConnected = !device.Connected && !activeAudio && await ConnectionService.IsWinRtClassicConnectedAsync(address, ct).ConfigureAwait(false);
                            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  Disconnection verify attempt {attempt}/5: Connected={device.Connected}, ActiveAudio={activeAudio}, WinRtConnected={winRtConnected}");
                            if (!device.Connected && !activeAudio && !winRtConnected)
                            {
                                disconnected = true;
                                break;
                            }
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch (Exception ex)
                        {
                            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  Disconnection verify attempt {attempt} exception: {ex.Message}");
                        }
                    }

                    bool finalActiveAudio = GetBluetoothAudioEndpointState(address, targetName) == BtAudioEndpointState.Active;
                    bool finalWinRtConnected = !disconnected && !device.Connected && !finalActiveAudio && await ConnectionService.IsWinRtClassicConnectedAsync(address, ct).ConfigureAwait(false);
                    if (disconnected || (!device.Connected && !finalActiveAudio && !finalWinRtConnected))
                    {
                        _batteryService?.HandleDeviceDisconnected(address);
                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"  '{targetName}' disconnected successfully.");
                        return DeviceOperationResult.Succeeded($"'{targetName}' disconnected successfully.");
                    }

                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Warning, $"  ClassicAudio: Disconnect failed for '{targetName}'.");
                    return DeviceOperationResult.Failed($"Disconnect failed for '{targetName}'.");
                }
                catch (OperationCanceledException)
                {
                    return DeviceOperationResult.Cancelled();
                }
                catch (Exception ex)
                {
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Error, $"  ClassicAudio.DisconnectAsync exception: {ex.Message}");
                    return DeviceOperationResult.Failed(ex.Message);
                }
            }).ConfigureAwait(false);
        }
    }
}
