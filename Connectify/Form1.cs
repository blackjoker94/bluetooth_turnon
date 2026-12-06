using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using bluetooth_turnon.Services;
using Microsoft.Win32;
using Timer = System.Windows.Forms.Timer;

namespace bluetooth_turnon
{
    public partial class main : Form
    {
        private readonly BluetoothManager _bluetoothManager;
        private bool _isUpdatingUiFromState;
        private bool _isTogglingAdapter;
        // THREAD SAFETY: _isRefreshingDevices and _refreshPending must ONLY be accessed on the UI thread.
        // Access is marshaled via SafeBeginInvokeAsync to prevent cross-thread race conditions.
        private bool _isRefreshingDevices;
        private bool _refreshPending;
        private bool _forceRefreshPending;
        private int _refreshGeneration;
        private sealed class CardFeedbackHold
        {
            public long Token { get; }
            public string Text { get; }
            public Color Color { get; }
            public CancellationTokenSource HoldCts { get; }

            public CardFeedbackHold(long token, string text, Color color, CancellationTokenSource holdCts)
            {
                Token = token;
                Text = text;
                Color = color;
                HoldCts = holdCts;
            }
        }

        private readonly DevicePresenter _devicePresenter;
        private readonly Dictionary<ulong, DeviceCardView> _cardViews = new Dictionary<ulong, DeviceCardView>();
        private readonly Dictionary<ulong, CardFeedbackHold> _cardFeedbackHolds = new Dictionary<ulong, CardFeedbackHold>();
        private long _nextFeedbackHoldToken;
        private Label _emptyLabel;
        private readonly System.Threading.CancellationTokenSource _cts = new System.Threading.CancellationTokenSource();

        private NotifyIcon _trayIcon;
        private ContextMenuStrip _trayMenu;
        private ContextMenuStrip _cardContextMenu;
        private Timer _refreshTimer;
        private Timer _deviceChangeDebounceTimer;

        private readonly UserPreferencesStore _preferences = new UserPreferencesStore();
        private readonly LowBatteryAlertPolicy _lowBatteryPolicy = new LowBatteryAlertPolicy();
        private IReadOnlyList<DeviceInfo> _lastDevicesSnapshot = Array.Empty<DeviceInfo>();
        private Icon _dynamicTrayIcon;
        private int? _lastTrayBadgeLevel;
        private bool _hotkeyRegistered;
        private IntPtr _registeredHotkeyHwnd = IntPtr.Zero;
        private bool _powerEventsSubscribed;
        private bool _isRefreshingTrayState;
        private bool _trayRefreshPending;
        private bool _startupAutoConnectRan;
        private bool _autoConnectPending;
        private readonly SemaphoreSlim _autoConnectSemaphore = new SemaphoreSlim(1, 1);

        private AdapterUiState _currentUiState = AdapterUiState.NoAdapter;
        private bool _needsRefreshOnRestore = false;
        private bool _isResetConfirmationOpen;
        private bool IsAppVisible => this.Visible && this.WindowState != FormWindowState.Minimized;

        private void SetUiState(AdapterUiState state)
        {
            _currentUiState = state;
            switch (state)
            {
                case AdapterUiState.Enabled:
                    labelStatus.Text = "Enabled";
                    labelStatus.ForeColor = Color.FromArgb(100, 180, 255);
                    break;
                case AdapterUiState.Disabled:
                    labelStatus.Text = "Disabled";
                    labelStatus.ForeColor = Color.FromArgb(200, 80, 80);
                    break;
                case AdapterUiState.NoAdapter:
                    labelStatus.Text = "No Adapter";
                    labelStatus.ForeColor = Color.FromArgb(140, 140, 150);
                    break;
                case AdapterUiState.TurningOn:
                    labelStatus.Text = "Turning On...";
                    labelStatus.ForeColor = Color.FromArgb(255, 200, 100);
                    break;
                case AdapterUiState.TurningOff:
                    labelStatus.Text = "Turning Off...";
                    labelStatus.ForeColor = Color.FromArgb(255, 200, 100);
                    break;
                case AdapterUiState.Reconnecting:
                    labelStatus.Text = "Reconnecting...";
                    labelStatus.ForeColor = Color.FromArgb(255, 200, 100);
                    break;
            }
        }

        private const int DBT_DEVNODES_CHANGED = 0x0007;
        private const int DBT_DEVICEARRIVAL = 0x8000;
        private const int DBT_DEVICEREMOVECOMPLETE = 0x8004;

        private readonly int _uiThreadId = System.Threading.Thread.CurrentThread.ManagedThreadId;
        private readonly SynchronizationContext _syncContext;

        public bool StartMinimized { get; set; }
        private bool _isLoaded;

        /// <summary>
        /// Determines whether marshaling to the UI thread is required.
        /// WinForms Control.InvokeRequired returns false on background threads when IsHandleCreated == false.
        /// This method checks the thread ID against the main UI thread ID first, guaranteeing accurate
        /// thread affinity detection even before the native window handle is created.
        /// </summary>
        private bool CheckInvokeRequired()
        {
            if (System.Threading.Thread.CurrentThread.ManagedThreadId != _uiThreadId)
            {
                return true;
            }
            return IsHandleCreated && InvokeRequired;
        }

        protected override void SetVisibleCore(bool value)
        {
            if (StartMinimized && !this.IsHandleCreated)
            {
                StartMinimized = false;
                value = false;
                CreateHandle();
                if (!_isLoaded)
                {
                    main_Load(this, EventArgs.Empty);
                }
            }
            base.SetVisibleCore(value);
        }

        /// <summary>
        /// Marshals an action to the UI thread safely.
        /// Uses CheckInvokeRequired and SynchronizationContext fallback when IsHandleCreated is false.
        /// </summary>
        private void SafeBeginInvoke(Action action)
        {
            if (action == null || IsDisposed || Disposing) return;

            try
            {
                if (CheckInvokeRequired())
                {
                    if (IsHandleCreated)
                    {
                        BeginInvoke(new Action(() =>
                        {
                            try
                            {
                                if (!IsDisposed && !Disposing) action();
                            }
                            catch (Exception ex)
                            {
                                BluetoothManager.Log($"SafeBeginInvoke action exception: {ex.Message}");
                            }
                        }));
                    }
                    else
                    {
                        _syncContext.Post(_ =>
                        {
                            try
                            {
                                if (!IsDisposed && !Disposing) action();
                            }
                            catch (Exception ex)
                            {
                                BluetoothManager.Log($"SafeBeginInvoke syncContext action exception: {ex.Message}");
                            }
                        }, null);
                    }
                }
                else
                {
                    try
                    {
                        if (!IsDisposed && !Disposing) action();
                    }
                    catch (Exception ex)
                    {
                        BluetoothManager.Log($"SafeBeginInvoke direct action exception: {ex.Message}");
                    }
                }
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        /// <summary>
        /// Marshals an async function to the UI thread safely.
        /// Returns a Task representing the completion of the operation.
        /// Catches and logs exceptions, and guards against ObjectDisposedException/InvalidOperationException.
        /// Prevents async void lambda exceptions from escaping to the SynchronizationContext.
        /// </summary>
        private Task SafeBeginInvokeAsync(Func<Task> asyncFunc)
        {
            if (asyncFunc == null || IsDisposed || Disposing || _cts.IsCancellationRequested)
                return Task.CompletedTask;

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            CancellationTokenRegistration ctsReg = default;
            if (!_cts.IsCancellationRequested)
            {
                try
                {
                    ctsReg = _cts.Token.Register(() => tcs.TrySetCanceled());
                }
                catch { }
            }

            Action cleanup = () =>
            {
                try { ctsReg.Dispose(); } catch { }
            };

            Action wrappedAction = async () =>
            {
                try
                {
                    if (IsDisposed || Disposing || _cts.IsCancellationRequested)
                    {
                        tcs.TrySetCanceled();
                        return;
                    }
                    await asyncFunc().ConfigureAwait(true);
                    tcs.TrySetResult(true);
                }
                catch (OperationCanceledException)
                {
                    tcs.TrySetCanceled();
                }
                catch (Exception ex)
                {
                    BluetoothManager.Log($"SafeBeginInvokeAsync exception: {ex.Message}");
                    tcs.TrySetResult(false);
                }
                finally
                {
                    cleanup();
                }
            };

            try
            {
                if (CheckInvokeRequired())
                {
                    if (IsHandleCreated)
                    {
                        BeginInvoke(wrappedAction);
                    }
                    else
                    {
                        _syncContext.Post(_ => wrappedAction(), null);
                    }
                }
                else
                {
                    wrappedAction();
                }
            }
            catch (ObjectDisposedException)
            {
                cleanup();
                tcs.TrySetCanceled();
            }
            catch (InvalidOperationException)
            {
                cleanup();
                tcs.TrySetCanceled();
            }

            return tcs.Task;
        }

        private void SetStartup(bool enable)
        {
            try
            {
                using (RegistryKey rk = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (rk != null)
                    {
                        string appName = "Connectify";
                        if (enable)
                        {
                            string path = $"\"{Application.ExecutablePath}\" -minimized";
                            rk.SetValue(appName, path);
                        }
                        else
                        {
                            rk.DeleteValue(appName, false);
                        }
                    }
                }
            }
            catch { }
        }

        public bool IsStartupEnabled()
        {
            try
            {
                using (RegistryKey rk = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", false))
                {
                    if (rk != null)
                    {
                        string val = rk.GetValue("Connectify") as string;
                        if (!string.IsNullOrEmpty(val))
                        {
                            return val.IndexOf(Application.ExecutablePath, StringComparison.OrdinalIgnoreCase) >= 0;
                        }
                    }
                    return false;
                }
            }
            catch { return false; }
        }

        private static readonly Dictionary<string, Image> _iconCache = new Dictionary<string, Image>();

        private static Image LoadCachedIcon(string assetsDir, string fileName)
        {
            if (fileName == null) return null;
            if (!_iconCache.TryGetValue(fileName, out var img))
            {
                string path = Path.Combine(assetsDir, fileName);
                if (System.IO.File.Exists(path))
                {
                    using (var stream = new MemoryStream(System.IO.File.ReadAllBytes(path)))
                    using (var temp = Image.FromStream(stream))
                    {
                        img = new Bitmap(temp);
                    }
                }
                _iconCache[fileName] = img;
            }
            return img;
        }

        // Alternating row background colors, matching the old hardcoded style
        private static readonly Color RowColorOdd  = Color.FromArgb(18, 18, 24);
        private static readonly Color RowColorEven = Color.FromArgb(22, 22, 30);

        // Static reusable fonts to prevent GDI+ handle leaks across card rebuilds
        private static readonly Font EmptyStateFont  = new Font("Segoe UI", 10F);
        private static readonly Font CardNameFont    = new Font("Segoe UI", 10F, FontStyle.Regular);
        private static readonly Font CardTypeFont    = new Font("Segoe UI", 8F);
        private static readonly Font CardBatteryFont = new Font("Segoe UI", 8F, FontStyle.Bold);
        private static readonly Font TrayBoldFont    = new Font("Segoe UI", 9F, FontStyle.Bold);

        public main()
        {
            InitializeComponent();
            _syncContext = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            _bluetoothManager = new BluetoothManager();
            _devicePresenter = new DevicePresenter(_bluetoothManager);
            _bluetoothManager.AdapterStateChanged    += BluetoothManager_AdapterStateChanged;
            _bluetoothManager.DeviceConnectionChanged += OnDeviceConnectionChanged;
            _bluetoothManager.OperationProgressChanged += BluetoothManager_OperationProgressChanged;
            this.FormClosing += main_FormClosing;
            this.Disposed += (s, e) =>
            {
                DisposeManagedResources();
                try { _cts?.Dispose(); } catch { }
            };
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            BluetoothManager.Log($"[Form Handle] OnHandleCreated: Handle=0x{this.Handle.ToInt64():X}");

            if (_isLoaded && _preferences.GlobalHotkeyEnabled && !_cts.IsCancellationRequested && !IsDisposed)
            {
                RegisterGlobalHotkey();
            }

            // Pitfall: During handle recreation, IsHandleCreated is briefly false and refreshes skip.
            // Queue a fresh refresh once the new handle is established.
            if (_isLoaded && !_cts.IsCancellationRequested && !IsDisposed)
            {
                _ = SafeBeginInvokeAsync(() => RefreshDevicesIfIdleAsync(force: true));
            }
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            BluetoothManager.Log($"[Form Handle] OnHandleDestroyed: Handle destroyed (recreating={this.RecreatingHandle})");
            UnregisterGlobalHotkey();
            base.OnHandleDestroyed(e);
            // CRITICAL: Do NOT cancel _cts here (Fix Issue #26).
            // HandleDestroyed fires on handle recreation (e.g. flipping ShowInTaskbar, DPI changes, style changes).
            // _cts is only cancelled on actual application exit / non-user form closing.
        }

        private void RegisterGlobalHotkey()
        {
            if (_hotkeyRegistered || !_preferences.GlobalHotkeyEnabled || !IsHandleCreated || IsDisposed)
                return;

            try
            {
                IntPtr hwnd = this.Handle;
                bool ok = ShellNativeMethods.RegisterHotKey(
                    hwnd,
                    ShellNativeMethods.HOTKEY_ID_TOGGLE_WINDOW,
                    ShellNativeMethods.MOD_CONTROL | ShellNativeMethods.MOD_ALT | ShellNativeMethods.MOD_NOREPEAT,
                    ShellNativeMethods.VK_B);

                if (ok)
                {
                    _hotkeyRegistered = true;
                    _registeredHotkeyHwnd = hwnd;
                }
                else
                {
                    _hotkeyRegistered = false;
                    _registeredHotkeyHwnd = IntPtr.Zero;
                    BluetoothManager.Log("Global hotkey Ctrl+Alt+B registration failed (already in use by another app).");
                }
            }
            catch (Exception ex)
            {
                _hotkeyRegistered = false;
                _registeredHotkeyHwnd = IntPtr.Zero;
                BluetoothManager.Log($"RegisterGlobalHotkey exception: {ex.Message}");
            }
        }

        private void UnregisterGlobalHotkey()
        {
            if (!_hotkeyRegistered && _registeredHotkeyHwnd == IntPtr.Zero) return;
            IntPtr hwnd = _registeredHotkeyHwnd;
            _registeredHotkeyHwnd = IntPtr.Zero;
            _hotkeyRegistered = false;
            try
            {
                if (hwnd != IntPtr.Zero)
                {
                    ShellNativeMethods.UnregisterHotKey(hwnd, ShellNativeMethods.HOTKEY_ID_TOGGLE_WINDOW);
                }
            }
            catch { }
        }



        /// <summary>
        /// Restores and activates the form if hidden or minimized in tray.
        /// Thread-safe via SafeBeginInvoke.
        /// </summary>
        public void ShowAndActivate()
        {
            if (CheckInvokeRequired())
            {
                SafeBeginInvoke(ShowAndActivate);
                return;
            }

            Show();
            if (WindowState == FormWindowState.Minimized)
            {
                WindowState = FormWindowState.Normal;
            }
            Activate();
            BringToFront();

            TriggerPendingRestoreRefreshIfVisible();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            TriggerPendingRestoreRefreshIfVisible();
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            TriggerPendingRestoreRefreshIfVisible();
        }

        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            TriggerPendingRestoreRefreshIfVisible();
        }

        private void TriggerPendingRestoreRefreshIfVisible()
        {
            if (!_needsRefreshOnRestore || !IsAppVisible || this.IsDisposed || !this.IsHandleCreated || _cts.IsCancellationRequested)
                return;

            _needsRefreshOnRestore = false;
            if (_currentUiState == AdapterUiState.NoAdapter)
            {
                _ = RestoreRefreshAsync();
            }
            else
            {
                _ = RefreshDevicesIfIdleAsync(force: true);
            }
        }

        private async Task RestoreRefreshAsync()
        {
            try
            {
                await RefreshAdapterStateCoreAsync(forceRefresh: true);
                await RefreshDevicesIfIdleAsync(force: true);
            }
            catch (Exception ex)
            {
                BluetoothManager.Log($"RestoreRefreshAsync exception: {ex.Message}");
            }
        }

        private const int WM_DEVICECHANGE = 0x0219;

        /// <summary>
        /// Listens for Windows hardware device arrival/removal messages (WM_DEVICECHANGE).
        /// Filters for DBT_DEVNODES_CHANGED, DBT_DEVICEARRIVAL, or DBT_DEVICEREMOVECOMPLETE,
        /// and uses a 500ms single-shot debounce timer to avoid WM_DEVICECHANGE storms.
        /// </summary>
        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg == ShellNativeMethods.WM_HOTKEY &&
                m.WParam.ToInt64() == ShellNativeMethods.HOTKEY_ID_TOGGLE_WINDOW &&
                !_cts.IsCancellationRequested &&
                !IsDisposed)
            {
                if (IsAppVisible && Form.ActiveForm == this)
                {
                    this.Hide();
                }
                else
                {
                    ShowAndActivate();
                }
                return;
            }

            if (m.Msg == WM_DEVICECHANGE && !_cts.IsCancellationRequested && !IsDisposed && IsHandleCreated)
            {
                long wParam = m.WParam.ToInt64();
                if (wParam == DBT_DEVNODES_CHANGED || wParam == DBT_DEVICEARRIVAL || wParam == DBT_DEVICEREMOVECOMPLETE)
                {
                    if (_isLoaded && !_isTogglingAdapter && (_devicePresenter != null ? !_devicePresenter.IsRadioBounceInProgress : (_bluetoothManager != null && !_bluetoothManager.IsRadioBounceInProgress)))
                    {
                        RestartDeviceChangeDebounceTimer();
                    }
                }
            }
        }

        private void RestartDeviceChangeDebounceTimer()
        {
            if (_deviceChangeDebounceTimer == null)
            {
                _deviceChangeDebounceTimer = new Timer();
                _deviceChangeDebounceTimer.Interval = 500;
                _deviceChangeDebounceTimer.Tick += async (s, e) =>
                {
                    _deviceChangeDebounceTimer.Stop();
                    if (IsDisposed || Disposing || _cts.IsCancellationRequested) return;
                    if (_isTogglingAdapter || (_devicePresenter != null ? _devicePresenter.IsRadioBounceInProgress : (_bluetoothManager != null && _bluetoothManager.IsRadioBounceInProgress))) return;

                    if (!IsAppVisible)
                    {
                        _needsRefreshOnRestore = true;
                        return;
                    }

                    try
                    {
                        var previousState = _currentUiState;
                        await RefreshAdapterStateCoreAsync(forceRefresh: previousState == AdapterUiState.NoAdapter);
                        if (previousState == AdapterUiState.NoAdapter && _currentUiState == AdapterUiState.Enabled)
                        {
                            await RefreshDevicesIfIdleAsync(force: true);
                        }
                        else if (_currentUiState == AdapterUiState.Enabled)
                        {
                            await RefreshDevicesIfIdleAsync(force: false);
                        }
                    }
                    catch (Exception ex)
                    {
                        BluetoothManager.Log($"Device change debounce timer exception: {ex.Message}");
                    }
                };
            }
            _deviceChangeDebounceTimer.Stop();
            _deviceChangeDebounceTimer.Start();
        }

        private async void main_Load(object sender, EventArgs e)
        {
            if (_isLoaded) return;
            _isLoaded = true;

            try
            {
                // Setup NotifyIcon
                _trayMenu = new ContextMenuStrip();
                _trayMenu.Opening += (s, ev) => RebuildTrayMenu();

                _trayIcon = new NotifyIcon();
                _trayIcon.Text = "Connectify";
                _trayIcon.Icon = this.Icon;
                _trayIcon.ContextMenuStrip = _trayMenu;
                _trayIcon.Visible = true;
                _trayIcon.DoubleClick += (s, ev) => ShowAndActivate();
                RebuildTrayMenu();

                // Setup Refresh Timer
                _refreshTimer = new Timer();
                _refreshTimer.Interval = 60000; // 60 seconds
                _refreshTimer.Tick += async (s, ev) =>
                {
                    try
                    {
                        if (!IsAppVisible)
                        {
                            _needsRefreshOnRestore = true;
                            if (_currentUiState == AdapterUiState.Enabled)
                            {
                                await RefreshTrayStateInBackgroundAsync();
                            }
                            return;
                        }

                        if (_currentUiState == AdapterUiState.NoAdapter)
                        {
                            await RefreshAdapterStateCoreAsync(forceRefresh: true);
                        }
                        await RefreshDevicesIfIdleAsync();
                    }
                    catch (Exception ex)
                    {
                        BluetoothManager.Log($"Refresh timer exception: {ex.Message}");
                    }
                };
                _refreshTimer.Start();

                // Enable DoubleBuffered on child scroll panel to prevent GDI repaint flicker
                SetDoubleBuffered(panelDeviceList);
                panelDeviceList.MouseUp += (s, ev) =>
                {
                    if (ev.Button == MouseButtons.Right && !panelDeviceList.IsDisposed)
                    {
                        ShowEmptyAreaContextMenu(Cursor.Position);
                    }
                };

                labelDevicesHeader.Text = "PAIRED DEVICES";
                labelFooter.Text = "Connectify  v2.0.3";
                CenterHeaderControls();

                if (this.WindowState == FormWindowState.Normal && this.Width > 0 && this.Height > 0)
                {
                    this.MinimumSize = new Size(this.Width, Math.Min(this.Height, (int)Math.Round(this.Height * 0.70)));
                }

                panelHeader.SizeChanged += (s, ev) =>
                {
                    if (_isLoaded && !IsDisposed && this.WindowState != FormWindowState.Minimized)
                    {
                        CenterHeaderControls();
                    }
                };
                panelDeviceList.SizeChanged += (s, ev) => LayoutDeviceCardsForCurrentSize();

                RegisterGlobalHotkey();
                SystemEvents.PowerModeChanged += OnPowerModeChanged;
                _powerEventsSubscribed = true;

                // Run tracked startup recovery before querying adapter/device state so load never races recovery
                await _bluetoothManager.InitializeAsync(_cts.Token);

                // Detect actual Bluetooth adapter state on form load (Rule B-2)
                await RefreshAdapterStateAsync();

                // Load devices initially
                await RefreshDevicesAsync(force: true);

                _startupAutoConnectRan = true;
                if (_currentUiState == AdapterUiState.Enabled && !_cts.IsCancellationRequested && !IsDisposed)
                {
                    _ = TriggerAutoConnectAsync("startup");
                }
            }
            catch (Exception ex)
            {
                BluetoothManager.Log($"main_Load unhandled exception: {ex}");
            }
        }

        // ── Adapter state ─────────────────────────────────────────────────────

        private Task RefreshAdapterStateAsync()
        {
            return RefreshAdapterStateCoreAsync(forceRefresh: false);
        }

        private async Task RefreshAdapterStateCoreAsync(bool forceRefresh)
        {
            try
            {
                bool? isEnabled = forceRefresh
                    ? await _bluetoothManager.ForceRefreshAdapterStateAsync()
                    : await _bluetoothManager.GetAdapterStateAsync();
                ApplyAdapterStateCore(isEnabled, refreshDevicesOnEnable: false);
            }
            catch
            {
                ApplyAdapterStateCore(null, refreshDevicesOnEnable: false);
            }
        }

        private async Task ResetBluetoothWithConfirmationAsync()
        {
            if (_isResetConfirmationOpen || (_devicePresenter != null && _devicePresenter.IsRadioBounceInProgress))
            {
                MessageBox.Show("A Bluetooth reset is already in progress.", "Reset Bluetooth", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            _isResetConfirmationOpen = true;
            try
            {
                bool hasPeripherals = false;
                string hidName = null;
                BluetoothDeviceType hidType = BluetoothDeviceType.Unknown;

                if (_devicePresenter != null)
                {
                    var checkResult = await _devicePresenter.CheckConnectedPeripheralsAsync(0, _cts.Token).ConfigureAwait(true);
                    hasPeripherals = checkResult.hasPeripherals;
                    hidName = checkResult.name;
                    hidType = checkResult.type;
                }

                if (this.IsDisposed || this.Disposing || !this.IsHandleCreated || _cts.IsCancellationRequested) return;

                if (hasPeripherals)
                {
                    var confirm = MessageBox.Show(
                        $"Warning: An active input peripheral '{hidName}' ({hidType}) is currently connected.\n\n" +
                        "Resetting Bluetooth will cycle adapter power and temporarily disconnect your mouse/keyboard.\n\n" +
                        "Do you want to continue?",
                        "Reset Bluetooth",
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Warning);

                    if (confirm != DialogResult.Yes) return;
                }
                else
                {
                    var confirm = MessageBox.Show(
                        "Resetting Bluetooth will power cycle the adapter and temporarily disconnect all connected Bluetooth devices.\n\n" +
                        "Do you want to continue?",
                        "Reset Bluetooth",
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Question);

                    if (confirm != DialogResult.Yes) return;
                }

                if (this.IsDisposed || this.Disposing || !this.IsHandleCreated || _cts.IsCancellationRequested) return;

                if (_devicePresenter != null && _devicePresenter.IsRadioBounceInProgress)
                {
                    MessageBox.Show("A Bluetooth reset is already in progress.", "Reset Bluetooth", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                SetUiState(AdapterUiState.Reconnecting);
                bool resetOk = _devicePresenter != null
                    ? await _devicePresenter.ManualResetBluetoothAsync(_cts.Token)
                    : (_bluetoothManager != null ? await _bluetoothManager.ManualResetBluetoothAsync(_cts.Token) : false);
                if (!this.IsDisposed && !this.Disposing && this.IsHandleCreated && !_cts.IsCancellationRequested)
                {
                    if (!resetOk)
                    {
                        MessageBox.Show("Bluetooth reset failed or was cancelled.", "Reset Bluetooth", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                    await RefreshAdapterStateAsync();
                    await RefreshDevicesIfIdleAsync(force: true);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                BluetoothManager.Log($"ResetBluetoothWithConfirmationAsync exception: {ex.Message}");
            }
            finally
            {
                _isResetConfirmationOpen = false;
            }
        }

        private void ApplyAdapterStateToUi(bool? isEnabled)
        {
            ApplyAdapterStateCore(isEnabled, refreshDevicesOnEnable: true);
        }

        private void ApplyAdapterStateCore(bool? isEnabled, bool refreshDevicesOnEnable)
        {
            if (CheckInvokeRequired())
            {
                SafeBeginInvoke(() => ApplyAdapterStateCore(isEnabled, refreshDevicesOnEnable));
                return;
            }

            // If a controlled radio bounce is in progress AND user did not explicitly request adapter off, show "Reconnecting..." in the header
            bool isBounceInProgress = _devicePresenter != null ? _devicePresenter.IsRadioBounceInProgress : (_bluetoothManager != null && _bluetoothManager.IsRadioBounceInProgress);
            if (isBounceInProgress && (_bluetoothManager == null || !_bluetoothManager.UserRequestedAdapterOff))
            {
                SetUiState(AdapterUiState.Reconnecting);
                if (!_isTogglingAdapter)
                {
                    on_off.Enabled = true;
                }
                UpdateTrayVisualsAndAlerts(_lastDevicesSnapshot);
                return;
            }

            var previousState = _currentUiState;
            bool shouldRefreshDevices = false;
            _isUpdatingUiFromState = true;
            try
            {
                if (isEnabled == true)
                {
                    bool wasShowingDisabledOrNoAdapter = _emptyLabel != null && !_emptyLabel.IsDisposed && _emptyLabel.Visible &&
                        (_emptyLabel.Text == "Bluetooth is turned off" || _emptyLabel.Text == "No Bluetooth adapter found");
                    SetUiState(AdapterUiState.Enabled);
                    if (!_isTogglingAdapter)
                    {
                        on_off.Enabled = true;
                    }
                    on_off.Checked = true;
                    on_off.Value = true;
                    _bluetoothManager.StartDeviceWatcher();

                    shouldRefreshDevices = refreshDevicesOnEnable && !_isTogglingAdapter && !_cts.IsCancellationRequested && !IsDisposed &&
                        (previousState != AdapterUiState.Enabled || wasShowingDisabledOrNoAdapter);
                }
                else if (isEnabled == false)
                {
                    unchecked { ++_refreshGeneration; }
                    _refreshPending = false;
                    _forceRefreshPending = false;
                    ClearCardFeedbackHolds();
                    if (!_isTogglingAdapter)
                    {
                        _devicePresenter?.CancelAllOperations(userRequestedAdapterOff: false);
                    }
                    SetUiState(AdapterUiState.Disabled);
                    if (!_isTogglingAdapter)
                    {
                        on_off.Enabled = true;
                    }
                    on_off.Checked = false;
                    on_off.Value = false;
                    _bluetoothManager.StopDeviceWatcher();
                    // Clear device list immediately when adapter is off
                    BuildDeviceCards(new List<DeviceInfo>(), force: true);
                }
                else
                {
                    unchecked { ++_refreshGeneration; }
                    _refreshPending = false;
                    _forceRefreshPending = false;
                    ClearCardFeedbackHolds();
                    if (!_isTogglingAdapter)
                    {
                        _devicePresenter?.CancelAllOperations(userRequestedAdapterOff: false);
                    }
                    SetUiState(AdapterUiState.NoAdapter);
                    on_off.Enabled = false;
                    on_off.Checked = false;
                    on_off.Value = false;
                    _bluetoothManager.StopDeviceWatcher();
                    BuildDeviceCards(new List<DeviceInfo>(), force: true);
                }
            }
            finally
            {
                _isUpdatingUiFromState = false;
            }

            if (isEnabled == true)
            {
                UpdateTrayVisualsAndAlerts(_lastDevicesSnapshot);
            }
            else
            {
                _lowBatteryPolicy.MarkAllDisconnected();
                UpdateTrayVisualsAndAlerts(Array.Empty<DeviceInfo>());
            }

            if (shouldRefreshDevices)
            {
                _bluetoothManager.InvalidateDeviceSnapshotCache();
                _ = RefreshDevicesIfIdleAsync(force: true);
                if (previousState != AdapterUiState.Enabled && _startupAutoConnectRan)
                {
                    _ = TriggerAutoConnectAsync("adapter enabled", initialDelayMs: 1500);
                }
            }
        }

        private void BluetoothManager_OperationProgressChanged(object sender, DeviceOperationProgressEventArgs e)
        {
            if (e == null) return;

            SafeBeginInvoke(() =>
            {
                bool bounceRunning = _devicePresenter != null ? _devicePresenter.IsRadioBounceInProgress : (_bluetoothManager != null && _bluetoothManager.IsRadioBounceInProgress);
                if (bounceRunning || e.Address == 0)
                {
                    SetUiState(AdapterUiState.Reconnecting);
                }
                if (e.Address != 0)
                {
                    if (_devicePresenter.TryUpdateInFlightStatus(e.Address, e.StatusMessage, Color.FromArgb(255, 190, 50)))
                    {
                        UpdateOperationFeedback(e.Address, e.StatusMessage, Color.FromArgb(255, 190, 50), null);
                    }
                }
                else
                {
                    UpdateOperationFeedback(e.Address, e.StatusMessage, Color.FromArgb(255, 190, 50), null);
                }
            });
        }

        private void BluetoothManager_AdapterStateChanged(object sender, AdapterStateChangedEventArgs e)
        {
            ApplyAdapterStateToUi(e?.IsEnabled);
        }

        private async void on_off_CheckedChanged(object sender, Bunifu.UI.WinForms.BunifuToggleSwitch.CheckedChangedEventArgs e)
        {
            if (_isUpdatingUiFromState || _isTogglingAdapter || IsDisposed || Disposing || _cts.IsCancellationRequested) return;
            await SetAdapterStateFromUiAsync(e.Checked);
        }

        private async Task SetAdapterStateFromUiAsync(bool targetState)
        {
            if (_isTogglingAdapter || IsDisposed || Disposing || _cts.IsCancellationRequested) return;

            if (!targetState)
            {
                unchecked { ++_refreshGeneration; }
                _refreshPending = false;
                _forceRefreshPending = false;
                ClearCardFeedbackHolds();
            }

            // Guard against rapid duplicate clicks and premature re-enabling by background state events
            _isTogglingAdapter = true;
            on_off.Enabled = false;

            try
            {
                if (!targetState)
                {
                    // User explicitly requested Bluetooth OFF:
                    // Cancel any in-flight device operations immediately so they do not keep running
                    // or attempt a radio bounce
                    _devicePresenter.CancelAllOperations(userRequestedAdapterOff: true);
                }

                // Temporary visual feedback (Fix Issue #29: typed UI state)
                SetUiState(targetState ? AdapterUiState.TurningOn : AdapterUiState.TurningOff);
                UpdateTrayVisualsAndAlerts(_lastDevicesSnapshot);

                bool success = await _bluetoothManager.SetAdapterStateAsync(targetState, _cts.Token);
                if (IsDisposed || Disposing || _cts.IsCancellationRequested) return;

                if (!success)
                {
                    // Revert and refresh from actual hardware state if toggle failed
                    await RefreshAdapterStateAsync();
                    if (_currentUiState == AdapterUiState.Enabled)
                    {
                        await RefreshDevicesIfIdleAsync(force: true);
                    }
                }
                else
                {
                    // Explicitly apply state to UI so labelStatus is never left stuck on "Turning On..." or "Turning Off..."
                    ApplyAdapterStateCore(targetState, refreshDevicesOnEnable: false);

                    if (targetState)
                    {
                        // Adapter just turned on — refresh device list
                        _bluetoothManager.InvalidateDeviceSnapshotCache();
                        await RefreshDevicesAsync(force: true);
                        _ = TriggerAutoConnectAsync("adapter toggled on", initialDelayMs: 1500);
                    }
                    else
                    {
                        // Adapter turned off — ensure device list is cleared
                        _devicePresenter.CancelAllOperations(userRequestedAdapterOff: true);
                        BuildDeviceCards(new List<DeviceInfo>(), force: true);
                    }
                }
            }
            catch (Exception ex)
            {
                BluetoothManager.Log($"SetAdapterStateFromUiAsync exception: {ex}");
            }
            finally
            {
                _isTogglingAdapter = false;
                // Re-enable toggle switch unless adapter is absent (Fix Issue #29: typed UI state)
                if (!IsDisposed && !Disposing && !on_off.IsDisposed && _currentUiState != AdapterUiState.NoAdapter && !_isUpdatingUiFromState)
                {
                    on_off.Enabled = true;
                    on_off.Invalidate();
                }
            }
        }

        // ── Devices ──────────────────────────────────────────────────────────

        /// <summary>
        /// Called by DeviceWatcher (background thread) whenever a Bluetooth device
        /// connects or disconnects. Marshals to UI thread via SafeBeginInvokeAsync to safely
        /// access _isRefreshingDevices and _refreshPending without threading races.
        /// </summary>
        private async void OnDeviceConnectionChanged(object sender, EventArgs e)
        {
            try
            {
                await SafeBeginInvokeAsync(() => RefreshDevicesIfIdleAsync());
            }
            catch (OperationCanceledException)
            {
                // Expected during form close / cancellation
            }
            catch (Exception ex)
            {
                BluetoothManager.Log($"OnDeviceConnectionChanged exception: {ex.Message}");
            }
        }

        /// <summary>
        /// Requests a device refresh if no refresh is currently running; otherwise queues a pending refresh.
        /// THREAD SAFETY: Must ONLY be called on the UI thread to guard _isRefreshingDevices / _refreshPending.
        /// </summary>
        private async Task RefreshDevicesIfIdleAsync(bool force = false)
        {
            if (this.IsDisposed || !this.IsHandleCreated || _cts.IsCancellationRequested) return;

            bool isBounceRunning = _devicePresenter != null ? _devicePresenter.IsRadioBounceInProgress : (_bluetoothManager != null && _bluetoothManager.IsRadioBounceInProgress);
            if (isBounceRunning)
            {
                // Suppress device list refresh while radio bounce is power-cycling the adapter (Fix Issue #6)
                return;
            }

            if (!IsAppVisible)
            {
                // Pause rebuilds while hidden or minimized to tray (Fix Issue #30),
                // but still keep tray tooltip/badge/alerts fresh when adapter is enabled.
                _needsRefreshOnRestore = true;
                if (_currentUiState == AdapterUiState.Enabled && !_isRefreshingDevices)
                {
                    await RefreshTrayStateInBackgroundAsync();
                }
                return;
            }

            if (_isRefreshingDevices)
            {
                _refreshPending = true;
                if (force) _forceRefreshPending = true;
                return;
            }
            await RefreshDevicesAsync(force);
        }

        private struct UiThreadSwitch : System.Runtime.CompilerServices.INotifyCompletion
        {
            private readonly main _form;
            public UiThreadSwitch(main form) => _form = form;
            public UiThreadSwitch GetAwaiter() => this;
            public bool IsCompleted => !_form.CheckInvokeRequired() || _form.IsDisposed || _form.Disposing || _form._cts.IsCancellationRequested;
            public void OnCompleted(Action continuation)
            {
                if (_form.IsDisposed || _form.Disposing || _form._cts.IsCancellationRequested)
                {
                    continuation();
                    return;
                }
                try
                {
                    if (_form.IsHandleCreated)
                    {
                        _form.BeginInvoke(new Action(continuation));
                    }
                    else
                    {
                        _form._syncContext.Post(_ => continuation(), null);
                    }
                }
                catch (ObjectDisposedException) { continuation(); }
                catch (InvalidOperationException) { continuation(); }
            }
            public void GetResult() { }
        }

        /// <summary>
        /// Queries paired devices and rebuilds cards in a coalescing loop.
        /// THREAD SAFETY: Must ONLY be called on the UI thread to guard _isRefreshingDevices / _refreshPending.
        /// </summary>
        private async Task RefreshDevicesAsync(bool force = false)
        {
            if (this.IsDisposed || !this.IsHandleCreated || _cts.IsCancellationRequested) return;

            bool isBounceRunning = _devicePresenter != null ? _devicePresenter.IsRadioBounceInProgress : (_bluetoothManager != null && _bluetoothManager.IsRadioBounceInProgress);
            if (isBounceRunning)
            {
                // Suppress device list refresh while radio bounce is power-cycling the adapter (Fix Issue #6)
                return;
            }

            if (!IsAppVisible)
            {
                // Pause rebuilds while hidden or minimized to tray (Fix Issue #30),
                // but still keep tray tooltip/badge/alerts fresh when adapter is enabled.
                _needsRefreshOnRestore = true;
                if (_currentUiState == AdapterUiState.Enabled && !_isRefreshingDevices)
                {
                    await RefreshTrayStateInBackgroundAsync();
                }
                return;
            }

            if (_isRefreshingDevices)
            {
                _refreshPending = true;
                if (force) _forceRefreshPending = true;
                return;
            }

            _isRefreshingDevices = true;
            try
            {
                do
                {
                    int currentGen = unchecked(++_refreshGeneration);
                    bool currentForce = force || _forceRefreshPending;
                    force = false; // Reset method parameter so subsequent coalesced passes only use _forceRefreshPending
                    _refreshPending = false;
                    _forceRefreshPending = false;
                    IReadOnlyList<DeviceInfo> devices = null;
                    Exception queryException = null;
                    try
                    {
                        devices = await _bluetoothManager.GetPairedDevicesAsync(_cts.Token);
                    }
                    catch (OperationCanceledException oce)
                    {
                        queryException = oce;
                    }
                    catch (Exception ex)
                    {
                        queryException = ex;
                    }

                    await new UiThreadSwitch(this);

                    if (queryException is OperationCanceledException || _cts.IsCancellationRequested || this.IsDisposed || this.Disposing)
                    {
                        break;
                    }

                    if (queryException != null)
                    {
                        if (currentGen != _refreshGeneration) continue;
                        BluetoothManager.Log($"RefreshDevicesAsync exception: {queryException.Message}");
                        // Fix Issue #22: Preserve existing cards rather than wiping the list on a transient query error
                        continue;
                    }

                    if (currentGen != _refreshGeneration)
                    {
                        // Stale pass superseded by newer refresh or adapter state change (Fix Issue #21);
                        // continue to loop condition so any queued _refreshPending pass still runs.
                        continue;
                    }

                    if (!this.IsDisposed && this.IsHandleCreated && !_cts.IsCancellationRequested)
                    {
                        // If devices is null (e.g. suppressed during radio bounce), preserve existing cards (Fix Issue #6)
                        if (devices != null)
                        {
                            BuildDeviceCards(devices, currentForce);
                        }
                    }

                    if (!IsAppVisible && _refreshPending)
                    {
                        _needsRefreshOnRestore = true;
                        _refreshPending = false;
                        break;
                    }
                } while (_refreshPending && !_cts.IsCancellationRequested && !this.IsDisposed);
            }
            finally
            {
                _isRefreshingDevices = false;
                _forceRefreshPending = false;
            }
        }

        /// <summary>
        /// Updates operation feedback text and color safely on typeLabel.
        /// </summary>
        private void UpdateOperationFeedback(ulong address, string text, Color color, Label originalLabel = null)
        {
            if (this.IsDisposed || !this.IsHandleCreated) return;
            if (CheckInvokeRequired())
            {
                SafeBeginInvoke(() => UpdateOperationFeedback(address, text, color, originalLabel));
                return;
            }

            if (originalLabel != null && !originalLabel.IsDisposed)
            {
                originalLabel.Text = text;
                originalLabel.ForeColor = color;
                return;
            }

            if (_cardViews.TryGetValue(address, out var view) && view.TypeLabel != null && !view.TypeLabel.IsDisposed)
            {
                view.TypeLabel.Text = text;
                view.TypeLabel.ForeColor = color;
                return;
            }

            // Fallback: If card is tracked via panel controls
            if (panelDeviceList.IsHandleCreated && !panelDeviceList.IsDisposed)
            {
                foreach (Control ctrl in panelDeviceList.Controls)
                {
                    if (ctrl is Panel p && !p.IsDisposed && p.Tag is ulong cardAddr && cardAddr == address)
                    {
                        foreach (Control child in p.Controls)
                        {
                            if (child is Label lbl && lbl.Name == "typeLabel" && !lbl.IsDisposed)
                            {
                                lbl.Text = text;
                                lbl.ForeColor = color;
                                return;
                            }
                        }
                    }
                }
            }
        }



        /// <summary>
        /// Reconciles panelDeviceList in-place diffing by address, updating labels, icons,
        /// and positions without destroying controls under cursor (Fix Issues #27, #28, #36).
        /// </summary>
        private void BuildDeviceCards(IReadOnlyList<DeviceInfo> devices, bool force = false)
        {
            if (this.IsDisposed) return;

            if (CheckInvokeRequired())
            {
                SafeBeginInvoke(() => BuildDeviceCards(devices, force));
                return;
            }

            if (this.IsDisposed || !this.IsHandleCreated) return;

            UpdateTrayVisualsAndAlerts(devices);

            panelDeviceList.SuspendLayout();
            try
            {
                if (devices == null || devices.Count == 0)
                {
                    // Dispose and clear all existing device cards
                    foreach (var view in _cardViews.Values)
                    {
                        try { view.Card.Dispose(); } catch { }
                    }
                    _cardViews.Clear();

                    string emptyMessage = "No paired devices found";
                    if (_currentUiState == AdapterUiState.Disabled || _currentUiState == AdapterUiState.TurningOff || labelStatus.Text == "Disabled" || labelStatus.Text == "Turning Off...")
                    {
                        emptyMessage = "Bluetooth is turned off";
                    }
                    else if (_currentUiState == AdapterUiState.NoAdapter || labelStatus.Text == "No Adapter")
                    {
                        emptyMessage = "No Bluetooth adapter found";
                    }

                    if (_emptyLabel == null || _emptyLabel.IsDisposed)
                    {
                        _emptyLabel = new Label
                        {
                            ForeColor = Color.FromArgb(100, 100, 120),
                            Font = EmptyStateFont,
                            AutoSize = false,
                            TextAlign = ContentAlignment.MiddleCenter,
                            Size = new Size(panelDeviceList.ClientSize.Width, 80),
                            Location = new Point(0, 20),
                            BackColor = Color.Transparent
                        };
                        _emptyLabel.MouseUp += (s, ev) =>
                        {
                            if (ev.Button == MouseButtons.Right && !_emptyLabel.IsDisposed)
                            {
                                ShowEmptyAreaContextMenu(Cursor.Position);
                            }
                        };
                        panelDeviceList.Controls.Add(_emptyLabel);
                    }
                    _emptyLabel.Text = emptyMessage;
                    _emptyLabel.Visible = true;
                    _emptyLabel.Width = panelDeviceList.ClientSize.Width;
                    panelDeviceList.AutoScrollMinSize = new Size(0, 0);
                    return;
                }

                // Non-empty device list: hide empty label
                if (_emptyLabel != null && !_emptyLabel.IsDisposed)
                {
                    _emptyLabel.Visible = false;
                }

                ComputeDeviceListMetrics(devices.Count, out int cardWidth, out int cardHeight, out int totalHeight, out int batteryColX);

                string assetsDir = Path.Combine(Application.StartupPath, "assets");

                // 1) Remove stale cards for devices no longer paired/present
                var activeAddresses = new HashSet<ulong>();
                for (int i = 0; i < devices.Count; i++)
                {
                    activeAddresses.Add(devices[i].Address);
                }

                var staleAddresses = new List<ulong>();
                foreach (var kvp in _cardViews)
                {
                    if (!activeAddresses.Contains(kvp.Key))
                    {
                        staleAddresses.Add(kvp.Key);
                    }
                }

                foreach (var addr in staleAddresses)
                {
                    if (_cardViews.TryGetValue(addr, out var view))
                    {
                        _cardViews.Remove(addr);
                        panelDeviceList.Controls.Remove(view.Card);
                        try { view.Card.Dispose(); } catch { }
                    }
                }

                int scrollY = panelDeviceList.AutoScrollPosition.Y;

                // 2) Reconcile each device card in order
                for (int i = 0; i < devices.Count; i++)
                {
                    var device = devices[i];
                    bool isOdd = (i % 2 == 0);
                    Color baseBgColor = isOdd ? RowColorOdd : RowColorEven;
                    Color hoverBgColor = Color.FromArgb(baseBgColor.R + 10, baseBgColor.G + 10, baseBgColor.B + 15);
                    int targetY = (i * cardHeight) + scrollY;

                    Color accentColor = GetDeviceAccentColor(device.DeviceType);
                    if (!device.IsConnected)
                    {
                        accentColor = Color.FromArgb(70, 70, 80);
                    }

                    Color nameColor = device.IsConnected ? Color.FromArgb(220, 220, 235) : Color.FromArgb(140, 140, 150);
                    string inFlightText = null;
                    Color inFlightColor = Color.Empty;
                    if (_devicePresenter.TryGetInFlightStatus(device.Address, out string ifText, out Color ifColor) && !string.IsNullOrEmpty(ifText))
                    {
                        inFlightText = ifText;
                        inFlightColor = ifColor;
                    }
                    else if (_cardFeedbackHolds.TryGetValue(device.Address, out var hold) && !string.IsNullOrEmpty(hold.Text))
                    {
                        inFlightText = hold.Text;
                        inFlightColor = hold.Color;
                    }

                    bool isAutoConnect = _preferences.IsAutoConnectEnabled(device.Address);
                    string typeLabelText = device.IsConnected
                        ? $"Connected  \u2022  {(isAutoConnect ? "Auto  \u2022  " : "")}{(device.BatteryPercent.HasValue ? GetCompactDeviceTypeLabel(device.DeviceType) : GetDeviceTypeLabel(device.DeviceType))}"
                        : (isAutoConnect ? $"{GetDeviceTypeLabel(device.DeviceType)}  \u2022  Auto" : GetDeviceTypeLabel(device.DeviceType));
                    Color typeLabelColor = device.IsConnected
                        ? Color.FromArgb(220, accentColor.R, accentColor.G, accentColor.B)
                        : Color.FromArgb(100, 100, 110);

                    string batteryText = device.BatteryPercent.HasValue ? $"{device.BatteryPercent.Value}%" : "";
                    Color batteryColor = GetBatteryColor(device.BatteryPercent);
                    string batteryIcon = GetBatteryIconFileName(device.BatteryPercent);
                    string iconFile = GetDeviceIconFileName(device.DeviceType);

                    var vm = new DeviceViewModel(
                        device,
                        i,
                        inFlightText,
                        inFlightColor,
                        baseBgColor,
                        hoverBgColor,
                        accentColor,
                        nameColor,
                        typeLabelText,
                        typeLabelColor,
                        batteryText,
                        batteryColor,
                        batteryIcon,
                        iconFile);

                    if (_cardViews.TryGetValue(device.Address, out var view))
                    {
                        DeviceCardFactory.UpdateCardView(view, vm, device, targetY, cardWidth, cardHeight, batteryColX, assetsDir, LoadCachedIcon);
                        if (panelDeviceList.Controls.GetChildIndex(view.Card) != i)
                        {
                            panelDeviceList.Controls.SetChildIndex(view.Card, i);
                        }
                    }
                    else
                    {
                        var newView = DeviceCardFactory.CreateCardView(
                            vm,
                            device,
                            targetY,
                            cardWidth,
                            cardHeight,
                            batteryColX,
                            assetsDir,
                            CardNameFont,
                            CardTypeFont,
                            CardBatteryFont,
                            LoadCachedIcon,
                            OnCardClick,
                            OnCardRightClick);

                        _cardViews[device.Address] = newView;
                        panelDeviceList.Controls.Add(newView.Card);
                        if (panelDeviceList.Controls.GetChildIndex(newView.Card) != i)
                        {
                            panelDeviceList.Controls.SetChildIndex(newView.Card, i);
                        }
                    }
                }

                panelDeviceList.AutoScrollMinSize = new Size(0, totalHeight);
            }
            finally
            {
                panelDeviceList.ResumeLayout(true);
            }

            panelDeviceList.HorizontalScroll.Maximum = 0;
            panelDeviceList.HorizontalScroll.Enabled = false;
            panelDeviceList.HorizontalScroll.Visible = false;
        }

        private void CenterHeaderControls()
        {
            if (IsDisposed || Disposing) return;

            labelBluetooth.Left = 0;
            labelBluetooth.Width = panelHeader.Width;
            labelBluetooth.TextAlignment = ContentAlignment.MiddleCenter;

            labelStatus.Left = 0;
            labelStatus.Width = panelHeader.Width;
            labelStatus.TextAlignment = ContentAlignment.MiddleCenter;

            pictureBoxBT.Left = (panelHeader.Width - pictureBoxBT.Width) / 2;
            on_off.Left = (panelHeader.Width - on_off.Width) / 2;

            labelDevicesHeader.Width = Math.Max(0, this.ClientSize.Width - 40);

            labelFooter.Left = 0;
            labelFooter.Width = this.ClientSize.Width;
            labelFooter.TextAlignment = ContentAlignment.MiddleCenter;
        }

        private void ComputeDeviceListMetrics(int deviceCount, out int cardWidth, out int cardHeight, out int totalHeight, out int batteryColX)
        {
            cardHeight = 72;
            totalHeight = deviceCount * cardHeight;
            bool needsVerticalScroll = totalHeight > panelDeviceList.ClientSize.Height;
            int availableWidth = panelDeviceList.Width;
            cardWidth = needsVerticalScroll
                ? (availableWidth - SystemInformation.VerticalScrollBarWidth)
                : availableWidth;
            cardWidth = Math.Max(160, cardWidth);
            const int batteryColWidth = 76;
            const int rightPad = 10;
            batteryColX = Math.Max(80, cardWidth - batteryColWidth - rightPad);
        }

        private void LayoutDeviceCardsForCurrentSize()
        {
            if (!_isLoaded || IsDisposed || !IsHandleCreated || this.WindowState == FormWindowState.Minimized || panelDeviceList.Width <= 0)
                return;

            if (_emptyLabel != null && !_emptyLabel.IsDisposed)
            {
                _emptyLabel.Width = panelDeviceList.ClientSize.Width;
            }

            if (_cardViews.Count == 0) return;

            ComputeDeviceListMetrics(_cardViews.Count, out int cardWidth, out int cardHeight, out _, out int batteryColX);
            panelDeviceList.SuspendLayout();
            try
            {
                foreach (var view in _cardViews.Values)
                {
                    DeviceCardFactory.ResizeCardView(view, cardWidth, cardHeight, batteryColX);
                }
            }
            finally
            {
                panelDeviceList.ResumeLayout(true);
            }

            panelDeviceList.HorizontalScroll.Maximum = 0;
            panelDeviceList.HorizontalScroll.Enabled = false;
            panelDeviceList.HorizontalScroll.Visible = false;
        }

        private void ClearCardFeedbackHolds()
        {
            if (_cardFeedbackHolds.Count == 0) return;

            var holds = new List<CardFeedbackHold>(_cardFeedbackHolds.Values);
            _cardFeedbackHolds.Clear();
            foreach (var hold in holds)
            {
                try { hold.HoldCts?.Cancel(); } catch { }
            }
        }

        private static bool TryGetPostOperationFeedback(
            DeviceOperationResult result,
            DeviceInfo device,
            bool userIntentConnect,
            out string feedbackText,
            out Color feedbackColor,
            out int holdMs)
        {
            Color errorColor = Color.FromArgb(230, 80, 80);
            feedbackText = null;
            feedbackColor = Color.Empty;
            holdMs = 0;

            if (result == null) return false;

            switch (result.Status)
            {
                case DeviceOperationStatus.Failed:
                    feedbackText = userIntentConnect ? "Failed (Try Reset BT)" : "Disconnect failed";
                    feedbackColor = errorColor;
                    holdMs = 1500;
                    BluetoothManager.Log($"Connection failed for '{device.Name}'. If in range, user can trigger 'Reset Bluetooth' from tray.");
                    return true;
                case DeviceOperationStatus.AccessDenied:
                    feedbackText = "Elevation required";
                    feedbackColor = errorColor;
                    holdMs = 1500;
                    return true;
                case DeviceOperationStatus.PeripheralInputProtected:
                    feedbackText = "Input in use (Reset skipped)";
                    feedbackColor = errorColor;
                    holdMs = 1500;
                    return true;
                case DeviceOperationStatus.RadioOff:
                    feedbackText = "Bluetooth is OFF";
                    feedbackColor = errorColor;
                    holdMs = 1500;
                    return true;
                case DeviceOperationStatus.TimedOut:
                    feedbackText = "Timed out";
                    feedbackColor = errorColor;
                    holdMs = 1500;
                    return true;
                case DeviceOperationStatus.DeviceNotFound:
                    feedbackText = "Device not found";
                    feedbackColor = errorColor;
                    holdMs = 1500;
                    return true;
                default:
                    if (result.IsSuccess)
                    {
                        holdMs = 200;
                        return true;
                    }
                    return false;
            }
        }

        private async void OnCardClick(DeviceCardView view)
        {
            if (this.IsDisposed || this.Disposing || !this.IsHandleCreated || _cts.IsCancellationRequested || view == null || view.Card.IsDisposed)
                return;

            await TriggerDeviceToggleAsync(view.BoundDevice, view);
        }

        private async Task TriggerDeviceToggleAsync(DeviceInfo device, DeviceCardView view)
        {
            if (this.IsDisposed || this.Disposing || !this.IsHandleCreated || _cts.IsCancellationRequested || device == null)
                return;

            try
            {
                ulong addr = device.Address;
                if (_cardFeedbackHolds.ContainsKey(addr) || _devicePresenter.TryGetInFlightStatus(addr, out _, out _))
                {
                    return;
                }

                Label targetLabel = (view != null && view.TypeLabel != null && !view.TypeLabel.IsDisposed) ? view.TypeLabel : null;
                bool userIntentConnect = !device.IsConnected;
                BluetoothManager.Log($"User clicked device '{device.Name}' ({addr:X12}), requestedAction={(userIntentConnect ? "Connect" : "Disconnect")}");

                // Immediate visual feedback upon click (Fix Issue #12)
                UpdateOperationFeedback(addr, userIntentConnect ? "Connecting..." : "Disconnecting...", Color.FromArgb(255, 190, 50), targetLabel);

                DeviceOperationResult result = await _devicePresenter.ExecuteDeviceToggleAsync(
                    device,
                    _cts.Token,
                    (statusText, statusColor) => UpdateOperationFeedback(addr, statusText, statusColor, targetLabel)
                );

                if (this.IsDisposed || this.Disposing || !this.IsHandleCreated || _cts.IsCancellationRequested) return;

                if (result.Status == DeviceOperationStatus.Cancelled)
                {
                    if (result.Message == "Operation already in flight" ||
                        _isTogglingAdapter ||
                        _cts.IsCancellationRequested ||
                        _currentUiState != AdapterUiState.Enabled)
                    {
                        // Duplicate click or cancelled due to adapter toggle/off/shutdown;
                        // do not probe radio state mid-toggle or overwrite TurningOff/Disabled state.
                        return;
                    }

                    try
                    {
                        await RefreshDevicesOrTrayAfterActionAsync();
                    }
                    catch (Exception ex)
                    {
                        BluetoothManager.Log($"OnCardClick cancelled refresh exception: {ex.Message}");
                    }
                    return;
                }

                bool holdCancelled = false;
                if (!_cts.IsCancellationRequested &&
                    TryGetPostOperationFeedback(result, device, userIntentConnect, out string feedbackText, out Color feedbackColor, out int holdMs))
                {
                    using (var holdCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
                    {
                        long holdToken = ++_nextFeedbackHoldToken;
                        _cardFeedbackHolds[addr] = new CardFeedbackHold(holdToken, feedbackText, feedbackColor, holdCts);

                        if (!string.IsNullOrEmpty(feedbackText))
                        {
                            UpdateOperationFeedback(addr, feedbackText, feedbackColor, (targetLabel != null && !targetLabel.IsDisposed) ? targetLabel : null);
                        }

                        try
                        {
                            await Task.Delay(holdMs, holdCts.Token);
                        }
                        catch (OperationCanceledException)
                        {
                            holdCancelled = true;
                        }
                        finally
                        {
                            if (_cardFeedbackHolds.TryGetValue(addr, out var existingHold) && existingHold.Token == holdToken)
                            {
                                _cardFeedbackHolds.Remove(addr);
                            }
                        }
                    }
                }

                if (!holdCancelled && !_isTogglingAdapter && !this.IsDisposed && !this.Disposing && this.IsHandleCreated && !_cts.IsCancellationRequested)
                {
                    try
                    {
                        await RefreshAdapterStateAsync();
                        await RefreshDevicesOrTrayAfterActionAsync();
                    }
                    catch (Exception ex)
                    {
                        BluetoothManager.Log($"OnCardClick refresh exception: {ex.Message}");
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                BluetoothManager.Log($"TriggerDeviceToggleAsync exception: {ex.Message}");
            }
        }

        private async Task RefreshDevicesOrTrayAfterActionAsync()
        {
            _bluetoothManager.InvalidateDeviceSnapshotCache();
            if (IsAppVisible)
            {
                await RefreshDevicesIfIdleAsync(force: true);
            }
            else if (_currentUiState == AdapterUiState.Enabled)
            {
                _needsRefreshOnRestore = true;
                await RefreshTrayStateInBackgroundAsync();
            }
        }

        private static void ClearAndDisposeItems(ToolStripItemCollection collection)
        {
            if (collection == null || collection.Count == 0) return;

            var items = new ToolStripItem[collection.Count];
            collection.CopyTo(items, 0);
            collection.Clear();

            for (int i = 0; i < items.Length; i++)
            {
                var item = items[i];
                if (item == null) continue;
                if (item is ToolStripDropDownItem dropDown)
                {
                    try { ClearAndDisposeItems(dropDown.DropDownItems); } catch { }
                }
                try { item.Dispose(); } catch { }
            }
        }

        private static void DisposeContextMenu(ref ContextMenuStrip menu)
        {
            var existing = menu;
            menu = null;
            if (existing == null) return;
            try { ClearAndDisposeItems(existing.Items); } catch { }
            try { existing.Dispose(); } catch { }
        }

        private void OnCardRightClick(DeviceCardView view, Point screenPoint)
        {
            if (IsDisposed || Disposing || !IsHandleCreated || _cts.IsCancellationRequested || view == null || view.Card.IsDisposed)
                return;

            DeviceInfo device = view.BoundDevice;
            if (device == null) return;

            bool isInFlight = _cardFeedbackHolds.ContainsKey(device.Address) ||
                              _devicePresenter.TryGetInFlightStatus(device.Address, out _, out _);

            DisposeContextMenu(ref _cardContextMenu);
            _cardContextMenu = new ContextMenuStrip();

            var toggleItem = new ToolStripMenuItem(device.IsConnected ? "Disconnect" : "Connect");
            toggleItem.Enabled = !isInFlight && _currentUiState == AdapterUiState.Enabled;
            toggleItem.Click += (s, ev) => _ = TriggerDeviceToggleAsync(device, view);
            _cardContextMenu.Items.Add(toggleItem);

            bool autoEnabled = _preferences.IsAutoConnectEnabled(device.Address);
            var autoItem = new ToolStripMenuItem("Auto-Connect on Startup / Wake")
            {
                Checked = autoEnabled
            };
            autoItem.Click += (s, ev) =>
            {
                bool next = !_preferences.IsAutoConnectEnabled(device.Address);
                _preferences.SetAutoConnectEnabled(device.Address, next);
                BuildDeviceCards(_lastDevicesSnapshot, force: true);
                if (next && !device.IsConnected && _currentUiState == AdapterUiState.Enabled)
                {
                    _ = TriggerAutoConnectAsync("user enabled auto-connect");
                }
            };
            _cardContextMenu.Items.Add(autoItem);

            _cardContextMenu.Items.Add(new ToolStripSeparator());

            var unpairItem = new ToolStripMenuItem("Remove / Unpair Device…");
            unpairItem.Enabled = !isInFlight;
            unpairItem.Click += (s, ev) => _ = UnpairDeviceWithConfirmationAsync(device, view);
            _cardContextMenu.Items.Add(unpairItem);

            _cardContextMenu.Show(screenPoint);
        }

        private void ShowEmptyAreaContextMenu(Point screenPoint)
        {
            if (IsDisposed || Disposing || !IsHandleCreated || _cts.IsCancellationRequested)
                return;

            DisposeContextMenu(ref _cardContextMenu);
            _cardContextMenu = new ContextMenuStrip();
            _cardContextMenu.Items.Add("Pair New Device…", null, (s, ev) => OpenWindowsBluetoothSettings());
            _cardContextMenu.Show(screenPoint);
        }

        private void OpenWindowsBluetoothSettings()
        {
            try
            {
                Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                BluetoothManager.Log($"OpenWindowsBluetoothSettings exception: {ex.Message}");
                MessageBox.Show("Could not open Windows Bluetooth Settings.", "Connectify", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private async Task UnpairDeviceWithConfirmationAsync(DeviceInfo device, DeviceCardView view)
        {
            if (device == null || IsDisposed || Disposing || !IsHandleCreated || _cts.IsCancellationRequested)
                return;

            try
            {
                string prompt = $"Remove and unpair '{device.Name}' from Windows Bluetooth?\n\nYou will need to pair it again to reconnect.";
                DialogResult confirm = (IsAppVisible && IsHandleCreated)
                    ? MessageBox.Show(this, prompt, "Unpair Device", MessageBoxButtons.YesNo, MessageBoxIcon.Warning)
                    : MessageBox.Show(prompt, "Unpair Device", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);

                if (confirm != DialogResult.Yes) return;
                if (IsDisposed || Disposing || !IsHandleCreated || _cts.IsCancellationRequested) return;

                ulong addr = device.Address;
                if (_cardFeedbackHolds.ContainsKey(addr) || _devicePresenter.TryGetInFlightStatus(addr, out _, out _))
                {
                    return;
                }

                Label targetLabel = (view != null && view.TypeLabel != null && !view.TypeLabel.IsDisposed) ? view.TypeLabel : null;
                UpdateOperationFeedback(addr, "Unpairing...", Color.FromArgb(255, 190, 50), targetLabel);

                DeviceOperationResult result = await _devicePresenter.ExecuteDeviceUnpairAsync(
                    device,
                    _cts.Token,
                    (statusText, statusColor) => UpdateOperationFeedback(addr, statusText, statusColor, targetLabel));

                if (IsDisposed || Disposing || !IsHandleCreated || _cts.IsCancellationRequested) return;

                if (result.IsSuccess)
                {
                    _preferences.SetAutoConnectEnabled(addr, false);
                    _lowBatteryPolicy.ClearDevice(addr);
                    if (_lastDevicesSnapshot != null && _lastDevicesSnapshot.Count > 0)
                    {
                        var remaining = new List<DeviceInfo>(_lastDevicesSnapshot.Count);
                        bool removedFromSnapshot = false;
                        for (int i = 0; i < _lastDevicesSnapshot.Count; i++)
                        {
                            var snapDev = _lastDevicesSnapshot[i];
                            if (snapDev != null && snapDev.Address == addr)
                            {
                                removedFromSnapshot = true;
                                continue;
                            }
                            if (snapDev != null) remaining.Add(snapDev);
                        }
                        if (removedFromSnapshot)
                        {
                            if (_currentUiState == AdapterUiState.Enabled)
                            {
                                UpdateTrayVisualsAndAlerts(remaining);
                            }
                            else
                            {
                                _lastDevicesSnapshot = remaining;
                            }
                        }
                    }
                    await RefreshDevicesOrTrayAfterActionAsync();
                }
                else if (result.Status != DeviceOperationStatus.Cancelled)
                {
                    string errText = result.Status == DeviceOperationStatus.AccessDenied ? "Elevation required" : "Unpair failed";
                    Color errColor = Color.FromArgb(230, 80, 80);
                    using (var holdCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
                    {
                        long holdToken = ++_nextFeedbackHoldToken;
                        _cardFeedbackHolds[addr] = new CardFeedbackHold(holdToken, errText, errColor, holdCts);
                        UpdateOperationFeedback(addr, errText, errColor, (targetLabel != null && !targetLabel.IsDisposed) ? targetLabel : null);
                        try { await Task.Delay(1500, holdCts.Token); }
                        catch (OperationCanceledException) { }
                        finally
                        {
                            if (_cardFeedbackHolds.TryGetValue(addr, out var existingHold) && existingHold.Token == holdToken)
                            {
                                _cardFeedbackHolds.Remove(addr);
                            }
                        }
                    }

                    if (!IsDisposed && !Disposing && IsHandleCreated && !_cts.IsCancellationRequested)
                    {
                        await RefreshDevicesOrTrayAfterActionAsync();
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                BluetoothManager.Log($"UnpairDeviceWithConfirmationAsync exception: {ex.Message}");
            }
        }

        private static TrayAdapterMode ToTrayAdapterMode(AdapterUiState state)
        {
            switch (state)
            {
                case AdapterUiState.Enabled: return TrayAdapterMode.Enabled;
                case AdapterUiState.Disabled: return TrayAdapterMode.Disabled;
                case AdapterUiState.TurningOn: return TrayAdapterMode.TurningOn;
                case AdapterUiState.TurningOff: return TrayAdapterMode.TurningOff;
                case AdapterUiState.Reconnecting: return TrayAdapterMode.Reconnecting;
                default: return TrayAdapterMode.NoAdapter;
            }
        }

        private void UpdateTrayVisualsAndAlerts(IReadOnlyList<DeviceInfo> devices)
        {
            _lastDevicesSnapshot = devices ?? Array.Empty<DeviceInfo>();
            if (_trayIcon == null || IsDisposed || Disposing) return;

            var summaries = new List<TrayDeviceSummary>(_lastDevicesSnapshot.Count);
            var alertInput = new List<(ulong Address, string Name, bool IsConnected, int? BatteryPercent)>(_lastDevicesSnapshot.Count);

            for (int i = 0; i < _lastDevicesSnapshot.Count; i++)
            {
                var d = _lastDevicesSnapshot[i];
                if (d == null) continue;
                summaries.Add(new TrayDeviceSummary(d.Name, d.IsConnected, d.BatteryPercent));
                alertInput.Add((d.Address, d.Name, d.IsConnected, d.BatteryPercent));
            }

            string tooltip = TrayStatusFormatter.BuildTooltipText(ToTrayAdapterMode(_currentUiState), summaries);
            if (tooltip.Length > TrayStatusFormatter.MaxNotifyIconTextLength)
            {
                tooltip = tooltip.Substring(0, TrayStatusFormatter.MaxNotifyIconTextLength - 3) + "...";
            }
            try
            {
                if (_trayIcon.Text != tooltip)
                {
                    _trayIcon.Text = tooltip;
                }
            }
            catch { }

            int? lowestBatt = (_preferences.TrayBatteryBadgeEnabled && _currentUiState == AdapterUiState.Enabled)
                ? TrayStatusFormatter.GetLowestConnectedBattery(summaries)
                : null;

            if (lowestBatt != _lastTrayBadgeLevel)
            {
                Icon oldDynamic = _dynamicTrayIcon;
                Icon nextDynamic = null;
                try
                {
                    if (lowestBatt.HasValue)
                    {
                        nextDynamic = TrayIconRenderer.CreateBatteryBadgeIcon(lowestBatt.Value);
                        _trayIcon.Icon = nextDynamic;
                        _dynamicTrayIcon = nextDynamic;
                    }
                    else
                    {
                        _trayIcon.Icon = this.Icon;
                        _dynamicTrayIcon = null;
                    }
                    _lastTrayBadgeLevel = lowestBatt;
                }
                catch (Exception ex)
                {
                    nextDynamic?.Dispose();
                    BluetoothManager.Log($"Tray badge update exception: {ex.Message}");
                }
                finally
                {
                    if (oldDynamic != null && !ReferenceEquals(oldDynamic, _dynamicTrayIcon))
                    {
                        try { oldDynamic.Dispose(); } catch { }
                    }
                }
            }

            if (_currentUiState == AdapterUiState.Enabled && _preferences.LowBatteryAlertsEnabled)
            {
                var alerts = _lowBatteryPolicy.Evaluate(alertInput, true, _preferences.LowBatteryThreshold, DateTime.UtcNow);
                for (int i = 0; i < alerts.Count; i++)
                {
                    var alert = alerts[i];
                    try
                    {
                        _trayIcon.ShowBalloonTip(
                            5000,
                            "Connectify — Low Battery",
                            $"{alert.DeviceName} is at {alert.BatteryPercent}%.",
                            ToolTipIcon.Warning);
                    }
                    catch { }
                }
            }
        }

        private async Task RefreshTrayStateInBackgroundAsync()
        {
            if (IsDisposed || Disposing || _cts.IsCancellationRequested)
                return;

            bool isBounceRunning = _devicePresenter != null ? _devicePresenter.IsRadioBounceInProgress : (_bluetoothManager != null && _bluetoothManager.IsRadioBounceInProgress);
            if (isBounceRunning || _isTogglingAdapter) return;

            if (_isRefreshingTrayState)
            {
                _trayRefreshPending = true;
                return;
            }

            _isRefreshingTrayState = true;
            try
            {
                do
                {
                    _trayRefreshPending = false;
                    var devices = await _bluetoothManager.GetPairedDevicesAsync(_cts.Token);
                    await new UiThreadSwitch(this);
                    if (!IsDisposed && !Disposing && !_cts.IsCancellationRequested && devices != null && _currentUiState == AdapterUiState.Enabled)
                    {
                        UpdateTrayVisualsAndAlerts(devices);
                    }
                }
                while (_trayRefreshPending && !IsDisposed && !Disposing && !_cts.IsCancellationRequested &&
                       _currentUiState == AdapterUiState.Enabled && !_isTogglingAdapter);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                BluetoothManager.Log($"RefreshTrayStateInBackgroundAsync exception: {ex.Message}");
            }
            finally
            {
                _isRefreshingTrayState = false;
                _trayRefreshPending = false;
            }
        }

        private void RebuildTrayMenu()
        {
            if (_trayMenu == null || IsDisposed || Disposing) return;

            ClearAndDisposeItems(_trayMenu.Items);

            var showHideItem = new ToolStripMenuItem(IsAppVisible ? "Hide Connectify" : "Show Connectify");
            showHideItem.Font = TrayBoldFont;
            showHideItem.Click += (s, ev) =>
            {
                if (IsAppVisible) this.Hide();
                else ShowAndActivate();
            };
            _trayMenu.Items.Add(showHideItem);

            bool isBounceRunning = _devicePresenter != null ? _devicePresenter.IsRadioBounceInProgress : (_bluetoothManager != null && _bluetoothManager.IsRadioBounceInProgress);
            bool isOn = (_currentUiState == AdapterUiState.Enabled);
            string btLabel;
            switch (_currentUiState)
            {
                case AdapterUiState.NoAdapter:
                    btLabel = "Bluetooth: No Adapter";
                    break;
                case AdapterUiState.TurningOn:
                    btLabel = "Bluetooth: Turning On...";
                    break;
                case AdapterUiState.TurningOff:
                    btLabel = "Bluetooth: Turning Off...";
                    break;
                case AdapterUiState.Reconnecting:
                    btLabel = "Bluetooth: Reconnecting...";
                    break;
                case AdapterUiState.Enabled:
                    btLabel = "Bluetooth: On";
                    break;
                default:
                    btLabel = "Bluetooth: Off";
                    break;
            }
            var btToggleItem = new ToolStripMenuItem(btLabel)
            {
                Checked = isOn,
                Enabled = !_isTogglingAdapter && !isBounceRunning &&
                          (_currentUiState == AdapterUiState.Enabled || _currentUiState == AdapterUiState.Disabled)
            };
            btToggleItem.Click += (s, ev) => _ = SetAdapterStateFromUiAsync(!isOn);
            _trayMenu.Items.Add(btToggleItem);

            _trayMenu.Items.Add(new ToolStripSeparator());

            if (_currentUiState == AdapterUiState.NoAdapter)
            {
                _trayMenu.Items.Add(new ToolStripMenuItem("No Bluetooth adapter found") { Enabled = false });
            }
            else if (_currentUiState == AdapterUiState.Disabled || _currentUiState == AdapterUiState.TurningOff)
            {
                _trayMenu.Items.Add(new ToolStripMenuItem("Bluetooth is turned off") { Enabled = false });
            }
            else if (_currentUiState == AdapterUiState.TurningOn)
            {
                _trayMenu.Items.Add(new ToolStripMenuItem("Turning Bluetooth on...") { Enabled = false });
            }
            else if (_lastDevicesSnapshot == null || _lastDevicesSnapshot.Count == 0)
            {
                _trayMenu.Items.Add(new ToolStripMenuItem("No paired devices") { Enabled = false });
            }
            else
            {
                for (int i = 0; i < _lastDevicesSnapshot.Count; i++)
                {
                    var dev = _lastDevicesSnapshot[i];
                    if (dev == null) continue;

                    string inFlightText = null;
                    bool inFlight = _devicePresenter != null &&
                                    _devicePresenter.TryGetInFlightStatus(dev.Address, out inFlightText, out _) &&
                                    !string.IsNullOrEmpty(inFlightText);

                    string text = inFlight
                        ? $"{dev.Name} — {inFlightText}"
                        : (dev.BatteryPercent.HasValue ? $"{dev.Name} ({dev.BatteryPercent.Value}%)" : dev.Name);

                    var devItem = new ToolStripMenuItem(text)
                    {
                        Checked = dev.IsConnected,
                        Enabled = isOn && !inFlight && !_cardFeedbackHolds.ContainsKey(dev.Address)
                    };
                    devItem.Click += (s, ev) =>
                    {
                        _cardViews.TryGetValue(dev.Address, out var cv);
                        _ = TriggerDeviceToggleAsync(dev, cv);
                    };
                    _trayMenu.Items.Add(devItem);
                }
            }

            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add("Pair New Device…", null, (s, ev) => OpenWindowsBluetoothSettings());

            var settingsMenu = new ToolStripMenuItem("Settings");

            var startupItem = new ToolStripMenuItem("Start with Windows")
            {
                Checked = IsStartupEnabled()
            };
            startupItem.Click += (s, ev) => SetStartup(!IsStartupEnabled());
            settingsMenu.DropDownItems.Add(startupItem);

            var hotkeyItem = new ToolStripMenuItem("Global Hotkey (Ctrl+Alt+B)")
            {
                Checked = _preferences.GlobalHotkeyEnabled
            };
            hotkeyItem.Click += (s, ev) =>
            {
                bool next = !_preferences.GlobalHotkeyEnabled;
                _preferences.GlobalHotkeyEnabled = next;
                if (next) RegisterGlobalHotkey();
                else UnregisterGlobalHotkey();
            };
            settingsMenu.DropDownItems.Add(hotkeyItem);

            var badgeItem = new ToolStripMenuItem("Tray Battery Badge")
            {
                Checked = _preferences.TrayBatteryBadgeEnabled
            };
            badgeItem.Click += (s, ev) =>
            {
                _preferences.TrayBatteryBadgeEnabled = !_preferences.TrayBatteryBadgeEnabled;
                UpdateTrayVisualsAndAlerts(_lastDevicesSnapshot);
            };
            settingsMenu.DropDownItems.Add(badgeItem);

            var alertsMenu = new ToolStripMenuItem("Low-Battery Alerts");
            bool alertsOn = _preferences.LowBatteryAlertsEnabled;
            int currentThresh = _preferences.LowBatteryThreshold;

            var alertsOffItem = new ToolStripMenuItem("Off") { Checked = !alertsOn };
            alertsOffItem.Click += (s, ev) => { _preferences.LowBatteryAlertsEnabled = false; };
            alertsMenu.DropDownItems.Add(alertsOffItem);

            foreach (int pct in new[] { 15, 20, 25 })
            {
                int capturedPct = pct;
                var pctItem = new ToolStripMenuItem($"{capturedPct}%")
                {
                    Checked = alertsOn && currentThresh == capturedPct
                };
                pctItem.Click += (s, ev) =>
                {
                    _preferences.LowBatteryThreshold = capturedPct;
                    _preferences.LowBatteryAlertsEnabled = true;
                    UpdateTrayVisualsAndAlerts(_lastDevicesSnapshot);
                };
                alertsMenu.DropDownItems.Add(pctItem);
            }
            settingsMenu.DropDownItems.Add(alertsMenu);

            bool autoBounce = _devicePresenter != null ? _devicePresenter.AllowAutomaticRadioBounce : BluetoothManager.AllowAutomaticRadioBounce;
            var autoBounceItem = new ToolStripMenuItem("Allow automatic radio bounce")
            {
                Checked = autoBounce
            };
            autoBounceItem.Click += (s, ev) =>
            {
                bool current = _devicePresenter != null ? _devicePresenter.AllowAutomaticRadioBounce : BluetoothManager.AllowAutomaticRadioBounce;
                bool next = !current;
                if (_devicePresenter != null) _devicePresenter.AllowAutomaticRadioBounce = next;
                else BluetoothManager.AllowAutomaticRadioBounce = next;
            };
            settingsMenu.DropDownItems.Add(autoBounceItem);

            settingsMenu.DropDownItems.Add(new ToolStripSeparator());
            settingsMenu.DropDownItems.Add("Reset Bluetooth (disconnects other devices)", null, async (s, ev) =>
            {
                await ResetBluetoothWithConfirmationAsync();
            });

            _trayMenu.Items.Add(settingsMenu);
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add("Exit", null, (s, ev) => SafeBeginInvoke(() => Application.Exit()));
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume && !IsDisposed && !Disposing && !_cts.IsCancellationRequested)
            {
                SafeBeginInvoke(() => _ = HandleSystemResumeAsync());
            }
        }

        private async Task HandleSystemResumeAsync()
        {
            if (IsDisposed || Disposing || _cts.IsCancellationRequested) return;
            try
            {
                await Task.Delay(3500, _cts.Token);
                if (IsDisposed || Disposing || _cts.IsCancellationRequested) return;

                await RefreshAdapterStateCoreAsync(forceRefresh: true);
                if (_currentUiState == AdapterUiState.Enabled)
                {
                    await RefreshDevicesOrTrayAfterActionAsync();
                    await TriggerAutoConnectAsync("system wake");
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                BluetoothManager.Log($"HandleSystemResumeAsync exception: {ex.Message}");
            }
        }

        private async Task TriggerAutoConnectAsync(string reason, int initialDelayMs = 0)
        {
            if (IsDisposed || Disposing || _cts.IsCancellationRequested) return;

            var initialAddresses = _preferences.GetAutoConnectAddresses();
            if (initialAddresses.Count == 0) return;

            if (!_autoConnectSemaphore.Wait(0))
            {
                _autoConnectPending = true;
                return;
            }

            try
            {
                bool firstPass = true;
                do
                {
                    _autoConnectPending = false;
                    if (firstPass && initialDelayMs > 0)
                    {
                        await Task.Delay(initialDelayMs, _cts.Token);
                    }
                    firstPass = false;

                    if (IsDisposed || Disposing || _cts.IsCancellationRequested) return;
                    if (_currentUiState != AdapterUiState.Enabled || _isTogglingAdapter ||
                        (_devicePresenter != null && _devicePresenter.IsRadioBounceInProgress) ||
                        _bluetoothManager.UserRequestedAdapterOff)
                    {
                        return;
                    }

                    var autoAddresses = _preferences.GetAutoConnectAddresses();
                    if (autoAddresses.Count == 0) continue;

                    BluetoothManager.Log($"Auto-Connect ({reason}): Checking {autoAddresses.Count} configured device(s)...");
                    var paired = await _bluetoothManager.GetPairedDevicesAsync(_cts.Token);
                    if (paired == null || IsDisposed || Disposing || _cts.IsCancellationRequested) return;

                    var targetSet = new HashSet<ulong>(autoAddresses);
                    bool anyAttempted = false;

                    for (int i = 0; i < paired.Count; i++)
                    {
                        if (IsDisposed || Disposing || _cts.IsCancellationRequested ||
                            _currentUiState != AdapterUiState.Enabled || _bluetoothManager.UserRequestedAdapterOff)
                        {
                            break;
                        }

                        var dev = paired[i];
                        if (dev == null || dev.IsConnected || !targetSet.Contains(dev.Address))
                            continue;

                        bool alreadyConnectedInSnapshot = false;
                        if (_lastDevicesSnapshot != null)
                        {
                            for (int j = 0; j < _lastDevicesSnapshot.Count; j++)
                            {
                                var snap = _lastDevicesSnapshot[j];
                                if (snap != null && snap.Address == dev.Address && snap.IsConnected)
                                {
                                    alreadyConnectedInSnapshot = true;
                                    break;
                                }
                            }
                        }
                        if (alreadyConnectedInSnapshot) continue;

                        if (_devicePresenter.TryGetInFlightStatus(dev.Address, out _, out _))
                            continue;

                        anyAttempted = true;
                        _cardViews.TryGetValue(dev.Address, out var view);
                        Label targetLabel = (view != null && view.TypeLabel != null && !view.TypeLabel.IsDisposed) ? view.TypeLabel : null;
                        UpdateOperationFeedback(dev.Address, "Connecting...", Color.FromArgb(255, 190, 50), targetLabel);

                        var res = await _devicePresenter.ExecuteDeviceToggleAsync(
                            dev,
                            _cts.Token,
                            (txt, col) => UpdateOperationFeedback(dev.Address, txt, col, targetLabel));

                        BluetoothManager.Log($"Auto-Connect ({reason}) for '{dev.Name}' ({dev.Address:X12}) -> {res.Status}");
                    }

                    if (anyAttempted && !IsDisposed && !Disposing && !_cts.IsCancellationRequested)
                    {
                        await RefreshDevicesOrTrayAfterActionAsync();
                    }
                }
                while (_autoConnectPending && !IsDisposed && !Disposing && !_cts.IsCancellationRequested);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                BluetoothManager.Log($"TriggerAutoConnectAsync ({reason}) exception: {ex.Message}");
            }
            finally
            {
                _autoConnectPending = false;
                try { _autoConnectSemaphore.Release(); } catch (ObjectDisposedException) { }
            }
        }

        // ── Device type helpers ───────────────────────────────────────────────

        private static string GetDeviceIconFileName(BluetoothDeviceType type)
        {
            switch (type)
            {
                case BluetoothDeviceType.Earbuds:     return "earbud_headphones_60px.png";
                case BluetoothDeviceType.Headphones:  return "headset_60px.png";
                case BluetoothDeviceType.Headset:     return "headset_60px.png";
                case BluetoothDeviceType.Speaker:     return "subwoofer_60px.png";
                case BluetoothDeviceType.Microphone:  return "microphone_60px.png";
                case BluetoothDeviceType.Mouse:       return "mouse_60px.png";
                case BluetoothDeviceType.Keyboard:    return "keyboard_60px.png";
                case BluetoothDeviceType.Controller:  return "game_controller_60px.png";
                case BluetoothDeviceType.Phone:       return "Smartphone_60px.png";
                case BluetoothDeviceType.Smartwatch:  return "smart_watch_60px.png";
                case BluetoothDeviceType.Computer:    return "Smartphone_60px.png"; // Fallback
                case BluetoothDeviceType.AudioDevice: return "subwoofer_60px.png"; // Fallback
                default:                              return "Smartphone_60px.png"; // Fallback
            }
        }

        /// <summary>
        /// Maps a nullable battery percentage to the correct battery icon asset.
        /// Returns null when battery is unknown so the UI can hide the icon.
        /// </summary>
        private static string GetBatteryIconFileName(int? battery)
        {
            if (!battery.HasValue) return null;          // unknown — hide icon
            if (battery.Value >= 85)  return "full_battery_480px.png";              // 85-100 %
            if (battery.Value >= 21)  return "Almost Charged Battery_480px.png";   // 21-84  %
            return "empty_battery_480px.png";                                       // 0-20   %
        }

        private static string GetCompactDeviceTypeLabel(BluetoothDeviceType type)
        {
            switch (type)
            {
                case BluetoothDeviceType.Earbuds:     return "Earbuds";
                case BluetoothDeviceType.Headphones:  return "Headphones";
                case BluetoothDeviceType.Headset:     return "Headset";
                case BluetoothDeviceType.Speaker:     return "Speaker";
                case BluetoothDeviceType.Microphone:  return "Microphone";
                case BluetoothDeviceType.Mouse:       return "Mouse";
                case BluetoothDeviceType.Keyboard:    return "Keyboard";
                case BluetoothDeviceType.Controller:  return "Controller";
                case BluetoothDeviceType.Phone:       return "Smartphone";
                case BluetoothDeviceType.Smartwatch:  return "Smartwatch";
                case BluetoothDeviceType.Computer:    return "Computer";
                case BluetoothDeviceType.AudioDevice: return "Audio Device";
                default:                              return "Device";
            }
        }

        private static string GetDeviceTypeLabel(BluetoothDeviceType type)
        {
            switch (type)
            {
                case BluetoothDeviceType.Earbuds:     return "Wireless Earbuds";
                case BluetoothDeviceType.Headphones:  return "Wireless Headphones";
                case BluetoothDeviceType.Headset:     return "Wireless Headset";
                case BluetoothDeviceType.Speaker:     return "Bluetooth Speaker";
                case BluetoothDeviceType.Microphone:  return "Bluetooth Microphone";
                case BluetoothDeviceType.Mouse:       return "Bluetooth Mouse";
                case BluetoothDeviceType.Keyboard:    return "Bluetooth Keyboard";
                case BluetoothDeviceType.Controller:  return "Bluetooth Controller";
                case BluetoothDeviceType.Phone:       return "Smartphone";
                case BluetoothDeviceType.Smartwatch:  return "Smartwatch";
                case BluetoothDeviceType.Computer:    return "Computer";
                case BluetoothDeviceType.AudioDevice: return "Audio Device";
                default:                              return "Bluetooth Device";
            }
        }

        /// <summary>
        /// Returns the colour used for the battery percentage label.
        ///   Green  : 85-100 % (full)
        ///   Amber  : 21-84  % (normal)
        ///   Red    : 0-20   % (critical)
        ///   Grey   : null   (unavailable)
        /// </summary>
        private static Color GetBatteryColor(int? battery)
        {
            if (!battery.HasValue) return Color.FromArgb(100, 100, 120);   // grey — unknown
            if (battery.Value >= 85) return Color.FromArgb(80,  200, 120); // green
            if (battery.Value >= 21) return Color.FromArgb(255, 190,  50); // amber
            return Color.FromArgb(220, 70, 70);                             // red
        }

        private static Color GetDeviceAccentColor(BluetoothDeviceType type)
        {
            switch (type)
            {
                case BluetoothDeviceType.Earbuds:
                case BluetoothDeviceType.Headphones:
                case BluetoothDeviceType.Headset:
                case BluetoothDeviceType.AudioDevice: return Color.FromArgb(100, 180, 255); // blue
                case BluetoothDeviceType.Speaker:     return Color.FromArgb(130, 220, 160); // green
                case BluetoothDeviceType.Microphone:  return Color.FromArgb(255, 160, 100); // orange
                case BluetoothDeviceType.Mouse:
                case BluetoothDeviceType.Keyboard:    return Color.FromArgb(190, 140, 255); // purple
                case BluetoothDeviceType.Controller:  return Color.FromArgb(255, 100, 120); // red/pink
                case BluetoothDeviceType.Phone:       return Color.FromArgb(80,  200, 220); // teal
                case BluetoothDeviceType.Smartwatch:  return Color.FromArgb(255, 210,  80); // gold
                case BluetoothDeviceType.Computer:    return Color.FromArgb(160, 200, 255); // light blue
                default:                              return Color.FromArgb(130, 130, 160); // grey
            }
        }

        /// <summary>
        /// Enables DoubleBuffered on a Control (such as Panel) using reflection to eliminate GDI repaint flicker.
        /// </summary>
        private static void SetDoubleBuffered(Control control)
        {
            if (control == null) return;
            try
            {
                typeof(Control).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                    ?.SetValue(control, true, null);
            }
            catch { }
        }

        // ── Disposal ─────────────────────────────────────────────────────────

        private bool _resourcesDisposed;

        private void DisposeManagedResources()
        {
            if (_resourcesDisposed) return;
            _resourcesDisposed = true;

            UnregisterGlobalHotkey();
            if (_powerEventsSubscribed)
            {
                _powerEventsSubscribed = false;
                try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }
            }

            try { _cts?.Cancel(); } catch { }
            ClearCardFeedbackHolds();
            try { _devicePresenter?.CancelAllOperations(); } catch { }
            try { _devicePresenter?.Dispose(); } catch { }

            if (_cardViews != null)
            {
                foreach (var view in _cardViews.Values)
                {
                    try { view.Card.Dispose(); } catch { }
                }
                _cardViews.Clear();
            }

            if (_refreshTimer != null)
            {
                try { _refreshTimer.Stop(); } catch { }
                try { _refreshTimer.Dispose(); } catch { }
                _refreshTimer = null;
            }

            if (_deviceChangeDebounceTimer != null)
            {
                try { _deviceChangeDebounceTimer.Stop(); } catch { }
                try { _deviceChangeDebounceTimer.Dispose(); } catch { }
                _deviceChangeDebounceTimer = null;
            }

            if (_bluetoothManager != null)
            {
                _bluetoothManager.AdapterStateChanged -= BluetoothManager_AdapterStateChanged;
                _bluetoothManager.DeviceConnectionChanged -= OnDeviceConnectionChanged;
                _bluetoothManager.OperationProgressChanged -= BluetoothManager_OperationProgressChanged;
                try { _bluetoothManager.Dispose(); } catch { }
            }

            if (_trayIcon != null)
            {
                try { _trayIcon.Icon = this.Icon; } catch { }
                try { _trayIcon.Visible = false; } catch { }
                try { _trayIcon.Dispose(); } catch { }
                _trayIcon = null;
            }

            if (_dynamicTrayIcon != null)
            {
                try { _dynamicTrayIcon.Dispose(); } catch { }
                _dynamicTrayIcon = null;
            }

            if (_trayMenu != null)
            {
                try { ClearAndDisposeItems(_trayMenu.Items); } catch { }
                try { _trayMenu.Dispose(); } catch { }
                _trayMenu = null;
            }

            DisposeContextMenu(ref _cardContextMenu);

            try { _autoConnectSemaphore.Dispose(); } catch { }

            foreach (var cached in _iconCache.Values)
            {
                try { cached?.Dispose(); } catch { }
            }
            _iconCache.Clear();
        }

        /// <summary>
        /// Disposes the BluetoothManager (stops BLE watchers, releases adapter handles)
        /// when the form is closing. Rule B-4: Disposal.
        /// </summary>
        private void main_FormClosing(object sender, FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                this.Hide();
                return;
            }

            DisposeManagedResources();
        }
    }
}
