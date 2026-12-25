using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;
using bluetooth_turnon.UI;

namespace bluetooth_turnon
{
    /// <summary>
    /// Holds the control reference and live state for an individual device card in the list.
    /// Preserved across refreshes to eliminate handle churn and flicker.
    /// </summary>
    public sealed class DeviceCardView
    {
        public ulong Address;
        public DeviceInfo BoundDevice;
        public Control Card;
        public Color AccentColor;
        public Color BaseBgColor;
        public Color HoverBgColor;
        public bool IsHovered;
        public bool HasBattery;

        internal DeviceCardControl CardControl => Card as DeviceCardControl;

        public void SetFeedbackOverride(string text, Color color, bool isInFlight, bool isErrorHold)
        {
            CardControl?.SetFeedbackOverride(text, color, isInFlight, isErrorHold);
        }

        public void ClearFeedbackOverride()
        {
            CardControl?.ClearFeedbackOverride();
        }
    }

    /// <summary>
    /// Double-buffered owner-drawn Fluent Dark device card (replaces 7 child WinForms controls
    /// with a single crisp GDI+ surface: rounded border, tinted icon ring, AUTO pill,
    /// inline 42x5px battery bar, critical dot, and interactive overflow trigger).
    /// </summary>
    internal sealed class DeviceCardControl : Control
    {
        private readonly DeviceCardView _owner;
        private DeviceViewModel _vm;
        private bool _isHovered;
        private bool _isOverflowHovered;
        private bool _isPressed;
        private string _overrideText;
        private Color _overrideColor;
        private bool _overrideInFlight;
        private bool _overrideError;
        private bool _hasOverride;

        public event Action<DeviceCardView> CardClicked;
        public event Action<DeviceCardView, Point> OverflowClicked;
        public event Action<DeviceCardView, Point> RightClicked;

        public DeviceCardControl(DeviceCardView owner, DeviceViewModel vm)
        {
            _owner = owner;
            _vm = vm;
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw |
                ControlStyles.SupportsTransparentBackColor,
                true);
            BackColor = ConnectifyTheme.WindowBg;
            Cursor = Cursors.Hand;
            TabStop = true;
        }

        public void UpdateModel(DeviceViewModel vm)
        {
            _vm = vm;
            // Clear stale override when view model brings matching authoritative state
            if (!vm.IsInFlight && !vm.IsErrorHold)
            {
                _hasOverride = false;
                _overrideText = null;
                _overrideInFlight = false;
                _overrideError = false;
            }
            Invalidate();
        }

        public void SetFeedbackOverride(string text, Color color, bool isInFlight, bool isErrorHold)
        {
            _hasOverride = !string.IsNullOrEmpty(text);
            _overrideText = text;
            _overrideColor = color;
            _overrideInFlight = isInFlight;
            _overrideError = isErrorHold;
            if (isInFlight) _isOverflowHovered = false;
            Invalidate();
        }

        public void ClearFeedbackOverride()
        {
            if (!_hasOverride) return;
            _hasOverride = false;
            _overrideText = null;
            _overrideInFlight = false;
            _overrideError = false;
            Invalidate();
        }

        private Rectangle GetOverflowRect()
        {
            float scale = ConnectifyTheme.GetScaleFactor(this);
            int w = ConnectifyTheme.Scale(24f, scale);
            int h = ConnectifyTheme.Scale(28f, scale);
            int rightPad = ConnectifyTheme.Scale(8f, scale);
            return new Rectangle(Math.Max(0, Width - rightPad - w), (Height - h) / 2, w, h);
        }

        private bool EffectiveInFlight => _hasOverride ? _overrideInFlight : (_vm != null && _vm.IsInFlight);
        private bool EffectiveError => _hasOverride ? _overrideError : (_vm != null && _vm.IsErrorHold);

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            _isHovered = true;
            _owner.IsHovered = true;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _isHovered = false;
            _isOverflowHovered = false;
            _isPressed = false;
            _owner.IsHovered = false;
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            bool ov = !EffectiveInFlight && GetOverflowRect().Contains(e.Location);
            if (ov != _isOverflowHovered)
            {
                _isOverflowHovered = ov;
                Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                _isPressed = true;
                Focus();
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            bool wasPressed = _isPressed;
            _isPressed = false;
            Invalidate();
            base.OnMouseUp(e);

            if (e.Button == MouseButtons.Right)
            {
                if (ClientRectangle.Contains(e.Location))
                {
                    RightClicked?.Invoke(_owner, Cursor.Position);
                }
                return;
            }

            if (wasPressed && e.Button == MouseButtons.Left && ClientRectangle.Contains(e.Location))
            {
                var ovRect = GetOverflowRect();
                if (ovRect.Contains(e.Location))
                {
                    if (!EffectiveInFlight)
                    {
                        Point anchor = PointToScreen(new Point(ovRect.Right, ovRect.Bottom + 4));
                        OverflowClicked?.Invoke(_owner, anchor);
                    }
                    return;
                }

                CardClicked?.Invoke(_owner);
            }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space)
            {
                e.Handled = true;
                CardClicked?.Invoke(_owner);
            }
            else if (e.KeyCode == Keys.Apps || (e.Shift && e.KeyCode == Keys.F10))
            {
                if (!EffectiveInFlight)
                {
                    var ovRect = GetOverflowRect();
                    Point anchor = PointToScreen(new Point(ovRect.Right, ovRect.Bottom + 4));
                    OverflowClicked?.Invoke(_owner, anchor);
                }
                e.Handled = true;
            }
        }

        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(ConnectifyTheme.WindowBg);

            if (_vm == null) return;

            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            float scale = ConnectifyTheme.GetScaleFactor(this);
            float radius = 12f * scale;
            var cardRect = new RectangleF(0.5f, 0.5f, Math.Max(4f, Width - 1f), Math.Max(4f, Height - 1f));

            bool isConnected = _vm.IsConnected;
            bool isInFlight = EffectiveInFlight;
            bool isError = EffectiveError;

            Color topBg;
            Color botBg;
            Color borderColor;
            Color ringColor;
            Color iconColor;

            if (isError)
            {
                topBg = ConnectifyTheme.CardErrorBg;
                botBg = ConnectifyTheme.CardErrorBg;
                borderColor = Color.FromArgb(105, ConnectifyTheme.Coral);
                ringColor = ConnectifyTheme.Coral;
                iconColor = ConnectifyTheme.Coral;
            }
            else if (isInFlight)
            {
                topBg = isConnected ? ConnectifyTheme.CardConnectedTop : ConnectifyTheme.CardDisconnected;
                botBg = isConnected ? ConnectifyTheme.CardConnectedBottom : ConnectifyTheme.CardDisconnected;
                borderColor = Color.FromArgb(105, ConnectifyTheme.Amber);
                ringColor = ConnectifyTheme.Amber;
                iconColor = ConnectifyTheme.Amber;
            }
            else if (_isHovered)
            {
                topBg = _isPressed ? ConnectifyTheme.CardConnectedTop : ConnectifyTheme.CardHoverTop;
                botBg = _isPressed ? ConnectifyTheme.CardConnectedBottom : ConnectifyTheme.CardHoverBottom;
                borderColor = ConnectifyTheme.CardHoverBorder;
                ringColor = isConnected ? _vm.AccentColor : Color.FromArgb(0x64, 0x74, 0x8B);
                iconColor = isConnected ? ConnectifyTheme.TextPrimary : Color.FromArgb(175, ConnectifyTheme.TextPrimary);
            }
            else if (isConnected)
            {
                topBg = ConnectifyTheme.CardConnectedTop;
                botBg = ConnectifyTheme.CardConnectedBottom;
                borderColor = ConnectifyTheme.CardConnectedBorder;
                ringColor = _vm.AccentColor;
                iconColor = ConnectifyTheme.TextPrimary;
            }
            else
            {
                topBg = ConnectifyTheme.CardDisconnected;
                botBg = ConnectifyTheme.CardDisconnected;
                borderColor = ConnectifyTheme.CardDisconnectedBorder;
                ringColor = Color.FromArgb(0x47, 0x55, 0x69);
                iconColor = Color.FromArgb(140, ConnectifyTheme.TextPrimary); // ~55% opacity per spec
            }

            // Card fill (solid / subtle vertical tonal gradient, no clashing left bar)
            using (var cardPath = ConnectifyTheme.CreateRoundedRectPath(cardRect, radius))
            using (var bgBrush = new LinearGradientBrush(cardRect, topBg, botBg, LinearGradientMode.Vertical))
            {
                bgBrush.WrapMode = WrapMode.TileFlipXY;
                g.FillPath(bgBrush, cardPath);
            }
            ConnectifyTheme.DrawRoundedBorder(g, cardRect, radius, borderColor, 1f);

            if (Focused && ShowFocusCues)
            {
                var focusRect = RectangleF.Inflate(cardRect, -1.5f, -1.5f);
                ConnectifyTheme.DrawRoundedBorder(g, focusRect, Math.Max(2f, radius - 1f), Color.FromArgb(120, ConnectifyTheme.Primary), 1f);
            }

            // Left 44x44 category icon badge (16% tinted fill + 1.5px ring + 22x22 vector icon)
            int padX = ConnectifyTheme.Scale(12f, scale);
            int badgeSz = ConnectifyTheme.Scale(44f, scale);
            var badgeRect = new RectangleF(padX, (Height - badgeSz) / 2f, badgeSz, badgeSz);

            using (var badgeFill = new SolidBrush(Color.FromArgb(41, ringColor))) // 16% opacity
            {
                g.FillEllipse(badgeFill, badgeRect);
            }
            using (var ringPen = new Pen(ringColor, 1.5f * scale))
            {
                g.DrawEllipse(ringPen, badgeRect.X + 0.75f, badgeRect.Y + 0.75f, badgeRect.Width - 1.5f, badgeRect.Height - 1.5f);
            }

            float iconSz = 22f * scale;
            var iconRect = new RectangleF(
                badgeRect.X + (badgeRect.Width - iconSz) / 2f,
                badgeRect.Y + (badgeRect.Height - iconSz) / 2f,
                iconSz,
                iconSz);
            VectorIconRenderer.DrawDeviceCategoryIcon(g, iconRect, _vm.DeviceType, iconColor);

            // Overflow trigger (⋮) — dimmed to 25% opacity during in-flight states
            Rectangle ovRect = GetOverflowRect();
            if (_isOverflowHovered && !isInFlight)
            {
                using (var ovPath = ConnectifyTheme.CreateRoundedRectPath(
                    new RectangleF(ovRect.X, ovRect.Y, ovRect.Width, ovRect.Height),
                    6f * scale))
                using (var ovBrush = new SolidBrush(ConnectifyTheme.TitleBarHover))
                {
                    g.FillPath(ovBrush, ovPath);
                }
            }
            Color ovColor = isInFlight
                ? Color.FromArgb(64, ConnectifyTheme.TextSecondary) // 25% opacity when locked
                : (_isOverflowHovered ? ConnectifyTheme.TextPrimary : ConnectifyTheme.TextMuted);
            float ovGlyphSz = 16f * scale;
            var ovGlyphRect = new RectangleF(
                ovRect.X + (ovRect.Width - ovGlyphSz) / 2f,
                ovRect.Y + (ovRect.Height - ovGlyphSz) / 2f,
                ovGlyphSz,
                ovGlyphSz);
            VectorIconRenderer.DrawUiGlyph(g, ovGlyphRect, UiGlyph.MoreVert, ovColor);

            // Right Battery Widget (ONLY when connected AND battery available AND not in-flight/error)
            bool showBattery = isConnected && _vm.BatteryPercent.HasValue && !isInFlight && !isError;
            int rightClusterLeft = ovRect.Left - ConnectifyTheme.Scale(6f, scale);

            if (showBattery)
            {
                int barW = ConnectifyTheme.Scale(42f, scale);
                int barH = Math.Max(4, ConnectifyTheme.Scale(5f, scale));
                int battRight = ovRect.Left - ConnectifyTheme.Scale(8f, scale);
                int battLeft = battRight - barW;
                int blockH = ConnectifyTheme.Scale(26f, scale);
                int blockTop = (Height - blockH) / 2;

                string battText = _vm.BatteryText;
                Color battColor = _vm.BatteryColor;

                var textRect = new Rectangle(battLeft - ConnectifyTheme.Scale(14f, scale), blockTop - ConnectifyTheme.Scale(1f, scale), barW + ConnectifyTheme.Scale(14f, scale), ConnectifyTheme.Scale(17f, scale));
                Size measuredPct = TextRenderer.MeasureText(g, battText, ConnectifyTheme.BatteryFont, new Size(int.MaxValue, int.MaxValue),
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);

                TextRenderer.DrawText(
                    g,
                    battText,
                    ConnectifyTheme.BatteryFont,
                    textRect,
                    battColor,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);

                if (_vm.IsCriticalBattery)
                {
                    float dotSz = 6f * scale;
                    float dotX = textRect.Right - measuredPct.Width - dotSz - 4f * scale;
                    float dotY = textRect.Top + (textRect.Height - dotSz) / 2f + 0.5f * scale;
                    using (var dotBrush = new SolidBrush(ConnectifyTheme.Coral))
                    {
                        g.FillEllipse(dotBrush, dotX, dotY, dotSz, dotSz);
                    }
                    rightClusterLeft = Math.Min(rightClusterLeft, (int)Math.Floor(dotX) - ConnectifyTheme.Scale(6f, scale));
                }
                else
                {
                    rightClusterLeft = Math.Min(rightClusterLeft, battLeft - ConnectifyTheme.Scale(8f, scale));
                }

                // 42x5px borderless rounded battery bar
                int barY = blockTop + ConnectifyTheme.Scale(19f, scale);
                var trackRect = new RectangleF(battLeft, barY, barW, barH);
                using (var trackPath = ConnectifyTheme.CreateRoundedRectPath(trackRect, barH / 2f))
                using (var trackBrush = new SolidBrush(ConnectifyTheme.BatteryTrack))
                {
                    g.FillPath(trackBrush, trackPath);
                }

                int pct = Math.Max(0, Math.Min(100, _vm.BatteryPercent.Value));
                float fillW = Math.Max(barH, (float)Math.Round(barW * pct / 100.0));
                if (pct > 0)
                {
                    var fillRect = new RectangleF(battLeft, barY, Math.Min(barW, fillW), barH);
                    using (var fillPath = ConnectifyTheme.CreateRoundedRectPath(fillRect, barH / 2f))
                    using (var fillBrush = new SolidBrush(battColor))
                    {
                        g.FillPath(fillBrush, fillPath);
                    }
                }
            }
            else if (!isConnected && _isHovered && !isInFlight && !isError)
            {
                // Subtle hover "Connect" hint pill on disconnected cards
                Size pillTextSz = TextRenderer.MeasureText(g, "Connect", ConnectifyTheme.CaptionFont, new Size(int.MaxValue, int.MaxValue),
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                int pillW = pillTextSz.Width + ConnectifyTheme.Scale(14f, scale);
                int pillH = ConnectifyTheme.Scale(22f, scale);
                int pillX = ovRect.Left - pillW - ConnectifyTheme.Scale(6f, scale);
                int pillY = (Height - pillH) / 2;
                var pillRect = new RectangleF(pillX, pillY, pillW, pillH);

                using (var pillPath = ConnectifyTheme.CreateRoundedRectPath(pillRect, pillH / 2f))
                using (var pillBrush = new SolidBrush(Color.FromArgb(0x1E, 0x3A, 0x5F)))
                {
                    g.FillPath(pillBrush, pillPath);
                }
                ConnectifyTheme.DrawRoundedBorder(g, pillRect, pillH / 2f, ConnectifyTheme.CardConnectedBorder, 1f);
                TextRenderer.DrawText(
                    g,
                    "Connect",
                    ConnectifyTheme.CaptionFont,
                    new Rectangle(pillX, pillY, pillW, pillH),
                    ConnectifyTheme.TextPrimary,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);

                rightClusterLeft = pillX - ConnectifyTheme.Scale(6f, scale);
            }

            // Middle text column: Line 1 (Name + optional AUTO badge), Line 2 (dot + subtitle)
            int textLeft = (int)Math.Round(badgeRect.Right) + ConnectifyTheme.Scale(12f, scale);
            int textAvailW = Math.Max(40, rightClusterLeft - textLeft);
            int contentTop = (Height - ConnectifyTheme.Scale(40f, scale)) / 2;

            // AUTO badge sizing
            int autoBadgeW = 0;
            int autoGap = 0;
            if (_vm.IsAutoConnect && !isInFlight && !isError && textAvailW > ConnectifyTheme.Scale(110f, scale))
            {
                Size autoSz = TextRenderer.MeasureText(g, "AUTO", ConnectifyTheme.BadgeFont, new Size(int.MaxValue, int.MaxValue),
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                autoBadgeW = autoSz.Width + ConnectifyTheme.Scale(10f, scale);
                autoGap = ConnectifyTheme.Scale(6f, scale);
            }

            int maxNameW = Math.Max(30, textAvailW - autoBadgeW - autoGap);
            Size nameMeasured = TextRenderer.MeasureText(g, _vm.Name, ConnectifyTheme.CardTitleFont, new Size(maxNameW, int.MaxValue),
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            int drawnNameW = Math.Min(maxNameW, nameMeasured.Width + 2);

            Color nameColor = isConnected || isInFlight || isError ? ConnectifyTheme.TextPrimary : ConnectifyTheme.TextSecondary;
            var nameRect = new Rectangle(textLeft, contentTop, maxNameW, ConnectifyTheme.Scale(21f, scale));
            TextRenderer.DrawText(
                g,
                _vm.Name,
                ConnectifyTheme.CardTitleFont,
                nameRect,
                nameColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

            if (autoBadgeW > 0)
            {
                int autoH = ConnectifyTheme.Scale(17f, scale);
                int autoX = textLeft + drawnNameW + autoGap;
                int autoY = nameRect.Top + (nameRect.Height - autoH) / 2;
                var autoRect = new RectangleF(autoX, autoY, autoBadgeW, autoH);
                using (var autoPath = ConnectifyTheme.CreateRoundedRectPath(autoRect, 4f * scale))
                using (var autoBrush = new SolidBrush(ConnectifyTheme.AutoBg))
                {
                    g.FillPath(autoBrush, autoPath);
                }
                ConnectifyTheme.DrawRoundedBorder(g, autoRect, 4f * scale, Color.FromArgb(68, ConnectifyTheme.Primary), 1f);
                TextRenderer.DrawText(
                    g,
                    "AUTO",
                    ConnectifyTheme.BadgeFont,
                    new Rectangle(autoX, autoY, autoBadgeW, autoH),
                    ConnectifyTheme.AutoText,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            }

            // Line 2: Status dot + subtitle
            string subtitleText = _hasOverride ? _overrideText : _vm.TypeLabelText;
            Color subtitleColor;
            Color dotColor;

            if (isError)
            {
                subtitleColor = _hasOverride ? _overrideColor : ConnectifyTheme.Coral;
                dotColor = ConnectifyTheme.Coral;
            }
            else if (isInFlight)
            {
                subtitleColor = _hasOverride ? _overrideColor : ConnectifyTheme.Amber;
                dotColor = ConnectifyTheme.Amber;
            }
            else if (isConnected)
            {
                subtitleColor = ConnectifyTheme.TextSecondary;
                dotColor = ConnectifyTheme.Emerald;
            }
            else
            {
                subtitleColor = ConnectifyTheme.TextMuted;
                dotColor = Color.Empty;
            }

            int subTop = contentTop + ConnectifyTheme.Scale(21f, scale);
            int subH = ConnectifyTheme.Scale(18f, scale);
            int subLeft = textLeft;

            if (!dotColor.IsEmpty)
            {
                float dotSz = 6f * scale;
                float dotY = subTop + (subH - dotSz) / 2f;
                using (var dotBrush = new SolidBrush(dotColor))
                {
                    g.FillEllipse(dotBrush, subLeft, dotY, dotSz, dotSz);
                }
                subLeft += (int)Math.Ceiling(dotSz) + ConnectifyTheme.Scale(6f, scale);
            }

            var subRect = new Rectangle(subLeft, subTop, Math.Max(20, rightClusterLeft - subLeft), subH);
            TextRenderer.DrawText(
                g,
                subtitleText,
                ConnectifyTheme.CaptionFont,
                subRect,
                subtitleColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }

    /// <summary>
    /// Factory for creating and updating Fluent Dark owner-drawn device cards.
    /// </summary>
    public static class DeviceCardFactory
    {
        public static DeviceCardView CreateCardView(
            DeviceViewModel vm,
            DeviceInfo boundDevice,
            int y,
            int cardWidth,
            int cardHeight,
            Action<DeviceCardView> onCardClick,
            Action<DeviceCardView, Point> onCardRightClick = null,
            Action<DeviceCardView, Point> onOverflowClick = null)
        {
            var view = new DeviceCardView
            {
                Address = vm.Address,
                BoundDevice = boundDevice,
                BaseBgColor = vm.BaseBgColor,
                HoverBgColor = vm.HoverBgColor,
                AccentColor = vm.AccentColor,
                HasBattery = vm.IsConnected && !string.IsNullOrEmpty(vm.BatteryText)
            };

            var card = new DeviceCardControl(view, vm)
            {
                Tag = vm.Address,
                Location = new Point(0, y),
                Size = new Size(cardWidth, cardHeight)
            };
            card.CardClicked += onCardClick;
            card.RightClicked += onCardRightClick;
            card.OverflowClicked += onOverflowClick ?? onCardRightClick;
            view.Card = card;

            return view;
        }

        public static void UpdateCardView(
            DeviceCardView view,
            DeviceViewModel vm,
            DeviceInfo boundDevice,
            int targetY,
            int cardWidth,
            int cardHeight)
        {
            view.BoundDevice = boundDevice;
            view.BaseBgColor = vm.BaseBgColor;
            view.HoverBgColor = vm.HoverBgColor;
            view.AccentColor = vm.AccentColor;
            view.HasBattery = vm.IsConnected && !string.IsNullOrEmpty(vm.BatteryText);

            if (view.Card.Location.Y != targetY || view.Card.Location.X != 0)
            {
                view.Card.Location = new Point(0, targetY);
            }
            ResizeCardView(view, cardWidth, cardHeight);
            view.CardControl?.UpdateModel(vm);
        }

        public static void ResizeCardView(
            DeviceCardView view,
            int cardWidth,
            int cardHeight)
        {
            if (view == null || view.Card == null || view.Card.IsDisposed) return;

            if (view.Card.Width != cardWidth || view.Card.Height != cardHeight)
            {
                view.Card.Size = new Size(cardWidth, cardHeight);
            }
        }

        public static void SetDoubleBuffered(Control c)
        {
            ConnectifyTheme.SetDoubleBuffered(c);
        }
    }
}
