using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace bluetooth_turnon
{
    /// <summary>
    /// Renders a crisp 32x32 tray badge icon displaying the lowest connected device battery percentage.
    /// Properly frees temporary HICON handles via DestroyIcon to avoid GDI handle leaks.
    /// </summary>
    internal static class TrayIconRenderer
    {
        public static Icon CreateBatteryBadgeIcon(int batteryPercent)
        {
            int clamped = Math.Max(0, Math.Min(100, batteryPercent));
            Color accentColor = GetAccentColor(clamped);

            using (var bmp = new Bitmap(32, 32, PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);

                using (var path = CreateRoundedRectPath(new RectangleF(1f, 1f, 29f, 29f), 6f))
                using (var bgBrush = new SolidBrush(Color.FromArgb(24, 24, 34)))
                using (var borderPen = new Pen(accentColor, 2f))
                {
                    g.FillPath(bgBrush, path);
                    g.DrawPath(borderPen, path);
                }

                // Bottom charge bar
                int barWidth = Math.Max(2, (int)Math.Round(22.0 * clamped / 100.0));
                using (var trackBrush = new SolidBrush(Color.FromArgb(50, 50, 68)))
                using (var barBrush = new SolidBrush(accentColor))
                {
                    g.FillRectangle(trackBrush, 5, 24, 22, 3);
                    g.FillRectangle(barBrush, 5, 24, barWidth, 3);
                }

                string text = clamped.ToString();
                float fontSize = clamped >= 100 ? 8.5f : 11f;
                using (var font = new Font("Segoe UI", fontSize, FontStyle.Bold, GraphicsUnit.Point))
                using (var textBrush = new SolidBrush(Color.FromArgb(242, 244, 255)))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                {
                    g.DrawString(text, font, textBrush, new RectangleF(1f, 2f, 30f, 21f), sf);
                }

                IntPtr hIcon = IntPtr.Zero;
                try
                {
                    hIcon = bmp.GetHicon();
                    using (var tmp = Icon.FromHandle(hIcon))
                    {
                        return (Icon)tmp.Clone();
                    }
                }
                finally
                {
                    if (hIcon != IntPtr.Zero)
                    {
                        ShellNativeMethods.DestroyIcon(hIcon);
                    }
                }
            }
        }

        private static Color GetAccentColor(int level)
        {
            if (level >= 85) return Color.FromArgb(80, 200, 120);
            if (level >= 21) return Color.FromArgb(255, 190, 50);
            return Color.FromArgb(220, 70, 70);
        }

        private static GraphicsPath CreateRoundedRectPath(RectangleF bounds, float radius)
        {
            float d = radius * 2f;
            var path = new GraphicsPath();
            path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
            path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
            path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
            path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}
