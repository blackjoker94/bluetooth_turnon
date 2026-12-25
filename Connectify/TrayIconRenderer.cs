using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using bluetooth_turnon.UI;

namespace bluetooth_turnon
{
    /// <summary>
    /// Renders crisp 32x32 system tray icons: active logo, muted Bluetooth-off logo,
    /// and dynamic battery percentage badge tiles matching the Fluent Dark palette.
    /// Properly frees temporary HICON handles via DestroyIcon to avoid GDI handle leaks.
    /// </summary>
    internal static class TrayIconRenderer
    {
        public static Icon CreateActiveLogoIcon()
        {
            using (var bmp = VectorIconRenderer.RenderBrandLogoMarkBitmap(32, mutedDisabled: false))
            {
                return BitmapToIcon(bmp);
            }
        }

        public static Icon CreateDisabledLogoIcon()
        {
            using (var bmp = VectorIconRenderer.RenderBrandLogoMarkBitmap(32, mutedDisabled: true))
            {
                return BitmapToIcon(bmp);
            }
        }

        public static Icon CreateBatteryBadgeIcon(int batteryPercent)
        {
            int clamped = Math.Max(0, Math.Min(100, batteryPercent));
            Color accentColor = ConnectifyTheme.GetBatteryColor(clamped);

            using (var bmp = new Bitmap(32, 32, PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);

                using (var path = ConnectifyTheme.CreateRoundedRectPath(new RectangleF(1f, 1f, 29.5f, 29.5f), 6f))
                using (var bgBrush = new SolidBrush(ConnectifyTheme.TrayBadgeBg))
                using (var borderPen = new Pen(accentColor, 2.2f))
                {
                    g.FillPath(bgBrush, path);
                    g.DrawPath(borderPen, path);
                }

                // Bottom charge bar
                float maxBarW = 22f;
                float barWidth = Math.Max(2f, (float)Math.Round(maxBarW * clamped / 100.0));
                using (var trackPath = ConnectifyTheme.CreateRoundedRectPath(new RectangleF(5f, 24f, maxBarW, 3f), 1.5f))
                using (var trackBrush = new SolidBrush(ConnectifyTheme.BatteryTrack))
                {
                    g.FillPath(trackBrush, trackPath);
                }
                using (var fillPath = ConnectifyTheme.CreateRoundedRectPath(new RectangleF(5f, 24f, barWidth, 3f), 1.5f))
                using (var barBrush = new SolidBrush(accentColor))
                {
                    g.FillPath(barBrush, fillPath);
                }

                // Tabular crisp number (tuned so 3-digit "100" stays completely unclipped)
                string text = clamped.ToString();
                float fontSize = clamped >= 100 ? 8.25f : 10.75f;
                using (var font = new Font("Segoe UI", fontSize, FontStyle.Bold, GraphicsUnit.Point))
                using (var textBrush = new SolidBrush(ConnectifyTheme.TextPrimary))
                using (var sf = new StringFormat
                {
                    Alignment = StringAlignment.Center,
                    LineAlignment = StringAlignment.Center,
                    FormatFlags = StringFormatFlags.NoWrap
                })
                {
                    g.DrawString(text, font, textBrush, new RectangleF(1f, 2.5f, 30f, 21f), sf);
                }

                return BitmapToIcon(bmp);
            }
        }

        private static Icon BitmapToIcon(Bitmap bmp)
        {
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
}
