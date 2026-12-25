using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using InTheHand.Net.Sockets;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;

namespace bluetooth_turnon.Services
{
    public sealed class DeviceEnumerator : IDeviceEnumerator
    {
        private readonly IRadioService _radioService;
        private readonly IBatteryService _batteryService;
        private readonly IConnectionService _connectionService;

        private DeviceWatcher _classicWatcher;
        private DeviceWatcher _bleWatcher;
        private volatile bool _classicEnumerationComplete;
        private volatile bool _bleEnumerationComplete;
        private readonly object _watcherLifecycleLock = new object();
        private readonly object _watcherDebounceLock = new object();
        private readonly ConcurrentDictionary<ulong, (string Name, BluetoothDeviceType Type, bool IsConnected)> _cachedDevices =
            new ConcurrentDictionary<ulong, (string Name, BluetoothDeviceType Type, bool IsConnected)>();
        private readonly ConcurrentDictionary<ulong, byte> _bleAddresses = new ConcurrentDictionary<ulong, byte>();
        private readonly ConcurrentDictionary<ulong, byte> _classicConnectedAddresses = new ConcurrentDictionary<ulong, byte>();
        private readonly ConcurrentDictionary<ulong, byte> _bleConnectedAddresses = new ConcurrentDictionary<ulong, byte>();
        private System.Threading.Timer _watcherDebounceTimer;
        private readonly object _snapshotLock = new object();
        private IReadOnlyList<DeviceInfo> _cachedPairedDevicesSnapshot;
        private DateTime _lastSnapshotUtc = DateTime.MinValue;
        private Task<IReadOnlyList<DeviceInfo>> _ongoingSnapshotTask;
        private int _activeEnumerationCount;
        private readonly CancellationTokenSource _disposeCts = new CancellationTokenSource();
        private volatile bool _disposed;

        public event EventHandler DeviceConnectionChanged;

        public DeviceEnumerator(IRadioService radioService, IBatteryService batteryService, IConnectionService connectionService)
        {
            _radioService = radioService ?? throw new ArgumentNullException(nameof(radioService));
            _batteryService = batteryService;
            _connectionService = connectionService;
            _radioService.RadioTurnedOff += OnRadioTurnedOff;
        }

        private void OnRadioTurnedOff(string reason)
        {
            if (!_radioService.IsRadioBounceInProgress || _radioService.UserRequestedAdapterOff)
            {
                _cachedDevices.Clear();
                _bleAddresses.Clear();
                _classicConnectedAddresses.Clear();
                _bleConnectedAddresses.Clear();
                InvalidateDeviceSnapshotCache();
            }
        }

        public void InvalidateDeviceSnapshotCache()
        {
            lock (_snapshotLock)
            {
                _lastSnapshotUtc = DateTime.MinValue;
                _cachedPairedDevicesSnapshot = null;
                _ongoingSnapshotTask = null;
            }
        }

        public void EvictDeviceFromCaches(ulong address)
        {
            if (address == 0) return;

            _cachedDevices.TryRemove(address, out _);
            _bleAddresses.TryRemove(address, out _);
            _classicConnectedAddresses.TryRemove(address, out _);
            _bleConnectedAddresses.TryRemove(address, out _);
            InvalidateDeviceSnapshotCache();
        }

        private void TriggerDeviceConnectionChangedDebounced()
        {
            if (_disposed) return;
            lock (_watcherDebounceLock)
            {
                if (_disposed) return;
                if (_watcherDebounceTimer == null)
                {
                    _watcherDebounceTimer = new System.Threading.Timer(_ =>
                    {
                        if (!_disposed)
                        {
                            InvalidateDeviceSnapshotCache();
                            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, "DeviceWatcher: Debounce elapsed (500ms). Raising DeviceConnectionChanged.");
                            DeviceConnectionChanged?.Invoke(this, EventArgs.Empty);
                        }
                    }, null, 500, Timeout.Infinite);
                }
                else
                {
                    _watcherDebounceTimer.Change(500, Timeout.Infinite);
                }
            }
        }

        public async Task<IReadOnlyList<DeviceInfo>> GetPairedDevicesAsync(CancellationToken ct = default)
        {
            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, "GetPairedDevicesAsync called");
            if (_disposed || ct.IsCancellationRequested)
            {
                return null;
            }

            if (_radioService.IsRadioBounceInProgress)
            {
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, "GetPairedDevicesAsync: radio bounce in progress; suppressing device refresh");
                return null;
            }

            var radio = _radioService.BluetoothRadio;
            var radioState = RadioService.TryGetRadioState(radio);
            bool? state = (radio != null && radioState != RadioState.Unknown)
                ? (radioState == RadioState.On)
                : await _radioService.GetAdapterStateAsync(ct).ConfigureAwait(false);

            if (_disposed || ct.IsCancellationRequested)
            {
                return null;
            }

            if (state != true)
            {
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, "GetPairedDevicesAsync: adapter is off or absent, returning empty list");
                _cachedDevices.Clear();
                _bleAddresses.Clear();
                _classicConnectedAddresses.Clear();
                _bleConnectedAddresses.Clear();
                InvalidateDeviceSnapshotCache();
                return new List<DeviceInfo>();
            }

            Task<IReadOnlyList<DeviceInfo>> taskToAwait = null;
            lock (_snapshotLock)
            {
                if (_disposed) return null;

                if (_cachedPairedDevicesSnapshot != null && (DateTime.UtcNow - _lastSnapshotUtc).TotalMilliseconds < 750)
                {
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, "GetPairedDevicesAsync: Returning cached 750ms snapshot");
                    return _cachedPairedDevicesSnapshot;
                }

                if (_ongoingSnapshotTask != null && !_ongoingSnapshotTask.IsCompleted)
                {
                    taskToAwait = _ongoingSnapshotTask;
                }
                else
                {
                    // Run shared enumeration on the enumerator lifetime token so cancelling one caller's ct
                    // never aborts or poisons the shared snapshot for other concurrent callers.
                    _activeEnumerationCount++;
                    _ongoingSnapshotTask = EnumeratePairedDevicesCoreAsync(_disposeCts.Token);
                    taskToAwait = _ongoingSnapshotTask;
                }
            }

            try
            {
                var snapshot = await AwaitWithCancellationAsync(taskToAwait, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || _disposed)
                {
                    return null;
                }

                lock (_snapshotLock)
                {
                    if (_ongoingSnapshotTask == taskToAwait)
                    {
                        if (snapshot != null)
                        {
                            _cachedPairedDevicesSnapshot = snapshot;
                            _lastSnapshotUtc = DateTime.UtcNow;
                        }
                        _ongoingSnapshotTask = null;
                    }
                }
                return snapshot;
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (Exception)
            {
                lock (_snapshotLock)
                {
                    if (_ongoingSnapshotTask == taskToAwait)
                    {
                        _ongoingSnapshotTask = null;
                    }
                }
                return null;
            }
        }

        private static async Task<IReadOnlyList<DeviceInfo>> AwaitWithCancellationAsync(
            Task<IReadOnlyList<DeviceInfo>> task,
            CancellationToken ct)
        {
            if (!ct.CanBeCanceled)
            {
                return await task.ConfigureAwait(false);
            }

            if (ct.IsCancellationRequested)
            {
                return null;
            }

            var cancelTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (ct.Register(s => ((TaskCompletionSource<bool>)s).TrySetResult(true), cancelTcs, useSynchronizationContext: false))
            {
                var completed = await Task.WhenAny(task, cancelTcs.Task).ConfigureAwait(false);
                if (completed != task)
                {
                    return null;
                }
            }

            return await task.ConfigureAwait(false);
        }

        private int? ResolveConnectedBattery(ulong address, string name, bool isBlePaired)
        {
            if (_batteryService == null) return null;

            string addrHex = address.ToString("X12");
            int? battery = _batteryService.QueryBatteryViaPnp(addrHex);

            var cacheEntry = _batteryService.BatteryCache.GetOrAdd(address, a => new BatteryCacheEntry { Address = a });
            if (battery != null)
            {
                cacheEntry.RecordSuccess(battery.Value, name);
                return battery;
            }

            battery = cacheEntry.GetEffectiveBattery();

            if (!isBlePaired)
            {
                if (cacheEntry.Outcome != BatteryQueryOutcome.Unsupported && cacheEntry.ShouldRetry())
                {
                    _batteryService.ScheduleDeferredBatteryQuery(address, name, isClassicOnly: true, immediate: false);
                }
            }
            else if (cacheEntry.ShouldRetry())
            {
                _batteryService.ScheduleDeferredBatteryQuery(address, name, isClassicOnly: false, immediate: true);
            }

            return battery;
        }

        private async Task<IReadOnlyList<DeviceInfo>> EnumeratePairedDevicesCoreAsync(CancellationToken ct)
        {

            try
            {
                var results = await Task.Run(async () =>
                {
                    var list = new List<DeviceInfo>();
                    var disconnectedClassicAddresses = new HashSet<ulong>();
                    bool classicErrored = false;
                    bool bleErrored = false;

                    DeviceInformationCollection bleCollection = null;
                    var pairedBleAddresses = new HashSet<ulong>();
                    var winRtClassicConnected = new Dictionary<ulong, bool>();
                    Task<DeviceInformationCollection> classicAepTask = null;
                    bool classicAepAwaited = false;
                    try
                    {
                        string bleSelector = BluetoothLEDevice.GetDeviceSelectorFromPairingState(true);
                        var bleTask = DeviceInformation.FindAllAsync(
                            bleSelector,
                            new string[] { "System.Devices.Aep.IsConnected" }
                        ).AsTask(ct);

                        string classicSelector = BluetoothDevice.GetDeviceSelectorFromPairingState(true);
                        classicAepTask = DeviceInformation.FindAllAsync(
                            classicSelector,
                            new string[] { "System.Devices.Aep.IsConnected" }
                        ).AsTask(ct);

                        bleCollection = await bleTask.ConfigureAwait(false);

                        if (bleCollection != null)
                        {
                            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"GetPairedDevicesAsync: Found {bleCollection.Count} paired BLE device(s)");
                            foreach (var devInfo in bleCollection)
                            {
                                ulong parsedAddr = BatteryPolicy.TryExtractAddressFromBleDeviceId(devInfo.Id);
                                if (parsedAddr != 0)
                                    pairedBleAddresses.Add(parsedAddr);
                            }
                        }

                        try
                        {
                            using (var classicAepTimeoutCts = new CancellationTokenSource(1500))
                            {
                                var completedClassic = await Task.WhenAny(classicAepTask, Task.Delay(1500, classicAepTimeoutCts.Token)).ConfigureAwait(false);
                                if (completedClassic == classicAepTask)
                                {
                                    classicAepTimeoutCts.Cancel();
                                    classicAepAwaited = true;
                                    var classicAepCollection = await classicAepTask.ConfigureAwait(false);
                                    if (classicAepCollection != null)
                                    {
                                        foreach (var devInfo in classicAepCollection)
                                        {
                                            ulong classicAddr = TryExtractAddressFromClassicDeviceId(devInfo.Id);
                                            if (classicAddr != 0 &&
                                                devInfo.Properties.TryGetValue("System.Devices.Aep.IsConnected", out var aepConnObj) &&
                                                aepConnObj is bool aepConn)
                                            {
                                                winRtClassicConnected[classicAddr] = aepConn;
                                            }
                                        }
                                    }
                                }
                            }
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch (Exception ex)
                        {
                            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"GetPairedDevicesAsync Classic AEP check note: {ex.Message}");
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        bleErrored = true;
                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Error, $"GetPairedDevicesAsync BLE enumeration exception: {ex.Message}");
                    }
                    finally
                    {
                        if (!classicAepAwaited && classicAepTask != null)
                        {
                            _ = classicAepTask.ContinueWith(
                                t => { var _ = t.Exception; },
                                CancellationToken.None,
                                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                                TaskScheduler.Default);
                        }
                    }

                    // 1. Enumerate Classic Bluetooth paired devices
                    try
                    {
                        using (var client = new BluetoothClient())
                        {
                            var paired = client.PairedDevices;
                            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"GetPairedDevicesAsync: BluetoothClient.PairedDevices returned {paired?.Count() ?? 0} Classic device(s)");
                            if (paired != null)
                            {
                                foreach (var device in paired)
                                {
                                    ct.ThrowIfCancellationRequested();

                                    try
                                    {
                                        device.Refresh();
                                    }
                                    catch (Exception ex)
                                    {
                                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"GetPairedDevicesAsync: device.Refresh() failed for '{device.DeviceName}': {ex.Message}");
                                    }

                                    ulong address = 0;
                                    try { address = device.DeviceAddress.ToUInt64(); } catch { }
                                    if (address == 0)
                                    {
                                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"GetPairedDevicesAsync: Classic device '{device.DeviceName}' address was 0; skipping");
                                        continue;
                                    }

                                    string name = string.IsNullOrWhiteSpace(device.DeviceName)
                                        ? "Unknown Device"
                                        : device.DeviceName;

                                    int codMajor = 0;
                                    int codMinor = 0;
                                    try
                                    {
                                        int cod = (int)device.ClassOfDevice.Value;
                                        codMajor = (cod >> 8) & 0x1F;
                                        codMinor = (cod >> 2) & 0x3F;
                                    }
                                    catch { }

                                    var deviceType = DeviceClassifier.ClassifyByCod(codMajor, codMinor);
                                    if (deviceType == BluetoothDeviceType.Unknown)
                                    {
                                        deviceType = DeviceClassifier.ClassifyByName(name);
                                    }

                                    bool isConnected = device.Connected;
                                    if (!isConnected && winRtClassicConnected.TryGetValue(address, out bool aepConnected) && aepConnected)
                                    {
                                        isConnected = true;
                                    }
                                    if (!isConnected && IsAudioDeviceCategory(codMajor, deviceType))
                                    {
                                        isConnected = ClassicAudioConnectionStrategy.GetBluetoothAudioEndpointState(address, name) ==
                                                      ClassicAudioConnectionStrategy.BtAudioEndpointState.Active;
                                    }

                                    if (isConnected)
                                        _classicConnectedAddresses[address] = 0;
                                    else
                                        _classicConnectedAddresses.TryRemove(address, out _);

                                    int? battery = null;

                                    if (!isConnected)
                                    {
                                        disconnectedClassicAddresses.Add(address);
                                    }
                                    else
                                    {
                                        bool isBlePaired = address != 0 && pairedBleAddresses.Contains(address);
                                        battery = ResolveConnectedBattery(address, name, isBlePaired);
                                    }

                                    int installedCount = 0;
                                    string installedProfilesStr = "none";
                                    try
                                    {
                                        var installed = device.InstalledServices;
                                        if (installed != null)
                                        {
                                            installedCount = installed.Count;
                                            installedProfilesStr = installedCount > 0
                                                ? string.Join(", ", installed.Select(BluetoothManager.GetProfileName))
                                                : "empty";
                                        }
                                    }
                                    catch (Exception ex)
                                    {
                                        installedProfilesStr = $"Error: {ex.Message}";
                                    }

                                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"  Paired Classic device: '{name}' ({address:X12}), Connected={isConnected}, Type={deviceType}, Battery={battery?.ToString() ?? "N/A"}, InstalledServices count={installedCount} [{installedProfilesStr}]");
                                    list.Add(new DeviceInfo(name, battery, deviceType, isConnected, address));
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        classicErrored = true;
                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Error, $"GetPairedDevicesAsync Classic enumeration exception: {ex.Message}");
                    }

                    // 2. Enumerate Bluetooth LE paired devices (reusing bleCollection from single query)
                    if (bleCollection != null)
                    {
                        try
                        {
                            foreach (var devInfo in bleCollection)
                            {
                                ct.ThrowIfCancellationRequested();

                                BluetoothLEDevice bleDevice = null;
                                bool isCachedHandle = false;
                                ulong extractedAddr = BatteryPolicy.TryExtractAddressFromBleDeviceId(devInfo.Id);
                                ulong address = extractedAddr;
                                try
                                {
                                    if (_connectionService != null && extractedAddr != 0 &&
                                        _connectionService.ConnectedBleDevices.TryGetValue(extractedAddr, out var existingTracked) &&
                                        existingTracked != null)
                                    {
                                        try
                                        {
                                            var _ = existingTracked.ConnectionStatus;
                                            bleDevice = existingTracked;
                                            isCachedHandle = true;
                                        }
                                        catch (Exception)
                                        {
                                            _connectionService.ReleaseConnectedBleHandle(extractedAddr);
                                            bleDevice = null;
                                            isCachedHandle = false;
                                        }
                                    }

                                    if (bleDevice == null)
                                    {
                                        using (var lookupCts = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
                                        using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, lookupCts.Token))
                                        {
                                            bleDevice = await BluetoothLEDevice.FromIdAsync(devInfo.Id)
                                                .AsTask(linkedCts.Token).ConfigureAwait(false);
                                        }
                                    }

                                    if (bleDevice == null)
                                    {
                                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"GetPairedDevicesAsync: FromIdAsync returned null for '{devInfo.Name}' ({devInfo.Id})");
                                        continue;
                                    }

                                    address = bleDevice.BluetoothAddress;
                                    if (address == 0)
                                    {
                                        address = extractedAddr;
                                    }
                                    if (address == 0)
                                    {
                                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"GetPairedDevicesAsync: BLE device '{bleDevice.Name}' address was 0; skipping");
                                        continue;
                                    }

                                    pairedBleAddresses.Add(address);

                                    if (!isCachedHandle && _connectionService != null && _connectionService.ConnectedBleDevices.TryGetValue(address, out var cachedHandle) && cachedHandle != null)
                                    {
                                        bool cachedValid = false;
                                        try
                                        {
                                            var _ = cachedHandle.ConnectionStatus;
                                            cachedValid = true;
                                        }
                                        catch (Exception)
                                        {
                                            _connectionService.ReleaseConnectedBleHandle(address);
                                        }

                                        if (cachedValid)
                                        {
                                            if (!ReferenceEquals(bleDevice, cachedHandle))
                                            {
                                                try { bleDevice.Dispose(); } catch { }
                                            }
                                            bleDevice = cachedHandle;
                                            isCachedHandle = true;
                                        }
                                    }

                                    string name = !string.IsNullOrWhiteSpace(bleDevice.Name)
                                        ? bleDevice.Name
                                        : (!string.IsNullOrWhiteSpace(devInfo.Name) ? devInfo.Name : "Unknown BLE Device");

                                    bool isConnected = (bleDevice.ConnectionStatus == BluetoothConnectionStatus.Connected);
                                    if (isConnected)
                                        _bleConnectedAddresses[address] = 0;
                                    else
                                        _bleConnectedAddresses.TryRemove(address, out _);

                                    var deviceType = DeviceClassifier.ClassifyByAppearance(bleDevice.Appearance.Category, bleDevice.Appearance.SubCategory);
                                    if (deviceType == BluetoothDeviceType.Unknown)
                                    {
                                        deviceType = DeviceClassifier.ClassifyByName(name);
                                    }

                                    int existingIndex = list.FindIndex(d => d.Address == address);
                                    if (existingIndex >= 0)
                                    {
                                        var existing = list[existingIndex];
                                        bool mergedConnected = existing.IsConnected || isConnected;
                                        string mergedName = (existing.Name == "Unknown Device" && name != "Unknown BLE Device") ? name : existing.Name;
                                        var mergedType = (existing.DeviceType == BluetoothDeviceType.Unknown && deviceType != BluetoothDeviceType.Unknown) ? deviceType : existing.DeviceType;
                                        int? mergedBattery = existing.BatteryPercent;

                                        if (mergedConnected && mergedBattery == null)
                                        {
                                            mergedBattery = ResolveConnectedBattery(address, mergedName, isBlePaired: true);
                                        }

                                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"  Paired BLE device: '{mergedName}' ({address:X12}) merged with Classic entry. Connected={mergedConnected}, Type={mergedType}, Battery={mergedBattery?.ToString() ?? "N/A"}");
                                        list[existingIndex] = new DeviceInfo(mergedName, mergedBattery, mergedType, mergedConnected, address);
                                    }
                                    else
                                    {
                                        int? battery = null;
                                        if (!isConnected)
                                        {
                                            _batteryService?.HandleDeviceDisconnected(address);
                                        }
                                        else
                                        {
                                            battery = ResolveConnectedBattery(address, name, isBlePaired: true);
                                        }

                                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"  Paired BLE device (Pure): '{name}' ({address:X12}), Connected={isConnected}, Type={deviceType}, Battery={battery?.ToString() ?? "N/A"}");
                                        list.Add(new DeviceInfo(name, battery, deviceType, isConnected, address));
                                    }
                                }
                                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                                catch (OperationCanceledException)
                                {
                                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Warning, $"GetPairedDevicesAsync: FromIdAsync timed out (3s) for BLE device '{devInfo.Name}'; skipping.");
                                }
                                catch (Exception ex)
                                {
                                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Error, $"GetPairedDevicesAsync: BLE entry processing exception for '{devInfo.Name}': {ex.Message}");
                                }
                                finally
                                {
                                    if (!isCachedHandle && bleDevice != null &&
                                        (_connectionService == null || !_connectionService.ConnectedBleDevices.TryGetValue(address, out var trackedBle) || !ReferenceEquals(trackedBle, bleDevice)))
                                    {
                                        try { bleDevice.Dispose(); } catch { }
                                    }
                                }
                            }
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            bleErrored = true;
                            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Error, $"GetPairedDevicesAsync BLE enumeration exception: {ex.Message}");
                        }
                    }

                    if (ct.IsCancellationRequested || _radioService.IsRadioBounceInProgress)
                    {
                        return (IReadOnlyList<DeviceInfo>)null;
                    }

                    if ((classicErrored || bleErrored) && list.Count == 0)
                    {
                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Warning, "GetPairedDevicesAsync: Enumeration failed with no devices discovered; preserving existing UI list.");
                        return (IReadOnlyList<DeviceInfo>)null;
                    }

                    foreach (var addr in disconnectedClassicAddresses)
                    {
                        var dev = list.FirstOrDefault(d => d.Address == addr);
                        if (dev != null && !dev.IsConnected)
                        {
                            _batteryService?.HandleDeviceDisconnected(addr);
                        }
                    }

                    var activeAddresses = new HashSet<ulong>();
                    foreach (var d in list)
                    {
                        activeAddresses.Add(d.Address);
                        _cachedDevices[d.Address] = (d.Name, d.DeviceType, d.IsConnected);
                    }
                    foreach (var bleAddr in pairedBleAddresses)
                    {
                        _bleAddresses[bleAddr] = 0;
                    }
                    if (!classicErrored && !bleErrored)
                    {
                        foreach (var key in _cachedDevices.Keys)
                        {
                            if (!activeAddresses.Contains(key))
                            {
                                _cachedDevices.TryRemove(key, out _);
                            }
                        }
                        foreach (var key in _bleAddresses.Keys)
                        {
                            if (!pairedBleAddresses.Contains(key))
                            {
                                _bleAddresses.TryRemove(key, out _);
                            }
                        }
                    }

                    return (IReadOnlyList<DeviceInfo>)list.OrderByDescending(d => d.IsConnected).ThenBy(d => d.Name).ToList();

                }, ct).ConfigureAwait(false);

                return results;
            }
            catch (OperationCanceledException)
            {
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, "GetPairedDevicesAsync cancelled");
                return null;
            }
            catch (Exception ex)
            {
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Error, $"GetPairedDevicesAsync outer exception: {ex.Message}");
                return null;
            }
            finally
            {
                lock (_snapshotLock)
                {
                    _activeEnumerationCount--;
                    if (_disposed && _activeEnumerationCount == 0)
                    {
                        try { _disposeCts.Dispose(); } catch { }
                    }
                }
            }
        }

        private static bool IsAudioDeviceCategory(int codMajor, BluetoothDeviceType deviceType)
        {
            return codMajor == 0x04 ||
                   deviceType == BluetoothDeviceType.Earbuds ||
                   deviceType == BluetoothDeviceType.Headphones ||
                   deviceType == BluetoothDeviceType.Headset ||
                   deviceType == BluetoothDeviceType.Speaker ||
                   deviceType == BluetoothDeviceType.AudioDevice;
        }

        public async Task<bool?> IsDeviceConnectedAsync(ulong address, CancellationToken ct = default)
        {
            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"IsDeviceConnectedAsync called for {address:X12}");
            try
            {
                var radio = _radioService.BluetoothRadio;
                var radioState = RadioService.TryGetRadioState(radio);
                bool? adapterState = (radio != null && radioState != RadioState.Unknown)
                    ? (radioState == RadioState.On)
                    : await _radioService.GetAdapterStateAsync(ct).ConfigureAwait(false);

                if (adapterState != true) return false;

                if (_connectionService != null && _connectionService.ConnectedBleDevices.TryGetValue(address, out var bleDev) && bleDev != null)
                {
                    try
                    {
                        if (bleDev.ConnectionStatus == BluetoothConnectionStatus.Connected)
                        {
                            return true;
                        }
                    }
                    catch { }
                }

                return await Task.Run(async () =>
                {
                    try
                    {
                        bool isClassicPaired = false;
                        string classicName = null;
                        bool checkAudioEndpoint = false;
                        using (var client = new BluetoothClient())
                        {
                            var paired = client.PairedDevices;
                            var device = paired?.FirstOrDefault(d => d.DeviceAddress.ToUInt64() == address);
                            if (device != null)
                            {
                                isClassicPaired = true;
                                classicName = device.DeviceName;
                                device.Refresh();
                                if (device.Connected) return true;

                                int codMajor = 0;
                                int codMinor = 0;
                                try
                                {
                                    int cod = (int)device.ClassOfDevice.Value;
                                    codMajor = (cod >> 8) & 0x1F;
                                    codMinor = (cod >> 2) & 0x3F;
                                }
                                catch { }
                                var devType = DeviceClassifier.ClassifyByCod(codMajor, codMinor);
                                if (devType == BluetoothDeviceType.Unknown && !string.IsNullOrWhiteSpace(classicName))
                                {
                                    devType = DeviceClassifier.ClassifyByName(classicName);
                                }
                                checkAudioEndpoint = IsAudioDeviceCategory(codMajor, devType);
                            }
                        }

                        if (checkAudioEndpoint &&
                            ClassicAudioConnectionStrategy.GetBluetoothAudioEndpointState(address, classicName) ==
                            ClassicAudioConnectionStrategy.BtAudioEndpointState.Active)
                        {
                            return true;
                        }

                        if (isClassicPaired)
                        {
                            BluetoothDevice winRtClassic = null;
                            try
                            {
                                using (var lookupCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500)))
                                using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, lookupCts.Token))
                                {
                                    winRtClassic = await BluetoothDevice.FromBluetoothAddressAsync(address)
                                        .AsTask(linkedCts.Token).ConfigureAwait(false);
                                }
                                if (winRtClassic != null && winRtClassic.ConnectionStatus == BluetoothConnectionStatus.Connected)
                                {
                                    return true;
                                }
                            }
                            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                            catch { }
                            finally
                            {
                                try { winRtClassic?.Dispose(); } catch { }
                            }
                        }

                        BluetoothLEDevice ble = null;
                        bool isBlePaired = false;
                        try
                        {
                            using (var lookupCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500)))
                            using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, lookupCts.Token))
                            {
                                ble = await BluetoothLEDevice.FromBluetoothAddressAsync(address)
                                    .AsTask(linkedCts.Token).ConfigureAwait(false);
                            }

                            if (ble != null)
                            {
                                isBlePaired = (ble.DeviceInformation?.Pairing?.IsPaired == true);
                                if (ble.ConnectionStatus == BluetoothConnectionStatus.Connected)
                                {
                                    return true;
                                }
                            }
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch { }
                        finally
                        {
                            if (ble != null && (_connectionService == null || !_connectionService.ConnectedBleDevices.TryGetValue(address, out var tracked) || !ReferenceEquals(tracked, ble)))
                            {
                                try { ble.Dispose(); } catch { }
                            }
                        }

                        return (isClassicPaired || isBlePaired) ? false : (bool?)null;
                    }
                    catch { return null; }
                }, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Error, $"IsDeviceConnectedAsync exception: {ex.Message}");
                return null;
            }
        }

        private static bool IsPeripheralDeviceType(BluetoothDeviceType type)
        {
            return type == BluetoothDeviceType.Mouse ||
                   type == BluetoothDeviceType.Keyboard ||
                   type == BluetoothDeviceType.Controller;
        }

        private bool TryFindConnectedBlePeripheralFromTracker(
            ulong currentTargetAddress,
            HashSet<ulong> liveDisconnectedBleAddresses,
            out string peripheralName,
            out BluetoothDeviceType peripheralType)
        {
            peripheralName = null;
            peripheralType = BluetoothDeviceType.Unknown;
            if (_connectionService == null) return false;

            foreach (var kvp in _connectionService.ConnectedBleDevices)
            {
                var dev = kvp.Value;
                if (dev == null) continue;

                try
                {
                    if (dev.ConnectionStatus == BluetoothConnectionStatus.Connected)
                    {
                        if (kvp.Key == currentTargetAddress) continue;
                        var type = DeviceClassifier.ClassifyByAppearance(dev.Appearance.Category, dev.Appearance.SubCategory);
                        if (type == BluetoothDeviceType.Unknown)
                        {
                            type = DeviceClassifier.ClassifyByName(dev.Name);
                        }
                        if (IsPeripheralDeviceType(type))
                        {
                            peripheralName = dev.Name;
                            peripheralType = type;
                            return true;
                        }
                    }
                    else
                    {
                        liveDisconnectedBleAddresses?.Add(kvp.Key);
                    }
                }
                catch (ObjectDisposedException)
                {
                    liveDisconnectedBleAddresses?.Add(kvp.Key);
                }
            }
            return false;
        }

        private bool TryInspectLiveClassicPeripherals(
            ulong currentTargetAddress,
            HashSet<ulong> pairedClassicAddresses,
            HashSet<ulong> liveDisconnectedClassicOnlyAddresses,
            out bool classicSucceeded,
            out string peripheralName,
            out BluetoothDeviceType peripheralType)
        {
            classicSucceeded = false;
            peripheralName = null;
            peripheralType = BluetoothDeviceType.Unknown;

            try
            {
                using (var client = new BluetoothClient())
                {
                    var paired = client.PairedDevices;
                    classicSucceeded = true;
                    if (paired == null) return false;

                    foreach (var d in paired)
                    {
                        try { d.Refresh(); } catch { }

                        ulong addr = 0;
                        try { addr = d.DeviceAddress.ToUInt64(); } catch { }
                        if (addr != 0)
                        {
                            pairedClassicAddresses?.Add(addr);
                        }

                        if (!d.Connected)
                        {
                            if (addr != 0 && !_bleAddresses.ContainsKey(addr))
                            {
                                liveDisconnectedClassicOnlyAddresses?.Add(addr);
                                if (_cachedDevices.TryGetValue(addr, out var cached) && cached.IsConnected)
                                {
                                    _cachedDevices[addr] = (cached.Name, cached.Type, false);
                                }
                            }
                            continue;
                        }

                        if (addr == currentTargetAddress) continue;

                        int cod = 0;
                        try { cod = (int)d.ClassOfDevice.Value; } catch { }
                        int major = (cod >> 8) & 0x1F;
                        int minor = (cod >> 2) & 0x3F;
                        var type = DeviceClassifier.ClassifyByCod(major, minor);
                        if (type == BluetoothDeviceType.Unknown)
                        {
                            type = DeviceClassifier.ClassifyByName(d.DeviceName);
                        }

                        if (IsPeripheralDeviceType(type))
                        {
                            peripheralName = d.DeviceName;
                            peripheralType = type;
                            return true;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                classicSucceeded = false;
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Error, $"Classic peripheral check exception: {ex.Message}");
            }

            return false;
        }

        public bool HasConnectedPeripherals(ulong currentTargetAddress, out string peripheralName, out BluetoothDeviceType peripheralType)
        {
            peripheralName = null;
            peripheralType = BluetoothDeviceType.Unknown;

            if (BluetoothManager.ConnectedPeripheralsProbe != null)
            {
                var probeResult = BluetoothManager.ConnectedPeripheralsProbe(currentTargetAddress);
                if (probeResult.hasPeripherals)
                {
                    peripheralName = probeResult.name;
                    peripheralType = probeResult.type;
                    return true;
                }
            }

            try
            {
                if (_radioService.BluetoothRadio != null && RadioService.TryGetRadioState(_radioService.BluetoothRadio) != RadioState.On)
                {
                    _cachedDevices.Clear();
                    _bleAddresses.Clear();
                    _classicConnectedAddresses.Clear();
                    _bleConnectedAddresses.Clear();
                    return false;
                }

                var liveDisconnectedAddresses = new HashSet<ulong>();

                // 1. Live tracked BLE connections
                if (TryFindConnectedBlePeripheralFromTracker(currentTargetAddress, liveDisconnectedAddresses, out peripheralName, out peripheralType))
                {
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"HasConnectedPeripherals: Active BLE peripheral found: '{peripheralName}' ({peripheralType})");
                    return true;
                }

                // 2. Live Classic paired devices (with d.Refresh()) before falling back to _cachedDevices
                var pairedClassicAddresses = new HashSet<ulong>();
                if (TryInspectLiveClassicPeripherals(currentTargetAddress, pairedClassicAddresses, liveDisconnectedAddresses, out bool classicSucceeded, out peripheralName, out peripheralType))
                {
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"HasConnectedPeripherals: Active Classic peripheral found: '{peripheralName}' ({peripheralType})");
                    return true;
                }

                // 3. Remaining cached devices (for OS-managed BLE HID peripherals), skipping disconnected or unpaired Classic entries
                foreach (var kvp in _cachedDevices)
                {
                    if (kvp.Key == currentTargetAddress) continue;
                    if (!kvp.Value.IsConnected) continue;
                    if (liveDisconnectedAddresses.Contains(kvp.Key)) continue;

                    if (classicSucceeded && !_bleAddresses.ContainsKey(kvp.Key) && !pairedClassicAddresses.Contains(kvp.Key))
                    {
                        _cachedDevices.TryRemove(kvp.Key, out _);
                        continue;
                    }

                    if (IsPeripheralDeviceType(kvp.Value.Type))
                    {
                        peripheralName = kvp.Value.Name;
                        peripheralType = kvp.Value.Type;
                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"HasConnectedPeripherals: Active cached peripheral found: '{peripheralName}' ({peripheralType})");
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Error, $"HasConnectedPeripherals check exception: {ex.Message}");
            }
            return false;
        }

        public async Task<(bool hasPeripherals, string name, BluetoothDeviceType type)> CheckConnectedPeripheralsAsync(ulong currentTargetAddress, CancellationToken ct = default)
        {
            if (BluetoothManager.ConnectedPeripheralsProbe != null)
            {
                var probeResult = BluetoothManager.ConnectedPeripheralsProbe(currentTargetAddress);
                if (probeResult.hasPeripherals)
                {
                    return probeResult;
                }
            }

            try
            {
                if (_radioService.BluetoothRadio != null && RadioService.TryGetRadioState(_radioService.BluetoothRadio) != RadioState.On)
                {
                    _cachedDevices.Clear();
                    _bleAddresses.Clear();
                    _classicConnectedAddresses.Clear();
                    _bleConnectedAddresses.Clear();
                    return (false, null, BluetoothDeviceType.Unknown);
                }

                var liveDisconnectedAddresses = new HashSet<ulong>();

                // 1. Live tracked BLE devices
                if (TryFindConnectedBlePeripheralFromTracker(currentTargetAddress, liveDisconnectedAddresses, out string trackerName, out BluetoothDeviceType trackerType))
                {
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"CheckConnectedPeripheralsAsync: Active BLE peripheral found: '{trackerName}' ({trackerType})");
                    return (true, trackerName, trackerType);
                }

                // 2. Live WinRT DeviceInformation paired BLE devices (includes Windows boot-connected BLE HID devices)
                bool bleCheckSucceeded = false;
                var livePairedBleAddresses = new HashSet<ulong>();
                try
                {
                    string bleSelector = BluetoothLEDevice.GetDeviceSelectorFromPairingState(true);
                    var bleCollection = await DeviceInformation.FindAllAsync(
                        bleSelector,
                        new string[] { "System.Devices.Aep.IsConnected" }
                    ).AsTask(ct).ConfigureAwait(false);

                    bleCheckSucceeded = true;
                    if (bleCollection != null)
                    {
                        foreach (var devInfo in bleCollection)
                        {
                            ct.ThrowIfCancellationRequested();
                            ulong parsedAddr = BatteryPolicy.TryExtractAddressFromBleDeviceId(devInfo.Id);
                            if (parsedAddr != 0)
                            {
                                livePairedBleAddresses.Add(parsedAddr);
                                _bleAddresses[parsedAddr] = 0;
                            }

                            bool isConnectedProp = false;
                            if (devInfo.Properties.TryGetValue("System.Devices.Aep.IsConnected", out var connVal) && connVal is bool bConn)
                            {
                                isConnectedProp = bConn;
                            }

                            if (!isConnectedProp)
                            {
                                if (parsedAddr != 0) liveDisconnectedAddresses.Add(parsedAddr);
                                continue;
                            }

                            if (parsedAddr != 0 && parsedAddr == currentTargetAddress) continue;

                            var type = DeviceClassifier.ClassifyByName(devInfo.Name);
                            if (IsPeripheralDeviceType(type))
                            {
                                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"CheckConnectedPeripheralsAsync: Connected paired BLE HID found via AEP property: '{devInfo.Name}' ({type})");
                                return (true, devInfo.Name, type);
                            }

                            BluetoothLEDevice bleDev = null;
                            try
                            {
                                using (var lookupCts = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
                                using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, lookupCts.Token))
                                {
                                    bleDev = await BluetoothLEDevice.FromIdAsync(devInfo.Id).AsTask(linkedCts.Token).ConfigureAwait(false);
                                }
                                if (bleDev != null)
                                {
                                    ulong bleAddr = bleDev.BluetoothAddress != 0 ? bleDev.BluetoothAddress : parsedAddr;
                                    if (bleAddr != 0 && bleAddr == currentTargetAddress) continue;

                                    var appType = DeviceClassifier.ClassifyByAppearance(bleDev.Appearance.Category, bleDev.Appearance.SubCategory);
                                    if (appType == BluetoothDeviceType.Unknown)
                                    {
                                        appType = DeviceClassifier.ClassifyByName(bleDev.Name);
                                    }
                                    if (IsPeripheralDeviceType(appType))
                                    {
                                        AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"CheckConnectedPeripheralsAsync: Connected paired BLE HID found via appearance: '{bleDev.Name}' ({appType})");
                                        return (true, bleDev.Name, appType);
                                    }
                                }
                            }
                            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                            catch { }
                            finally
                            {
                                try { bleDev?.Dispose(); } catch { }
                            }
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    bleCheckSucceeded = false;
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"CheckConnectedPeripheralsAsync: BLE AEP check note: {ex.Message}");
                }

                // 3. Live Classic Bluetooth paired devices on background thread (with d.Refresh())
                var pairedClassicAddresses = new HashSet<ulong>();
                var classicResult = await Task.Run(() =>
                {
                    bool found = TryInspectLiveClassicPeripherals(
                        currentTargetAddress,
                        pairedClassicAddresses,
                        liveDisconnectedAddresses,
                        out bool classicOk,
                        out string cName,
                        out BluetoothDeviceType cType);
                    return (found, cName, cType, classicOk);
                }, ct).ConfigureAwait(false);

                bool classicCheckSucceeded = classicResult.classicOk;
                if (classicResult.found)
                {
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"CheckConnectedPeripheralsAsync: Active Classic peripheral found: '{classicResult.cName}' ({classicResult.cType})");
                    return (true, classicResult.cName, classicResult.cType);
                }

                // Prune unpaired entries from _cachedDevices when live queries succeeded
                if (bleCheckSucceeded && classicCheckSucceeded)
                {
                    foreach (var key in _cachedDevices.Keys)
                    {
                        if (!livePairedBleAddresses.Contains(key) && !pairedClassicAddresses.Contains(key))
                        {
                            _cachedDevices.TryRemove(key, out _);
                        }
                    }
                    foreach (var key in _bleAddresses.Keys)
                    {
                        if (!livePairedBleAddresses.Contains(key))
                        {
                            _bleAddresses.TryRemove(key, out _);
                        }
                    }
                }
                else
                {
                    // Fall back to _cachedDevices only if a live check failed, excluding confirmed disconnected entries
                    foreach (var kvp in _cachedDevices)
                    {
                        if (kvp.Key == currentTargetAddress) continue;
                        if (!kvp.Value.IsConnected) continue;
                        if (liveDisconnectedAddresses.Contains(kvp.Key)) continue;

                        if (bleCheckSucceeded && _bleAddresses.ContainsKey(kvp.Key) && !livePairedBleAddresses.Contains(kvp.Key))
                        {
                            _cachedDevices.TryRemove(kvp.Key, out _);
                            continue;
                        }
                        if (classicCheckSucceeded && !_bleAddresses.ContainsKey(kvp.Key) && !pairedClassicAddresses.Contains(kvp.Key))
                        {
                            _cachedDevices.TryRemove(kvp.Key, out _);
                            continue;
                        }

                        if (IsPeripheralDeviceType(kvp.Value.Type))
                        {
                            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, $"CheckConnectedPeripheralsAsync: Active cached peripheral found: '{kvp.Value.Name}' ({kvp.Value.Type})");
                            return (true, kvp.Value.Name, kvp.Value.Type);
                        }
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Error, $"CheckConnectedPeripheralsAsync exception: {ex.Message}");
            }

            return (false, null, BluetoothDeviceType.Unknown);
        }

        public void StartDeviceWatcher()
        {
            lock (_watcherLifecycleLock)
            {
                if (_disposed) return;

                bool classicRunning = _classicWatcher != null &&
                    (_classicWatcher.Status == DeviceWatcherStatus.Started ||
                     _classicWatcher.Status == DeviceWatcherStatus.EnumerationCompleted);
                bool bleRunning = _bleWatcher != null &&
                    (_bleWatcher.Status == DeviceWatcherStatus.Started ||
                     _bleWatcher.Status == DeviceWatcherStatus.EnumerationCompleted);

                if (classicRunning && bleRunning)
                {
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, "DeviceWatcher: Both Classic and BLE watchers already running, ignoring start request");
                    return;
                }

                StopDeviceWatcherLocked();
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, "DeviceWatcher: Starting Classic and BLE watchers...");

                _classicEnumerationComplete = false;
                _bleEnumerationComplete = false;

                try
                {
                    string classicSelector = Windows.Devices.Bluetooth.BluetoothDevice.GetDeviceSelectorFromPairingState(true);
                    _classicWatcher = DeviceInformation.CreateWatcher(
                        classicSelector,
                        new string[] { "System.Devices.Aep.IsConnected" },
                        DeviceInformationKind.AssociationEndpoint);

                    _classicWatcher.Added += ClassicWatcher_Added;
                    _classicWatcher.Removed += ClassicWatcher_Removed;
                    _classicWatcher.Updated += ClassicWatcher_Updated;
                    _classicWatcher.EnumerationCompleted += ClassicWatcher_EnumerationCompleted;

                    _classicWatcher.Start();
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, "DeviceWatcher: Classic watcher started");
                }
                catch (Exception ex)
                {
                    if (_classicWatcher != null)
                    {
                        try
                        {
                            _classicWatcher.Added -= ClassicWatcher_Added;
                            _classicWatcher.Removed -= ClassicWatcher_Removed;
                            _classicWatcher.Updated -= ClassicWatcher_Updated;
                            _classicWatcher.EnumerationCompleted -= ClassicWatcher_EnumerationCompleted;
                        }
                        catch { }
                        _classicWatcher = null;
                    }
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Error, $"DeviceWatcher: Failed to start Classic watcher: {ex.Message}");
                }

                try
                {
                    string bleSelector = Windows.Devices.Bluetooth.BluetoothLEDevice.GetDeviceSelectorFromPairingState(true);
                    _bleWatcher = DeviceInformation.CreateWatcher(
                        bleSelector,
                        new string[] { "System.Devices.Aep.IsConnected" },
                        DeviceInformationKind.AssociationEndpoint);

                    _bleWatcher.Added += BleWatcher_Added;
                    _bleWatcher.Removed += BleWatcher_Removed;
                    _bleWatcher.Updated += BleWatcher_Updated;
                    _bleWatcher.EnumerationCompleted += BleWatcher_EnumerationCompleted;

                    _bleWatcher.Start();
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, "DeviceWatcher: BLE watcher started");
                }
                catch (Exception ex)
                {
                    if (_bleWatcher != null)
                    {
                        try
                        {
                            _bleWatcher.Added -= BleWatcher_Added;
                            _bleWatcher.Removed -= BleWatcher_Removed;
                            _bleWatcher.Updated -= BleWatcher_Updated;
                            _bleWatcher.EnumerationCompleted -= BleWatcher_EnumerationCompleted;
                        }
                        catch { }
                        _bleWatcher = null;
                    }
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Error, $"DeviceWatcher: Failed to start BLE watcher: {ex.Message}");
                }
            }
        }

        public void StopDeviceWatcher()
        {
            lock (_watcherLifecycleLock)
            {
                StopDeviceWatcherLocked();
            }
        }

        private void StopDeviceWatcherLocked()
        {
            if (_classicWatcher == null && _bleWatcher == null) return;
            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, "DeviceWatcher: Stopping watchers...");

            if (_classicWatcher != null)
            {
                try
                {
                    _classicWatcher.Added -= ClassicWatcher_Added;
                    _classicWatcher.Removed -= ClassicWatcher_Removed;
                    _classicWatcher.Updated -= ClassicWatcher_Updated;
                    _classicWatcher.EnumerationCompleted -= ClassicWatcher_EnumerationCompleted;

                    if (_classicWatcher.Status == DeviceWatcherStatus.Started ||
                        _classicWatcher.Status == DeviceWatcherStatus.EnumerationCompleted)
                    {
                        _classicWatcher.Stop();
                    }
                }
                catch (Exception ex)
                {
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Warning, $"DeviceWatcher: Stop Classic watcher exception: {ex.Message}");
                }
                finally
                {
                    _classicWatcher = null;
                    _classicEnumerationComplete = false;
                }
            }

            if (_bleWatcher != null)
            {
                try
                {
                    _bleWatcher.Added -= BleWatcher_Added;
                    _bleWatcher.Removed -= BleWatcher_Removed;
                    _bleWatcher.Updated -= BleWatcher_Updated;
                    _bleWatcher.EnumerationCompleted -= BleWatcher_EnumerationCompleted;

                    if (_bleWatcher.Status == DeviceWatcherStatus.Started ||
                        _bleWatcher.Status == DeviceWatcherStatus.EnumerationCompleted)
                    {
                        _bleWatcher.Stop();
                    }
                }
                catch (Exception ex)
                {
                    AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Warning, $"DeviceWatcher: Stop BLE watcher exception: {ex.Message}");
                }
                finally
                {
                    _bleWatcher = null;
                    _bleEnumerationComplete = false;
                }
            }

            AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Info, "DeviceWatcher: Stopped all watchers");
        }

        internal static ulong TryExtractAddressFromClassicDeviceId(string deviceId)
        {
            if (string.IsNullOrWhiteSpace(deviceId)) return 0;
            try
            {
                const string prefix = "Bluetooth#Bluetooth";
                int idx = deviceId.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    string sub = deviceId.Substring(idx + prefix.Length);
                    int hyphenIdx = sub.IndexOf('-');
                    if (hyphenIdx > 0)
                    {
                        string afterHyphen = sub.Substring(hyphenIdx + 1);
                        int endAfter = afterHyphen.IndexOfAny(new[] { '_', '#' });
                        if (endAfter >= 0) afterHyphen = afterHyphen.Substring(0, endAfter);
                        string cleanAfter = afterHyphen.Replace(":", "").Replace("-", "").Trim();
                        if (cleanAfter.Length == 12 &&
                            ulong.TryParse(cleanAfter, System.Globalization.NumberStyles.HexNumber, null, out ulong devAddr) &&
                            devAddr != 0)
                        {
                            return devAddr;
                        }

                        int trailingHyphen = afterHyphen.IndexOf('-');
                        if (trailingHyphen >= 12)
                        {
                            string devPart = afterHyphen.Substring(0, trailingHyphen).Replace(":", "").Trim();
                            if (devPart.Length == 12 &&
                                ulong.TryParse(devPart, System.Globalization.NumberStyles.HexNumber, null, out devAddr) &&
                                devAddr != 0)
                            {
                                return devAddr;
                            }
                        }

                        return 0;
                    }

                    sub = sub.TrimStart('_', '#');
                    int endIdx = sub.IndexOfAny(new[] { '_', '#' });
                    if (endIdx >= 0) sub = sub.Substring(0, endIdx);
                    sub = sub.Replace(":", "").Trim();
                    if (sub.Length == 12 &&
                        ulong.TryParse(sub, System.Globalization.NumberStyles.HexNumber, null, out ulong addr) &&
                        addr != 0)
                    {
                        return addr;
                    }
                }
            }
            catch { }
            return 0;
        }

        private void UpdateTransportConnectionState(bool isBle, ulong address, bool isConnected, bool notifyBatteryOnDisconnect)
        {
            if (address == 0) return;

            var primary = isBle ? _bleConnectedAddresses : _classicConnectedAddresses;
            var secondary = isBle ? _classicConnectedAddresses : _bleConnectedAddresses;

            if (isConnected)
            {
                primary[address] = 0;
            }
            else
            {
                primary.TryRemove(address, out _);
                if (notifyBatteryOnDisconnect && !_disposed && !secondary.ContainsKey(address))
                {
                    _batteryService?.HandleDeviceDisconnected(address);
                }
            }

            bool anyConnected = _bleConnectedAddresses.ContainsKey(address) || _classicConnectedAddresses.ContainsKey(address);
            if (_cachedDevices.TryGetValue(address, out var cached))
            {
                _cachedDevices[address] = (cached.Name, cached.Type, anyConnected);
            }
        }

        private void ClassicWatcher_EnumerationCompleted(DeviceWatcher sender, object args)
        {
            if (_disposed) return;
            try
            {
                _classicEnumerationComplete = true;
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, "DeviceWatcher (Classic): Initial enumeration complete — now live-watching for changes");
            }
            catch (Exception ex)
            {
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"DeviceWatcher (Classic) EnumerationCompleted exception: {ex.Message}");
            }
        }

        private void ClassicWatcher_Added(DeviceWatcher sender, DeviceInformation args)
        {
            if (_disposed) return;
            try
            {
                ulong addedAddr = TryExtractAddressFromClassicDeviceId(args?.Id);
                if (addedAddr != 0 && args != null && args.Properties.TryGetValue("System.Devices.Aep.IsConnected", out var connVal) && connVal is bool isConn)
                {
                    UpdateTransportConnectionState(isBle: false, addedAddr, isConn, notifyBatteryOnDisconnect: false);
                }
                if (!_classicEnumerationComplete) return;
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"DeviceWatcher (Classic): Device connected/paired: '{args?.Name}'");
                TriggerDeviceConnectionChangedDebounced();
            }
            catch (Exception ex)
            {
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"DeviceWatcher (Classic) Added exception: {ex.Message}");
            }
        }

        private void ClassicWatcher_Removed(DeviceWatcher sender, DeviceInformationUpdate args)
        {
            if (_disposed) return;
            try
            {
                ulong removedAddr = TryExtractAddressFromClassicDeviceId(args?.Id);
                if (removedAddr != 0)
                {
                    if (!_bleAddresses.ContainsKey(removedAddr))
                    {
                        _cachedDevices.TryRemove(removedAddr, out _);
                    }
                    UpdateTransportConnectionState(isBle: false, removedAddr, isConnected: false, notifyBatteryOnDisconnect: true);
                }
                if (!_classicEnumerationComplete) return;
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"DeviceWatcher (Classic): Device disconnected/unpaired: {args?.Id}");
                TriggerDeviceConnectionChangedDebounced();
            }
            catch (Exception ex)
            {
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"DeviceWatcher (Classic) Removed exception: {ex.Message}");
            }
        }

        private void ClassicWatcher_Updated(DeviceWatcher sender, DeviceInformationUpdate args)
        {
            if (_disposed) return;
            try
            {
                if (args != null && args.Properties.TryGetValue("System.Devices.Aep.IsConnected", out var connVal) && connVal is bool isConn)
                {
                    ulong updatedAddr = TryExtractAddressFromClassicDeviceId(args.Id);
                    UpdateTransportConnectionState(isBle: false, updatedAddr, isConn, notifyBatteryOnDisconnect: true);
                }
                if (!_classicEnumerationComplete) return;
                if (args == null || !args.Properties.ContainsKey("System.Devices.Aep.IsConnected")) return;
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"DeviceWatcher (Classic): IsConnected changed for {args.Id}");
                TriggerDeviceConnectionChangedDebounced();
            }
            catch (Exception ex)
            {
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"DeviceWatcher (Classic) Updated exception: {ex.Message}");
            }
        }

        private void BleWatcher_EnumerationCompleted(DeviceWatcher sender, object args)
        {
            if (_disposed) return;
            try
            {
                _bleEnumerationComplete = true;
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, "DeviceWatcher (BLE): Initial enumeration complete — now live-watching for changes");
            }
            catch (Exception ex)
            {
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"DeviceWatcher (BLE) EnumerationCompleted exception: {ex.Message}");
            }
        }

        private void BleWatcher_Added(DeviceWatcher sender, DeviceInformation args)
        {
            if (_disposed) return;
            try
            {
                ulong addedAddr = BatteryPolicy.TryExtractAddressFromBleDeviceId(args?.Id);
                if (addedAddr != 0 && args != null && args.Properties.TryGetValue("System.Devices.Aep.IsConnected", out var connVal) && connVal is bool isConn)
                {
                    UpdateTransportConnectionState(isBle: true, addedAddr, isConn, notifyBatteryOnDisconnect: false);
                }
                if (!_bleEnumerationComplete) return;
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"DeviceWatcher (BLE): Device connected/paired: '{args?.Name}'");
                TriggerDeviceConnectionChangedDebounced();
            }
            catch (Exception ex)
            {
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"DeviceWatcher (BLE) Added exception: {ex.Message}");
            }
        }

        private void BleWatcher_Removed(DeviceWatcher sender, DeviceInformationUpdate args)
        {
            if (_disposed) return;
            try
            {
                ulong removedAddr = BatteryPolicy.TryExtractAddressFromBleDeviceId(args?.Id);
                if (removedAddr != 0)
                {
                    _bleAddresses.TryRemove(removedAddr, out _);
                    if (!_classicConnectedAddresses.ContainsKey(removedAddr))
                    {
                        _cachedDevices.TryRemove(removedAddr, out _);
                    }
                    UpdateTransportConnectionState(isBle: true, removedAddr, isConnected: false, notifyBatteryOnDisconnect: true);
                }
                if (!_bleEnumerationComplete) return;
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"DeviceWatcher (BLE): Device disconnected/unpaired: {args?.Id}");
                TriggerDeviceConnectionChangedDebounced();
            }
            catch (Exception ex)
            {
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"DeviceWatcher (BLE) Removed exception: {ex.Message}");
            }
        }

        private void BleWatcher_Updated(DeviceWatcher sender, DeviceInformationUpdate args)
        {
            if (_disposed) return;
            try
            {
                if (args != null && args.Properties.TryGetValue("System.Devices.Aep.IsConnected", out var connVal) && connVal is bool isConn)
                {
                    ulong updatedAddr = BatteryPolicy.TryExtractAddressFromBleDeviceId(args.Id);
                    if (updatedAddr != 0)
                    {
                        UpdateTransportConnectionState(isBle: true, updatedAddr, isConn, notifyBatteryOnDisconnect: true);
                    }
                }
                if (!_bleEnumerationComplete) return;
                if (args == null || !args.Properties.ContainsKey("System.Devices.Aep.IsConnected")) return;
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"DeviceWatcher (BLE): IsConnected changed for {args.Id}");
                TriggerDeviceConnectionChangedDebounced();
            }
            catch (Exception ex)
            {
                AsyncFileLogger.Log(AsyncFileLogger.LogLevel.Debug, $"DeviceWatcher (BLE) Updated exception: {ex.Message}");
            }
        }

        public void Dispose()
        {
            bool canDisposeCts;
            lock (_snapshotLock)
            {
                if (_disposed) return;
                _disposed = true;
                canDisposeCts = (_activeEnumerationCount == 0);
                _cachedPairedDevicesSnapshot = null;
                _ongoingSnapshotTask = null;
            }
            try { _disposeCts.Cancel(); } catch { }
            _radioService.RadioTurnedOff -= OnRadioTurnedOff;
            _cachedDevices.Clear();
            _bleAddresses.Clear();
            _classicConnectedAddresses.Clear();
            _bleConnectedAddresses.Clear();
            StopDeviceWatcher();
            lock (_watcherDebounceLock)
            {
                try { _watcherDebounceTimer?.Dispose(); } catch { }
                _watcherDebounceTimer = null;
            }
            if (canDisposeCts)
            {
                try { _disposeCts.Dispose(); } catch { }
            }
        }
    }
}
