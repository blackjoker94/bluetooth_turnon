using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using bluetooth_turnon.Services;
using bluetooth_turnon.UI;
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
        private readonly List<ulong> _orderedCardAddresses = new List<ulong>();
        private readonly Dictionary<ulong, CardFeedbackHold> _cardFeedbackHolds = new Dictionary<ulong, CardFeedbackHold>();
        private long _nextFeedbackHoldToken;
        private readonly System.Threading.CancellationTokenSource _cts = new System.Threading.CancellationTokenSource();

        private NotifyIcon _trayIcon;
        private ContextMenuStrip _trayMenu;
        private ContextMenuStrip _cardContextMenu;
        private Timer _refreshTimer;
        private Timer _deviceChangeDebounceTimer;

        private readonly UserPreferencesStore _preferences = new UserPreferencesStore();
        private readonly LowBatteryAlertPolicy _lowBatteryPolicy = new LowBatteryAlertPolicy();
        private IReadOnlyList<DeviceInfo> _lastDevicesSnapshot = Array.Empty<DeviceInfo>();
        private Icon _customFormIcon;
        private Icon _dynamicTrayIcon;
        private Icon _activeTrayIcon;
        private Icon _disabledTrayIcon;
        private int? _lastTrayBadgeLevel;
        private int _lastTrayIconMode = -1; // -1=unset, 0=disabled, 1=active, 2=badge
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

        // ── Redesigned Fluent Dark UI shell controls (license-free GDI+) ──────
        private bool _uiShellInitialized;
        private float _uiScale = 1f;
        private EdgePassthroughPanel _titleBar;
        private FluentButton _btnSettings;
        private FluentButton _btnMinimize;
        private FluentButton _btnCloseTray;
        private EdgePassthroughPanel _contentHost;
        private EdgePassthroughPanel _dashboardView;
        private Panel _heroCard;
        private FluentButton _btnPairDevice;
        private FluentButton _btnRefresh;
        private Panel _sectionHeaderPanel;
        private FluentSegmentedControl _filterSegment;
        private bool _showActiveOnly;
        private FluentScrollContainer _deviceScrollContainer;
        private FluentEmptyStateCard _emptyStateCard;
        private EdgePassthroughPanel _footerBar;
        private SettingsPanel _settingsPanel;
        private bool _isSettingsOpen;

        private string _heroStatusText = "No Adapter";
        private Color _heroStatusDotColor = ConnectifyTheme.TextSecondary;
        private Color _heroStatusFgColor = ConnectifyTheme.TextSecondary;
        private Color _heroStatusBgColor = ConnectifyTheme.StatusNeutralBg;
        private Color _heroStatusBorderColor = ConnectifyTheme.BorderElevated;
        private int _totalPairedCount;
        private int _connectedCount;

        private int S(float px) => ConnectifyTheme.Scale(px, _uiScale);

        private void SetUiState(AdapterUiState state)
        {
            _currentUiState = state;
            switch (state)
            {
                case AdapterUiState.Enabled:
                    labelStatus.Text = "Enabled";
                    labelStatus.ForeColor = Color.FromArgb(100, 180, 255);
                    _heroStatusText = "Bluetooth Enabled";
                    _heroStatusDotColor = ConnectifyTheme.Primary;
                    _heroStatusFgColor = ConnectifyTheme.PrimaryText;
                    _heroStatusBgColor = ConnectifyTheme.PrimaryTint;
                    _heroStatusBorderColor = Color.FromArgb(70, ConnectifyTheme.Primary);
                    break;
                case AdapterUiState.Disabled:
                    labelStatus.Text = "Disabled";
                    labelStatus.ForeColor = Color.FromArgb(200, 80, 80);
                    _heroStatusText = "Bluetooth Disabled";
                    _heroStatusDotColor = ConnectifyTheme.Coral;
                    _heroStatusFgColor = ConnectifyTheme.Coral;
                    _heroStatusBgColor = ConnectifyTheme.StatusRedBg;
                    _heroStatusBorderColor = Color.FromArgb(77, ConnectifyTheme.Coral);
                    break;
                case AdapterUiState.NoAdapter:
                    labelStatus.Text = "No Adapter";
                    labelStatus.ForeColor = Color.FromArgb(140, 140, 150);
                    _heroStatusText = "No Adapter";
                    _heroStatusDotColor = ConnectifyTheme.TextSecondary;
                    _heroStatusFgColor = ConnectifyTheme.TextSecondary;
                    _heroStatusBgColor = ConnectifyTheme.StatusNeutralBg;
                    _heroStatusBorderColor = ConnectifyTheme.BorderElevated;
                    break;
                case AdapterUiState.TurningOn:
                    labelStatus.Text = "Turning On...";
                    labelStatus.ForeColor = Color.FromArgb(255, 200, 100);
                    _heroStatusText = "Turning On...";
                    _heroStatusDotColor = ConnectifyTheme.Amber;
                    _heroStatusFgColor = ConnectifyTheme.Amber;
                    _heroStatusBgColor = ConnectifyTheme.StatusAmberBg;
                    _heroStatusBorderColor = Color.FromArgb(90, ConnectifyTheme.Amber);
                    break;
                case AdapterUiState.TurningOff:
                    labelStatus.Text = "Turning Off...";
                    labelStatus.ForeColor = Color.FromArgb(255, 200, 100);
                    _heroStatusText = "Turning Off...";
                    _heroStatusDotColor = ConnectifyTheme.Amber;
                    _heroStatusFgColor = ConnectifyTheme.Amber;
                    _heroStatusBgColor = ConnectifyTheme.StatusAmberBg;
                    _heroStatusBorderColor = Color.FromArgb(90, ConnectifyTheme.Amber);
                    break;
                case AdapterUiState.Reconnecting:
                    labelStatus.Text = "Reconnecting...";
                    labelStatus.ForeColor = Color.FromArgb(255, 200, 100);
                    _heroStatusText = "Reconnecting...";
                    _heroStatusDotColor = ConnectifyTheme.Amber;
                    _heroStatusFgColor = ConnectifyTheme.Amber;
                    _heroStatusBgColor = ConnectifyTheme.StatusAmberBg;
                    _heroStatusBorderColor = Color.FromArgb(90, ConnectifyTheme.Amber);
                    break;
            }

            if (_uiShellInitialized)
            {
                if (_btnPairDevice != null && !_btnPairDevice.IsDisposed)
                {
                    _btnPairDevice.Enabled = (state != AdapterUiState.NoAdapter);
                }
                if (_btnRefresh != null && !_btnRefresh.IsDisposed)
                {
                    _btnRefresh.Enabled = (state == AdapterUiState.Enabled);
                }
                _titleBar?.Invalidate();
                _heroCard?.Invalidate();
                _sectionHeaderPanel?.Invalidate();
                if (_isSettingsOpen && _settingsPanel != null && !_settingsPanel.IsDisposed)
                {
                    SyncSettingsPanel();
                }
                if (_emptyStateCard != null && !_emptyStateCard.IsDisposed && _emptyStateCard.Visible)
                {
                    ConfigureEmptyStateForCurrentUiState(_totalPairedCount);
                }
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
            catch (Exception ex)
            {
                BluetoothManager.Log($"SetStartup({enable}) exception: {ex.Message}");
            }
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

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.Style |= 0x00020000; // WS_MINIMIZEBOX so taskbar click minimizes/restores borderless form
                return cp;
            }
        }

        public main()
        {
            InitializeComponent();
            InitializeRedesignedUi();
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

        private void InitializeRedesignedUi()
        {
            _uiScale = ConnectifyTheme.GetScaleFactor(this);

            // Load new multi-resolution app icon (with embedded EXE icon fallback)
            try
            {
                string icoPath = Path.Combine(Application.StartupPath, "assets", "logo_v5.ico");
                if (System.IO.File.Exists(icoPath))
                {
                    _customFormIcon = new Icon(icoPath, 32, 32);
                    this.Icon = _customFormIcon;
                }
                else
                {
                    _customFormIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                    if (_customFormIcon != null)
                    {
                        this.Icon = _customFormIcon;
                    }
                }
            }
            catch { }

            try
            {
                _activeTrayIcon = TrayIconRenderer.CreateActiveLogoIcon();
                _disabledTrayIcon = TrayIconRenderer.CreateDisabledLogoIcon();
            }
            catch { }

            // Configure borderless dark window shell (keeps Form1.Designer.cs untouched)
            this.SuspendLayout();
            this.AutoScaleMode = AutoScaleMode.None;
            this.FormBorderStyle = FormBorderStyle.None;
            this.BackColor = ConnectifyTheme.WindowBg;
            this.ForeColor = ConnectifyTheme.TextPrimary;
            this.KeyPreview = true;
            this.Padding = new Padding(1);
            this.DoubleBuffered = true;

            // Hide legacy designer layout containers (kept alive for Designer/licensing safety)
            panelHeader.Visible = false;
            panelDivider.Visible = false;
            labelDevicesHeader.Visible = false;
            panelDeviceList.Visible = false;
            labelFooter.Visible = false;

            // 1. Custom 36px seamless dark Title Bar
            _titleBar = new EdgePassthroughPanel
            {
                BackColor = ConnectifyTheme.WindowBg
            };
            ConnectifyTheme.SetDoubleBuffered(_titleBar);
            _titleBar.Paint += TitleBar_Paint;
            _titleBar.MouseDown += (s, e) =>
            {
                if (e.Button == MouseButtons.Left && IsHandleCreated)
                {
                    ShellNativeMethods.ReleaseCapture();
                    ShellNativeMethods.SendMessage(Handle, ShellNativeMethods.WM_NCLBUTTONDOWN, (IntPtr)ShellNativeMethods.HTCAPTION, IntPtr.Zero);
                }
            };

            _btnSettings = new FluentButton
            {
                Icon = UiGlyph.SettingsGear,
                IconSize = 16f,
                CornerRadius = 6f,
                Variant = FluentButtonVariant.TitleBarIcon
            };
            _btnSettings.Click += (s, e) => ToggleSettingsView(!_isSettingsOpen);

            _btnMinimize = new FluentButton
            {
                Icon = UiGlyph.Minimize,
                IconSize = 15f,
                CornerRadius = 6f,
                Variant = FluentButtonVariant.TitleBarIcon
            };
            _btnMinimize.Click += (s, e) => this.WindowState = FormWindowState.Minimized;

            _btnCloseTray = new FluentButton
            {
                Icon = UiGlyph.Close,
                IconSize = 14.5f,
                CornerRadius = 6f,
                Variant = FluentButtonVariant.TitleBarClose
            };
            _btnCloseTray.Click += (s, e) => this.Hide();

            _titleBar.Controls.AddRange(new Control[] { _btnSettings, _btnMinimize, _btnCloseTray });

            // 2. Content Host (swaps between Dashboard and Settings)
            _contentHost = new EdgePassthroughPanel
            {
                BackColor = ConnectifyTheme.WindowBg
            };
            ConnectifyTheme.SetDoubleBuffered(_contentHost);

            _dashboardView = new EdgePassthroughPanel
            {
                BackColor = ConnectifyTheme.WindowBg
            };
            ConnectifyTheme.SetDoubleBuffered(_dashboardView);

            // Hero Adapter Card
            _heroCard = new Panel
            {
                BackColor = ConnectifyTheme.WindowBg
            };
            ConnectifyTheme.SetDoubleBuffered(_heroCard);
            _heroCard.Paint += HeroCard_Paint;

            // Reparent & restyle existing license-safe BunifuToggleSwitch (on_off)
            RestyleMasterToggleSwitch();
            _heroCard.Controls.Add(on_off);

            _btnPairDevice = new FluentButton
            {
                Text = "Pair New Device",
                Icon = UiGlyph.Plus,
                IconSize = 13f,
                IconGap = 5f,
                CornerRadius = 8f,
                Variant = FluentButtonVariant.Secondary,
                Font = ConnectifyTheme.LabelMediumFont
            };
            _btnPairDevice.Click += (s, e) => OpenWindowsBluetoothSettings();

            _btnRefresh = new FluentButton
            {
                Text = "Refresh",
                Icon = UiGlyph.Refresh,
                IconSize = 13f,
                IconGap = 5f,
                CornerRadius = 8f,
                Variant = FluentButtonVariant.Subtle,
                Font = ConnectifyTheme.LabelMediumFont
            };
            _btnRefresh.Click += async (s, e) =>
            {
                if (_currentUiState == AdapterUiState.Enabled && !_isTogglingAdapter)
                {
                    _bluetoothManager.InvalidateDeviceSnapshotCache();
                    await RefreshDevicesIfIdleAsync(force: true);
                }
            };

            _heroCard.Controls.Add(_btnPairDevice);
            _heroCard.Controls.Add(_btnRefresh);

            // Section Header Row (PAIRED DEVICES + count pill + All | Active filter)
            _sectionHeaderPanel = new Panel
            {
                BackColor = ConnectifyTheme.WindowBg
            };
            ConnectifyTheme.SetDoubleBuffered(_sectionHeaderPanel);
            _sectionHeaderPanel.Paint += SectionHeaderPanel_Paint;

            _filterSegment = new FluentSegmentedControl
            {
                Items = new[] { "All", "Active" },
                PillStyle = true,
                ActiveFillColor = ConnectifyTheme.CardHoverBottom,
                Font = ConnectifyTheme.CaptionFont
            };
            _filterSegment.SelectedIndexChanged += (s, e) =>
            {
                _showActiveOnly = (_filterSegment.SelectedIndex == 1);
                BuildDeviceCards(_lastDevicesSnapshot, force: true);
            };
            _sectionHeaderPanel.Controls.Add(_filterSegment);

            // Device list slim-scrollbar container + dashed empty-state card
            _deviceScrollContainer = new FluentScrollContainer();
            _deviceScrollContainer.EmptyAreaRightClick += (s, e) => ShowEmptyAreaContextMenu(Cursor.Position);

            _emptyStateCard = new FluentEmptyStateCard
            {
                Visible = false
            };
            _emptyStateCard.MouseUp += (s, e) =>
            {
                if (e.Button == MouseButtons.Right && _emptyStateCard.ClientRectangle.Contains(e.Location))
                {
                    ShowEmptyAreaContextMenu(Cursor.Position);
                }
            };

            _dashboardView.Controls.Add(_heroCard);
            _dashboardView.Controls.Add(_sectionHeaderPanel);
            _dashboardView.Controls.Add(_deviceScrollContainer);
            _dashboardView.Controls.Add(_emptyStateCard);

            // Settings Panel (initially hidden)
            _settingsPanel = new SettingsPanel
            {
                Visible = false
            };
            _settingsPanel.BackRequested += (s, e) => ToggleSettingsView(false);
            _settingsPanel.StartWithWindowsChanged += (s, enabled) =>
            {
                SetStartup(enabled);
                SyncSettingsPanel();
            };
            _settingsPanel.GlobalHotkeyChanged += (s, enabled) =>
            {
                _preferences.GlobalHotkeyEnabled = enabled;
                if (enabled) RegisterGlobalHotkey();
                else UnregisterGlobalHotkey();
                _footerBar?.Invalidate();
            };
            _settingsPanel.TrayBatteryBadgeChanged += (s, enabled) =>
            {
                _preferences.TrayBatteryBadgeEnabled = enabled;
                UpdateTrayVisualsAndAlerts(_lastDevicesSnapshot);
            };
            _settingsPanel.LowBatteryAlertsChanged += (s, enabled) =>
            {
                _preferences.LowBatteryAlertsEnabled = enabled;
                if (enabled) UpdateTrayVisualsAndAlerts(_lastDevicesSnapshot);
            };
            _settingsPanel.LowBatteryThresholdChanged += (s, threshold) =>
            {
                _preferences.LowBatteryThreshold = threshold;
                UpdateTrayVisualsAndAlerts(_lastDevicesSnapshot);
            };
            _settingsPanel.AutoRadioBounceChanged += (s, enabled) =>
            {
                if (_devicePresenter != null) _devicePresenter.AllowAutomaticRadioBounce = enabled;
                else BluetoothManager.AllowAutomaticRadioBounce = enabled;
            };
            _settingsPanel.ResetBluetoothRequested += async (s, e) =>
            {
                await ResetBluetoothWithConfirmationAsync();
            };

            _contentHost.Controls.Add(_dashboardView);
            _contentHost.Controls.Add(_settingsPanel);

            // 3. Compact 34px Footer Bar
            _footerBar = new EdgePassthroughPanel
            {
                BackColor = ConnectifyTheme.FooterBg
            };
            ConnectifyTheme.SetDoubleBuffered(_footerBar);
            _footerBar.Paint += FooterBar_Paint;

            this.Controls.Add(_contentHost);
            this.Controls.Add(_titleBar);
            this.Controls.Add(_footerBar);

            this.SizeChanged += (s, e) =>
            {
                if (!_resourcesDisposed && this.WindowState != FormWindowState.Minimized)
                {
                    LayoutMainShell();
                }
            };

            this.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Escape && _isSettingsOpen)
                {
                    ToggleSettingsView(false);
                    e.Handled = true;
                }
            };

            this.MinimumSize = new Size(S(380f), S(520f));
            this.ClientSize = new Size(S(420f), S(660f));
            this.ResumeLayout(true);

            _uiShellInitialized = true;
            LayoutMainShell();
        }

        private void ApplyDpiScaleIfChanged()
        {
            if (!_uiShellInitialized || IsDisposed || Disposing) return;
            float nextScale = ConnectifyTheme.GetScaleFactor(this);
            if (Math.Abs(nextScale - _uiScale) < 0.01f) return;

            _uiScale = nextScale;
            this.MinimumSize = new Size(S(380f), S(520f));
            this.ClientSize = new Size(S(420f), S(660f));
            RestyleMasterToggleSwitch();
            LayoutMainShell();
            if (_isSettingsOpen && _settingsPanel != null && !_settingsPanel.IsDisposed)
            {
                _settingsPanel.PerformCustomLayout();
            }
        }

        private void RestyleMasterToggleSwitch()
        {
            if (on_off == null || on_off.IsDisposed) return;

            int sw = S(60f);
            int sh = S(30f);
            int radOuter = Math.Max(10, sh / 2);
            int radInner = Math.Max(6, (sh - S(8f)) / 2);

            on_off.BackgroundImage = null;
            on_off.BackColor = ConnectifyTheme.SurfaceElevated;
            on_off.Margin = new Padding(0);
            on_off.Size = new Size(sw, sh);
            on_off.ThumbMargin = S(4f);
            on_off.InnerCirclePadding = S(4f);
            on_off.Cursor = Cursors.Hand;

            on_off.ToggleStateOn.BackColor = ConnectifyTheme.PrimaryAction;
            on_off.ToggleStateOn.BorderColor = ConnectifyTheme.PrimaryAction;
            on_off.ToggleStateOn.BackColorInner = ConnectifyTheme.TextPrimary;
            on_off.ToggleStateOn.BorderColorInner = ConnectifyTheme.TextPrimary;
            on_off.ToggleStateOn.BorderRadius = radOuter;
            on_off.ToggleStateOn.BorderRadiusInner = radInner;
            on_off.ToggleStateOn.BorderThickness = 1;
            on_off.ToggleStateOn.BorderThicknessInner = 1;

            on_off.ToggleStateOff.BackColor = ConnectifyTheme.ToggleRedTrack;
            on_off.ToggleStateOff.BorderColor = Color.FromArgb(80, ConnectifyTheme.Coral);
            on_off.ToggleStateOff.BackColorInner = ConnectifyTheme.Coral;
            on_off.ToggleStateOff.BorderColorInner = ConnectifyTheme.Coral;
            on_off.ToggleStateOff.BorderRadius = radOuter;
            on_off.ToggleStateOff.BorderRadiusInner = radInner;
            on_off.ToggleStateOff.BorderThickness = 1;
            on_off.ToggleStateOff.BorderThicknessInner = 1;

            on_off.ToggleStateDisabled.BackColor = ConnectifyTheme.ToggleDisabledTrack;
            on_off.ToggleStateDisabled.BorderColor = ConnectifyTheme.BorderElevated;
            on_off.ToggleStateDisabled.BackColorInner = ConnectifyTheme.ToggleDisabledThumb;
            on_off.ToggleStateDisabled.BorderColorInner = ConnectifyTheme.ToggleDisabledThumb;
            on_off.ToggleStateDisabled.BorderRadius = radOuter;
            on_off.ToggleStateDisabled.BorderRadiusInner = radInner;
            on_off.ToggleStateDisabled.BorderThickness = 1;
            on_off.ToggleStateDisabled.BorderThicknessInner = 1;
        }

        private void ToggleSettingsView(bool openSettings)
        {
            if (!_uiShellInitialized || IsDisposed || Disposing) return;
            _isSettingsOpen = openSettings;

            if (openSettings)
            {
                SyncSettingsPanel();
                _dashboardView.Visible = false;
                _settingsPanel.Visible = true;
                _btnSettings.Visible = false;
                _settingsPanel.PerformCustomLayout();
            }
            else
            {
                _settingsPanel.Visible = false;
                _dashboardView.Visible = true;
                _btnSettings.Visible = true;
                LayoutMainShell();
            }
            _titleBar?.Invalidate();
            _footerBar?.Invalidate();
        }

        private void SyncSettingsPanel()
        {
            if (_settingsPanel == null || _settingsPanel.IsDisposed) return;
            bool autoBounce = _devicePresenter != null ? _devicePresenter.AllowAutomaticRadioBounce : BluetoothManager.AllowAutomaticRadioBounce;
            bool canReset = _currentUiState == AdapterUiState.Enabled && !_isTogglingAdapter &&
                            !(_devicePresenter != null && _devicePresenter.IsRadioBounceInProgress);
            _settingsPanel.SyncState(
                IsStartupEnabled(),
                _preferences.GlobalHotkeyEnabled,
                _preferences.TrayBatteryBadgeEnabled,
                _preferences.LowBatteryAlertsEnabled,
                _preferences.LowBatteryThreshold,
                autoBounce,
                canReset);
        }

        private void LayoutMainShell()
        {
            if (!_uiShellInitialized || IsDisposed || Disposing || ClientSize.Width <= 0 || ClientSize.Height <= 0)
                return;

            int innerL = 1;
            int innerT = 1;
            int innerW = Math.Max(100, ClientSize.Width - 2);
            int innerH = Math.Max(100, ClientSize.Height - 2);

            int titleH = S(36f);
            int footerH = S(34f);
            int contentH = Math.Max(40, innerH - titleH - footerH);

            _titleBar.SetBounds(innerL, innerT, innerW, titleH);
            int tbBtnW = S(32f);
            int tbBtnH = S(28f);
            int tbPadR = S(6f);
            int tbGap = S(2f);
            int tbY = (titleH - tbBtnH) / 2;
            _btnCloseTray.SetBounds(innerW - tbPadR - tbBtnW, tbY, tbBtnW, tbBtnH);
            _btnMinimize.SetBounds(_btnCloseTray.Left - tbGap - tbBtnW, tbY, tbBtnW, tbBtnH);
            _btnSettings.SetBounds(_btnMinimize.Left - tbGap - tbBtnW, tbY, tbBtnW, tbBtnH);

            _footerBar.SetBounds(innerL, innerT + titleH + contentH, innerW, footerH);
            _contentHost.SetBounds(innerL, innerT + titleH, innerW, contentH);
            _dashboardView.SetBounds(0, 0, innerW, contentH);
            _settingsPanel.SetBounds(0, 0, innerW, contentH);

            // Dashboard vertical layout
            int padX = S(16f);
            int heroTop = S(6f);
            int heroW = Math.Max(160, innerW - padX * 2);
            int heroH = S(128f);
            _heroCard.SetBounds(padX, heroTop, heroW, heroH);

            int heroPad = S(16f);
            int topRowCenterY = S(40f);
            if (on_off != null && !on_off.IsDisposed)
            {
                on_off.Location = new Point(heroW - heroPad - on_off.Width, topRowCenterY - on_off.Height / 2);
            }

            int btnY = heroH - heroPad - S(32f);
            int btnH = S(32f);
            int btnGap = S(8f);
            int refreshW = S(92f);
            int pairW = Math.Max(100, heroW - heroPad * 2 - refreshW - btnGap);
            _btnPairDevice.SetBounds(heroPad, btnY, pairW, btnH);
            _btnRefresh.SetBounds(_btnPairDevice.Right + btnGap, btnY, refreshW, btnH);

            int secTop = _heroCard.Bottom + S(12f);
            int secH = S(28f);
            _sectionHeaderPanel.SetBounds(padX, secTop, heroW, secH);

            int segW = S(98f);
            int segH = S(24f);
            _filterSegment.SetBounds(heroW - segW, (secH - segH) / 2, segW, segH);

            int listTop = _sectionHeaderPanel.Bottom + S(8f);
            int listH = Math.Max(40, contentH - listTop - S(8f));
            _deviceScrollContainer.SetBounds(padX, listTop, innerW - padX, listH);
            _emptyStateCard.SetBounds(padX, listTop + S(4f), heroW, Math.Max(S(180f), Math.Min(listH - S(8f), S(320f))));

            LayoutDeviceCardsForCurrentSize();
            _titleBar.Invalidate();
            _heroCard.Invalidate();
            _sectionHeaderPanel.Invalidate();
            _footerBar.Invalidate();
        }

        private void TitleBar_Paint(object sender, PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            bool muted = (_currentUiState == AdapterUiState.Disabled || _currentUiState == AdapterUiState.NoAdapter);
            float logoSz = S(18f);
            float logoX = S(14f);
            float logoY = (_titleBar.Height - logoSz) / 2f;
            VectorIconRenderer.DrawBrandLogoMark(g, new RectangleF(logoX, logoY, logoSz, logoSz), mutedDisabled: muted);

            int textX = (int)Math.Round(logoX + logoSz + S(8f));
            TextRenderer.DrawText(
                g,
                "Connectify",
                ConnectifyTheme.TitleBarFont,
                new Rectangle(textX, 0, S(140f), _titleBar.Height),
                ConnectifyTheme.TextSecondary,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }

        private void HeroCard_Paint(object sender, PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            var cardRect = new RectangleF(0.5f, 0.5f, Math.Max(4f, _heroCard.Width - 1f), Math.Max(4f, _heroCard.Height - 1f));
            float radius = 14f * _uiScale;

            using (var path = ConnectifyTheme.CreateRoundedRectPath(cardRect, radius))
            using (var brush = new SolidBrush(ConnectifyTheme.SurfaceElevated))
            {
                g.FillPath(brush, path);
            }
            ConnectifyTheme.DrawRoundedBorder(g, cardRect, radius, ConnectifyTheme.BorderElevated, 1f);

            // Logo squircle badge (48x48)
            int pad = S(16f);
            int badgeSz = S(48f);
            var badgeRect = new RectangleF(pad, S(16f), badgeSz, badgeSz);
            using (var badgePath = ConnectifyTheme.CreateRoundedRectPath(badgeRect, 12f * _uiScale))
            using (var badgeBrush = new SolidBrush(ConnectifyTheme.HeroLogoBg))
            {
                g.FillPath(badgeBrush, badgePath);
            }
            ConnectifyTheme.DrawRoundedBorder(g, badgeRect, 12f * _uiScale, ConnectifyTheme.HeroLogoBorder, 1f);

            bool muted = (_currentUiState == AdapterUiState.Disabled || _currentUiState == AdapterUiState.NoAdapter);
            float markSz = S(28f);
            VectorIconRenderer.DrawBrandLogoMark(
                g,
                new RectangleF(badgeRect.X + (badgeSz - markSz) / 2f, badgeRect.Y + (badgeSz - markSz) / 2f, markSz, markSz),
                mutedDisabled: muted);

            // Title & live status pill
            int textX = (int)Math.Round(badgeRect.Right) + S(12f);
            int maxTextW = Math.Max(60, (on_off != null ? on_off.Left : _heroCard.Width) - textX - S(10f));
            TextRenderer.DrawText(
                g,
                "Connectify",
                ConnectifyTheme.HeadlineFont,
                new Rectangle(textX, S(15f), maxTextW, S(25f)),
                ConnectifyTheme.TextPrimary,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);

            // Live status pill
            Size pillTextSz = TextRenderer.MeasureText(g, _heroStatusText, ConnectifyTheme.CaptionFont, new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            int dotSz = S(7f);
            int pillPadX = S(9f);
            int pillGap = S(6f);
            int pillH = S(22f);
            int pillW = Math.Min(maxTextW, pillPadX * 2 + dotSz + pillGap + pillTextSz.Width + 2);
            var pillRect = new RectangleF(textX, S(43f), pillW, pillH);

            using (var pillPath = ConnectifyTheme.CreateRoundedRectPath(pillRect, pillH / 2f))
            using (var pillBg = new SolidBrush(_heroStatusBgColor))
            {
                g.FillPath(pillBg, pillPath);
            }
            ConnectifyTheme.DrawRoundedBorder(g, pillRect, pillH / 2f, _heroStatusBorderColor, 1f);

            using (var dotBrush = new SolidBrush(_heroStatusDotColor))
            {
                g.FillEllipse(dotBrush, pillRect.X + pillPadX, pillRect.Y + (pillH - dotSz) / 2f, dotSz, dotSz);
            }
            TextRenderer.DrawText(
                g,
                _heroStatusText,
                ConnectifyTheme.CaptionFont,
                new Rectangle((int)Math.Round(pillRect.X + pillPadX + dotSz + pillGap), (int)Math.Round(pillRect.Y), Math.Max(10, pillW - pillPadX * 2 - dotSz - pillGap), pillH),
                _heroStatusFgColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

            // Subtle internal divider
            int divY = _heroCard.Height - S(60f);
            using (var divPen = new Pen(ConnectifyTheme.Divider, 1f))
            {
                g.DrawLine(divPen, pad, divY, _heroCard.Width - pad, divY);
            }
        }

        private void SectionHeaderPanel_Paint(object sender, PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            string heading = "PAIRED DEVICES";
            Size hSz = TextRenderer.MeasureText(g, heading, ConnectifyTheme.SectionHeaderFont, new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);

            TextRenderer.DrawText(
                g,
                heading,
                ConnectifyTheme.SectionHeaderFont,
                new Rectangle(0, 0, hSz.Width + 4, _sectionHeaderPanel.Height),
                ConnectifyTheme.TextSecondary,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);

            if (_currentUiState == AdapterUiState.Enabled && _totalPairedCount > 0)
            {
                string countText = $"{_connectedCount} / {_totalPairedCount}";
                Size cSz = TextRenderer.MeasureText(g, countText, ConnectifyTheme.BadgeFont, new Size(int.MaxValue, int.MaxValue),
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                int pillW = cSz.Width + S(14f);
                int pillH = S(19f);
                int pillX = hSz.Width + S(10f);
                int pillY = (_sectionHeaderPanel.Height - pillH) / 2;
                var pillRect = new RectangleF(pillX, pillY, pillW, pillH);

                using (var pillPath = ConnectifyTheme.CreateRoundedRectPath(pillRect, pillH / 2f))
                using (var pillBg = new SolidBrush(ConnectifyTheme.SurfaceElevated))
                {
                    g.FillPath(pillBg, pillPath);
                }
                ConnectifyTheme.DrawRoundedBorder(g, pillRect, pillH / 2f, ConnectifyTheme.BorderElevated, 1f);
                TextRenderer.DrawText(
                    g,
                    countText,
                    ConnectifyTheme.BadgeFont,
                    new Rectangle(pillX, pillY, pillW, pillH),
                    ConnectifyTheme.PrimaryText,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            }
            else if (_currentUiState == AdapterUiState.Disabled)
            {
                TextRenderer.DrawText(
                    g,
                    "Adapter off",
                    ConnectifyTheme.CaptionFont,
                    new Rectangle(hSz.Width + S(10f), 0, S(100f), _sectionHeaderPanel.Height),
                    ConnectifyTheme.TextMuted,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            }
            else if (_currentUiState == AdapterUiState.NoAdapter)
            {
                TextRenderer.DrawText(
                    g,
                    "Unavailable",
                    ConnectifyTheme.CaptionFont,
                    new Rectangle(hSz.Width + S(10f), 0, S(100f), _sectionHeaderPanel.Height),
                    ConnectifyTheme.TextMuted,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            }
        }

        private void FooterBar_Paint(object sender, PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            using (var pen = new Pen(ConnectifyTheme.FooterBorder, 1f))
            {
                g.DrawLine(pen, 0, 0, _footerBar.Width, 0);
            }

            int padX = S(16f);
            TextRenderer.DrawText(
                g,
                "Connectify v2.2.0",
                ConnectifyTheme.CaptionFont,
                new Rectangle(padX, 0, S(160f), _footerBar.Height),
                ConnectifyTheme.TextSecondary,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);

            if (!_preferences.GlobalHotkeyEnabled)
            {
                return;
            }

            string hotkeyText = "Ctrl+Alt+B";
            Size kSz = TextRenderer.MeasureText(g, hotkeyText, ConnectifyTheme.MonoKeycapFont, new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            int capW = kSz.Width + S(12f);
            int capH = S(20f);
            int capX = _footerBar.Width - padX - capW;
            int capY = (_footerBar.Height - capH) / 2;
            var capRect = new RectangleF(capX, capY, capW, capH);

            using (var capPath = ConnectifyTheme.CreateRoundedRectPath(capRect, 4f * _uiScale))
            using (var capBg = new SolidBrush(ConnectifyTheme.SurfaceElevated))
            {
                g.FillPath(capBg, capPath);
            }
            ConnectifyTheme.DrawRoundedBorder(g, capRect, 4f * _uiScale, ConnectifyTheme.BorderElevated, 1f);
            TextRenderer.DrawText(
                g,
                hotkeyText,
                ConnectifyTheme.MonoKeycapFont,
                new Rectangle(capX, capY, capW, capH),
                ConnectifyTheme.TextSecondary,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (var borderPen = new Pen(ConnectifyTheme.WindowBorder, 1f))
            {
                e.Graphics.DrawRectangle(borderPen, 0, 0, Width - 1, Height - 1);
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            BluetoothManager.Log($"[Form Handle] OnHandleCreated: Handle=0x{this.Handle.ToInt64():X}");
            ShellNativeMethods.TryApplyDarkRoundedFrame(this.Handle, ConnectifyTheme.WindowBorder);
            ApplyDpiScaleIfChanged();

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
            if (m.Msg == ShellNativeMethods.WM_NCHITTEST && this.WindowState == FormWindowState.Normal && !IsDisposed)
            {
                base.WndProc(ref m);
                if (m.Result.ToInt64() == ShellNativeMethods.HTCLIENT)
                {
                    long lParam = m.LParam.ToInt64();
                    int screenX = unchecked((short)(lParam & 0xFFFF));
                    int screenY = unchecked((short)((lParam >> 16) & 0xFFFF));
                    Point pt = PointToClient(new Point(screenX, screenY));
                    int grip = S(6f);

                    bool left = pt.X <= grip;
                    bool right = pt.X >= ClientSize.Width - grip;
                    bool top = pt.Y <= grip;
                    bool bottom = pt.Y >= ClientSize.Height - grip;

                    if (top && left) m.Result = (IntPtr)ShellNativeMethods.HTTOPLEFT;
                    else if (top && right) m.Result = (IntPtr)ShellNativeMethods.HTTOPRIGHT;
                    else if (bottom && left) m.Result = (IntPtr)ShellNativeMethods.HTBOTTOMLEFT;
                    else if (bottom && right) m.Result = (IntPtr)ShellNativeMethods.HTBOTTOMRIGHT;
                    else if (left) m.Result = (IntPtr)ShellNativeMethods.HTLEFT;
                    else if (right) m.Result = (IntPtr)ShellNativeMethods.HTRIGHT;
                    else if (top) m.Result = (IntPtr)ShellNativeMethods.HTTOP;
                    else if (bottom) m.Result = (IntPtr)ShellNativeMethods.HTBOTTOM;
                }
                return;
            }

            base.WndProc(ref m);
            if (m.Msg == ShellNativeMethods.WM_HOTKEY &&
                m.WParam.ToInt64() == ShellNativeMethods.HOTKEY_ID_TOGGLE_WINDOW &&
                !_cts.IsCancellationRequested &&
                !IsDisposed)
            {
                if (DarkConfirmDialog.IsModalOpen)
                {
                    ShowAndActivate();
                    if (OwnedForms != null && OwnedForms.Length > 0)
                    {
                        var topOwned = OwnedForms[OwnedForms.Length - 1];
                        if (topOwned != null && !topOwned.IsDisposed) topOwned.Activate();
                    }
                    return;
                }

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
                DarkMenuRenderer.Apply(_trayMenu, S(260f));
                _trayMenu.Opening += (s, ev) => RebuildTrayMenu();

                _trayIcon = new NotifyIcon();
                _trayIcon.Text = "Connectify";
                _trayIcon.Icon = _disabledTrayIcon ?? this.Icon;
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

                labelDevicesHeader.Text = "PAIRED DEVICES";
                labelFooter.Text = "Connectify  v2.2.0";
                LayoutMainShell();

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
                DarkConfirmDialog.ShowInfo(this, "Reset Bluetooth", "A Bluetooth reset is already in progress.", isWarning: false);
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

                bool confirmed = hasPeripherals
                    ? DarkConfirmDialog.ShowPeripheralResetWarning(this, hidName, hidType)
                    : DarkConfirmDialog.ShowStandardResetConfirm(this);

                if (!confirmed) return;

                if (this.IsDisposed || this.Disposing || !this.IsHandleCreated || _cts.IsCancellationRequested) return;

                if (_devicePresenter != null && _devicePresenter.IsRadioBounceInProgress)
                {
                    DarkConfirmDialog.ShowInfo(this, "Reset Bluetooth", "A Bluetooth reset is already in progress.", isWarning: false);
                    return;
                }

                ClearCardFeedbackHolds();
                _devicePresenter?.CancelAllOperations(userRequestedAdapterOff: false);

                SetUiState(AdapterUiState.Reconnecting);
                bool resetOk = _devicePresenter != null
                    ? await _devicePresenter.ManualResetBluetoothAsync(_cts.Token)
                    : (_bluetoothManager != null ? await _bluetoothManager.ManualResetBluetoothAsync(_cts.Token) : false);
                if (!this.IsDisposed && !this.Disposing && this.IsHandleCreated && !_cts.IsCancellationRequested)
                {
                    if (!resetOk)
                    {
                        DarkConfirmDialog.ShowInfo(this, "Reset Bluetooth", "Bluetooth reset failed or was cancelled.", isWarning: true);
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
                    bool wasShowingDisabledOrNoAdapter = _emptyStateCard != null && !_emptyStateCard.IsDisposed && _emptyStateCard.Visible &&
                        (previousState == AdapterUiState.Disabled || previousState == AdapterUiState.NoAdapter);
                    SetUiState(AdapterUiState.Enabled);
                    if (!_isTogglingAdapter)
                    {
                        on_off.Enabled = true;
                    }
                    on_off.Checked = true;
                    on_off.Value = true;
                    on_off.Invalidate();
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
                    on_off.Invalidate();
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
                    on_off.Invalidate();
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
        /// Updates operation feedback text and color safely on a device card.
        /// </summary>
        private void UpdateOperationFeedback(ulong address, string text, Color color, Label originalLabel = null)
        {
            if (this.IsDisposed || !this.IsHandleCreated) return;
            if (CheckInvokeRequired())
            {
                SafeBeginInvoke(() => UpdateOperationFeedback(address, text, color, originalLabel));
                return;
            }

            if (_cardViews.TryGetValue(address, out var view) && view.Card != null && !view.Card.IsDisposed)
            {
                bool isError = color.R > 200 && color.G < 130;
                view.SetFeedbackOverride(text, color, isInFlight: !isError, isErrorHold: isError);
            }
        }

        /// <summary>
        /// Reconciles the slim-scrollbar device container in-place diffing by address,
        /// preserving control instances to eliminate handle churn and flicker.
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

            // Always feed the FULL unfiltered device list to tray tooltip/badge/low-battery alerts
            UpdateTrayVisualsAndAlerts(devices);

            int totalCount = devices != null ? devices.Count : 0;
            int connCount = 0;
            if (devices != null)
            {
                for (int i = 0; i < devices.Count; i++)
                {
                    if (devices[i] != null && devices[i].IsConnected) connCount++;
                }
            }
            _totalPairedCount = totalCount;
            _connectedCount = connCount;
            _sectionHeaderPanel?.Invalidate();

            // Apply UI filter pill ("All" vs "Active") only when adapter is not disabled/turning off/absent
            List<DeviceInfo> visibleDevices = new List<DeviceInfo>();
            if (devices != null &&
                _currentUiState != AdapterUiState.Disabled &&
                _currentUiState != AdapterUiState.TurningOff &&
                _currentUiState != AdapterUiState.NoAdapter)
            {
                for (int i = 0; i < devices.Count; i++)
                {
                    var d = devices[i];
                    if (d == null) continue;
                    if (_showActiveOnly && !d.IsConnected) continue;
                    visibleDevices.Add(d);
                }
            }

            var host = _deviceScrollContainer.ContentHost;
            host.SuspendLayout();
            try
            {
                if (visibleDevices.Count == 0)
                {
                    foreach (var view in _cardViews.Values)
                    {
                        try { view.Card.Dispose(); } catch { }
                    }
                    _cardViews.Clear();
                    _orderedCardAddresses.Clear();
                    _deviceScrollContainer.SetContentHeight(0, resetScroll: true);
                    _deviceScrollContainer.Visible = false;

                    ConfigureEmptyStateForCurrentUiState(totalCount);

                    _emptyStateCard.Visible = true;
                    return;
                }

                _emptyStateCard.Visible = false;
                _deviceScrollContainer.Visible = true;

                ComputeDeviceListMetrics(visibleDevices.Count, out int cardWidth, out int cardHeight, out int cardGap, out int totalHeight);
                _deviceScrollContainer.SetContentHeight(totalHeight);
                ComputeDeviceListMetrics(visibleDevices.Count, out cardWidth, out cardHeight, out cardGap, out totalHeight);

                // 1) Remove stale cards
                var activeAddresses = new HashSet<ulong>();
                for (int i = 0; i < visibleDevices.Count; i++)
                {
                    activeAddresses.Add(visibleDevices[i].Address);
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
                        host.Controls.Remove(view.Card);
                        try { view.Card.Dispose(); } catch { }
                    }
                }

                // 2) Reconcile each visible card in order
                _orderedCardAddresses.Clear();
                for (int i = 0; i < visibleDevices.Count; i++)
                {
                    var device = visibleDevices[i];
                    _orderedCardAddresses.Add(device.Address);
                    int targetY = i * (cardHeight + cardGap);

                    Color accentColor = ConnectifyTheme.GetDeviceAccentColor(device.DeviceType);
                    if (!device.IsConnected)
                    {
                        accentColor = Color.FromArgb(0x47, 0x55, 0x69);
                    }

                    Color baseBgColor = device.IsConnected ? ConnectifyTheme.CardConnectedBottom : ConnectifyTheme.CardDisconnected;
                    Color hoverBgColor = ConnectifyTheme.CardHoverBottom;
                    Color nameColor = device.IsConnected ? ConnectifyTheme.TextPrimary : ConnectifyTheme.TextSecondary;

                    string inFlightText = null;
                    Color inFlightColor = Color.Empty;
                    bool isInFlight = false;
                    bool isErrorHold = false;
                    if (_devicePresenter.TryGetInFlightStatus(device.Address, out string ifText, out Color ifColor) && !string.IsNullOrEmpty(ifText))
                    {
                        inFlightText = ifText;
                        inFlightColor = ifColor;
                        isInFlight = true;
                    }
                    else if (_cardFeedbackHolds.TryGetValue(device.Address, out var hold) && !string.IsNullOrEmpty(hold.Text))
                    {
                        inFlightText = hold.Text;
                        inFlightColor = hold.Color;
                        isErrorHold = true;
                    }

                    bool isAutoConnect = _preferences.IsAutoConnectEnabled(device.Address);
                    string shortType = GetCompactDeviceTypeLabel(device.DeviceType);
                    string typeLabelText = device.IsConnected
                        ? $"Connected  \u2022  {shortType}"
                        : $"Disconnected  \u2022  {shortType}";
                    Color typeLabelColor = device.IsConnected
                        ? ConnectifyTheme.TextSecondary
                        : ConnectifyTheme.TextMuted;
                    Color statusDotColor = isErrorHold ? ConnectifyTheme.Coral
                        : (isInFlight ? ConnectifyTheme.Amber
                        : (device.IsConnected ? ConnectifyTheme.Emerald : Color.Empty));

                    int? clampedBatt = device.BatteryPercent.HasValue
                        ? Math.Max(0, Math.Min(100, device.BatteryPercent.Value))
                        : (int?)null;
                    string batteryText = clampedBatt.HasValue ? $"{clampedBatt.Value}%" : "";
                    Color batteryColor = ConnectifyTheme.GetBatteryColor(clampedBatt);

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
                        null,
                        null,
                        isAutoConnect: isAutoConnect,
                        isInFlight: isInFlight,
                        isErrorHold: isErrorHold,
                        statusDotColor: statusDotColor);

                    if (_cardViews.TryGetValue(device.Address, out var view))
                    {
                        DeviceCardFactory.UpdateCardView(view, vm, device, targetY, cardWidth, cardHeight);
                    }
                    else
                    {
                        var newView = DeviceCardFactory.CreateCardView(
                            vm,
                            device,
                            targetY,
                            cardWidth,
                            cardHeight,
                            OnCardClick,
                            OnCardRightClick,
                            OnCardRightClick);

                        _cardViews[device.Address] = newView;
                        host.Controls.Add(newView.Card);
                    }
                }
            }
            finally
            {
                host.ResumeLayout(true);
            }
        }

        private void CenterHeaderControls()
        {
            LayoutMainShell();
        }

        private void ComputeDeviceListMetrics(int deviceCount, out int cardWidth, out int cardHeight, out int cardGap, out int totalHeight)
        {
            cardHeight = S(76f);
            cardGap = S(8f);
            totalHeight = deviceCount > 0 ? (deviceCount * cardHeight + (deviceCount - 1) * cardGap + S(4f)) : 0;

            int padR = S(16f);
            int rightReserve = _deviceScrollContainer.IsScrollBarVisible ? S(14f) : padR;
            cardWidth = Math.Max(S(180f), _deviceScrollContainer.ClientSize.Width - rightReserve);
        }

        private void ConfigureEmptyStateForCurrentUiState(int totalPairedCount)
        {
            if (_emptyStateCard == null || _emptyStateCard.IsDisposed) return;

            if (_currentUiState == AdapterUiState.TurningOn)
            {
                _emptyStateCard.Configure(
                    UiGlyph.Bluetooth,
                    "Turning Bluetooth on...",
                    "Initializing your Bluetooth adapter and loading paired devices.",
                    null,
                    null,
                    FluentButtonVariant.Secondary,
                    null);
            }
            else if (_currentUiState == AdapterUiState.TurningOff)
            {
                _emptyStateCard.Configure(
                    UiGlyph.BluetoothDisabled,
                    "Turning Bluetooth off...",
                    "Disconnecting active devices and powering down the adapter.",
                    null,
                    null,
                    FluentButtonVariant.Secondary,
                    null);
            }
            else if (_currentUiState == AdapterUiState.Reconnecting)
            {
                _emptyStateCard.Configure(
                    UiGlyph.Restart,
                    "Reconnecting Bluetooth...",
                    "Power-cycling the Bluetooth adapter. Please wait a moment.",
                    null,
                    null,
                    FluentButtonVariant.Secondary,
                    null);
            }
            else if (_currentUiState == AdapterUiState.Disabled)
            {
                _emptyStateCard.Configure(
                    UiGlyph.BluetoothDisabled,
                    "Bluetooth is turned off",
                    "Turn Bluetooth on to view and manage your paired devices.",
                    "Turn On Bluetooth",
                    UiGlyph.Bluetooth,
                    FluentButtonVariant.PrimaryBlue,
                    () => _ = SetAdapterStateFromUiAsync(true));
            }
            else if (_currentUiState == AdapterUiState.NoAdapter)
            {
                _emptyStateCard.Configure(
                    UiGlyph.UsbOff,
                    "No Bluetooth adapter found",
                    "Plug in a Bluetooth adapter or enable it in Windows Device Manager.",
                    null,
                    null,
                    FluentButtonVariant.Secondary,
                    null);
            }
            else if (_showActiveOnly && totalPairedCount > 0)
            {
                _emptyStateCard.Configure(
                    UiGlyph.Bluetooth,
                    "No active devices",
                    "None of your paired devices are currently connected.",
                    "Show All Devices",
                    null,
                    FluentButtonVariant.Secondary,
                    () => _filterSegment.SelectedIndex = 0);
            }
            else
            {
                _emptyStateCard.Configure(
                    UiGlyph.Bluetooth,
                    "No paired devices found",
                    "Pair headphones, earbuds, mice, or controllers via Windows.",
                    "Pair New Device",
                    UiGlyph.Plus,
                    FluentButtonVariant.Secondary,
                    OpenWindowsBluetoothSettings);
            }
        }

        private void ClearCardFeedbackOverrideIfIdle(ulong address)
        {
            if (IsDisposed || !IsHandleCreated) return;
            if (CheckInvokeRequired())
            {
                SafeBeginInvoke(() => ClearCardFeedbackOverrideIfIdle(address));
                return;
            }
            if (!_cardFeedbackHolds.ContainsKey(address) &&
                (_devicePresenter == null || !_devicePresenter.TryGetInFlightStatus(address, out _, out _)) &&
                _cardViews.TryGetValue(address, out var view))
            {
                view.ClearFeedbackOverride();
            }
        }

        private void LayoutDeviceCardsForCurrentSize()
        {
            if (!_uiShellInitialized || IsDisposed || !IsHandleCreated || this.WindowState == FormWindowState.Minimized)
                return;

            if (_cardViews.Count == 0) return;

            ComputeDeviceListMetrics(_orderedCardAddresses.Count, out int cardWidth, out int cardHeight, out int cardGap, out int totalHeight);
            _deviceScrollContainer.SetContentHeight(totalHeight);
            ComputeDeviceListMetrics(_orderedCardAddresses.Count, out cardWidth, out cardHeight, out cardGap, out totalHeight);

            var host = _deviceScrollContainer.ContentHost;
            host.SuspendLayout();
            try
            {
                for (int i = 0; i < _orderedCardAddresses.Count; i++)
                {
                    if (_cardViews.TryGetValue(_orderedCardAddresses[i], out var view) && view?.Card != null && !view.Card.IsDisposed)
                    {
                        int targetY = i * (cardHeight + cardGap);
                        if (view.Card.Location.Y != targetY || view.Card.Location.X != 0)
                        {
                            view.Card.Location = new Point(0, targetY);
                        }
                        DeviceCardFactory.ResizeCardView(view, cardWidth, cardHeight);
                    }
                }
            }
            finally
            {
                host.ResumeLayout(true);
            }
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

            ulong addr = device.Address;
            try
            {
                if (_cardFeedbackHolds.ContainsKey(addr) || _devicePresenter.TryGetInFlightStatus(addr, out _, out _))
                {
                    return;
                }

                bool userIntentConnect = !device.IsConnected;
                BluetoothManager.Log($"User clicked device '{device.Name}' ({addr:X12}), requestedAction={(userIntentConnect ? "Connect" : "Disconnect")}");

                // Immediate visual feedback upon click (Fix Issue #12)
                UpdateOperationFeedback(addr, userIntentConnect ? "Connecting..." : "Disconnecting...", ConnectifyTheme.Amber);

                DeviceOperationResult result = await _devicePresenter.ExecuteDeviceToggleAsync(
                    device,
                    _cts.Token,
                    (statusText, statusColor) => UpdateOperationFeedback(addr, statusText, statusColor)
                );

                if (this.IsDisposed || this.Disposing || !this.IsHandleCreated || _cts.IsCancellationRequested) return;

                if (result.Status == DeviceOperationStatus.Cancelled)
                {
                    ClearCardFeedbackOverrideIfIdle(addr);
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
                            UpdateOperationFeedback(addr, feedbackText, feedbackColor);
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
            finally
            {
                ClearCardFeedbackOverrideIfIdle(addr);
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
            DarkMenuRenderer.Apply(_cardContextMenu, S(252f));

            var toggleItem = new ToolStripMenuItem(device.IsConnected ? "Disconnect" : "Connect")
            {
                Enabled = !isInFlight && _currentUiState == AdapterUiState.Enabled,
                Tag = new DarkMenuItemMeta
                {
                    IconGlyph = device.IsConnected ? UiGlyph.LinkOff : UiGlyph.Bluetooth,
                    IconColor = ConnectifyTheme.TextPrimary
                }
            };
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

            var unpairItem = new ToolStripMenuItem("Remove / Unpair Device\u2026")
            {
                Enabled = !isInFlight,
                Tag = new DarkMenuItemMeta
                {
                    IsDestructive = true,
                    IconGlyph = UiGlyph.Trash,
                    IconColor = ConnectifyTheme.Coral
                }
            };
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
            DarkMenuRenderer.Apply(_cardContextMenu, S(200f));

            var pairItem = new ToolStripMenuItem("Pair New Device\u2026")
            {
                Tag = new DarkMenuItemMeta { IconGlyph = UiGlyph.Plus, IconColor = ConnectifyTheme.PrimaryText }
            };
            pairItem.Click += (s, ev) => OpenWindowsBluetoothSettings();
            _cardContextMenu.Items.Add(pairItem);

            var refreshItem = new ToolStripMenuItem("Refresh Devices")
            {
                Enabled = _currentUiState == AdapterUiState.Enabled && !_isTogglingAdapter,
                Tag = new DarkMenuItemMeta { IconGlyph = UiGlyph.Refresh, IconColor = ConnectifyTheme.TextSecondary }
            };
            refreshItem.Click += async (s, ev) =>
            {
                _bluetoothManager.InvalidateDeviceSnapshotCache();
                await RefreshDevicesIfIdleAsync(force: true);
            };
            _cardContextMenu.Items.Add(refreshItem);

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
                DarkConfirmDialog.ShowInfo(this, "Connectify", "Could not open Windows Bluetooth Settings.", isWarning: true);
            }
        }

        private async Task UnpairDeviceWithConfirmationAsync(DeviceInfo device, DeviceCardView view)
        {
            if (device == null || IsDisposed || Disposing || !IsHandleCreated || _cts.IsCancellationRequested)
                return;

            ulong addr = device.Address;
            try
            {
                if (!DarkConfirmDialog.ShowUnpairConfirm(this, device.Name)) return;
                if (IsDisposed || Disposing || !IsHandleCreated || _cts.IsCancellationRequested) return;

                if (_cardFeedbackHolds.ContainsKey(addr) || _devicePresenter.TryGetInFlightStatus(addr, out _, out _))
                {
                    return;
                }

                UpdateOperationFeedback(addr, "Unpairing...", ConnectifyTheme.Amber);

                DeviceOperationResult result = await _devicePresenter.ExecuteDeviceUnpairAsync(
                    device,
                    _cts.Token,
                    (statusText, statusColor) => UpdateOperationFeedback(addr, statusText, statusColor));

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
                else if (result.Status == DeviceOperationStatus.Cancelled)
                {
                    ClearCardFeedbackOverrideIfIdle(addr);
                }
                else
                {
                    string errText = result.Status == DeviceOperationStatus.AccessDenied ? "Elevation required" : "Unpair failed";
                    Color errColor = Color.FromArgb(230, 80, 80);
                    using (var holdCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
                    {
                        long holdToken = ++_nextFeedbackHoldToken;
                        _cardFeedbackHolds[addr] = new CardFeedbackHold(holdToken, errText, errColor, holdCts);
                        UpdateOperationFeedback(addr, errText, errColor);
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
            finally
            {
                ClearCardFeedbackOverrideIfIdle(addr);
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

            int targetMode = lowestBatt.HasValue ? 2 : (_currentUiState == AdapterUiState.Enabled ? 1 : 0);

            if (targetMode != _lastTrayIconMode || (targetMode == 2 && lowestBatt != _lastTrayBadgeLevel))
            {
                Icon oldDynamic = _dynamicTrayIcon;
                Icon nextDynamic = null;
                try
                {
                    if (targetMode == 2)
                    {
                        nextDynamic = TrayIconRenderer.CreateBatteryBadgeIcon(lowestBatt.Value);
                        _trayIcon.Icon = nextDynamic;
                        _dynamicTrayIcon = nextDynamic;
                    }
                    else if (targetMode == 1)
                    {
                        _trayIcon.Icon = _activeTrayIcon ?? this.Icon;
                        _dynamicTrayIcon = null;
                    }
                    else
                    {
                        _trayIcon.Icon = _disabledTrayIcon ?? this.Icon;
                        _dynamicTrayIcon = null;
                    }
                    _lastTrayBadgeLevel = lowestBatt;
                    _lastTrayIconMode = targetMode;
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
            DarkMenuRenderer.Apply(_trayMenu, S(260f));

            var showHideItem = new ToolStripMenuItem(IsAppVisible ? "Hide Connectify" : "Show Connectify")
            {
                Font = ConnectifyTheme.MenuBoldFont,
                Tag = new DarkMenuItemMeta
                {
                    RightText = _preferences.GlobalHotkeyEnabled ? "Ctrl+Alt+B" : null,
                    RightColor = ConnectifyTheme.TextSecondary
                }
            };
            showHideItem.Click += (s, ev) =>
            {
                if (DarkConfirmDialog.IsModalOpen)
                {
                    ShowAndActivate();
                    if (OwnedForms != null && OwnedForms.Length > 0)
                    {
                        var topOwned = OwnedForms[OwnedForms.Length - 1];
                        if (topOwned != null && !topOwned.IsDisposed) topOwned.Activate();
                    }
                    return;
                }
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
                ForeColor = isOn ? ConnectifyTheme.PrimaryText : ConnectifyTheme.TextSecondary,
                Font = ConnectifyTheme.LabelMediumFont,
                Enabled = !_isTogglingAdapter && !isBounceRunning &&
                          (_currentUiState == AdapterUiState.Enabled || _currentUiState == AdapterUiState.Disabled),
                Tag = new DarkMenuItemMeta { UseAccentDotForCheck = true }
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

                    int? clampedDevBatt = dev.BatteryPercent.HasValue
                        ? Math.Max(0, Math.Min(100, dev.BatteryPercent.Value))
                        : (int?)null;
                    string text = inFlight ? $"{dev.Name} \u2014 {inFlightText}" : dev.Name;
                    string rightText = (!inFlight && dev.IsConnected && clampedDevBatt.HasValue)
                        ? $"{clampedDevBatt.Value}%"
                        : null;
                    Color rightColor = ConnectifyTheme.GetBatteryColor(clampedDevBatt);

                    var devItem = new ToolStripMenuItem(text)
                    {
                        Checked = dev.IsConnected,
                        Enabled = isOn && !inFlight && !_cardFeedbackHolds.ContainsKey(dev.Address),
                        ForeColor = dev.IsConnected ? ConnectifyTheme.TextPrimary : ConnectifyTheme.TextSecondary,
                        Tag = new DarkMenuItemMeta
                        {
                            IsConnectedDeviceCheck = true,
                            RightText = rightText,
                            RightColor = rightColor
                        }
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
            var pairMenuItem = new ToolStripMenuItem("Pair New Device\u2026")
            {
                Tag = new DarkMenuItemMeta { IconGlyph = UiGlyph.Plus, IconColor = ConnectifyTheme.PrimaryText }
            };
            pairMenuItem.Click += (s, ev) => OpenWindowsBluetoothSettings();
            _trayMenu.Items.Add(pairMenuItem);

            var settingsMenu = new ToolStripMenuItem("Settings")
            {
                Tag = new DarkMenuItemMeta { IconGlyph = UiGlyph.SettingsGear, IconColor = ConnectifyTheme.TextSecondary }
            };
            DarkMenuRenderer.StyleDropDown(settingsMenu.DropDown as ToolStripDropDownMenu);

            var startupItem = new ToolStripMenuItem("Start with Windows")
            {
                Checked = IsStartupEnabled()
            };
            startupItem.Click += (s, ev) =>
            {
                SetStartup(!IsStartupEnabled());
                if (_isSettingsOpen) SyncSettingsPanel();
            };
            settingsMenu.DropDownItems.Add(startupItem);

            var hotkeyItem = new ToolStripMenuItem("Global Hotkey")
            {
                Checked = _preferences.GlobalHotkeyEnabled,
                Tag = new DarkMenuItemMeta { RightText = "Ctrl+Alt+B", RightColor = ConnectifyTheme.TextSecondary }
            };
            hotkeyItem.Click += (s, ev) =>
            {
                bool next = !_preferences.GlobalHotkeyEnabled;
                _preferences.GlobalHotkeyEnabled = next;
                if (next) RegisterGlobalHotkey();
                else UnregisterGlobalHotkey();
                _footerBar?.Invalidate();
                if (_isSettingsOpen) SyncSettingsPanel();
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
                if (_isSettingsOpen) SyncSettingsPanel();
            };
            settingsMenu.DropDownItems.Add(badgeItem);

            bool alertsOn = _preferences.LowBatteryAlertsEnabled;
            int currentThresh = _preferences.LowBatteryThreshold;
            string alertsTitle = alertsOn ? $"Low-Battery Alerts ({currentThresh}%)" : "Low-Battery Alerts (Off)";
            var alertsMenu = new ToolStripMenuItem(alertsTitle);
            DarkMenuRenderer.StyleDropDown(alertsMenu.DropDown as ToolStripDropDownMenu);

            var alertsOffItem = new ToolStripMenuItem("Off") { Checked = !alertsOn };
            alertsOffItem.Click += (s, ev) =>
            {
                _preferences.LowBatteryAlertsEnabled = false;
                if (_isSettingsOpen) SyncSettingsPanel();
            };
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
                    if (_isSettingsOpen) SyncSettingsPanel();
                };
                alertsMenu.DropDownItems.Add(pctItem);
            }
            settingsMenu.DropDownItems.Add(alertsMenu);

            bool autoBounce = _devicePresenter != null ? _devicePresenter.AllowAutomaticRadioBounce : BluetoothManager.AllowAutomaticRadioBounce;
            var autoBounceItem = new ToolStripMenuItem("Automatic Radio Bounce")
            {
                Checked = autoBounce
            };
            autoBounceItem.Click += (s, ev) =>
            {
                bool current = _devicePresenter != null ? _devicePresenter.AllowAutomaticRadioBounce : BluetoothManager.AllowAutomaticRadioBounce;
                bool next = !current;
                if (_devicePresenter != null) _devicePresenter.AllowAutomaticRadioBounce = next;
                else BluetoothManager.AllowAutomaticRadioBounce = next;
                if (_isSettingsOpen) SyncSettingsPanel();
            };
            settingsMenu.DropDownItems.Add(autoBounceItem);

            settingsMenu.DropDownItems.Add(new ToolStripSeparator());
            var resetItem = new ToolStripMenuItem("Reset Bluetooth")
            {
                Enabled = _currentUiState == AdapterUiState.Enabled && !_isTogglingAdapter && !isBounceRunning,
                Tag = new DarkMenuItemMeta
                {
                    IsDestructive = true,
                    IconGlyph = UiGlyph.Restart,
                    IconColor = ConnectifyTheme.Coral
                }
            };
            resetItem.Click += async (s, ev) => await ResetBluetoothWithConfirmationAsync();
            settingsMenu.DropDownItems.Add(resetItem);

            _trayMenu.Items.Add(settingsMenu);
            _trayMenu.Items.Add(new ToolStripSeparator());
            var exitItem = new ToolStripMenuItem("Exit")
            {
                ForeColor = ConnectifyTheme.TextSecondary
            };
            exitItem.Click += (s, ev) => SafeBeginInvoke(() => Application.Exit());
            _trayMenu.Items.Add(exitItem);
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

                        if (_devicePresenter.TryGetInFlightStatus(dev.Address, out _, out _))
                            continue;

                        anyAttempted = true;
                        UpdateOperationFeedback(dev.Address, "Connecting...", ConnectifyTheme.Amber);

                        var res = await _devicePresenter.ExecuteDeviceToggleAsync(
                            dev,
                            _cts.Token,
                            (txt, col) => UpdateOperationFeedback(dev.Address, txt, col));

                        ClearCardFeedbackOverrideIfIdle(dev.Address);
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

            if (_customFormIcon != null)
            {
                try { _customFormIcon.Dispose(); } catch { }
                _customFormIcon = null;
            }

            if (_dynamicTrayIcon != null)
            {
                try { _dynamicTrayIcon.Dispose(); } catch { }
                _dynamicTrayIcon = null;
            }

            if (_activeTrayIcon != null)
            {
                try { _activeTrayIcon.Dispose(); } catch { }
                _activeTrayIcon = null;
            }

            if (_disabledTrayIcon != null)
            {
                try { _disabledTrayIcon.Dispose(); } catch { }
                _disabledTrayIcon = null;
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
