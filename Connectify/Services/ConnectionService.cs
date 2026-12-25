using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using InTheHand.Net.Sockets;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Radios;

namespace bluetooth_turnon.Services
{
    public sealed class ConnectionService : IConnectionService
    {
        private readonly ConcurrentDictionary<ulong, SemaphoreSlim> _deviceSemaphores = new ConcurrentDictionary<ulong, SemaphoreSlim>();
        private readonly ConcurrentDictionary<ulong, BluetoothLEDevice> _connectedBleDevices = new ConcurrentDictionary<ulong, BluetoothLEDevice>();
        private readonly ConcurrentDictionary<ulong, GattSession> _connectedBleSessions = new ConcurrentDictionary<ulong, GattSession>();

        private readonly object _deviceOpCtsLock = new object();
        private CancellationTokenSource _deviceOpCts = new CancellationTokenSource();
        private volatile bool _disposed;

        private readonly IRadioService _radioService;
        private readonly IBatteryService _batteryService;
        private IDeviceEnumerator _deviceEnumerator;

        private readonly BleConnectionStrategy _bleStrategy;
        private readonly ClassicAudioConnectionStrategy _classicAudioStrategy;
        private readonly ClassicHidConnectionStrategy _classicHidStrategy;

        public event EventHandler<DeviceOperationProgressEventArgs> OperationProgressChanged;

        public ConcurrentDictionary<ulong, BluetoothLEDevice> ConnectedBleDevices => _connectedBleDevices;
        public ConcurrentDictionary<ulong, GattSession> ConnectedBleSessions => _connectedBleSessions;

        public ConnectionService(IRadioService radioService, IBatteryService batteryService)
        {
            _radioService = radioService ?? throw new ArgumentNullException(nameof(radioService));
            _batteryService = batteryService;

            _bleStrategy = new BleConnectionStrategy(this, batteryService);
            _classicAudioStrategy = new ClassicAudioConnectionStrategy(
                radioService,
                batteryService,
                peripheralsChecker: null,
                progressNotifier: (addr, msg) => OperationProgressChanged?.Invoke(this, new DeviceOperationProgressEventArgs(addr, msg)));
            _classicAudioStrategy.SetAsyncPeripheralsChecker(async (addr, ct) =>
            {
                if (_deviceEnumerator != null)
                {
                    return await _deviceEnumerator.CheckConnectedPeripheralsAsync(addr, ct).ConfigureAwait(false);
                }
                return (false, null, BluetoothDeviceType.Unknown);
            });
            _classicHidStrategy = new ClassicHidConnectionStrategy(batteryService);
        }

        public void SetDeviceEnumerator(IDeviceEnumerator enumerator)
        {
            _deviceEnumerator = enumerator;
        }

        private SemaphoreSlim GetDeviceSemaphore(ulong address)
        {
            return _deviceSemaphores.GetOrAdd(address, _ => new SemaphoreSlim(1, 1));
        }

        private static void SafeRelease(SemaphoreSlim semaphore)
        {
            if (semaphore == null) return;
            try { semaphore.Release(); }
            catch (ObjectDisposedException) { }
            catch (SemaphoreFullException) { }
        }

        public void CancelDeviceOperations(bool userRequestedAdapterOff = false)
        {
            if (userRequestedAdapterOff && _radioService != null)
            {
                _radioService.UserRequestedAdapterOff = true;
            }
            CancellationTokenSource oldCts = null;
            lock (_deviceOpCtsLock)
            {
                if (_disposed) return;
                oldCts = _deviceOpCts;
                _deviceOpCts = new CancellationTokenSource();
            }
            try { oldCts?.Cancel(); } catch { }
            try { oldCts?.Dispose(); } catch { }
        }

        internal static async Task<bool> CheckIsBlePairedAsync(
            ulong address,
            IBatteryService batteryService,
            CancellationToken ct)
        {
            if (address == 0) return false;

            if (batteryService != null && batteryService.BatteryCache.TryGetValue(address, out var entry))
            {
                if (entry.IsClassicOnly) return false;
            }

            try
            {
                // Query paired BLE devices only; GetDeviceSelectorFromBluetoothAddress includes
                // IssueInquiry:=True, which triggers a ~30s over-the-air scan on Classic-only devices.
                string selector = BluetoothLEDevice.GetDeviceSelectorFromPairingState(true);
                using (var lookupCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500)))
                using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, lookupCts.Token))
                {
                    var devices = await Windows.Devices.Enumeration.DeviceInformation
                        .FindAllAsync(selector).AsTask(linkedCts.Token).ConfigureAwait(false);
                    if (devices != null)
                    {
                        foreach (var d in devices)
                        {
                            if (BatteryPolicy.TryExtractAddressFromBleDeviceId(d.Id) == address)
                            {
                                return true;
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"CheckIsBlePairedAsync({address:X12}) exception: {ex.Message}");
            }

            return false;
        }

        internal static async Task SchedulePostConnectBatteryQueryAsync(
            ulong address,
            string deviceName,
            IBatteryService batteryService,
            CancellationToken ct)
        {
            if (batteryService == null || address == 0 || ct.IsCancellationRequested)
            {
                return;
            }

            bool isBlePaired = false;
            try
            {
                isBlePaired = await CheckIsBlePairedAsync(address, batteryService, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }

            if (!ct.IsCancellationRequested)
            {
                batteryService.ScheduleDeferredBatteryQuery(address, deviceName, isClassicOnly: !isBlePaired, immediate: true);
            }
        }

        internal static async Task<bool> IsWinRtClassicConnectedAsync(ulong address, CancellationToken ct)
        {
            if (address == 0) return false;
            BluetoothDevice winRtClassic = null;
            try
            {
                using (var classicLookupCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1200)))
                using (var classicLinkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, classicLookupCts.Token))
                {
                    winRtClassic = await BluetoothDevice.FromBluetoothAddressAsync(address)
                        .AsTask(classicLinkedCts.Token).ConfigureAwait(false);
                }
                return winRtClassic != null && winRtClassic.ConnectionStatus == BluetoothConnectionStatus.Connected;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return false;
            }
            finally
            {
                try { winRtClassic?.Dispose(); } catch { }
            }
        }

        private static BluetoothDeviceInfo FindPairedClassicDevice(ulong address)
        {
            using (var client = new BluetoothClient())
            {
                return client.PairedDevices?.FirstOrDefault(d => d.DeviceAddress.ToUInt64() == address);
            }
        }

        private async Task<DeviceOperationResult> TryBleFallbackIfDualModeAsync(
            ulong address,
            string targetDeviceName,
            DeviceOperationResult classicResult,
            bool isBlePaired,
            bool canFallbackToBle,
            CancellationToken token)
        {
            if ((classicResult.Status == DeviceOperationStatus.Failed || classicResult.Status == DeviceOperationStatus.TimedOut)
                && canFallbackToBle
                && isBlePaired
                && !token.IsCancellationRequested
                && !_radioService.UserRequestedAdapterOff)
            {
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"  Classic connect chain did not establish connection for dual-mode device '{targetDeviceName}'. Attempting BLE fallback...");
                var bleRes = await _bleStrategy.ConnectAsync(address, targetDeviceName, token).ConfigureAwait(false);
                if (bleRes.IsSuccess) return bleRes;
            }
            return classicResult;
        }

        public void ReleaseConnectedBleHandle(ulong address)
        {
            if (_connectedBleSessions.TryRemove(address, out var session))
            {
                try { session.MaintainConnection = false; session.Dispose(); } catch { }
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  ReleaseConnectedBleHandle: released GattSession for {address:X12}");
            }

            if (_connectedBleDevices.TryRemove(address, out var dev))
            {
                try { dev?.Dispose(); } catch { }
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  ReleaseConnectedBleHandle: released handle for {address:X12}");
            }
        }

        public void ReleaseAllConnectedBleHandles(string reason)
        {
            var sessionKeys = _connectedBleSessions.Keys.ToArray();
            foreach (var addr in sessionKeys)
            {
                if (_connectedBleSessions.TryRemove(addr, out var session))
                {
                    try { session.MaintainConnection = false; session.Dispose(); } catch { }
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  ReleaseAllConnectedBleHandles ({reason}): released GattSession for {addr:X12}");
                }
            }

            var keys = _connectedBleDevices.Keys.ToArray();
            foreach (var addr in keys)
            {
                if (_connectedBleDevices.TryRemove(addr, out var dev))
                {
                    try { dev?.Dispose(); } catch { }
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  ReleaseAllConnectedBleHandles ({reason}): released handle for {addr:X12}");
                }
            }
        }

        public async Task<bool> ConnectDeviceAsync(ulong address, CancellationToken ct = default)
        {
            var res = await ConnectDeviceWithResultAsync(address, ct).ConfigureAwait(false);
            return res.IsSuccess;
        }

        public async Task<DeviceOperationResult> ConnectDeviceWithResultAsync(ulong address, CancellationToken ct = default)
        {
            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"ConnectDeviceAsync called for {address:X12}");

            if (_disposed)
            {
                return DeviceOperationResult.Cancelled("ConnectionService is disposed");
            }

            if (ct.IsCancellationRequested)
            {
                return DeviceOperationResult.Cancelled("Operation was cancelled");
            }

            CancellationTokenSource linkedCts;
            lock (_deviceOpCtsLock)
            {
                if (_disposed || _deviceOpCts == null)
                {
                    return DeviceOperationResult.Cancelled("ConnectionService is disposed");
                }
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _deviceOpCts.Token);
            }

            using (linkedCts)
            {
                var token = linkedCts.Token;

                var radio = _radioService.BluetoothRadio;
                if (radio == null || RadioService.TryGetRadioState(radio) == RadioState.Unknown)
                {
                    try
                    {
                        radio = await _radioService.GetBluetoothRadioAsync(token, forceRefresh: true).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return DeviceOperationResult.Cancelled("Cancelled while checking Bluetooth adapter");
                    }
                    catch (ObjectDisposedException)
                    {
                        return DeviceOperationResult.Cancelled("RadioService is disposed");
                    }
                }

                if (_disposed || token.IsCancellationRequested)
                {
                    return DeviceOperationResult.Cancelled("Operation was cancelled");
                }

                if (radio == null || RadioService.TryGetRadioState(radio) != RadioState.On)
                {
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Warning, $"  ConnectDeviceAsync: Bluetooth adapter is OFF or absent. Aborting connection for {address:X12}.");
                    return DeviceOperationResult.RadioOff("Bluetooth adapter is OFF or absent");
                }

                var sem = GetDeviceSemaphore(address);
                try
                {
                    await sem.WaitAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"ConnectDeviceAsync: Cancelled while waiting for lock ({address:X12})");
                    return DeviceOperationResult.Cancelled("Cancelled while waiting for lock");
                }
                catch (ObjectDisposedException)
                {
                    return DeviceOperationResult.Cancelled("ConnectionService is disposed");
                }

                try
                {
                    return await Task.Run(async () =>
                    {
                        try
                        {
                            var device = FindPairedClassicDevice(address);
                            if (device == null)
                            {
                                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"  ConnectDeviceAsync: device {address:X12} not found in Classic PairedDevices. Routing to BLE...");
                                return await _bleStrategy.ConnectAsync(address, null, token).ConfigureAwait(false);
                            }

                            string targetDeviceName = device.DeviceName;
                            device.Refresh();
                            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  device.Refresh() called for '{targetDeviceName}', initial Connected={device.Connected}");

                            bool isBlePaired = false;
                            BluetoothDeviceType bleType = BluetoothDeviceType.Unknown;
                            BluetoothLEDevice tempBle = null;
                            try
                            {
                                using (var bleLookupCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1200)))
                                using (var bleLinkedCts = CancellationTokenSource.CreateLinkedTokenSource(token, bleLookupCts.Token))
                                {
                                    tempBle = await BluetoothLEDevice.FromBluetoothAddressAsync(address)
                                        .AsTask(bleLinkedCts.Token).ConfigureAwait(false);
                                }

                                if (tempBle != null)
                                {
                                    isBlePaired = (tempBle.DeviceInformation?.Pairing?.IsPaired == true);
                                    bleType = DeviceClassifier.ClassifyByAppearance(tempBle.Appearance.Category, tempBle.Appearance.SubCategory);
                                    if (bleType == BluetoothDeviceType.Unknown)
                                    {
                                        bleType = DeviceClassifier.ClassifyByName(tempBle.Name);
                                    }
                                }
                            }
                            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                            catch { }
                            finally
                            {
                                if (tempBle != null && (!_connectedBleDevices.TryGetValue(address, out var tracked) || !ReferenceEquals(tracked, tempBle)))
                                {
                                    try { tempBle.Dispose(); } catch { }
                                }
                            }

                            int codMajor = 0;
                            int codMinor = 0;
                            bool codReadSuccess = false;
                            try
                            {
                                int cod = (int)device.ClassOfDevice.Value;
                                codMajor = (cod >> 8) & 0x1F;
                                codMinor = (cod >> 2) & 0x3F;
                                codReadSuccess = true;
                            }
                            catch { }

                            var classicType = DeviceClassifier.ClassifyByCod(codMajor, codMinor);
                            if (classicType == BluetoothDeviceType.Unknown)
                            {
                                classicType = DeviceClassifier.ClassifyByName(targetDeviceName);
                            }

                            bool isClassicPeripheral = DeviceClassifier.IsPeripheralType(classicType);
                            bool isBlePeripheral = DeviceClassifier.IsPeripheralType(bleType);
                            bool isPeripheral = isClassicPeripheral || isBlePeripheral;

                            IReadOnlyCollection<Guid> installedServices = null;
                            bool installedReadSuccess = false;
                            int installedCount = 0;
                            string installedProfilesStr = "none";
                            try
                            {
                                var installed = device.InstalledServices;
                                installedReadSuccess = true;
                                if (installed != null)
                                {
                                    installedServices = installed.ToArray();
                                    installedCount = installed.Count;
                                    installedProfilesStr = installedCount > 0
                                        ? string.Join(", ", installedServices.Select(BluetoothManager.GetProfileName))
                                        : "empty";
                                }
                            }
                            catch (Exception ex)
                            {
                                installedReadSuccess = false;
                                installedProfilesStr = $"Read error: {ex.Message}";
                                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"  Reading InstalledServices for '{targetDeviceName}' note: {ex.Message}");
                            }

                            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"  [InstalledServices] Device '{targetDeviceName}' ({address:X12}, Connected={device.Connected}): count={installedCount}, profiles=[{installedProfilesStr}]");

                            var capability = ConnectRoutingPolicy.ClassifyTransportCapability(isBlePaired, installedReadSuccess, installedServices, codMajor, codReadSuccess);
                            var route = ConnectRoutingPolicy.DetermineConnectionRoute(capability, codMajor, isPeripheral);

                            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"  [Routing Decision] Device '{targetDeviceName}' ({address:X12}): Capability={capability}, Route={route}, isBlePaired={isBlePaired}, CoDMajor=0x{codMajor:X2}, isPeripheral={isPeripheral}");

                            if (device.Connected &&
                                (route != ConnectionRoute.ClassicWithAudio ||
                                 ClassicAudioConnectionStrategy.IsAudioConnectionEstablished(device, address, targetDeviceName, out _)))
                            {
                                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"  '{targetDeviceName}' is already connected.");
                                return DeviceOperationResult.AlreadyConnected($"'{targetDeviceName}' is already connected");
                            }

                            if (route == ConnectionRoute.BleDirect)
                            {
                                return await _bleStrategy.ConnectAsync(address, targetDeviceName, token).ConfigureAwait(false);
                            }
                            else if (route == ConnectionRoute.ClassicWithHid)
                            {
                                var hidRes = await _classicHidStrategy.ConnectAsync(address, targetDeviceName, token).ConfigureAwait(false);
                                return await TryBleFallbackIfDualModeAsync(address, targetDeviceName, hidRes, isBlePaired, canFallbackToBle: true, token).ConfigureAwait(false);
                            }
                            else
                            {
                                var audioRes = await _classicAudioStrategy.ConnectAsync(address, targetDeviceName, token).ConfigureAwait(false);
                                return await TryBleFallbackIfDualModeAsync(address, targetDeviceName, audioRes, isBlePaired, canFallbackToBle: codMajor != 0x04, token).ConfigureAwait(false);
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            return DeviceOperationResult.Cancelled();
                        }
                        catch (Exception ex)
                        {
                            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Error, $"ConnectDeviceAsync inner exception: {ex.Message}");
                            return DeviceOperationResult.Failed(ex.Message);
                        }
                    }, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"ConnectDeviceAsync cancelled for {address:X12}");
                    return DeviceOperationResult.Cancelled();
                }
                finally
                {
                    _deviceEnumerator?.InvalidateDeviceSnapshotCache();
                    SafeRelease(sem);
                }
            }
        }

        public async Task<bool> DisconnectDeviceAsync(ulong address, CancellationToken ct = default)
        {
            var res = await DisconnectDeviceWithResultAsync(address, ct).ConfigureAwait(false);
            return res.IsSuccess;
        }

        public async Task<DeviceOperationResult> DisconnectDeviceWithResultAsync(ulong address, CancellationToken ct = default)
        {
            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"DisconnectDeviceAsync called for {address:X12}");

            if (_disposed)
            {
                return DeviceOperationResult.Cancelled("ConnectionService is disposed");
            }

            CancellationTokenSource linkedCts;
            lock (_deviceOpCtsLock)
            {
                if (_disposed || _deviceOpCts == null)
                {
                    return DeviceOperationResult.Cancelled("ConnectionService is disposed");
                }
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _deviceOpCts.Token);
            }

            using (linkedCts)
            {
                var token = linkedCts.Token;
                var sem = GetDeviceSemaphore(address);
                try
                {
                    await sem.WaitAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"DisconnectDeviceAsync: Cancelled while waiting for lock ({address:X12})");
                    return DeviceOperationResult.Cancelled("Cancelled while waiting for lock");
                }
                catch (ObjectDisposedException)
                {
                    return DeviceOperationResult.Cancelled("ConnectionService is disposed");
                }

                try
                {
                    return await Task.Run(async () =>
                    {
                        try
                        {
                            var device = FindPairedClassicDevice(address);
                            if (device == null)
                            {
                                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"  DisconnectDeviceAsync: device {address:X12} not found in Classic PairedDevices. Attempting BLE disconnect...");
                                return await _bleStrategy.DisconnectAsync(address, null, token).ConfigureAwait(false);
                            }

                            string targetName = device.DeviceName;
                            device.Refresh();

                            bool isPeripheral = false;
                            int codMajor = 0;
                            int codMinor = 0;
                            try
                            {
                                int cod = (int)device.ClassOfDevice.Value;
                                codMajor = (cod >> 8) & 0x1F;
                                codMinor = (cod >> 2) & 0x3F;
                            }
                            catch { }

                            var classifiedType = DeviceClassifier.ClassifyByCod(codMajor, codMinor);
                            if (classifiedType == BluetoothDeviceType.Unknown)
                            {
                                classifiedType = DeviceClassifier.ClassifyByName(targetName);
                            }
                            isPeripheral = DeviceClassifier.IsPeripheralType(classifiedType);

                            bool classicConnected = device.Connected;
                            if (!classicConnected && !isPeripheral &&
                                ClassicAudioConnectionStrategy.GetBluetoothAudioEndpointState(address, targetName) ==
                                ClassicAudioConnectionStrategy.BtAudioEndpointState.Active)
                            {
                                classicConnected = true;
                            }

                            if (!classicConnected)
                            {
                                classicConnected = await IsWinRtClassicConnectedAsync(address, token).ConfigureAwait(false);
                            }

                            if (!classicConnected)
                            {
                                bool bleStillConnected = false;
                                if (_connectedBleDevices.TryGetValue(address, out var bleHandle) && bleHandle != null)
                                {
                                    try { bleStillConnected = (bleHandle.ConnectionStatus == BluetoothConnectionStatus.Connected); }
                                    catch { }
                                }
                                if (!bleStillConnected)
                                {
                                    BluetoothLEDevice checkDev = null;
                                    try
                                    {
                                        using (var bleLookupCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1200)))
                                        using (var bleLinkedCts = CancellationTokenSource.CreateLinkedTokenSource(token, bleLookupCts.Token))
                                        {
                                            checkDev = await BluetoothLEDevice.FromBluetoothAddressAsync(address)
                                                .AsTask(bleLinkedCts.Token).ConfigureAwait(false);
                                        }

                                        if (checkDev != null)
                                            bleStillConnected = (checkDev.ConnectionStatus == BluetoothConnectionStatus.Connected);
                                    }
                                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                                    catch { }
                                    finally
                                    {
                                        if (checkDev != null && (!_connectedBleDevices.TryGetValue(address, out var tracked) || !ReferenceEquals(tracked, checkDev)))
                                        {
                                            try { checkDev.Dispose(); } catch { }
                                        }
                                    }
                                }

                                if (bleStillConnected)
                                {
                                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"  '{targetName}' is connected over BLE — routing to BLE disconnect.");
                                    return await _bleStrategy.DisconnectAsync(address, targetName, token).ConfigureAwait(false);
                                }

                                _batteryService?.HandleDeviceDisconnected(address);
                                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"  '{targetName}' is already disconnected (Classic and BLE).");
                                return DeviceOperationResult.AlreadyDisconnected($"'{targetName}' is already disconnected (Classic and BLE)");
                            }

                            ReleaseConnectedBleHandle(address);

                            DeviceOperationResult disconnectedRes;
                            if (isPeripheral)
                            {
                                disconnectedRes = await _classicHidStrategy.DisconnectAsync(address, targetName, token).ConfigureAwait(false);
                            }
                            else
                            {
                                disconnectedRes = await _classicAudioStrategy.DisconnectAsync(address, targetName, token).ConfigureAwait(false);
                            }

                            ReleaseConnectedBleHandle(address);
                            return disconnectedRes;
                        }
                        catch (OperationCanceledException)
                        {
                            return DeviceOperationResult.Cancelled();
                        }
                        catch (Exception ex)
                        {
                            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Error, $"DisconnectDeviceAsync inner exception: {ex.Message}");
                            return DeviceOperationResult.Failed(ex.Message);
                        }
                    }, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"DisconnectDeviceAsync cancelled for {address:X12}");
                    return DeviceOperationResult.Cancelled();
                }
                finally
                {
                    _deviceEnumerator?.InvalidateDeviceSnapshotCache();
                    SafeRelease(sem);
                }
            }
        }

        public async Task<DeviceOperationResult> UnpairDeviceWithResultAsync(ulong address, CancellationToken ct = default)
        {
            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"UnpairDeviceWithResultAsync called for {address:X12}");

            if (address == 0)
            {
                return DeviceOperationResult.DeviceNotFound("Invalid Bluetooth address");
            }

            if (_disposed)
            {
                return DeviceOperationResult.Cancelled("ConnectionService is disposed");
            }

            if (ct.IsCancellationRequested)
            {
                return DeviceOperationResult.Cancelled("Operation was cancelled");
            }

            CancellationTokenSource linkedCts;
            lock (_deviceOpCtsLock)
            {
                if (_disposed || _deviceOpCts == null)
                {
                    return DeviceOperationResult.Cancelled("ConnectionService is disposed");
                }
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _deviceOpCts.Token);
            }

            using (linkedCts)
            {
                var token = linkedCts.Token;
                var sem = GetDeviceSemaphore(address);
                try
                {
                    await sem.WaitAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"UnpairDeviceWithResultAsync: Cancelled while waiting for lock ({address:X12})");
                    return DeviceOperationResult.Cancelled("Cancelled while waiting for lock");
                }
                catch (ObjectDisposedException)
                {
                    return DeviceOperationResult.Cancelled("ConnectionService is disposed");
                }

                try
                {
                    ReleaseConnectedBleHandle(address);
                    _batteryService?.HandleDeviceDisconnected(address);

                    return await Task.Run(async () =>
                    {
                        bool foundAny = false;
                        bool unpairedAny = false;
                        bool alreadyUnpaired = false;
                        bool accessDenied = false;
                        bool classicUnpairedByWinRt = false;

                        try
                        {
                            // 1. WinRT BLE unpair
                            try
                            {
                                string bleSelector = BluetoothLEDevice.GetDeviceSelectorFromPairingState(true);
                                Windows.Devices.Enumeration.DeviceInformationCollection bleDevices;
                                using (var findCts = new CancellationTokenSource(TimeSpan.FromSeconds(4)))
                                using (var linkedFind = CancellationTokenSource.CreateLinkedTokenSource(token, findCts.Token))
                                {
                                    bleDevices = await Windows.Devices.Enumeration.DeviceInformation
                                        .FindAllAsync(bleSelector).AsTask(linkedFind.Token).ConfigureAwait(false);
                                }

                                if (bleDevices != null)
                                {
                                    foreach (var d in bleDevices)
                                    {
                                        token.ThrowIfCancellationRequested();
                                        if (BatteryPolicy.TryExtractAddressFromBleDeviceId(d.Id) != address) continue;

                                        foundAny = true;
                                        using (var unpairCts = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                                        using (var linkedUnpair = CancellationTokenSource.CreateLinkedTokenSource(token, unpairCts.Token))
                                        {
                                            var res = await d.Pairing.UnpairAsync().AsTask(linkedUnpair.Token).ConfigureAwait(false);
                                            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"  Unpair BLE '{d.Name}' ({address:X12}) status={res?.Status}");
                                            if (res?.Status == Windows.Devices.Enumeration.DeviceUnpairingResultStatus.Unpaired)
                                                unpairedAny = true;
                                            else if (res?.Status == Windows.Devices.Enumeration.DeviceUnpairingResultStatus.AlreadyUnpaired)
                                                alreadyUnpaired = true;
                                            else if (res?.Status == Windows.Devices.Enumeration.DeviceUnpairingResultStatus.AccessDenied)
                                                accessDenied = true;
                                        }
                                    }
                                }
                            }
                            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                            catch (UnauthorizedAccessException) { accessDenied = true; }
                            catch (Exception ex)
                            {
                                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Warning, $"  Unpair BLE note for {address:X12}: {ex.Message}");
                            }

                            // 2. WinRT Classic unpair
                            try
                            {
                                string classicSelector = BluetoothDevice.GetDeviceSelectorFromPairingState(true);
                                Windows.Devices.Enumeration.DeviceInformationCollection classicDevices;
                                using (var findCts = new CancellationTokenSource(TimeSpan.FromSeconds(4)))
                                using (var linkedFind = CancellationTokenSource.CreateLinkedTokenSource(token, findCts.Token))
                                {
                                    classicDevices = await Windows.Devices.Enumeration.DeviceInformation
                                        .FindAllAsync(classicSelector).AsTask(linkedFind.Token).ConfigureAwait(false);
                                }

                                if (classicDevices != null)
                                {
                                    foreach (var d in classicDevices)
                                    {
                                        token.ThrowIfCancellationRequested();
                                        if (DeviceEnumerator.TryExtractAddressFromClassicDeviceId(d.Id) != address) continue;

                                        foundAny = true;
                                        using (var unpairCts = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                                        using (var linkedUnpair = CancellationTokenSource.CreateLinkedTokenSource(token, unpairCts.Token))
                                        {
                                            var res = await d.Pairing.UnpairAsync().AsTask(linkedUnpair.Token).ConfigureAwait(false);
                                            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"  Unpair Classic '{d.Name}' ({address:X12}) status={res?.Status}");
                                            if (res?.Status == Windows.Devices.Enumeration.DeviceUnpairingResultStatus.Unpaired)
                                            {
                                                unpairedAny = true;
                                                classicUnpairedByWinRt = true;
                                            }
                                            else if (res?.Status == Windows.Devices.Enumeration.DeviceUnpairingResultStatus.AlreadyUnpaired)
                                            {
                                                alreadyUnpaired = true;
                                                classicUnpairedByWinRt = true;
                                            }
                                            else if (res?.Status == Windows.Devices.Enumeration.DeviceUnpairingResultStatus.AccessDenied)
                                            {
                                                accessDenied = true;
                                            }
                                        }
                                    }
                                }
                            }
                            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                            catch (UnauthorizedAccessException) { accessDenied = true; }
                            catch (Exception ex)
                            {
                                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Warning, $"  Unpair Classic WinRT note for {address:X12}: {ex.Message}");
                            }

                            // 3. 32feet.NET Classic cleanup fallback
                            if (!classicUnpairedByWinRt)
                            {
                                token.ThrowIfCancellationRequested();
                                try
                                {
                                    var classicDev = FindPairedClassicDevice(address);
                                    if (classicDev != null) foundAny = true;
                                    if (classicDev != null || !foundAny)
                                    {
                                        bool removed = InTheHand.Net.Bluetooth.BluetoothSecurity.RemoveDevice(
                                            new InTheHand.Net.BluetoothAddress(address));
                                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"  BluetoothSecurity.RemoveDevice({address:X12}) returned {removed}");
                                        if (removed) unpairedAny = true;
                                    }
                                }
                                catch (UnauthorizedAccessException) { accessDenied = true; }
                                catch (Exception ex)
                                {
                                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Warning, $"  BluetoothSecurity.RemoveDevice note for {address:X12}: {ex.Message}");
                                }
                            }

                            if (unpairedAny || alreadyUnpaired)
                            {
                                _deviceEnumerator?.EvictDeviceFromCaches(address);
                                _batteryService?.EvictDevice(address);
                            }

                            if (unpairedAny)
                            {
                                return DeviceOperationResult.Succeeded("Device unpaired successfully");
                            }
                            if (accessDenied)
                            {
                                return DeviceOperationResult.AccessDenied("Administrator permissions required to unpair");
                            }
                            if (alreadyUnpaired)
                            {
                                return DeviceOperationResult.AlreadyDisconnected("Device is already unpaired");
                            }
                            if (!foundAny)
                            {
                                return DeviceOperationResult.DeviceNotFound("Device not found in paired list");
                            }
                            return DeviceOperationResult.Failed("Failed to unpair device");
                        }
                        catch (OperationCanceledException)
                        {
                            return DeviceOperationResult.Cancelled();
                        }
                        catch (Exception ex)
                        {
                            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Error, $"UnpairDeviceWithResultAsync inner exception: {ex.Message}");
                            return DeviceOperationResult.Failed(ex.Message);
                        }
                    }, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"UnpairDeviceWithResultAsync cancelled for {address:X12}");
                    return DeviceOperationResult.Cancelled();
                }
                finally
                {
                    _deviceEnumerator?.InvalidateDeviceSnapshotCache();
                    SafeRelease(sem);
                }
            }
        }

        public void Dispose()
        {
            CancellationTokenSource ctsToDispose;
            lock (_deviceOpCtsLock)
            {
                if (_disposed) return;
                _disposed = true;
                ctsToDispose = _deviceOpCts;
                _deviceOpCts = null;
            }
            try { ctsToDispose?.Cancel(); } catch { }
            try { ctsToDispose?.Dispose(); } catch { }
            ReleaseAllConnectedBleHandles("disposing ConnectionService");
            foreach (var sem in _deviceSemaphores.Values)
            {
                try { sem.Dispose(); } catch { }
            }
            _deviceSemaphores.Clear();
        }
    }
}
