using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;

namespace bluetooth_turnon.UI
{
    /// <summary>
    /// Dashed-border centered empty-state card used for Disabled, No Adapter,
    /// No Paired Devices, and empty Active filter views.
    /// </summary>
    internal sealed class FluentEmptyStateCard : Panel
    {
        private UiGlyph _glyph = UiGlyph.BluetoothDisabled;
        private string _heading = string.Empty;
        private string _subtitle = string.Empty;
        private readonly FluentButton _actionButton;
        private Action _onActionClick;

        public FluentEmptyStateCard()
        {
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw,
                true);
            BackColor = ConnectifyTheme.WindowBg;

            _actionButton = new FluentButton
            {
                Visible = false,
                CornerRadius = 8f,
                Font = ConnectifyTheme.LabelMediumFont
            };
            _actionButton.Click += (s, e) => _onActionClick?.Invoke();
            Controls.Add(_actionButton);
        }

        public void Configure(
            UiGlyph glyph,
            string heading,
            string subtitle,
            string actionText,
            UiGlyph? actionGlyph,
            FluentButtonVariant actionVariant,
            Action onActionClick)
        {
            _glyph = glyph;
            _heading = heading ?? string.Empty;
            _subtitle = subtitle ?? string.Empty;
            _onActionClick = onActionClick;

            if (!string.IsNullOrEmpty(actionText))
            {
                _actionButton.Text = actionText;
                _actionButton.Icon = actionGlyph;
                _actionButton.IconSize = 14f;
                _actionButton.IconGap = 6f;
                _actionButton.Variant = actionVariant;
                _actionButton.Visible = true;
            }
            else
            {
                _actionButton.Visible = false;
            }

            LayoutButton();
            Invalidate();
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            LayoutButton();
        }

        private void LayoutButton()
        {
            if (!_actionButton.Visible || Width <= 0 || Height <= 0) return;

            float scale = ConnectifyTheme.GetScaleFactor(this);
            int btnH = ConnectifyTheme.Scale(34f, scale);
            Size measured = TextRenderer.MeasureText(_actionButton.Text, ConnectifyTheme.LabelMediumFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPrefix);
            int btnW = measured.Width + ConnectifyTheme.Scale(_actionButton.Icon.HasValue ? 48f : 32f, scale);
            btnW = Math.Max(ConnectifyTheme.Scale(130f, scale), Math.Min(Width - ConnectifyTheme.Scale(48f, scale), btnW));

            int contentH = GetContentBlockHeight(scale);
            int topY = (Height - contentH) / 2;
            _actionButton.SetBounds((Width - btnW) / 2, topY + contentH - btnH, btnW, btnH);
        }

        private int GetContentBlockHeight(float scale)
        {
            int h = ConnectifyTheme.Scale(48f, scale) + ConnectifyTheme.Scale(14f, scale); // icon circle + gap
            h += ConnectifyTheme.Scale(22f, scale); // heading
            h += ConnectifyTheme.Scale(36f, scale); // subtitle (up to 2 lines)
            if (_actionButton.Visible)
            {
                h += ConnectifyTheme.Scale(14f, scale) + ConnectifyTheme.Scale(34f, scale);
            }
            return h;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            float scale = ConnectifyTheme.GetScaleFactor(this);
            var rect = new RectangleF(0.5f, 0.5f, Math.Max(4f, Width - 1f), Math.Max(4f, Height - 1f));
            float radius = 14f * scale;

            using (var path = ConnectifyTheme.CreateRoundedRectPath(rect, radius))
            using (var bg = new SolidBrush(ConnectifyTheme.CardDisconnected))
            {
                g.FillPath(bg, path);
            }
            using (var path = ConnectifyTheme.CreateRoundedRectPath(rect, radius))
            using (var pen = new Pen(ConnectifyTheme.EmptyDashedBorder, 1.25f) { DashStyle = DashStyle.Dash })
            {
                g.DrawPath(pen, path);
            }

            int contentH = GetContentBlockHeight(scale);
            int y = (Height - contentH) / 2;

            // Muted circular icon badge
            int circleSz = ConnectifyTheme.Scale(48f, scale);
            var circleRect = new RectangleF((Width - circleSz) / 2f, y, circleSz, circleSz);
            using (var fill = new SolidBrush(ConnectifyTheme.SurfaceElevated))
            {
                g.FillEllipse(fill, circleRect);
            }
            using (var border = new Pen(ConnectifyTheme.BorderElevated, 1f))
            {
                g.DrawEllipse(border, circleRect.X + 0.5f, circleRect.Y + 0.5f, circleRect.Width - 1f, circleRect.Height - 1f);
            }

            float glyphSz = 22f * scale;
            VectorIconRenderer.DrawUiGlyph(
                g,
                new RectangleF(circleRect.X + (circleSz - glyphSz) / 2f, circleRect.Y + (circleSz - glyphSz) / 2f, glyphSz, glyphSz),
                _glyph,
                ConnectifyTheme.TextSecondary);

            y += circleSz + ConnectifyTheme.Scale(14f, scale);
            int padX = ConnectifyTheme.Scale(24f, scale);
            int textW = Math.Max(60, Width - padX * 2);

            TextRenderer.DrawText(
                g,
                _heading,
                ConnectifyTheme.CardTitleFont,
                new Rectangle(padX, y, textW, ConnectifyTheme.Scale(22f, scale)),
                ConnectifyTheme.BtnPairText,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);

            y += ConnectifyTheme.Scale(22f, scale);
            TextRenderer.DrawText(
                g,
                _subtitle,
                ConnectifyTheme.CaptionFont,
                new Rectangle(padX, y, textW, ConnectifyTheme.Scale(36f, scale)),
                ConnectifyTheme.TextSecondary,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.Top | TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix);
        }
    }
}
