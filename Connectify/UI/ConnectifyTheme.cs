using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace bluetooth_turnon.UI
{
    /// <summary>
    /// Central Fluent Dark theme palette, reusable Windows-native fonts, DPI scaling,
    /// and GDI+ rounded-geometry helpers matching the approved Stitch design system.
    /// </summary>
    internal static class ConnectifyTheme
    {
        // Window & Chrome
        public static readonly Color WindowBg = Color.FromArgb(0x0F, 0x11, 0x17);
        public static readonly Color WindowBorder = Color.FromArgb(0x2A, 0x2D, 0x3E);
        public static readonly Color FooterBg = Color.FromArgb(0x0C, 0x0E, 0x14);
        public static readonly Color FooterBorder = Color.FromArgb(0x1E, 0x22, 0x30);
        public static readonly Color TitleBarHover = Color.FromArgb(0x1E, 0x23, 0x33);
        public static readonly Color CloseHover = Color.FromArgb(0x3B, 0x1F, 0x26);

        // Surfaces & Cards
        public static readonly Color SurfaceElevated = Color.FromArgb(0x17, 0x1A, 0x24);
        public static readonly Color HeroTop = Color.FromArgb(0x1B, 0x1F, 0x2E);
        public static readonly Color HeroBottom = Color.FromArgb(0x15, 0x18, 0x22);
        public static readonly Color BorderElevated = Color.FromArgb(0x25, 0x2A, 0x3A);
        public static readonly Color HeroLogoBg = Color.FromArgb(0x10, 0x14, 0x22);
        public static readonly Color HeroLogoBorder = Color.FromArgb(0x2A, 0x35, 0x50);
        public static readonly Color Divider = Color.FromArgb(0x22, 0x27, 0x38);

        public static readonly Color CardConnectedTop = Color.FromArgb(0x1E, 0x23, 0x34);
        public static readonly Color CardConnectedBottom = Color.FromArgb(0x1B, 0x1F, 0x2E);
        public static readonly Color CardConnectedBorder = Color.FromArgb(0x2C, 0x35, 0x4D);
        public static readonly Color CardDisconnected = Color.FromArgb(0x14, 0x17, 0x20);
        public static readonly Color CardDisconnectedBorder = Color.FromArgb(0x1F, 0x23, 0x32);
        public static readonly Color CardHoverTop = Color.FromArgb(0x24, 0x2A, 0x3E);
        public static readonly Color CardHoverBottom = Color.FromArgb(0x21, 0x26, 0x38);
        public static readonly Color CardHoverBorder = Color.FromArgb(0x3A, 0x46, 0x66);
        public static readonly Color CardErrorBg = Color.FromArgb(0x1F, 0x15, 0x1A);

        // Status & Semantic Accents
        public static readonly Color Primary = Color.FromArgb(0x3B, 0x82, 0xF6);
        public static readonly Color PrimaryAction = Color.FromArgb(0x25, 0x63, 0xEB);
        public static readonly Color PrimaryTint = Color.FromArgb(0x17, 0x25, 0x54);
        public static readonly Color PrimaryText = Color.FromArgb(0x60, 0xA5, 0xFA);

        public static readonly Color AutoBg = Color.FromArgb(0x1E, 0x29, 0x3B);
        public static readonly Color AutoText = Color.FromArgb(0x93, 0xC5, 0xFD);

        public static readonly Color Emerald = Color.FromArgb(0x34, 0xD3, 0x99);
        public static readonly Color Amber = Color.FromArgb(0xFB, 0xBF, 0x24);
        public static readonly Color Coral = Color.FromArgb(0xF8, 0x71, 0x71);

        public static readonly Color StatusRedBg = Color.FromArgb(0x2A, 0x15, 0x1A);
        public static readonly Color StatusAmberBg = Color.FromArgb(0x2B, 0x23, 0x12);
        public static readonly Color StatusNeutralBg = Color.FromArgb(0x1E, 0x22, 0x2E);

        // Buttons & Inputs
        public static readonly Color BtnPairBg = Color.FromArgb(0x1E, 0x24, 0x36);
        public static readonly Color BtnPairBorder = Color.FromArgb(0x2D, 0x37, 0x52);
        public static readonly Color BtnPairText = Color.FromArgb(0xE2, 0xE8, 0xF0);
        public static readonly Color BtnRefreshBg = Color.FromArgb(0x1A, 0x1F, 0x2E);
        public static readonly Color BtnRefreshBorder = Color.FromArgb(0x28, 0x30, 0x46);
        public static readonly Color BtnCancelBg = Color.FromArgb(0x1E, 0x23, 0x33);
        public static readonly Color BtnCancelBorder = Color.FromArgb(0x2F, 0x37, 0x4E);
        public static readonly Color BtnCancelText = Color.FromArgb(0xCB, 0xD5, 0xE1);
        public static readonly Color BtnAmberFill = Color.FromArgb(0xD9, 0x77, 0x06);
        public static readonly Color BtnRedFill = Color.FromArgb(0xDC, 0x26, 0x26);

        // Danger / Recovery Card
        public static readonly Color DangerCardBg = Color.FromArgb(0x1C, 0x14, 0x19);
        public static readonly Color DangerCardBorder = Color.FromArgb(0x5C, 0x24, 0x2B);
        public static readonly Color DangerTitle = Color.FromArgb(0xFC, 0xA5, 0xA5);
        public static readonly Color DangerBtnBg = Color.FromArgb(0x2B, 0x17, 0x1D);
        public static readonly Color DangerBtnBorder = Color.FromArgb(0xEF, 0x44, 0x44);

        // Toggles
        public static readonly Color ToggleOffTrack = Color.FromArgb(0x2A, 0x30, 0x42);
        public static readonly Color ToggleRedTrack = Color.FromArgb(0x38, 0x20, 0x26);
        public static readonly Color ToggleDisabledTrack = Color.FromArgb(0x23, 0x27, 0x34);
        public static readonly Color ToggleDisabledThumb = Color.FromArgb(0x47, 0x55, 0x69);

        // Modals & Empty States
        public static readonly Color BadgeAmberBg = Color.FromArgb(0x2D, 0x23, 0x10);
        public static readonly Color NoteAmberBg = Color.FromArgb(0x24, 0x1E, 0x11);
        public static readonly Color BadgeCobaltBg = Color.FromArgb(0x13, 0x23, 0x42);
        public static readonly Color BadgeRedBg = Color.FromArgb(0x2B, 0x15, 0x19);
        public static readonly Color EmptyDashedBorder = Color.FromArgb(0x26, 0x2C, 0x3E);
        public static readonly Color ModalBorder = Color.FromArgb(0x2E, 0x35, 0x48);

        // Menus
        public static readonly Color MenuSurface = Color.FromArgb(0x1A, 0x1E, 0x2C);
        public static readonly Color MenuBorder = Color.FromArgb(0x2F, 0x36, 0x4E);
        public static readonly Color MenuHover = Color.FromArgb(0x25, 0x2C, 0x42);
        public static readonly Color MenuDivider = Color.FromArgb(0x28, 0x2F, 0x45);

        // Battery, Tray & Scrollbar
        public static readonly Color BatteryTrack = Color.FromArgb(0x25, 0x2B, 0x3D);
        public static readonly Color TrayBadgeBg = Color.FromArgb(0x13, 0x17, 0x22);
        public static readonly Color ScrollThumb = Color.FromArgb(0x2E, 0x35, 0x48);
        public static readonly Color ScrollThumbHover = Color.FromArgb(0x43, 0x4D, 0x69);

        // Text Hierarchy
        public static readonly Color TextPrimary = Color.FromArgb(0xF1, 0xF5, 0xF9);
        public static readonly Color TextSecondary = Color.FromArgb(0x94, 0xA3, 0xB8);
        public static readonly Color TextMuted = Color.FromArgb(0x64, 0x74, 0x8B);

        // Reusable Windows-native fonts (zero GDI+ leaks across repaints)
        public static readonly Font TitleBarFont = new Font("Segoe UI Semibold", 9F, FontStyle.Regular, GraphicsUnit.Point);
        public static readonly Font HeadlineFont = new Font("Segoe UI", 13.5F, FontStyle.Bold, GraphicsUnit.Point);
        public static readonly Font SectionHeaderFont = new Font("Segoe UI", 8.25F, FontStyle.Bold, GraphicsUnit.Point);
        public static readonly Font CardTitleFont = new Font("Segoe UI Semibold", 9.75F, FontStyle.Regular, GraphicsUnit.Point);
        public static readonly Font BodyFont = new Font("Segoe UI", 8.75F, FontStyle.Regular, GraphicsUnit.Point);
        public static readonly Font LabelMediumFont = new Font("Segoe UI Semibold", 8.75F, FontStyle.Regular, GraphicsUnit.Point);
        public static readonly Font CaptionFont = new Font("Segoe UI", 8.25F, FontStyle.Regular, GraphicsUnit.Point);
        public static readonly Font BadgeFont = new Font("Segoe UI", 7F, FontStyle.Bold, GraphicsUnit.Point);
        public static readonly Font BatteryFont = new Font("Segoe UI", 8.75F, FontStyle.Bold, GraphicsUnit.Point);
        public static readonly Font MonoKeycapFont = new Font("Consolas", 8.25F, FontStyle.Regular, GraphicsUnit.Point);
        public static readonly Font ModalTitleFont = new Font("Segoe UI", 11F, FontStyle.Bold, GraphicsUnit.Point);
        public static readonly Font MenuFont = new Font("Segoe UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
        public static readonly Font MenuBoldFont = new Font("Segoe UI", 9F, FontStyle.Bold, GraphicsUnit.Point);

        public static Color GetDeviceAccentColor(BluetoothDeviceType type)
        {
            switch (type)
            {
                case BluetoothDeviceType.Earbuds:
                case BluetoothDeviceType.Headphones:
                case BluetoothDeviceType.Headset:
                    return Color.FromArgb(0x60, 0xA5, 0xFA); // Blue
                case BluetoothDeviceType.Speaker:
                    return Color.FromArgb(0x34, 0xD3, 0x99); // Emerald
                case BluetoothDeviceType.Microphone:
                    return Color.FromArgb(0xFB, 0x92, 0x3C); // Orange
                case BluetoothDeviceType.Mouse:
                case BluetoothDeviceType.Keyboard:
                    return Color.FromArgb(0xC0, 0x84, 0xFC); // Purple
                case BluetoothDeviceType.Controller:
                    return Color.FromArgb(0xFB, 0x71, 0x85); // Rose-Pink
                case BluetoothDeviceType.Phone:
                    return Color.FromArgb(0x2D, 0xD4, 0xBF); // Teal
                case BluetoothDeviceType.Smartwatch:
                    return Color.FromArgb(0xFA, 0xCC, 0x15); // Gold
                case BluetoothDeviceType.Computer:
                    return Color.FromArgb(0x93, 0xC5, 0xFD); // Sky Blue
                case BluetoothDeviceType.AudioDevice:
                default:
                    return Color.FromArgb(0x94, 0xA3, 0xB8); // Slate
            }
        }

        public static Color GetBatteryColor(int? battery)
        {
            if (!battery.HasValue) return TextMuted;
            if (battery.Value >= 85) return Emerald;
            if (battery.Value >= 21) return Amber;
            return Coral;
        }

        public static float GetScaleFactor(Control control)
        {
            try
            {
                if (control != null && !control.IsDisposed)
                {
                    int dpi = control.DeviceDpi;
                    if (dpi > 0)
                    {
                        float factor = dpi / 96f;
                        if (factor < 1f) return 1f;
                        if (factor > 3f) return 3f;
                        return factor;
                    }
                }
            }
            catch { }

            try
            {
                using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
                {
                    float factor = g.DpiX / 96f;
                    if (factor < 1f) return 1f;
                    if (factor > 3f) return 3f;
                    return factor;
                }
            }
            catch
            {
                return 1f;
            }
        }

        public static int Scale(float px, float factor)
        {
            return (int)Math.Round(px * factor);
        }

        public static GraphicsPath CreateRoundedRectPath(RectangleF bounds, float radius)
        {
            var path = new GraphicsPath();
            if (bounds.Width <= 0f || bounds.Height <= 0f)
            {
                return path;
            }

            float maxRadius = Math.Min(bounds.Width, bounds.Height) / 2f;
            float r = Math.Max(0f, Math.Min(radius, maxRadius));
            if (r <= 0.1f)
            {
                path.AddRectangle(bounds);
                return path;
            }

            float d = r * 2f;
            path.AddArc(bounds.X, bounds.Y, d, d, 180f, 90f);
            path.AddArc(bounds.Right - d, bounds.Y, d, d, 270f, 90f);
            path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0f, 90f);
            path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90f, 90f);
            path.CloseFigure();
            return path;
        }

        public static void DrawRoundedBorder(Graphics g, RectangleF rect, float radius, Color color, float width = 1f)
        {
            if (rect.Width <= 0f || rect.Height <= 0f) return;
            using (var path = CreateRoundedRectPath(rect, radius))
            using (var pen = new Pen(color, width))
            {
                pen.Alignment = PenAlignment.Center;
                g.DrawPath(pen, path);
            }
        }

        public static void SetDoubleBuffered(Control control)
        {
            if (control == null) return;
            try
            {
                var prop = typeof(Control).GetProperty(
                    "DoubleBuffered",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                prop?.SetValue(control, true, null);
            }
            catch { }
        }

        public static bool ShouldForwardResizeGripHitTest(Control child, ref Message m)
        {
            if (m.Msg != ShellNativeMethods.WM_NCHITTEST || child == null || child.IsDisposed)
                return false;

            var form = child.FindForm();
            if (form == null || form.IsDisposed || !form.IsHandleCreated ||
                form.FormBorderStyle != FormBorderStyle.None ||
                form.WindowState != FormWindowState.Normal ||
                form.MinimumSize.IsEmpty)
            {
                return false;
            }

            long lp = m.LParam.ToInt64();
            int screenX = unchecked((short)(lp & 0xFFFF));
            int screenY = unchecked((short)((lp >> 16) & 0xFFFF));
            Point pt = form.PointToClient(new Point(screenX, screenY));
            int grip = Scale(6f, GetScaleFactor(form));

            bool onEdge = pt.X <= grip ||
                          pt.X >= form.ClientSize.Width - grip ||
                          pt.Y <= grip ||
                          pt.Y >= form.ClientSize.Height - grip;

            if (onEdge)
            {
                m.Result = (IntPtr)(-1); // HTTRANSPARENT — forward to parent window for borderless resize
                return true;
            }
            return false;
        }
    }
}
