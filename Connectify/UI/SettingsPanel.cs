using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;

namespace bluetooth_turnon.UI
{
    /// <summary>
    /// Swappable in-app Settings view matching the approved Stitch specification.
    /// Contains zero Bluetooth or registry logic — raises events for Form1 to coordinate.
    /// </summary>
    internal sealed class SettingsPanel : Panel
    {
        private readonly EdgePassthroughPanel _subHeader;
        private readonly FluentButton _btnBack;
        private readonly FluentScrollContainer _scrollContainer;
        private readonly SettingsContentCanvas _canvas;

        public event EventHandler BackRequested;
        public event EventHandler<bool> StartWithWindowsChanged;
        public event EventHandler<bool> GlobalHotkeyChanged;
        public event EventHandler<bool> TrayBatteryBadgeChanged;
        public event EventHandler<bool> LowBatteryAlertsChanged;
        public event EventHandler<int> LowBatteryThresholdChanged;
        public event EventHandler<bool> AutoRadioBounceChanged;
        public event EventHandler ResetBluetoothRequested;

        public SettingsPanel()
        {
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw,
                true);
            BackColor = ConnectifyTheme.WindowBg;

            _subHeader = new EdgePassthroughPanel
            {
                BackColor = ConnectifyTheme.WindowBg
            };
            ConnectifyTheme.SetDoubleBuffered(_subHeader);
            _subHeader.Paint += (s, e) =>
            {
                using (var pen = new Pen(ConnectifyTheme.FooterBorder, 1f))
                {
                    e.Graphics.DrawLine(pen, 0, _subHeader.Height - 1, _subHeader.Width, _subHeader.Height - 1);
                }
                TextRenderer.DrawText(
                    e.Graphics,
                    "Settings",
                    ConnectifyTheme.CardTitleFont,
                    new Rectangle(0, 0, _subHeader.Width, _subHeader.Height),
                    ConnectifyTheme.TextPrimary,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            };

            _btnBack = new FluentButton
            {
                Text = "Back",
                Icon = UiGlyph.ArrowBack,
                IconSize = 13f,
                IconGap = 5f,
                Variant = FluentButtonVariant.Secondary,
                CornerRadius = 8f,
                Font = ConnectifyTheme.LabelMediumFont
            };
            _btnBack.Click += (s, e) => BackRequested?.Invoke(this, EventArgs.Empty);
            _subHeader.Controls.Add(_btnBack);

            _scrollContainer = new FluentScrollContainer();
            _canvas = new SettingsContentCanvas();
            _canvas.StartWithWindowsChanged += (s, v) => StartWithWindowsChanged?.Invoke(this, v);
            _canvas.GlobalHotkeyChanged += (s, v) => GlobalHotkeyChanged?.Invoke(this, v);
            _canvas.TrayBatteryBadgeChanged += (s, v) => TrayBatteryBadgeChanged?.Invoke(this, v);
            _canvas.LowBatteryAlertsChanged += (s, v) => LowBatteryAlertsChanged?.Invoke(this, v);
            _canvas.LowBatteryThresholdChanged += (s, v) => LowBatteryThresholdChanged?.Invoke(this, v);
            _canvas.AutoRadioBounceChanged += (s, v) => AutoRadioBounceChanged?.Invoke(this, v);
            _canvas.ResetBluetoothRequested += (s, e) => ResetBluetoothRequested?.Invoke(this, EventArgs.Empty);

            _scrollContainer.ContentHost.Controls.Add(_canvas);

            Controls.Add(_subHeader);
            Controls.Add(_scrollContainer);
        }

        public void SyncState(
            bool startWithWindows,
            bool globalHotkeyEnabled,
            bool trayBatteryBadgeEnabled,
            bool lowBatteryAlertsEnabled,
            int lowBatteryThreshold,
            bool autoRadioBounceEnabled,
            bool canResetBluetooth)
        {
            _canvas.SyncState(
                startWithWindows,
                globalHotkeyEnabled,
                trayBatteryBadgeEnabled,
                lowBatteryAlertsEnabled,
                lowBatteryThreshold,
                autoRadioBounceEnabled,
                canResetBluetooth);
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            PerformCustomLayout();
        }

        protected override void WndProc(ref Message m)
        {
            if (ConnectifyTheme.ShouldForwardResizeGripHitTest(this, ref m))
            {
                return;
            }
            base.WndProc(ref m);
        }

        public void PerformCustomLayout()
        {
            if (IsDisposed || Width <= 0 || Height <= 0) return;

            float scale = ConnectifyTheme.GetScaleFactor(this);
            int padX = ConnectifyTheme.Scale(16f, scale);
            int headerH = ConnectifyTheme.Scale(42f, scale);

            _subHeader.SetBounds(0, 0, Width, headerH);
            int backW = ConnectifyTheme.Scale(72f, scale);
            int backH = ConnectifyTheme.Scale(28f, scale);
            _btnBack.SetBounds(padX, (headerH - backH) / 2, backW, backH);

            _scrollContainer.SetBounds(0, headerH, Width, Math.Max(0, Height - headerH));

            int initialW = _scrollContainer.AvailableContentWidth;
            int contentH = _canvas.LayoutForWidth(initialW, scale);
            _scrollContainer.SetContentHeight(contentH);
            int finalW = _scrollContainer.AvailableContentWidth;
            if (initialW != finalW)
            {
                contentH = _canvas.LayoutForWidth(finalW, scale);
                _scrollContainer.SetContentHeight(contentH);
            }
            _canvas.SetBounds(0, 0, finalW, contentH);
        }

        private sealed class SettingsContentCanvas : Panel
        {
            protected override void WndProc(ref Message m)
            {
                if (ConnectifyTheme.ShouldForwardResizeGripHitTest(this, ref m))
                {
                    return;
                }
                base.WndProc(ref m);
            }
            private readonly FluentToggleSwitch _toggleStartup;
            private readonly FluentToggleSwitch _toggleHotkey;
            private readonly FluentToggleSwitch _toggleTrayBadge;
            private readonly FluentToggleSwitch _toggleLowBattery;
            private readonly FluentSegmentedControl _thresholdSegment;
            private readonly FluentToggleSwitch _toggleAutoBounce;
            private readonly FluentButton _btnReset;

            private bool _suppressEvents;
            private float _scale = 1f;

            private RectangleF _group1CardRect;
            private RectangleF _group2CardRect;
            private RectangleF _group3BounceRect;
            private RectangleF _dangerCardRect;
            private float _section1LabelY;
            private float _section2LabelY;
            private float _section3LabelY;
            private RectangleF _row1Rect, _row2Rect, _row3Rect;
            private RectangleF _batRow1Rect, _batRow2Rect;

            private static readonly int[] ThresholdValues = { 15, 20, 25 };

            public event EventHandler<bool> StartWithWindowsChanged;
            public event EventHandler<bool> GlobalHotkeyChanged;
            public event EventHandler<bool> TrayBatteryBadgeChanged;
            public event EventHandler<bool> LowBatteryAlertsChanged;
            public event EventHandler<int> LowBatteryThresholdChanged;
            public event EventHandler<bool> AutoRadioBounceChanged;
            public event EventHandler ResetBluetoothRequested;

            public SettingsContentCanvas()
            {
                SetStyle(
                    ControlStyles.AllPaintingInWmPaint |
                    ControlStyles.UserPaint |
                    ControlStyles.OptimizedDoubleBuffer |
                    ControlStyles.ResizeRedraw,
                    true);
                BackColor = ConnectifyTheme.WindowBg;

                _toggleStartup = new FluentToggleSwitch();
                _toggleHotkey = new FluentToggleSwitch();
                _toggleTrayBadge = new FluentToggleSwitch();
                _toggleLowBattery = new FluentToggleSwitch();
                _toggleAutoBounce = new FluentToggleSwitch();

                _thresholdSegment = new FluentSegmentedControl
                {
                    Items = new[] { "15%", "20%", "25%" },
                    PillStyle = false,
                    ActiveFillColor = ConnectifyTheme.PrimaryAction,
                    Font = ConnectifyTheme.LabelMediumFont
                };

                _btnReset = new FluentButton
                {
                    Text = "Reset Bluetooth",
                    Icon = UiGlyph.Restart,
                    IconSize = 14f,
                    IconGap = 6f,
                    Variant = FluentButtonVariant.DangerOutline,
                    CornerRadius = 8f,
                    Font = ConnectifyTheme.LabelMediumFont
                };

                _toggleStartup.CheckedChanged += (s, e) => { if (!_suppressEvents) StartWithWindowsChanged?.Invoke(this, _toggleStartup.Checked); };
                _toggleHotkey.CheckedChanged += (s, e) => { if (!_suppressEvents) GlobalHotkeyChanged?.Invoke(this, _toggleHotkey.Checked); };
                _toggleTrayBadge.CheckedChanged += (s, e) => { if (!_suppressEvents) TrayBatteryBadgeChanged?.Invoke(this, _toggleTrayBadge.Checked); };
                _toggleLowBattery.CheckedChanged += (s, e) =>
                {
                    _thresholdSegment.Enabled = _toggleLowBattery.Checked;
                    if (!_suppressEvents) LowBatteryAlertsChanged?.Invoke(this, _toggleLowBattery.Checked);
                };
                _thresholdSegment.SelectedIndexChanged += (s, e) =>
                {
                    if (_suppressEvents) return;
                    int idx = Math.Max(0, Math.Min(ThresholdValues.Length - 1, _thresholdSegment.SelectedIndex));
                    LowBatteryThresholdChanged?.Invoke(this, ThresholdValues[idx]);
                };
                _toggleAutoBounce.CheckedChanged += (s, e) => { if (!_suppressEvents) AutoRadioBounceChanged?.Invoke(this, _toggleAutoBounce.Checked); };
                _btnReset.Click += (s, e) => ResetBluetoothRequested?.Invoke(this, EventArgs.Empty);

                Controls.AddRange(new Control[]
                {
                    _toggleStartup,
                    _toggleHotkey,
                    _toggleTrayBadge,
                    _toggleLowBattery,
                    _thresholdSegment,
                    _toggleAutoBounce,
                    _btnReset
                });
            }

            public void SyncState(
                bool startWithWindows,
                bool globalHotkeyEnabled,
                bool trayBatteryBadgeEnabled,
                bool lowBatteryAlertsEnabled,
                int lowBatteryThreshold,
                bool autoRadioBounceEnabled,
                bool canResetBluetooth)
            {
                _suppressEvents = true;
                try
                {
                    _toggleStartup.SetCheckedSilent(startWithWindows);
                    _toggleHotkey.SetCheckedSilent(globalHotkeyEnabled);
                    _toggleTrayBadge.SetCheckedSilent(trayBatteryBadgeEnabled);
                    _toggleLowBattery.SetCheckedSilent(lowBatteryAlertsEnabled);

                    int threshIdx = 1; // default 20%
                    if (lowBatteryThreshold <= 15) threshIdx = 0;
                    else if (lowBatteryThreshold >= 25) threshIdx = 2;
                    _thresholdSegment.SetSelectedIndexSilent(threshIdx);
                    _thresholdSegment.Enabled = lowBatteryAlertsEnabled;

                    _toggleAutoBounce.SetCheckedSilent(autoRadioBounceEnabled);
                    _btnReset.Enabled = canResetBluetooth;
                }
                finally
                {
                    _suppressEvents = false;
                }
                Invalidate();
            }

            public int LayoutForWidth(int width, float scale)
            {
                _scale = scale;
                int padX = ConnectifyTheme.Scale(16f, scale);
                int cardW = Math.Max(200, width - padX * 2);
                int rowH = ConnectifyTheme.Scale(49f, scale);
                int toggleW = ConnectifyTheme.Scale(40f, scale);
                int toggleH = ConnectifyTheme.Scale(22f, scale);
                int innerPad = ConnectifyTheme.Scale(14f, scale);

                float y = 10f * scale;

                // GROUP 1: GENERAL & SYSTEM TRAY
                _section1LabelY = y;
                y += 18f * scale;
                _group1CardRect = new RectangleF(padX, y, cardW, rowH * 3);
                _row1Rect = new RectangleF(padX, y, cardW, rowH);
                _row2Rect = new RectangleF(padX, y + rowH, cardW, rowH);
                _row3Rect = new RectangleF(padX, y + rowH * 2, cardW, rowH);

                int toggleX = padX + cardW - innerPad - toggleW;
                _toggleStartup.SetBounds(toggleX, (int)Math.Round(_row1Rect.Y + (rowH - toggleH) / 2f), toggleW, toggleH);
                _toggleHotkey.SetBounds(toggleX, (int)Math.Round(_row2Rect.Y + (rowH - toggleH) / 2f), toggleW, toggleH);
                _toggleTrayBadge.SetBounds(toggleX, (int)Math.Round(_row3Rect.Y + (rowH - toggleH) / 2f), toggleW, toggleH);

                y += rowH * 3 + 12f * scale;

                // GROUP 2: BATTERY ALERTS
                _section2LabelY = y;
                y += 18f * scale;
                int batRow2H = ConnectifyTheme.Scale(64f, scale);
                _group2CardRect = new RectangleF(padX, y, cardW, rowH + batRow2H);
                _batRow1Rect = new RectangleF(padX, y, cardW, rowH);
                _batRow2Rect = new RectangleF(padX, y + rowH, cardW, batRow2H);

                _toggleLowBattery.SetBounds(toggleX, (int)Math.Round(_batRow1Rect.Y + (rowH - toggleH) / 2f), toggleW, toggleH);
                int segH = ConnectifyTheme.Scale(28f, scale);
                _thresholdSegment.SetBounds(
                    padX + innerPad,
                    (int)Math.Round(_batRow2Rect.Y + 27f * scale),
                    Math.Max(100, cardW - innerPad * 2),
                    segH);

                y += rowH + batRow2H + 12f * scale;

                // GROUP 3: CONNECTION & RECOVERY
                _section3LabelY = y;
                y += 18f * scale;
                _group3BounceRect = new RectangleF(padX, y, cardW, rowH);
                _toggleAutoBounce.SetBounds(toggleX, (int)Math.Round(_group3BounceRect.Y + (rowH - toggleH) / 2f), toggleW, toggleH);

                y += rowH + 8f * scale;

                int dangerH = ConnectifyTheme.Scale(92f, scale);
                int dangerPad = ConnectifyTheme.Scale(11f, scale);
                _dangerCardRect = new RectangleF(padX, y, cardW, dangerH);
                int resetH = ConnectifyTheme.Scale(30f, scale);
                _btnReset.SetBounds(
                    padX + dangerPad,
                    (int)Math.Round(_dangerCardRect.Bottom - dangerPad - resetH),
                    Math.Max(100, cardW - dangerPad * 2),
                    resetH);

                y += dangerH + 10f * scale;
                Invalidate();
                return (int)Math.Ceiling(y);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

                float radius = 12f * _scale;
                float innerPad = 14f * _scale;
                float dangerPad = 11f * _scale;
                float labelX = _group1CardRect.X + 2f * _scale;

                // Section labels
                TextRenderer.DrawText(g, "GENERAL & SYSTEM TRAY", ConnectifyTheme.SectionHeaderFont,
                    new Point((int)Math.Round(labelX), (int)Math.Round(_section1LabelY)), ConnectifyTheme.TextSecondary, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                TextRenderer.DrawText(g, "BATTERY ALERTS", ConnectifyTheme.SectionHeaderFont,
                    new Point((int)Math.Round(labelX), (int)Math.Round(_section2LabelY)), ConnectifyTheme.TextSecondary, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                TextRenderer.DrawText(g, "CONNECTION & RECOVERY", ConnectifyTheme.SectionHeaderFont,
                    new Point((int)Math.Round(labelX), (int)Math.Round(_section3LabelY)), ConnectifyTheme.TextSecondary, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

                // Group 1 card
                DrawCard(g, _group1CardRect, radius, ConnectifyTheme.SurfaceElevated, ConnectifyTheme.BorderElevated);
                DrawDivider(g, _row1Rect.X, _row1Rect.Bottom, _row1Rect.Right);
                DrawDivider(g, _row2Rect.X, _row2Rect.Bottom, _row2Rect.Right);

                int textMaxW = Math.Max(80, _toggleStartup.Left - (int)Math.Round(_row1Rect.X + innerPad) - ConnectifyTheme.Scale(10f, _scale));
                DrawSettingRowText(g, _row1Rect, innerPad, textMaxW, "Start with Windows", "Launch minimized in system tray at sign-in", null);
                DrawSettingRowText(g, _row2Rect, innerPad, textMaxW, "Global Hotkey", "Show or hide Connectify from any app", "Ctrl+Alt+B");
                DrawSettingRowText(g, _row3Rect, innerPad, textMaxW, "Tray Battery Badge", "Show lowest battery % on tray icon", null);

                // Group 2 card
                DrawCard(g, _group2CardRect, radius, ConnectifyTheme.SurfaceElevated, ConnectifyTheme.BorderElevated);
                DrawDivider(g, _batRow1Rect.X, _batRow1Rect.Bottom, _batRow1Rect.Right);
                DrawSettingRowText(g, _batRow1Rect, innerPad, textMaxW, "Low-Battery Notifications", "Notify via tray when a device battery is low", null);

                TextRenderer.DrawText(
                    g,
                    "Alert Threshold",
                    ConnectifyTheme.LabelMediumFont,
                    new Rectangle((int)Math.Round(_batRow2Rect.X + innerPad), (int)Math.Round(_batRow2Rect.Y + 7f * _scale), textMaxW, ConnectifyTheme.Scale(17f, _scale)),
                    _toggleLowBattery.Checked ? ConnectifyTheme.BtnPairText : ConnectifyTheme.TextMuted,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);

                // Group 3 card
                DrawCard(g, _group3BounceRect, radius, ConnectifyTheme.SurfaceElevated, ConnectifyTheme.BorderElevated);
                DrawSettingRowText(g, _group3BounceRect, innerPad, textMaxW, "Automatic Radio Bounce", "Allow brief reset to recover stalled audio links", null);

                // Danger Reset Card
                DrawCard(g, _dangerCardRect, radius, ConnectifyTheme.DangerCardBg, ConnectifyTheme.DangerCardBorder);
                float warnSz = 16f * _scale;
                var warnRect = new RectangleF(_dangerCardRect.X + dangerPad, _dangerCardRect.Y + dangerPad + 1f * _scale, warnSz, warnSz);
                VectorIconRenderer.DrawUiGlyph(g, warnRect, UiGlyph.WarningTriangle, ConnectifyTheme.Coral);

                int dTextX = (int)Math.Round(warnRect.Right + 8f * _scale);
                int dTextW = Math.Max(80, (int)Math.Round(_dangerCardRect.Right - dangerPad) - dTextX);
                TextRenderer.DrawText(
                    g,
                    "Reset Bluetooth Adapter",
                    ConnectifyTheme.CardTitleFont,
                    new Rectangle(dTextX, (int)Math.Round(_dangerCardRect.Y + dangerPad - 1f * _scale), dTextW, ConnectifyTheme.Scale(19f, _scale)),
                    ConnectifyTheme.DangerTitle,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                TextRenderer.DrawText(
                    g,
                    "Power-cycles the radio and disconnects devices.",
                    ConnectifyTheme.CaptionFont,
                    new Rectangle(dTextX, (int)Math.Round(_dangerCardRect.Y + dangerPad + 18f * _scale), dTextW, ConnectifyTheme.Scale(17f, _scale)),
                    ConnectifyTheme.TextSecondary,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }

            private static void DrawCard(Graphics g, RectangleF rect, float radius, Color fill, Color border)
            {
                using (var path = ConnectifyTheme.CreateRoundedRectPath(rect, radius))
                using (var brush = new SolidBrush(fill))
                {
                    g.FillPath(brush, path);
                }
                ConnectifyTheme.DrawRoundedBorder(g, rect, radius, border, 1f);
            }

            private static void DrawDivider(Graphics g, float x1, float y, float x2)
            {
                using (var pen = new Pen(ConnectifyTheme.Divider, 1f))
                {
                    g.DrawLine(pen, x1 + 1f, y, x2 - 1f, y);
                }
            }

            private void DrawSettingRowText(Graphics g, RectangleF row, float padX, int maxW, string title, string subtitle, string keycap)
            {
                int left = (int)Math.Round(row.X + padX);
                int top = (int)Math.Round(row.Y + (row.Height - 38f * _scale) / 2f);
                int titleH = ConnectifyTheme.Scale(21f, _scale);

                TextRenderer.DrawText(
                    g,
                    title,
                    ConnectifyTheme.CardTitleFont,
                    new Rectangle(left, top, maxW, titleH),
                    ConnectifyTheme.TextPrimary,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

                if (!string.IsNullOrEmpty(keycap))
                {
                    Size titleSz = TextRenderer.MeasureText(g, title, ConnectifyTheme.CardTitleFont, new Size(maxW, int.MaxValue),
                        TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                    Size capSz = TextRenderer.MeasureText(g, keycap, ConnectifyTheme.MonoKeycapFont, new Size(int.MaxValue, int.MaxValue),
                        TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                    int capX = left + titleSz.Width + ConnectifyTheme.Scale(8f, _scale);
                    int capW = capSz.Width + ConnectifyTheme.Scale(10f, _scale);
                    int capH = ConnectifyTheme.Scale(17f, _scale);
                    if (capX + capW < left + maxW)
                    {
                        var capRect = new RectangleF(capX, top + (titleH - capH) / 2f, capW, capH);
                        using (var capPath = ConnectifyTheme.CreateRoundedRectPath(capRect, 4f * _scale))
                        using (var capBrush = new SolidBrush(ConnectifyTheme.WindowBg))
                        {
                            g.FillPath(capBrush, capPath);
                        }
                        ConnectifyTheme.DrawRoundedBorder(g, capRect, 4f * _scale, ConnectifyTheme.BorderElevated, 1f);
                        TextRenderer.DrawText(
                            g,
                            keycap,
                            ConnectifyTheme.MonoKeycapFont,
                            Rectangle.Round(capRect),
                            ConnectifyTheme.TextSecondary,
                            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                    }
                }

                TextRenderer.DrawText(
                    g,
                    subtitle,
                    ConnectifyTheme.CaptionFont,
                    new Rectangle(left, top + ConnectifyTheme.Scale(20f, _scale), maxW, ConnectifyTheme.Scale(19f, _scale)),
                    ConnectifyTheme.TextSecondary,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
        }
    }
}
