using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace bluetooth_turnon.UI
{
    /// <summary>
    /// Double-buffered scroll container featuring a slim 6px dark rounded scrollbar thumb.
    /// Completely eliminates the bright-grey Win32 default scrollbar.
    /// </summary>
    internal sealed class FluentScrollContainer : Panel, IMessageFilter
    {
        private readonly EdgePassthroughPanel _contentHost;
        private int _contentHeight;
        private int _scrollOffset;
        private bool _isDraggingThumb;
        private bool _isHoveringThumb;
        private int _dragStartY;
        private int _dragStartOffset;
        private bool _filterInstalled;
        private int _thumbTrackWidth;

        public Panel ContentHost => _contentHost;
        public int ScrollOffset => _scrollOffset;
        public int ContentHeight => _contentHeight;

        public event EventHandler<MouseEventArgs> EmptyAreaRightClick;

        public bool IsScrollBarVisible => _contentHeight > ClientSize.Height && ClientSize.Height > 0;

        public int AvailableContentWidth
        {
            get
            {
                float scale = ConnectifyTheme.GetScaleFactor(this);
                int sbReserve = IsScrollBarVisible ? ConnectifyTheme.Scale(10f, scale) : 0;
                return Math.Max(40, ClientSize.Width - sbReserve);
            }
        }

        public FluentScrollContainer()
        {
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw,
                true);
            BackColor = ConnectifyTheme.WindowBg;

            _contentHost = new EdgePassthroughPanel
            {
                BackColor = ConnectifyTheme.WindowBg,
                Location = new Point(0, 0),
                Size = new Size(100, 100)
            };
            ConnectifyTheme.SetDoubleBuffered(_contentHost);
            _contentHost.MouseUp += (s, e) =>
            {
                if (e.Button == MouseButtons.Right && ((Control)s).ClientRectangle.Contains(e.Location))
                {
                    EmptyAreaRightClick?.Invoke(this, e);
                }
            };
            Controls.Add(_contentHost);

            UpdateMetrics();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (!_filterInstalled)
            {
                Application.AddMessageFilter(this);
                _filterInstalled = true;
            }
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            if (_filterInstalled)
            {
                Application.RemoveMessageFilter(this);
                _filterInstalled = false;
            }
            base.OnHandleDestroyed(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _filterInstalled)
            {
                Application.RemoveMessageFilter(this);
                _filterInstalled = false;
            }
            base.Dispose(disposing);
        }

        public void SetContentHeight(int contentHeight, bool resetScroll = false)
        {
            _contentHeight = Math.Max(0, contentHeight);
            if (resetScroll)
            {
                _scrollOffset = 0;
            }
            UpdateMetrics();
            Invalidate();
        }

        public void ScrollBy(int deltaPixels)
        {
            int maxOffset = Math.Max(0, _contentHeight - ClientSize.Height);
            int next = Math.Max(0, Math.Min(maxOffset, _scrollOffset + deltaPixels));
            if (next != _scrollOffset)
            {
                _scrollOffset = next;
                _contentHost.Top = -_scrollOffset;
                Invalidate();
            }
        }

        private void UpdateMetrics()
        {
            float scale = ConnectifyTheme.GetScaleFactor(this);
            _thumbTrackWidth = ConnectifyTheme.Scale(6f, scale);

            int maxOffset = Math.Max(0, _contentHeight - ClientSize.Height);
            if (_scrollOffset > maxOffset) _scrollOffset = maxOffset;
            if (_scrollOffset < 0) _scrollOffset = 0;

            int hostW = AvailableContentWidth;
            int hostH = Math.Max(ClientSize.Height, _contentHeight);
            if (_contentHost.Width != hostW || _contentHost.Height != hostH)
            {
                _contentHost.Size = new Size(hostW, hostH);
            }
            if (_contentHost.Top != -_scrollOffset || _contentHost.Left != 0)
            {
                _contentHost.Location = new Point(0, -_scrollOffset);
            }
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            UpdateMetrics();
            Invalidate();
        }

        protected override void WndProc(ref Message m)
        {
            if (ConnectifyTheme.ShouldForwardResizeGripHitTest(this, ref m))
            {
                return;
            }
            base.WndProc(ref m);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_isDraggingThumb)
            {
                _isDraggingThumb = false;
                Capture = false;
                Invalidate();
            }
            else if (e.Button == MouseButtons.Right && ClientRectangle.Contains(e.Location))
            {
                EmptyAreaRightClick?.Invoke(this, e);
            }
        }

        private Rectangle GetThumbBounds()
        {
            if (!IsScrollBarVisible) return Rectangle.Empty;

            float scale = ConnectifyTheme.GetScaleFactor(this);
            int padV = ConnectifyTheme.Scale(4f, scale);
            int padR = ConnectifyTheme.Scale(3f, scale);
            int trackH = Math.Max(10, ClientSize.Height - padV * 2);

            float ratio = (float)ClientSize.Height / _contentHeight;
            int thumbH = Math.Max(ConnectifyTheme.Scale(28f, scale), (int)Math.Round(trackH * ratio));
            int maxOffset = Math.Max(1, _contentHeight - ClientSize.Height);
            int travel = Math.Max(0, trackH - thumbH);
            int thumbY = padV + (int)Math.Round(((float)_scrollOffset / maxOffset) * travel);

            return new Rectangle(ClientSize.Width - _thumbTrackWidth - padR, thumbY, _thumbTrackWidth, thumbH);
        }

        private Rectangle GetTrackHitBounds()
        {
            if (!IsScrollBarVisible) return Rectangle.Empty;
            float scale = ConnectifyTheme.GetScaleFactor(this);
            int hitW = ConnectifyTheme.Scale(12f, scale);
            return new Rectangle(ClientSize.Width - hitW, 0, hitW, ClientSize.Height);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left || !IsScrollBarVisible) return;

            var thumb = GetThumbBounds();
            if (thumb.Contains(e.Location))
            {
                _isDraggingThumb = true;
                _dragStartY = e.Y;
                _dragStartOffset = _scrollOffset;
                Capture = true;
                Invalidate();
                return;
            }

            var trackHit = GetTrackHitBounds();
            if (trackHit.Contains(e.Location))
            {
                int direction = e.Y < thumb.Top ? -1 : 1;
                ScrollBy(direction * Math.Max(48, ClientSize.Height / 2));
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_isDraggingThumb)
            {
                var thumb = GetThumbBounds();
                float scale = ConnectifyTheme.GetScaleFactor(this);
                int padV = ConnectifyTheme.Scale(4f, scale);
                int trackH = Math.Max(10, ClientSize.Height - padV * 2);
                int travel = Math.Max(1, trackH - thumb.Height);
                int maxOffset = Math.Max(0, _contentHeight - ClientSize.Height);

                int dy = e.Y - _dragStartY;
                int nextOffset = _dragStartOffset + (int)Math.Round(((float)dy / travel) * maxOffset);
                nextOffset = Math.Max(0, Math.Min(maxOffset, nextOffset));
                if (nextOffset != _scrollOffset)
                {
                    _scrollOffset = nextOffset;
                    _contentHost.Top = -_scrollOffset;
                    Invalidate();
                }
                return;
            }

            bool hover = GetThumbBounds().Contains(e.Location);
            if (hover != _isHoveringThumb)
            {
                _isHoveringThumb = hover;
                Cursor = hover ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (!_isDraggingThumb && _isHoveringThumb)
            {
                _isHoveringThumb = false;
                Cursor = Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (!IsScrollBarVisible) return;

            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            var thumb = GetThumbBounds();
            if (thumb.Width <= 0 || thumb.Height <= 0) return;

            Color thumbColor = (_isDraggingThumb || _isHoveringThumb)
                ? ConnectifyTheme.ScrollThumbHover
                : ConnectifyTheme.ScrollThumb;

            using (var path = ConnectifyTheme.CreateRoundedRectPath(
                new RectangleF(thumb.X, thumb.Y, thumb.Width, thumb.Height),
                thumb.Width / 2f))
            using (var brush = new SolidBrush(thumbColor))
            {
                g.FillPath(brush, path);
            }
        }

        public bool PreFilterMessage(ref Message m)
        {
            if (m.Msg != ShellNativeMethods.WM_MOUSEWHEEL || !Visible || !IsHandleCreated || !IsScrollBarVisible)
                return false;

            var form = FindForm();
            if (form == null || !form.Visible || form.WindowState == FormWindowState.Minimized)
                return false;

            // Only scroll if pointer is over this container
            Point ptScreen = Cursor.Position;
            Rectangle screenBounds = RectangleToScreen(ClientRectangle);
            if (!screenBounds.Contains(ptScreen))
                return false;

            // Do not hijack wheel if a popup/context menu from another window is active
            if (Form.ActiveForm != form)
                return false;

            int delta = (short)((m.WParam.ToInt64() >> 16) & 0xFFFF);
            if (delta == 0) return false;

            float scale = ConnectifyTheme.GetScaleFactor(this);
            int step = ConnectifyTheme.Scale(42f, scale);
            ScrollBy(delta > 0 ? -step : step);
            return true;
        }
    }
}
