using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace bluetooth_turnon.UI
{
    internal enum UiGlyph
    {
        SettingsGear,
        Minimize,
        Close,
        Plus,
        Refresh,
        ArrowBack,
        MoreVert,
        Bluetooth,
        BluetoothDisabled,
        UsbOff,
        WarningTriangle,
        LinkOff,
        Trash,
        Check,
        ChevronRight,
        Restart
    }

    /// <summary>
    /// Pure GDI+ anti-aliased vector renderer for the Connectify brand mark,
    /// Windows 11 squircle app icon, all 12 device category icons, and UI glyphs.
    /// Zero external image dependencies or font icons required.
    /// </summary>
    internal static class VectorIconRenderer
    {
        public static void DrawBrandLogoMark(Graphics g, RectangleF bounds, bool mutedDisabled)
        {
            if (bounds.Width <= 0f || bounds.Height <= 0f) return;

            if (mutedDisabled)
            {
                int px = Math.Max(16, (int)Math.Ceiling(Math.Max(bounds.Width, bounds.Height)));
                using (var bmp = RenderBrandLogoMarkBitmap(px, mutedDisabled: true))
                {
                    var prevInterp = g.InterpolationMode;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(bmp, bounds);
                    g.InterpolationMode = prevInterp;
                }
                return;
            }

            var state = g.Save();
            try
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;

                float scale = Math.Min(bounds.Width, bounds.Height) / 256f;
                float ox = bounds.X + (bounds.Width - 256f * scale) / 2f;
                float oy = bounds.Y + (bounds.Height - 256f * scale) / 2f;
                g.TranslateTransform(ox, oy);
                g.ScaleTransform(scale, scale);

                // Geometric "C" monogram with 110-degree right opening (centered at 135, 128, r=82)
                using (var grad = new LinearGradientBrush(
                    new PointF(36f, 36f),
                    new PointF(220f, 220f),
                    Color.FromArgb(0x25, 0x63, 0xEB),
                    Color.FromArgb(0x22, 0xD3, 0xEE)))
                {
                    var blend = new ColorBlend(3)
                    {
                        Colors = new[]
                        {
                            Color.FromArgb(0x25, 0x63, 0xEB),
                            Color.FromArgb(0x38, 0xBD, 0xF8),
                            Color.FromArgb(0x22, 0xD3, 0xEE)
                        },
                        Positions = new[] { 0f, 0.55f, 1f }
                    };
                    grad.InterpolationColors = blend;

                    using (var cPen = new Pen(grad, 28f))
                    {
                        cPen.StartCap = LineCap.Round;
                        cPen.EndCap = LineCap.Round;
                        g.DrawArc(cPen, 135f - 82f, 128f - 82f, 164f, 164f, 55f, 250f);
                    }
                }

                // Central connection node dot
                using (var dotGrad = new LinearGradientBrush(
                    new PointF(120f, 113f),
                    new PointF(150f, 143f),
                    Color.FromArgb(0x60, 0xA5, 0xFA),
                    Color.FromArgb(0x22, 0xD3, 0xEE)))
                {
                    g.FillEllipse(dotGrad, 135f - 15f, 128f - 15f, 30f, 30f);
                }

                // Concentric wireless signal arcs cleanly nested inside right opening
                using (var arc1Pen = new Pen(Color.FromArgb(0x38, 0xBD, 0xF8), 16f))
                {
                    arc1Pen.StartCap = LineCap.Round;
                    arc1Pen.EndCap = LineCap.Round;
                    g.DrawArc(arc1Pen, 135f - 44f, 128f - 44f, 88f, 88f, -32f, 64f);
                }

                using (var arc2Pen = new Pen(Color.FromArgb(0x22, 0xD3, 0xEE), 16f))
                {
                    arc2Pen.StartCap = LineCap.Round;
                    arc2Pen.EndCap = LineCap.Round;
                    g.DrawArc(arc2Pen, 135f - 74f, 128f - 74f, 148f, 148f, -30f, 60f);
                }
            }
            finally
            {
                g.Restore(state);
            }
        }

        public static Bitmap RenderBrandLogoMarkBitmap(int pixelSize, bool mutedDisabled)
        {
            var bmp = new Bitmap(pixelSize, pixelSize, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;

                if (!mutedDisabled)
                {
                    DrawBrandLogoMark(g, new RectangleF(0f, 0f, pixelSize, pixelSize), mutedDisabled: false);
                    return bmp;
                }

                float scale = pixelSize / 256f;
                g.ScaleTransform(scale, scale);

                Color slate = Color.FromArgb(0x64, 0x74, 0x8B);
                using (var cPen = new Pen(slate, 28f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    g.DrawArc(cPen, 135f - 82f, 128f - 82f, 164f, 164f, 55f, 250f);
                }
                using (var dotBrush = new SolidBrush(slate))
                {
                    g.FillEllipse(dotBrush, 135f - 15f, 128f - 15f, 30f, 30f);
                }
                using (var arc1Pen = new Pen(Color.FromArgb(210, slate), 16f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    g.DrawArc(arc1Pen, 135f - 44f, 128f - 44f, 88f, 88f, -32f, 64f);
                }
                using (var arc2Pen = new Pen(Color.FromArgb(175, slate), 16f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    g.DrawArc(arc2Pen, 135f - 74f, 128f - 74f, 148f, 148f, -30f, 60f);
                }

                // True alpha knockout gap so the slash cuts crisply on ANY background
                var prevComp = g.CompositingMode;
                g.CompositingMode = CompositingMode.SourceCopy;
                using (var erasePen = new Pen(Color.Transparent, 38f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    g.DrawLine(erasePen, 42f, 214f, 214f, 42f);
                }
                g.CompositingMode = prevComp;

                using (var slashPen = new Pen(Color.FromArgb(0x94, 0xA3, 0xB8), 20f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    g.DrawLine(slashPen, 42f, 214f, 214f, 42f);
                }
            }
            return bmp;
        }

        public static Bitmap RenderAppIconSquircleBitmap(int pixelSize)
        {
            var bmp = new Bitmap(pixelSize, pixelSize, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;

                float scale = pixelSize / 256f;
                g.ScaleTransform(scale, scale);

                // Windows 11 obsidian squircle tile (#1B2338 -> #101420)
                var tileRect = new RectangleF(12f, 12f, 232f, 232f);
                using (var tilePath = ConnectifyTheme.CreateRoundedRectPath(tileRect, 52f))
                using (var tileGrad = new LinearGradientBrush(
                    new PointF(128f, 12f),
                    new PointF(128f, 244f),
                    Color.FromArgb(0x1B, 0x23, 0x38),
                    Color.FromArgb(0x10, 0x14, 0x20)))
                {
                    g.FillPath(tileGrad, tilePath);
                }

                // Crisp subtle 1px inner specular highlight rim
                var rimRect = new RectangleF(12.5f, 12.5f, 231f, 231f);
                using (var rimPath = ConnectifyTheme.CreateRoundedRectPath(rimRect, 51.5f))
                using (var rimGrad = new LinearGradientBrush(
                    new PointF(128f, 12f),
                    new PointF(128f, 244f),
                    Color.FromArgb(51, 255, 255, 255),
                    Color.FromArgb(64, 0, 0, 0)))
                {
                    rimGrad.InterpolationColors = new ColorBlend(3)
                    {
                        Colors = new[]
                        {
                            Color.FromArgb(51, 255, 255, 255),
                            Color.FromArgb(13, 255, 255, 255),
                            Color.FromArgb(64, 0, 0, 0)
                        },
                        Positions = new[] { 0f, 0.35f, 1f }
                    };
                    using (var rimPen = new Pen(rimGrad, Math.Max(1.5f, 2f / Math.Max(1f, 1f / Math.Max(scale, 0.1f)))))
                    {
                        g.DrawPath(rimPen, rimPath);
                    }
                }

                // Optically centered geometric "C" (center 133, 128, r=64, stroke=22)
                using (var grad = new LinearGradientBrush(
                    new PointF(56f, 56f),
                    new PointF(204f, 200f),
                    Color.FromArgb(0x25, 0x63, 0xEB),
                    Color.FromArgb(0x22, 0xD3, 0xEE)))
                {
                    grad.InterpolationColors = new ColorBlend(3)
                    {
                        Colors = new[]
                        {
                            Color.FromArgb(0x25, 0x63, 0xEB),
                            Color.FromArgb(0x38, 0xBD, 0xF8),
                            Color.FromArgb(0x22, 0xD3, 0xEE)
                        },
                        Positions = new[] { 0f, 0.55f, 1f }
                    };

                    using (var cPen = new Pen(grad, 22f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    {
                        g.DrawArc(cPen, 133f - 64f, 128f - 64f, 128f, 128f, 55f, 250f);
                    }
                }

                // Central node
                using (var dotGrad = new LinearGradientBrush(
                    new PointF(120f, 115f),
                    new PointF(146f, 141f),
                    Color.FromArgb(0x60, 0xA5, 0xFA),
                    Color.FromArgb(0x22, 0xD3, 0xEE)))
                {
                    g.FillEllipse(dotGrad, 133f - 12f, 128f - 12f, 24f, 24f);
                }

                // Inner signal arc
                using (var arc1Pen = new Pen(Color.FromArgb(0x38, 0xBD, 0xF8), 13f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    g.DrawArc(arc1Pen, 133f - 34f, 128f - 34f, 68f, 68f, -32f, 64f);
                }

                // Outer signal arc
                using (var arc2Pen = new Pen(Color.FromArgb(0x22, 0xD3, 0xEE), 13f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    g.DrawArc(arc2Pen, 133f - 58f, 128f - 58f, 116f, 116f, -30f, 60f);
                }
            }
            return bmp;
        }

        public static void DrawDeviceCategoryIcon(Graphics g, RectangleF bounds, BluetoothDeviceType type, Color strokeColor)
        {
            var state = g.Save();
            try
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;

                float scale = Math.Min(bounds.Width, bounds.Height) / 24f;
                float ox = bounds.X + (bounds.Width - 24f * scale) / 2f;
                float oy = bounds.Y + (bounds.Height - 24f * scale) / 2f;
                g.TranslateTransform(ox, oy);
                g.ScaleTransform(scale, scale);

                using (var pen = new Pen(strokeColor, 1.75f)
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round,
                    LineJoin = LineJoin.Round
                })
                using (var fill = new SolidBrush(strokeColor))
                {
                    switch (type)
                    {
                        case BluetoothDeviceType.Earbuds:
                            // True-wireless pair of earbuds with stems
                            using (var left = new GraphicsPath())
                            {
                                left.AddArc(4f, 6f, 6f, 6f, 90f, 180f);
                                left.AddLine(7f, 6f, 8.5f, 6f);
                                left.AddLine(8.5f, 6f, 8.5f, 14f);
                                left.AddLine(8.5f, 14f, 7f, 14f);
                                left.CloseFigure();
                                g.DrawPath(pen, left);
                            }
                            g.DrawLine(pen, 8.5f, 14f, 8.5f, 19f);

                            using (var right = new GraphicsPath())
                            {
                                right.AddArc(14f, 6f, 6f, 6f, 270f, 180f);
                                right.AddLine(17f, 14f, 15.5f, 14f);
                                right.AddLine(15.5f, 14f, 15.5f, 6f);
                                right.AddLine(15.5f, 6f, 17f, 6f);
                                right.CloseFigure();
                                g.DrawPath(pen, right);
                            }
                            g.DrawLine(pen, 15.5f, 14f, 15.5f, 19f);
                            break;

                        case BluetoothDeviceType.Headphones:
                            // Over-ear arch + 2 earcups (no boom mic)
                            g.DrawArc(pen, 4f, 4f, 16f, 16f, 180f, 180f);
                            g.DrawLine(pen, 4f, 12f, 4f, 14f);
                            g.DrawLine(pen, 20f, 12f, 20f, 14f);
                            using (var cupL = ConnectifyTheme.CreateRoundedRectPath(new RectangleF(3f, 13f, 4f, 7f), 2f))
                                g.DrawPath(pen, cupL);
                            using (var cupR = ConnectifyTheme.CreateRoundedRectPath(new RectangleF(17f, 13f, 4f, 7f), 2f))
                                g.DrawPath(pen, cupR);
                            break;

                        case BluetoothDeviceType.Headset:
                            // Over-ear arch + earcups + boom microphone
                            g.DrawArc(pen, 4f, 3f, 16f, 16f, 180f, 180f);
                            g.DrawLine(pen, 4f, 11f, 4f, 13f);
                            g.DrawLine(pen, 20f, 11f, 20f, 13f);
                            using (var cupL = ConnectifyTheme.CreateRoundedRectPath(new RectangleF(3f, 12f, 4f, 6f), 2f))
                                g.DrawPath(pen, cupL);
                            using (var cupR = ConnectifyTheme.CreateRoundedRectPath(new RectangleF(17f, 12f, 4f, 6f), 2f))
                                g.DrawPath(pen, cupR);
                            g.DrawArc(pen, 13f, 15f, 6f, 6f, 0f, 90f);
                            g.DrawLine(pen, 16f, 21f, 12.8f, 21f);
                            g.FillEllipse(fill, 10.6f, 19.8f, 2.4f, 2.4f);
                            break;

                        case BluetoothDeviceType.Speaker:
                            using (var body = ConnectifyTheme.CreateRoundedRectPath(new RectangleF(5f, 3f, 14f, 18f), 3f))
                                g.DrawPath(pen, body);
                            g.DrawEllipse(pen, 8.5f, 10.5f, 7f, 7f);
                            g.FillEllipse(fill, 11f, 6.2f, 2f, 2f);
                            break;

                        case BluetoothDeviceType.Microphone:
                            using (var mic = ConnectifyTheme.CreateRoundedRectPath(new RectangleF(9f, 3f, 6f, 10f), 3f))
                                g.DrawPath(pen, mic);
                            g.DrawArc(pen, 5f, 3f, 14f, 14f, 0f, 180f);
                            g.DrawLine(pen, 12f, 17f, 12f, 21f);
                            g.DrawLine(pen, 8f, 21f, 16f, 21f);
                            break;

                        case BluetoothDeviceType.Mouse:
                            using (var mouse = ConnectifyTheme.CreateRoundedRectPath(new RectangleF(6f, 3f, 12f, 18f), 6f))
                                g.DrawPath(pen, mouse);
                            g.DrawLine(pen, 12f, 7f, 12f, 10f);
                            break;

                        case BluetoothDeviceType.Keyboard:
                            using (var kb = ConnectifyTheme.CreateRoundedRectPath(new RectangleF(2f, 6f, 20f, 12f), 2.5f))
                                g.DrawPath(pen, kb);
                            g.FillEllipse(fill, 5.2f, 9.2f, 1.7f, 1.7f);
                            g.FillEllipse(fill, 9.2f, 9.2f, 1.7f, 1.7f);
                            g.FillEllipse(fill, 13.2f, 9.2f, 1.7f, 1.7f);
                            g.FillEllipse(fill, 17.2f, 9.2f, 1.7f, 1.7f);
                            g.DrawLine(pen, 8f, 14f, 16f, 14f);
                            break;

                        case BluetoothDeviceType.Controller:
                            using (var gp = new GraphicsPath())
                            {
                                gp.AddLine(6f, 8f, 18f, 8f);
                                gp.AddArc(14f, 8f, 8f, 8f, 270f, 90f);
                                gp.AddLine(22f, 12f, 21.1f, 15.8f);
                                gp.AddArc(16.2f, 13.5f, 5f, 5f, 15f, 125f);
                                gp.AddLine(14.8f, 15f, 9.2f, 15f);
                                gp.AddArc(2.8f, 13.5f, 5f, 5f, 40f, 125f);
                                gp.AddLine(2.9f, 15.8f, 2f, 12f);
                                gp.AddArc(2f, 8f, 8f, 8f, 180f, 90f);
                                gp.CloseFigure();
                                g.DrawPath(pen, gp);
                            }
                            g.DrawLine(pen, 7f, 11.5f, 9.5f, 11.5f);
                            g.DrawLine(pen, 8.25f, 10.25f, 8.25f, 12.75f);
                            g.FillEllipse(fill, 15f, 10.2f, 1.6f, 1.6f);
                            g.FillEllipse(fill, 16.8f, 12f, 1.6f, 1.6f);
                            break;

                        case BluetoothDeviceType.Phone:
                            using (var phone = ConnectifyTheme.CreateRoundedRectPath(new RectangleF(6f, 2.5f, 12f, 19f), 2.5f))
                                g.DrawPath(pen, phone);
                            g.DrawLine(pen, 10.5f, 18.5f, 13.5f, 18.5f);
                            break;

                        case BluetoothDeviceType.Smartwatch:
                            using (var watch = ConnectifyTheme.CreateRoundedRectPath(new RectangleF(6.5f, 6.5f, 11f, 11f), 3f))
                                g.DrawPath(pen, watch);
                            g.DrawLine(pen, 9f, 6.5f, 9.5f, 3.2f);
                            g.DrawLine(pen, 9.5f, 3.2f, 14.5f, 3.2f);
                            g.DrawLine(pen, 14.5f, 3.2f, 15f, 6.5f);
                            g.DrawLine(pen, 9f, 17.5f, 9.5f, 20.8f);
                            g.DrawLine(pen, 9.5f, 20.8f, 14.5f, 20.8f);
                            g.DrawLine(pen, 14.5f, 20.8f, 15f, 17.5f);
                            g.DrawLine(pen, 12f, 10f, 12f, 12.5f);
                            g.DrawLine(pen, 12f, 12.5f, 13.8f, 13.5f);
                            break;

                        case BluetoothDeviceType.Computer:
                            using (var screen = ConnectifyTheme.CreateRoundedRectPath(new RectangleF(4f, 4.5f, 16f, 11f), 2f))
                                g.DrawPath(pen, screen);
                            g.DrawLine(pen, 2.5f, 19f, 21.5f, 19f);
                            break;

                        case BluetoothDeviceType.AudioDevice:
                        default:
                            // Clean geometric Bluetooth symbol
                            g.DrawLines(pen, new[]
                            {
                                new PointF(7f, 7f),
                                new PointF(17f, 17f),
                                new PointF(12f, 21f),
                                new PointF(12f, 3f),
                                new PointF(17f, 7f),
                                new PointF(7f, 17f)
                            });
                            break;
                    }
                }
            }
            finally
            {
                g.Restore(state);
            }
        }

        public static void DrawUiGlyph(Graphics g, RectangleF bounds, UiGlyph glyph, Color color)
        {
            var state = g.Save();
            try
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;

                float scale = Math.Min(bounds.Width, bounds.Height) / 20f;
                float ox = bounds.X + (bounds.Width - 20f * scale) / 2f;
                float oy = bounds.Y + (bounds.Height - 20f * scale) / 2f;
                g.TranslateTransform(ox, oy);
                g.ScaleTransform(scale, scale);

                using (var pen = new Pen(color, 1.65f)
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round,
                    LineJoin = LineJoin.Round
                })
                using (var fill = new SolidBrush(color))
                {
                    switch (glyph)
                    {
                        case UiGlyph.SettingsGear:
                            g.DrawEllipse(pen, 7f, 7f, 6f, 6f);
                            for (int i = 0; i < 8; i++)
                            {
                                double ang = i * Math.PI / 4.0;
                                float x1 = 10f + (float)Math.Cos(ang) * 5.2f;
                                float y1 = 10f + (float)Math.Sin(ang) * 5.2f;
                                float x2 = 10f + (float)Math.Cos(ang) * 7.6f;
                                float y2 = 10f + (float)Math.Sin(ang) * 7.6f;
                                g.DrawLine(pen, x1, y1, x2, y2);
                            }
                            break;

                        case UiGlyph.Minimize:
                            g.DrawLine(pen, 4.5f, 10f, 15.5f, 10f);
                            break;

                        case UiGlyph.Close:
                            g.DrawLine(pen, 5.2f, 5.2f, 14.8f, 14.8f);
                            g.DrawLine(pen, 14.8f, 5.2f, 5.2f, 14.8f);
                            break;

                        case UiGlyph.Plus:
                            g.DrawLine(pen, 10f, 4.2f, 10f, 15.8f);
                            g.DrawLine(pen, 4.2f, 10f, 15.8f, 10f);
                            break;

                        case UiGlyph.Refresh:
                        case UiGlyph.Restart:
                            g.DrawArc(pen, 4f, 4f, 12f, 12f, -35f, 290f);
                            g.DrawLine(pen, 14.2f, 3.8f, 15.1f, 7.6f);
                            g.DrawLine(pen, 11.4f, 7.5f, 15.1f, 7.6f);
                            break;

                        case UiGlyph.ArrowBack:
                            g.DrawLine(pen, 15f, 10f, 5f, 10f);
                            g.DrawLine(pen, 9.5f, 5.5f, 5f, 10f);
                            g.DrawLine(pen, 9.5f, 14.5f, 5f, 10f);
                            break;

                        case UiGlyph.MoreVert:
                            g.FillEllipse(fill, 8.7f, 4.2f, 2.6f, 2.6f);
                            g.FillEllipse(fill, 8.7f, 8.7f, 2.6f, 2.6f);
                            g.FillEllipse(fill, 8.7f, 13.2f, 2.6f, 2.6f);
                            break;

                        case UiGlyph.Bluetooth:
                            g.DrawLines(pen, new[]
                            {
                                new PointF(6.2f, 6.2f),
                                new PointF(13.8f, 13.8f),
                                new PointF(10f, 17f),
                                new PointF(10f, 3f),
                                new PointF(13.8f, 6.2f),
                                new PointF(6.2f, 13.8f)
                            });
                            break;

                        case UiGlyph.BluetoothDisabled:
                            g.DrawLines(pen, new[]
                            {
                                new PointF(10f, 7.5f),
                                new PointF(10f, 3f),
                                new PointF(13.8f, 6.2f),
                                new PointF(11.6f, 8.1f)
                            });
                            g.DrawLines(pen, new[]
                            {
                                new PointF(12.2f, 12.2f),
                                new PointF(13.8f, 13.8f),
                                new PointF(10f, 17f),
                                new PointF(10f, 11.2f)
                            });
                            g.DrawLine(pen, 6.2f, 13.8f, 9.5f, 10.8f);
                            g.DrawLine(pen, 3.8f, 3.8f, 16.2f, 16.2f);
                            break;

                        case UiGlyph.UsbOff:
                            g.DrawLine(pen, 10f, 3.5f, 10f, 10.5f);
                            g.DrawLine(pen, 8f, 5.5f, 10f, 3.5f);
                            g.DrawLine(pen, 12f, 5.5f, 10f, 3.5f);
                            g.DrawLine(pen, 10f, 13f, 6.5f, 10f);
                            g.DrawLine(pen, 10f, 12f, 13.5f, 9f);
                            g.FillEllipse(fill, 8.4f, 14.4f, 3.2f, 3.2f);
                            g.DrawLine(pen, 3.5f, 3.5f, 16.5f, 16.5f);
                            break;

                        case UiGlyph.WarningTriangle:
                            using (var tri = new GraphicsPath())
                            {
                                tri.AddLines(new[]
                                {
                                    new PointF(10f, 3.2f),
                                    new PointF(17.2f, 15.8f),
                                    new PointF(2.8f, 15.8f)
                                });
                                tri.CloseFigure();
                                g.DrawPath(pen, tri);
                            }
                            g.DrawLine(pen, 10f, 7.6f, 10f, 11.4f);
                            g.FillEllipse(fill, 9.1f, 12.9f, 1.8f, 1.8f);
                            break;

                        case UiGlyph.LinkOff:
                            g.DrawArc(pen, 3.2f, 6.8f, 6.2f, 6.2f, 110f, 160f);
                            g.DrawArc(pen, 10.6f, 6.8f, 6.2f, 6.2f, -70f, 160f);
                            g.DrawLine(pen, 4f, 4f, 16f, 16f);
                            break;

                        case UiGlyph.Trash:
                            g.DrawLine(pen, 4f, 6f, 16f, 6f);
                            g.DrawLine(pen, 7.5f, 6f, 7.5f, 4f);
                            g.DrawLine(pen, 7.5f, 4f, 12.5f, 4f);
                            g.DrawLine(pen, 12.5f, 4f, 12.5f, 6f);
                            g.DrawLines(pen, new[]
                            {
                                new PointF(5.5f, 6f),
                                new PointF(6.2f, 16.2f),
                                new PointF(13.8f, 16.2f),
                                new PointF(14.5f, 6f)
                            });
                            g.DrawLine(pen, 8.6f, 9f, 8.6f, 13.5f);
                            g.DrawLine(pen, 11.4f, 9f, 11.4f, 13.5f);
                            break;

                        case UiGlyph.Check:
                            g.DrawLines(pen, new[]
                            {
                                new PointF(4.2f, 10.3f),
                                new PointF(8.2f, 14.3f),
                                new PointF(15.8f, 6f)
                            });
                            break;

                        case UiGlyph.ChevronRight:
                            g.DrawLines(pen, new[]
                            {
                                new PointF(7.5f, 5f),
                                new PointF(12.8f, 10f),
                                new PointF(7.5f, 15f)
                            });
                            break;
                    }
                }
            }
            finally
            {
                g.Restore(state);
            }
        }
    }
}
