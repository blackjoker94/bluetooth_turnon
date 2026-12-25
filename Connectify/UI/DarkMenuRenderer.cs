using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;

namespace bluetooth_turnon.UI
{
    /// <summary>
    /// Metadata attached to ToolStripMenuItem.Tag for dark-menu rendering
    /// (color-coded right-aligned battery %, shortcut text, optional vector glyph, destructive tint).
    /// </summary>
    internal sealed class DarkMenuItemMeta
    {
        public string RightText { get; set; }
        public Color RightColor { get; set; } = ConnectifyTheme.TextSecondary;
        public bool IsDestructive { get; set; }
        public bool UseAccentDotForCheck { get; set; }
        public bool IsConnectedDeviceCheck { get; set; }
        public UiGlyph? IconGlyph { get; set; }
        public Color IconColor { get; set; } = ConnectifyTheme.TextSecondary;
    }

    internal sealed class DarkMenuColorTable : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => ConnectifyTheme.MenuSurface;
        public override Color MenuBorder => ConnectifyTheme.MenuBorder;
        public override Color MenuItemBorder => Color.Transparent;
        public override Color MenuItemSelected => ConnectifyTheme.MenuHover;
        public override Color MenuItemSelectedGradientBegin => ConnectifyTheme.MenuHover;
        public override Color MenuItemSelectedGradientEnd => ConnectifyTheme.MenuHover;
        public override Color ImageMarginGradientBegin => ConnectifyTheme.MenuSurface;
        public override Color ImageMarginGradientMiddle => ConnectifyTheme.MenuSurface;
        public override Color ImageMarginGradientEnd => ConnectifyTheme.MenuSurface;
        public override Color SeparatorDark => ConnectifyTheme.MenuDivider;
        public override Color SeparatorLight => Color.Transparent;
    }

    /// <summary>
    /// Custom WinForms ToolStripProfessionalRenderer giving ContextMenuStrip and cascading
    /// submenus a cohesive Fluent Dark look with rounded hover states and right-aligned battery %.
    /// </summary>
    internal sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        public DarkMenuRenderer() : base(new DarkMenuColorTable())
        {
            RoundedEdges = true;
        }

        public static void Apply(ContextMenuStrip menu, int minWidth)
        {
            if (menu == null) return;
            if (!(menu.Renderer is DarkMenuRenderer))
            {
                menu.Renderer = new DarkMenuRenderer();
            }
            menu.ShowImageMargin = true;
            menu.ShowCheckMargin = false;
            menu.BackColor = ConnectifyTheme.MenuSurface;
            menu.ForeColor = ConnectifyTheme.TextPrimary;
            menu.Font = ConnectifyTheme.MenuFont;
            menu.Padding = new Padding(5, 6, 5, 6);
            menu.MinimumSize = new Size(minWidth, 0);
        }

        public static void StyleDropDown(ToolStripDropDownMenu dropDown)
        {
            if (dropDown == null) return;
            dropDown.ShowImageMargin = true;
            dropDown.ShowCheckMargin = false;
            dropDown.BackColor = ConnectifyTheme.MenuSurface;
            dropDown.ForeColor = ConnectifyTheme.TextPrimary;
            dropDown.Font = ConnectifyTheme.MenuFont;
            dropDown.Padding = new Padding(5, 6, 5, 6);
        }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using (var brush = new SolidBrush(ConnectifyTheme.MenuSurface))
            {
                e.Graphics.FillRectangle(brush, e.AffectedBounds);
            }
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            var rect = new Rectangle(0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
            using (var pen = new Pen(ConnectifyTheme.MenuBorder, 1f))
            {
                e.Graphics.DrawRectangle(pen, rect);
            }
        }

        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
        {
            // Keep image margin seamless with MenuSurface
            using (var brush = new SolidBrush(ConnectifyTheme.MenuSurface))
            {
                e.Graphics.FillRectangle(brush, e.AffectedBounds);
            }
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            var item = e.Item;
            if (!item.Enabled) return;

            bool selected = item.Selected || (item is ToolStripMenuItem mi && mi.HasDropDownItems && mi.DropDown.Visible);
            if (!selected) return;

            var meta = item.Tag as DarkMenuItemMeta;
            Color hoverBg = (meta != null && meta.IsDestructive)
                ? ConnectifyTheme.StatusRedBg
                : ConnectifyTheme.MenuHover;

            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var rect = new RectangleF(3f, 1f, Math.Max(4f, item.Width - 6f), Math.Max(4f, item.Height - 2f));
            using (var path = ConnectifyTheme.CreateRoundedRectPath(rect, 6f))
            using (var brush = new SolidBrush(hoverBg))
            {
                g.FillPath(brush, path);
            }
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            var meta = e.Item.Tag as DarkMenuItemMeta;
            Rectangle r = e.ImageRectangle;

            if (meta != null && meta.UseAccentDotForCheck)
            {
                float dotScale = ConnectifyTheme.GetScaleFactor(e.ToolStrip);
                float dotSz = 7f * dotScale;
                using (var brush = new SolidBrush(ConnectifyTheme.Primary))
                {
                    g.FillEllipse(brush, r.X + (r.Width - dotSz) / 2f, r.Y + (r.Height - dotSz) / 2f, dotSz, dotSz);
                }
                return;
            }

            Color checkColor = (meta != null && meta.IsConnectedDeviceCheck)
                ? ConnectifyTheme.Emerald
                : ConnectifyTheme.Primary;
            float sz = Math.Min(r.Width, r.Height) * 0.9f;
            var glyphRect = new RectangleF(r.X + (r.Width - sz) / 2f, r.Y + (r.Height - sz) / 2f, sz, sz);
            VectorIconRenderer.DrawUiGlyph(g, glyphRect, UiGlyph.Check, checkColor);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            var g = e.Graphics;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            var meta = e.Item.Tag as DarkMenuItemMeta;

            // Optional custom glyph inside left margin when not checked
            if (meta != null && meta.IconGlyph.HasValue && !(e.Item is ToolStripMenuItem cmi && cmi.Checked))
            {
                float scale = ConnectifyTheme.GetScaleFactor(e.ToolStrip);
                float glyphSz = 14f * scale;
                float marginCenterX = 16f * scale;
                var glyphRect = new RectangleF(marginCenterX - glyphSz / 2f, (e.Item.Height - glyphSz) / 2f, glyphSz, glyphSz);
                Color ic = e.Item.Enabled ? meta.IconColor : ConnectifyTheme.TextMuted;
                VectorIconRenderer.DrawUiGlyph(g, glyphRect, meta.IconGlyph.Value, ic);
            }

            // Override text color
            Color textColor;
            if (!e.Item.Enabled)
            {
                textColor = ConnectifyTheme.TextMuted;
            }
            else if (meta != null && meta.IsDestructive)
            {
                textColor = ConnectifyTheme.Coral;
            }
            else
            {
                textColor = e.TextColor == SystemColors.ControlText ? ConnectifyTheme.TextPrimary : e.TextColor;
            }

            bool isRightSegment = (e.Item is ToolStripMenuItem mi && !string.IsNullOrEmpty(mi.ShortcutKeyDisplayString) && e.Text == mi.ShortcutKeyDisplayString);
            if (isRightSegment)
            {
                textColor = ConnectifyTheme.TextSecondary;
            }

            int rightReserve = 0;
            if (!isRightSegment && meta != null && !string.IsNullOrEmpty(meta.RightText))
            {
                Font rightFont = meta.RightColor == ConnectifyTheme.TextSecondary
                    ? ConnectifyTheme.MonoKeycapFont
                    : ConnectifyTheme.LabelMediumFont;
                Size rtSz = TextRenderer.MeasureText(g, meta.RightText, rightFont, new Size(int.MaxValue, int.MaxValue),
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                rightReserve = rtSz.Width + 14;

                var rtRect = new Rectangle(e.Item.Width - rtSz.Width - 14, 0, rtSz.Width + 2, e.Item.Height);
                TextRenderer.DrawText(
                    g,
                    meta.RightText,
                    rightFont,
                    rtRect,
                    e.Item.Enabled ? meta.RightColor : ConnectifyTheme.TextMuted,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            }

            Rectangle drawRect = e.TextRectangle;
            if (!isRightSegment && rightReserve > 0 && drawRect.Right > e.Item.Width - rightReserve)
            {
                drawRect = new Rectangle(drawRect.X, drawRect.Y, Math.Max(20, e.Item.Width - rightReserve - drawRect.X), drawRect.Height);
            }

            TextRenderer.DrawText(
                g,
                e.Text,
                e.TextFont,
                drawRect,
                textColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using (var pen = new Pen(ConnectifyTheme.MenuDivider, 1f))
            {
                e.Graphics.DrawLine(pen, 8, y, e.Item.Width - 8, y);
            }
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = e.ArrowRectangle;
            float sz = 12f * ConnectifyTheme.GetScaleFactor(e.Item?.Owner);
            var glyphRect = new RectangleF(r.X + (r.Width - sz) / 2f, r.Y + (r.Height - sz) / 2f, sz, sz);
            Color c = e.Item.Enabled ? ConnectifyTheme.TextSecondary : ConnectifyTheme.TextMuted;
            VectorIconRenderer.DrawUiGlyph(g, glyphRect, UiGlyph.ChevronRight, c);
        }
    }
}
