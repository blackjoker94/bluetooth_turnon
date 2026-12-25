using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;

namespace bluetooth_turnon.UI
{
    /// <summary>
    /// Reusable dark-mode modal confirmation and notification dialogs replacing
    /// bright-white legacy Windows MessageBox popups.
    /// </summary>
    internal sealed class DarkConfirmDialog : Form
    {
        private static int _openModalCount;
        internal static bool IsModalOpen => System.Threading.Volatile.Read(ref _openModalCount) > 0;

        private sealed class DimOverlayForm : Form
        {
            protected override bool ShowWithoutActivation => true;

            protected override CreateParams CreateParams
            {
                get
                {
                    var cp = base.CreateParams;
                    cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW — omit from Alt-Tab switcher
                    return cp;
                }
            }
        }

        private readonly UiGlyph _iconGlyph;
        private readonly Color _iconFg;
        private readonly Color _iconBg;
        private readonly Color _iconBorder;
        private readonly string _title;
        private readonly string _body;
        private readonly string _noteBoxText;
        private readonly float _scale;
        private readonly int _headerHeight;
        private readonly bool _singleLineTitle;

        private DarkConfirmDialog(
            UiGlyph iconGlyph,
            Color iconFg,
            Color iconBg,
            Color iconBorder,
            string title,
            string body,
            string noteBoxText,
            string primaryText,
            FluentButtonVariant primaryVariant,
            string cancelText,
            float scale)
        {
            _iconGlyph = iconGlyph;
            _iconFg = iconFg;
            _iconBg = iconBg;
            _iconBorder = iconBorder;
            _title = title ?? string.Empty;
            _body = body ?? string.Empty;
            _noteBoxText = noteBoxText;
            _scale = scale;

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = ConnectifyTheme.SurfaceElevated;
            KeyPreview = true;
            DoubleBuffered = true;

            int modalW = ConnectifyTheme.Scale(360f, scale);
            int pad = ConnectifyTheme.Scale(20f, scale);
            int innerW = modalW - pad * 2;
            int badgeSz = ConnectifyTheme.Scale(36f, scale);
            int titleX = pad + badgeSz + ConnectifyTheme.Scale(12f, scale);
            int titleW = Math.Max(40, modalW - pad - titleX);

            Size singleTitleMeasured = TextRenderer.MeasureText(
                _title,
                ConnectifyTheme.ModalTitleFont,
                new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

            if (singleTitleMeasured.Width <= titleW)
            {
                _singleLineTitle = true;
                _headerHeight = badgeSz;
            }
            else
            {
                Size wrappedTitle = TextRenderer.MeasureText(
                    _title,
                    ConnectifyTheme.ModalTitleFont,
                    new Size(titleW, int.MaxValue),
                    TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix);
                _singleLineTitle = false;
                _headerHeight = Math.Max(badgeSz, wrappedTitle.Height + ConnectifyTheme.Scale(4f, scale));
            }

            Size bodyMeasured = TextRenderer.MeasureText(
                _body,
                ConnectifyTheme.BodyFont,
                new Size(innerW, int.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix);

            int y = pad + _headerHeight + ConnectifyTheme.Scale(12f, scale) + bodyMeasured.Height;

            if (!string.IsNullOrEmpty(_noteBoxText))
            {
                int notePad = ConnectifyTheme.Scale(10f, scale);
                Size noteMeasured = TextRenderer.MeasureText(
                    _noteBoxText,
                    ConnectifyTheme.CaptionFont,
                    new Size(innerW - notePad * 2, int.MaxValue),
                    TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix);
                y += ConnectifyTheme.Scale(12f, scale) + noteMeasured.Height + notePad * 2;
            }

            int btnH = ConnectifyTheme.Scale(34f, scale);
            int btnTop = y + ConnectifyTheme.Scale(20f, scale);
            int modalH = btnTop + btnH + pad;

            ClientSize = new Size(modalW, modalH);

            int rightX = modalW - pad;
            var primaryBtn = new FluentButton
            {
                Text = primaryText,
                Variant = primaryVariant,
                CornerRadius = 8f,
                Font = ConnectifyTheme.LabelMediumFont,
                DialogResult = DialogResult.Yes
            };
            Size pText = TextRenderer.MeasureText(primaryText, ConnectifyTheme.LabelMediumFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPrefix);
            int pWidth = Math.Max(ConnectifyTheme.Scale(88f, scale), pText.Width + ConnectifyTheme.Scale(26f, scale));
            primaryBtn.SetBounds(rightX - pWidth, btnTop, pWidth, btnH);
            primaryBtn.Click += (s, e) => { DialogResult = DialogResult.Yes; Close(); };
            Controls.Add(primaryBtn);

            FluentButton cancelBtn = null;
            if (!string.IsNullOrEmpty(cancelText))
            {
                cancelBtn = new FluentButton
                {
                    Text = cancelText,
                    Variant = FluentButtonVariant.Secondary,
                    CornerRadius = 8f,
                    Font = ConnectifyTheme.LabelMediumFont,
                    DialogResult = DialogResult.Cancel
                };
                Size cText = TextRenderer.MeasureText(cancelText, ConnectifyTheme.LabelMediumFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPrefix);
                int cWidth = Math.Max(ConnectifyTheme.Scale(74f, scale), cText.Width + ConnectifyTheme.Scale(24f, scale));
                cancelBtn.SetBounds(primaryBtn.Left - ConnectifyTheme.Scale(8f, scale) - cWidth, btnTop, cWidth, btnH);
                cancelBtn.Click += (s, e) => { DialogResult = DialogResult.Cancel; Close(); };
                Controls.Add(cancelBtn);
                CancelButton = null;
            }

            FluentButton initialFocusBtn = cancelBtn ?? primaryBtn;
            ActiveControl = initialFocusBtn;
            Shown += (s, e) => initialFocusBtn.Focus();

            KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Escape)
                {
                    e.Handled = true;
                    DialogResult = DialogResult.Cancel;
                    Close();
                }
                else if (e.KeyCode == Keys.Enter && primaryBtn.Focused)
                {
                    e.Handled = true;
                    DialogResult = DialogResult.Yes;
                    Close();
                }
            };
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ShellNativeMethods.TryApplyDarkRoundedFrame(Handle, ConnectifyTheme.ModalBorder);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            g.Clear(ConnectifyTheme.SurfaceElevated);

            // Outer 1px border (handles Win10 where DWMWA_BORDER_COLOR is unavailable)
            using (var borderPen = new Pen(ConnectifyTheme.ModalBorder, 1f))
            {
                g.DrawRectangle(borderPen, 0.5f, 0.5f, Width - 1f, Height - 1f);
            }

            int pad = ConnectifyTheme.Scale(20f, _scale);
            int innerW = Width - pad * 2;
            int badgeSz = ConnectifyTheme.Scale(36f, _scale);
            var badgeRect = new RectangleF(pad, pad, badgeSz, badgeSz);

            using (var bg = new SolidBrush(_iconBg))
            {
                g.FillEllipse(bg, badgeRect);
            }
            using (var pen = new Pen(_iconBorder, 1f))
            {
                g.DrawEllipse(pen, badgeRect.X + 0.5f, badgeRect.Y + 0.5f, badgeRect.Width - 1f, badgeRect.Height - 1f);
            }
            float glyphSz = 19f * _scale;
            VectorIconRenderer.DrawUiGlyph(
                g,
                new RectangleF(badgeRect.X + (badgeSz - glyphSz) / 2f, badgeRect.Y + (badgeSz - glyphSz) / 2f, glyphSz, glyphSz),
                _iconGlyph,
                _iconFg);

            int titleX = pad + badgeSz + ConnectifyTheme.Scale(12f, _scale);
            int titleW = Width - pad - titleX;
            if (_singleLineTitle)
            {
                TextRenderer.DrawText(
                    g,
                    _title,
                    ConnectifyTheme.ModalTitleFont,
                    new Rectangle(titleX, pad, titleW, _headerHeight),
                    ConnectifyTheme.TextPrimary,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            }
            else
            {
                Size wrappedTitle = TextRenderer.MeasureText(
                    g,
                    _title,
                    ConnectifyTheme.ModalTitleFont,
                    new Size(titleW, int.MaxValue),
                    TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix);
                int titleY = pad + Math.Max(0, (_headerHeight - wrappedTitle.Height) / 2);
                TextRenderer.DrawText(
                    g,
                    _title,
                    ConnectifyTheme.ModalTitleFont,
                    new Rectangle(titleX, titleY, titleW, _headerHeight - Math.Max(0, titleY - pad)),
                    ConnectifyTheme.TextPrimary,
                    TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }

            int bodyTop = pad + _headerHeight + ConnectifyTheme.Scale(12f, _scale);
            Size bodyMeasured = TextRenderer.MeasureText(
                _body,
                ConnectifyTheme.BodyFont,
                new Size(innerW, int.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(
                g,
                _body,
                ConnectifyTheme.BodyFont,
                new Rectangle(pad, bodyTop, innerW, bodyMeasured.Height + 4),
                ConnectifyTheme.TextSecondary,
                TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix);

            if (!string.IsNullOrEmpty(_noteBoxText))
            {
                int noteTop = bodyTop + bodyMeasured.Height + ConnectifyTheme.Scale(12f, _scale);
                int notePad = ConnectifyTheme.Scale(10f, _scale);
                Size noteMeasured = TextRenderer.MeasureText(
                    _noteBoxText,
                    ConnectifyTheme.CaptionFont,
                    new Size(innerW - notePad * 2, int.MaxValue),
                    TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix);
                var noteRect = new RectangleF(pad, noteTop, innerW, noteMeasured.Height + notePad * 2);
                using (var notePath = ConnectifyTheme.CreateRoundedRectPath(noteRect, 8f * _scale))
                using (var noteBg = new SolidBrush(ConnectifyTheme.NoteAmberBg))
                {
                    g.FillPath(noteBg, notePath);
                }
                ConnectifyTheme.DrawRoundedBorder(g, noteRect, 8f * _scale, Color.FromArgb(60, ConnectifyTheme.Amber), 1f);
                TextRenderer.DrawText(
                    g,
                    _noteBoxText,
                    ConnectifyTheme.CaptionFont,
                    new Rectangle(pad + notePad, noteTop + notePad, innerW - notePad * 2, noteMeasured.Height + 2),
                    ConnectifyTheme.Amber,
                    TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix);
            }
        }

        private static DialogResult ShowWithDimOverlay(IWin32Window owner, DarkConfirmDialog dialog)
        {
            Form ownerForm = owner as Form;
            System.Threading.Interlocked.Increment(ref _openModalCount);
            try
            {
                if (ownerForm != null && ownerForm.Visible && ownerForm.WindowState != FormWindowState.Minimized && !ownerForm.IsDisposed)
                {
                    DimOverlayForm overlay = null;
                    bool ownerWasEnabled = ownerForm.Enabled;
                    try
                    {
                        overlay = new DimOverlayForm
                        {
                            FormBorderStyle = FormBorderStyle.None,
                            ShowInTaskbar = false,
                            StartPosition = FormStartPosition.Manual,
                            Bounds = ownerForm.Bounds,
                            BackColor = Color.Black,
                            Opacity = 0.58
                        };
                        overlay.Show(ownerForm);
                        ownerForm.Enabled = false;
                        return dialog.ShowDialog(overlay);
                    }
                    finally
                    {
                        if (!ownerForm.IsDisposed)
                        {
                            ownerForm.Enabled = ownerWasEnabled;
                            if (ownerForm.Visible && ownerForm.WindowState != FormWindowState.Minimized)
                            {
                                ownerForm.Activate();
                            }
                        }
                        if (overlay != null)
                        {
                            try { overlay.Close(); } catch { }
                            try { overlay.Dispose(); } catch { }
                        }
                    }
                }

                dialog.StartPosition = FormStartPosition.CenterScreen;
                return dialog.ShowDialog();
            }
            finally
            {
                System.Threading.Interlocked.Decrement(ref _openModalCount);
            }
        }

        public static bool ShowPeripheralResetWarning(IWin32Window owner, string deviceName, BluetoothDeviceType deviceType)
        {
            float scale = ConnectifyTheme.GetScaleFactor(owner as Control);
            string kind = deviceType == BluetoothDeviceType.Keyboard ? "keyboard"
                : (deviceType == BluetoothDeviceType.Mouse ? "mouse" : "input device");
            string safeName = string.IsNullOrWhiteSpace(deviceName) ? "input device" : deviceName;

            using (var dlg = new DarkConfirmDialog(
                UiGlyph.WarningTriangle,
                ConnectifyTheme.Amber,
                ConnectifyTheme.BadgeAmberBg,
                Color.FromArgb(80, ConnectifyTheme.Amber),
                "Active Input Device Connected",
                $"Your Bluetooth {kind} '{safeName}' is currently in use. Resetting Bluetooth will cycle adapter power and temporarily disconnect your mouse or keyboard.",
                "Make sure you have another way to control your PC if reconnection takes a moment.",
                "Reset Bluetooth",
                FluentButtonVariant.PrimaryAmber,
                "Cancel",
                scale))
            {
                return ShowWithDimOverlay(owner, dlg) == DialogResult.Yes;
            }
        }

        public static bool ShowStandardResetConfirm(IWin32Window owner)
        {
            float scale = ConnectifyTheme.GetScaleFactor(owner as Control);
            using (var dlg = new DarkConfirmDialog(
                UiGlyph.Restart,
                ConnectifyTheme.PrimaryText,
                ConnectifyTheme.BadgeCobaltBg,
                Color.FromArgb(80, ConnectifyTheme.Primary),
                "Reset Bluetooth Adapter?",
                "Power-cycling the Bluetooth adapter will temporarily disconnect all active devices and reinitialize Windows Bluetooth services.",
                null,
                "Reset Bluetooth",
                FluentButtonVariant.PrimaryBlue,
                "Cancel",
                scale))
            {
                return ShowWithDimOverlay(owner, dlg) == DialogResult.Yes;
            }
        }

        public static bool ShowUnpairConfirm(IWin32Window owner, string deviceName)
        {
            float scale = ConnectifyTheme.GetScaleFactor(owner as Control);
            string safeName = string.IsNullOrWhiteSpace(deviceName) ? "this device" : deviceName;

            using (var dlg = new DarkConfirmDialog(
                UiGlyph.LinkOff,
                ConnectifyTheme.Coral,
                ConnectifyTheme.BadgeRedBg,
                Color.FromArgb(80, ConnectifyTheme.DangerBtnBorder),
                $"Unpair '{safeName}'?",
                $"This removes '{safeName}' from Windows Bluetooth and clears its Auto-Connect setting. You will need to pair it again to reconnect.",
                null,
                "Unpair Device",
                FluentButtonVariant.PrimaryRed,
                "Cancel",
                scale))
            {
                return ShowWithDimOverlay(owner, dlg) == DialogResult.Yes;
            }
        }

        public static void ShowInfo(IWin32Window owner, string title, string message, bool isWarning)
        {
            float scale = ConnectifyTheme.GetScaleFactor(owner as Control);
            using (var dlg = new DarkConfirmDialog(
                isWarning ? UiGlyph.WarningTriangle : UiGlyph.Bluetooth,
                isWarning ? ConnectifyTheme.Amber : ConnectifyTheme.PrimaryText,
                isWarning ? ConnectifyTheme.BadgeAmberBg : ConnectifyTheme.BadgeCobaltBg,
                Color.FromArgb(80, isWarning ? ConnectifyTheme.Amber : ConnectifyTheme.Primary),
                title,
                message,
                null,
                "OK",
                FluentButtonVariant.PrimaryBlue,
                null,
                scale))
            {
                ShowWithDimOverlay(owner, dlg);
            }
        }
    }
}
