using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;

namespace bluetooth_turnon.UI
{
    internal enum FluentButtonVariant
    {
        Secondary,
        Subtle,
        PrimaryBlue,
        PrimaryAmber,
        PrimaryRed,
        DangerOutline,
        TitleBarIcon,
        TitleBarClose
    }

    /// <summary>
    /// License-free double-buffered owner-drawn rounded button matching the Fluent Dark design system.
    /// </summary>
    internal sealed class FluentButton : Control
    {
        private bool _isHovered;
        private bool _isPressed;
        private FluentButtonVariant _variant = FluentButtonVariant.Secondary;
        private UiGlyph? _icon;
        private float _cornerRadius = 8f;
        private float _iconSize = 14f;
        private float _iconGap = 6f;

        public FluentButtonVariant Variant
        {
            get => _variant;
            set { _variant = value; Invalidate(); }
        }

        public UiGlyph? Icon
        {
            get => _icon;
            set { _icon = value; Invalidate(); }
        }

        public float CornerRadius
        {
            get => _cornerRadius;
            set { _cornerRadius = value; Invalidate(); }
        }

        public float IconSize
        {
            get => _iconSize;
            set { _iconSize = value; Invalidate(); }
        }

        public float IconGap
        {
            get => _iconGap;
            set { _iconGap = value; Invalidate(); }
        }

        public DialogResult DialogResult { get; set; } = DialogResult.None;

        public FluentButton()
        {
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw |
                ControlStyles.SupportsTransparentBackColor,
                true);
            BackColor = Color.Transparent;
            Font = ConnectifyTheme.LabelMediumFont;
            Cursor = Cursors.Hand;
            TabStop = true;
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            _isHovered = true;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _isHovered = false;
            _isPressed = false;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left && Enabled)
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
            if (wasPressed && Enabled && e.Button == MouseButtons.Left && ClientRectangle.Contains(e.Location) && DialogResult != DialogResult.None)
            {
                var form = FindForm();
                if (form != null) form.DialogResult = DialogResult;
            }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (Enabled && (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter))
            {
                e.Handled = true;
                OnClick(EventArgs.Empty);
                if (DialogResult != DialogResult.None)
                {
                    var form = FindForm();
                    if (form != null) form.DialogResult = DialogResult;
                }
            }
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            Cursor = Enabled ? Cursors.Hand : Cursors.Default;
            if (!Enabled)
            {
                _isHovered = false;
                _isPressed = false;
            }
            Invalidate();
        }

        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            float scale = ConnectifyTheme.GetScaleFactor(this);
            float radius = _cornerRadius * scale;
            var rect = new RectangleF(0.5f, 0.5f, Math.Max(1f, Width - 1f), Math.Max(1f, Height - 1f));

            GetColors(out Color bg, out Color border, out Color fg);

            if (bg.A > 0)
            {
                using (var path = ConnectifyTheme.CreateRoundedRectPath(rect, radius))
                using (var brush = new SolidBrush(bg))
                {
                    g.FillPath(brush, path);
                }
            }

            if (border.A > 0)
            {
                ConnectifyTheme.DrawRoundedBorder(g, rect, radius, border, 1f);
            }

            if (Focused && ShowFocusCues && Enabled && _variant != FluentButtonVariant.TitleBarIcon && _variant != FluentButtonVariant.TitleBarClose)
            {
                var focusRect = RectangleF.Inflate(rect, -1.5f, -1.5f);
                ConnectifyTheme.DrawRoundedBorder(g, focusRect, Math.Max(2f, radius - 1f), Color.FromArgb(140, ConnectifyTheme.Primary), 1f);
            }

            bool hasText = !string.IsNullOrEmpty(Text);
            float iconPx = _icon.HasValue ? _iconSize * scale : 0f;
            float gapPx = (_icon.HasValue && hasText) ? _iconGap * scale : 0f;
            float textWidth = 0f;

            if (hasText)
            {
                Size measured = TextRenderer.MeasureText(g, Text, Font, new Size(int.MaxValue, int.MaxValue),
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                textWidth = measured.Width;
            }

            float contentWidth = iconPx + gapPx + textWidth;
            float startX = (Width - contentWidth) / 2f;

            if (_icon.HasValue)
            {
                var iconRect = new RectangleF(startX, (Height - iconPx) / 2f, iconPx, iconPx);
                VectorIconRenderer.DrawUiGlyph(g, iconRect, _icon.Value, fg);
                startX += iconPx + gapPx;
            }

            if (hasText)
            {
                var textRect = new Rectangle(
                    (int)Math.Round(startX),
                    0,
                    Math.Max(1, (int)Math.Ceiling(textWidth + 4)),
                    Height);
                TextRenderer.DrawText(
                    g,
                    Text,
                    Font,
                    textRect,
                    fg,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            }
        }

        private void GetColors(out Color bg, out Color border, out Color fg)
        {
            if (!Enabled)
            {
                switch (_variant)
                {
                    case FluentButtonVariant.TitleBarIcon:
                    case FluentButtonVariant.TitleBarClose:
                        bg = Color.Transparent;
                        border = Color.Transparent;
                        fg = Color.FromArgb(90, ConnectifyTheme.TextMuted);
                        return;
                    default:
                        bg = Color.FromArgb(115, ConnectifyTheme.BtnRefreshBg);
                        border = Color.FromArgb(115, ConnectifyTheme.BtnRefreshBorder);
                        fg = Color.FromArgb(130, ConnectifyTheme.TextSecondary);
                        return;
                }
            }

            switch (_variant)
            {
                case FluentButtonVariant.PrimaryBlue:
                    bg = _isPressed ? Color.FromArgb(0x1D, 0x4E, 0xD8)
                        : (_isHovered ? Color.FromArgb(0x3B, 0x82, 0xF6) : ConnectifyTheme.PrimaryAction);
                    border = Color.Transparent;
                    fg = Color.White;
                    break;

                case FluentButtonVariant.PrimaryAmber:
                    bg = _isPressed ? Color.FromArgb(0xB4, 0x53, 0x09)
                        : (_isHovered ? Color.FromArgb(0xE8, 0x87, 0x10) : ConnectifyTheme.BtnAmberFill);
                    border = Color.Transparent;
                    fg = Color.White;
                    break;

                case FluentButtonVariant.PrimaryRed:
                    bg = _isPressed ? Color.FromArgb(0xB9, 0x1C, 0x1C)
                        : (_isHovered ? Color.FromArgb(0xEF, 0x44, 0x44) : ConnectifyTheme.BtnRedFill);
                    border = Color.Transparent;
                    fg = Color.White;
                    break;

                case FluentButtonVariant.DangerOutline:
                    bg = _isPressed ? Color.FromArgb(0x40, 0x1E, 0x26)
                        : (_isHovered ? Color.FromArgb(0x3A, 0x1B, 0x22) : ConnectifyTheme.DangerBtnBg);
                    border = _isHovered ? ConnectifyTheme.DangerBtnBorder : Color.FromArgb(140, ConnectifyTheme.DangerBtnBorder);
                    fg = ConnectifyTheme.Coral;
                    break;

                case FluentButtonVariant.Subtle:
                    bg = _isPressed ? Color.FromArgb(0x28, 0x2E, 0x44)
                        : (_isHovered ? Color.FromArgb(0x21, 0x26, 0x38) : ConnectifyTheme.BtnRefreshBg);
                    border = _isHovered ? ConnectifyTheme.CardHoverBorder : ConnectifyTheme.BtnRefreshBorder;
                    fg = _isHovered ? ConnectifyTheme.TextPrimary : ConnectifyTheme.TextSecondary;
                    break;

                case FluentButtonVariant.TitleBarIcon:
                    bg = _isPressed ? Color.FromArgb(0x28, 0x2E, 0x44)
                        : (_isHovered ? ConnectifyTheme.TitleBarHover : Color.Transparent);
                    border = Color.Transparent;
                    fg = _isHovered ? ConnectifyTheme.TextPrimary : ConnectifyTheme.TextSecondary;
                    break;

                case FluentButtonVariant.TitleBarClose:
                    bg = _isPressed ? Color.FromArgb(0x52, 0x22, 0x2B)
                        : (_isHovered ? ConnectifyTheme.CloseHover : Color.Transparent);
                    border = Color.Transparent;
                    fg = _isHovered ? ConnectifyTheme.Coral : ConnectifyTheme.TextSecondary;
                    break;

                case FluentButtonVariant.Secondary:
                default:
                    bg = _isPressed ? Color.FromArgb(0x28, 0x2F, 0x46)
                        : (_isHovered ? Color.FromArgb(0x21, 0x26, 0x38) : ConnectifyTheme.BtnPairBg);
                    border = _isHovered ? ConnectifyTheme.CardHoverBorder : ConnectifyTheme.BtnPairBorder;
                    fg = ConnectifyTheme.BtnPairText;
                    break;
            }
        }
    }

    /// <summary>
    /// Compact license-free Fluent pill toggle switch used inside the Settings panel.
    /// </summary>
    internal sealed class FluentToggleSwitch : Control
    {
        private bool _checked;
        private bool _isHovered;

        public event EventHandler CheckedChanged;

        public bool Checked
        {
            get => _checked;
            set
            {
                if (_checked == value) return;
                _checked = value;
                Invalidate();
                CheckedChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public void SetCheckedSilent(bool value)
        {
            if (_checked == value) return;
            _checked = value;
            Invalidate();
        }

        public FluentToggleSwitch()
        {
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw |
                ControlStyles.SupportsTransparentBackColor,
                true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
            TabStop = true;
            Size = new Size(40, 22);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _isHovered = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _isHovered = false; Invalidate(); }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            if (!Enabled) return;
            Focus();
            Checked = !Checked;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (Enabled && (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter))
            {
                e.Handled = true;
                Checked = !Checked;
            }
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            Cursor = Enabled ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            var rect = new RectangleF(0.5f, 0.5f, Math.Max(2f, Width - 1f), Math.Max(2f, Height - 1f));
            float radius = rect.Height / 2f;

            Color trackColor;
            Color thumbColor;
            Color borderColor = Color.Transparent;

            if (!Enabled)
            {
                trackColor = ConnectifyTheme.ToggleDisabledTrack;
                thumbColor = ConnectifyTheme.ToggleDisabledThumb;
                borderColor = ConnectifyTheme.BorderElevated;
            }
            else if (_checked)
            {
                trackColor = _isHovered ? Color.FromArgb(0x4B, 0x8F, 0xFA) : ConnectifyTheme.Primary;
                thumbColor = ConnectifyTheme.TextPrimary;
            }
            else
            {
                trackColor = _isHovered ? Color.FromArgb(0x34, 0x3C, 0x52) : ConnectifyTheme.ToggleOffTrack;
                thumbColor = ConnectifyTheme.TextSecondary;
            }

            using (var path = ConnectifyTheme.CreateRoundedRectPath(rect, radius))
            using (var brush = new SolidBrush(trackColor))
            {
                g.FillPath(brush, path);
            }

            if (borderColor.A > 0)
            {
                ConnectifyTheme.DrawRoundedBorder(g, rect, radius, borderColor, 1f);
            }

            float pad = Math.Max(2.5f, Height * 0.14f);
            float thumbSize = Math.Max(4f, Height - pad * 2f);
            float thumbX = _checked ? (Width - pad - thumbSize) : pad;
            var thumbRect = new RectangleF(thumbX, pad, thumbSize, thumbSize);
            using (var thumbBrush = new SolidBrush(thumbColor))
            {
                g.FillEllipse(thumbBrush, thumbRect);
            }
        }
    }

    /// <summary>
    /// Single-select segmented control for filter pills (All | Active) and alert thresholds (15% | 20% | 25%).
    /// </summary>
    internal sealed class FluentSegmentedControl : Control
    {
        private string[] _items = new string[0];
        private int _selectedIndex;
        private int _hoveredIndex = -1;
        private bool _pillStyle = true;

        public event EventHandler SelectedIndexChanged;

        public string[] Items
        {
            get => _items;
            set
            {
                _items = value ?? new string[0];
                if (_selectedIndex >= _items.Length) _selectedIndex = Math.Max(0, _items.Length - 1);
                Invalidate();
            }
        }

        public int SelectedIndex
        {
            get => _selectedIndex;
            set
            {
                int next = Math.Max(0, Math.Min(Math.Max(0, _items.Length - 1), value));
                if (_selectedIndex == next) return;
                _selectedIndex = next;
                Invalidate();
                SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public void SetSelectedIndexSilent(int index)
        {
            int next = Math.Max(0, Math.Min(Math.Max(0, _items.Length - 1), index));
            if (_selectedIndex == next) return;
            _selectedIndex = next;
            Invalidate();
        }

        public bool PillStyle
        {
            get => _pillStyle;
            set { _pillStyle = value; Invalidate(); }
        }

        public Color ActiveFillColor { get; set; } = ConnectifyTheme.CardHoverBottom;

        public FluentSegmentedControl()
        {
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw |
                ControlStyles.SupportsTransparentBackColor,
                true);
            BackColor = Color.Transparent;
            Font = ConnectifyTheme.CaptionFont;
            Cursor = Cursors.Hand;
        }

        private int HitTestIndex(int x)
        {
            if (_items == null || _items.Length == 0 || Width <= 0) return -1;
            int idx = (int)((long)x * _items.Length / Width);
            return Math.Max(0, Math.Min(_items.Length - 1, idx));
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!Enabled) return;
            int idx = HitTestIndex(e.X);
            if (idx != _hoveredIndex)
            {
                _hoveredIndex = idx;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoveredIndex != -1)
            {
                _hoveredIndex = -1;
                Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (!Enabled || e.Button != MouseButtons.Left) return;
            int idx = HitTestIndex(e.X);
            if (idx >= 0) SelectedIndex = idx;
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            Cursor = Enabled ? Cursors.Hand : Cursors.Default;
            _hoveredIndex = -1;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            float scale = ConnectifyTheme.GetScaleFactor(this);
            var outer = new RectangleF(0.5f, 0.5f, Math.Max(2f, Width - 1f), Math.Max(2f, Height - 1f));
            float outerRadius = _pillStyle ? outer.Height / 2f : 8f * scale;

            Color trackBg = _pillStyle ? ConnectifyTheme.SurfaceElevated : ConnectifyTheme.HeroLogoBg;
            Color trackBorder = _pillStyle ? ConnectifyTheme.BorderElevated : ConnectifyTheme.Divider;

            using (var trackPath = ConnectifyTheme.CreateRoundedRectPath(outer, outerRadius))
            using (var brush = new SolidBrush(Enabled ? trackBg : Color.FromArgb(140, trackBg)))
            {
                g.FillPath(brush, trackPath);
            }
            ConnectifyTheme.DrawRoundedBorder(g, outer, outerRadius, trackBorder, 1f);

            if (_items == null || _items.Length == 0) return;

            float pad = _pillStyle ? 2f * scale : 3f * scale;
            float innerW = Math.Max(1f, Width - pad * 2f);
            float innerH = Math.Max(1f, Height - pad * 2f);
            float segW = innerW / _items.Length;
            float innerRadius = _pillStyle ? innerH / 2f : 5.5f * scale;

            for (int i = 0; i < _items.Length; i++)
            {
                bool isSelected = (i == _selectedIndex);
                bool isHovered = (i == _hoveredIndex && Enabled);
                var segRect = new RectangleF(pad + i * segW, pad, segW, innerH);

                if (isSelected)
                {
                    Color fill = Enabled ? ActiveFillColor : Color.FromArgb(90, ActiveFillColor);
                    using (var segPath = ConnectifyTheme.CreateRoundedRectPath(segRect, innerRadius))
                    using (var brush = new SolidBrush(fill))
                    {
                        g.FillPath(brush, segPath);
                    }
                }
                else if (isHovered)
                {
                    using (var segPath = ConnectifyTheme.CreateRoundedRectPath(segRect, innerRadius))
                    using (var brush = new SolidBrush(Color.FromArgb(40, 255, 255, 255)))
                    {
                        g.FillPath(brush, segPath);
                    }
                }

                Color fg;
                if (!Enabled)
                    fg = Color.FromArgb(110, ConnectifyTheme.TextMuted);
                else if (isSelected)
                    fg = _pillStyle ? ConnectifyTheme.TextPrimary : Color.White;
                else if (isHovered)
                    fg = ConnectifyTheme.TextPrimary;
                else
                    fg = ConnectifyTheme.TextSecondary;

                Font drawFont = isSelected && !_pillStyle ? ConnectifyTheme.LabelMediumFont : Font;
                var textBounds = Rectangle.Round(segRect);
                TextRenderer.DrawText(
                    g,
                    _items[i],
                    drawFont,
                    textBounds,
                    fg,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            }
        }
    }

    /// <summary>
    /// Panel that forwards borderless window-edge WM_NCHITTEST messages to its parent Form
    /// so the 6px outer resize grip remains responsive underneath full-width child chrome.
    /// </summary>
    internal sealed class EdgePassthroughPanel : Panel
    {
        protected override void WndProc(ref Message m)
        {
            if (ConnectifyTheme.ShouldForwardResizeGripHitTest(this, ref m))
            {
                return;
            }
            base.WndProc(ref m);
        }
    }
}
