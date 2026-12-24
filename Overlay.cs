using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using static TrafficLight.Native;

namespace TrafficLight;

/// <summary>
/// One traffic-light overlay attached to one target window.
///
/// The overlay is an owned popup of the target (so it follows the target's z-order,
/// minimize state and virtual desktop). A cross-process owner relationship attaches
/// the input queues of both threads, so every overlay runs on its own thread: a hung
/// application can only freeze its own overlay, never the tracker or other overlays.
/// </summary>
internal enum OverlayNotificationKind { Ready, Failed }

internal sealed class Overlay : IDisposable
{
    private const int WM_APP_UPDATE = WM_APP + 1;
    private const int WM_APP_CLOSE = WM_APP + 2;

    public IntPtr Target { get; }
    public uint TargetProcessId { get; }

    public Color? Background { get; set; }

    private readonly Action<Overlay, OverlayNotificationKind> notify;
    private readonly object gate = new();
    private OverlayState? pending;
    private OverlayState? lastSent;
    private bool posted;
    private bool disposed;
    private bool faulted;
    private bool readyReported;
    private IntPtr hwnd;
    private uint threadId;

    public Overlay(IntPtr target, bool topmost, Action<Overlay, OverlayNotificationKind> notify)
    {
        Target = target;
        GetWindowThreadProcessId(target, out uint pid);
        TargetProcessId = pid;
        this.notify = notify;
        var thread = new Thread(() => Run(topmost)) { IsBackground = true, Name = $"Overlay {target:X}" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    /// <summary>Called from the tracker thread. Coalesces bursts of updates into one repaint.</summary>
    public void Update(OverlayState state)
    {
        IntPtr h;
        lock (gate)
        {
            if (disposed || faulted || state.Equals(lastSent)) return;
            lastSent = state;
            pending = state;
            if (posted || hwnd == IntPtr.Zero) return;
            posted = true;
            h = hwnd;
        }
        if (!PostMessage(h, WM_APP_UPDATE, IntPtr.Zero, IntPtr.Zero)) Fail();
    }

    public void Dispose()
    {
        IntPtr h;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            h = hwnd;
        }
        if (h == IntPtr.Zero || PostMessage(h, WM_APP_CLOSE, IntPtr.Zero, IntPtr.Zero)) return;
        uint id;
        lock (gate) id = threadId;
        if (id != 0) PostThreadMessage(id, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
    }

    private OverlayState? TakePending()
    {
        lock (gate)
        {
            posted = false;
            var s = pending;
            pending = null;
            return s;
        }
    }

    private void Fail()
    {
        lock (gate)
        {
            if (disposed || faulted) return;
            faulted = true;
            posted = false;
        }
        notify(this, OverlayNotificationKind.Failed);
    }

    private void ReportReady()
    {
        lock (gate)
        {
            if (disposed || faulted || readyReported) return;
            readyReported = true;
        }
        notify(this, OverlayNotificationKind.Ready);
    }

    private bool IsDisposed
    {
        get { lock (gate) return disposed; }
    }

    private void Run(bool topmost)
    {
        lock (gate) threadId = GetCurrentThreadId();
        var window = new OverlayWindow(this);
        try
        {
            if (!IsWindow(Target)) throw new InvalidOperationException("The target window no longer exists.");
            window.Create(Target, topmost);
            if (!IsWindow(Target) || GetWindowThreadProcessId(Target, out uint pid) == 0 || pid != TargetProcessId)
                throw new InvalidOperationException("The target window changed during overlay creation.");

            bool postClose;
            bool postUpdate;
            lock (gate)
            {
                hwnd = window.Handle;
                postClose = disposed;
                postUpdate = !postClose && !faulted && pending != null;
                posted = postUpdate;
            }

            if (postClose)
                PostCloseOrQuit(window.Handle);
            else if (postUpdate && !PostMessage(window.Handle, WM_APP_UPDATE, IntPtr.Zero, IntPtr.Zero))
                Fail();

            Application.Run();
        }
        catch (Exception)
        {
            Fail();
        }
        finally
        {
            lock (gate)
            {
                hwnd = IntPtr.Zero;
                pending = null;
                posted = false;
            }
            try
            {
                if (window.Handle != IntPtr.Zero) window.Destroy();
            }
            catch (Exception)
            {
                Fail();
            }
            finally
            {
                lock (gate) threadId = 0;
            }
            if (!IsDisposed) Fail();
        }
    }

    private void PostCloseOrQuit(IntPtr handle)
    {
        if (handle != IntPtr.Zero && PostMessage(handle, WM_APP_CLOSE, IntPtr.Zero, IntPtr.Zero)) return;
        uint id;
        lock (gate) id = threadId;
        if (id != 0) PostThreadMessage(id, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
    }

    private sealed class OverlayWindow : NativeWindow
    {
        private readonly Overlay owner;
        private OverlayState? state;
        private LightButton[] buttons = Array.Empty<LightButton>();
        private bool shown;
        private bool topmost;
        private bool tracking;
        private bool groupHover;
        private int pressed = -1;
        private bool exited;
        private long lastBlankClick;
        private Point lastBlankPoint;

        public OverlayWindow(Overlay owner) => this.owner = owner;

        public void Create(IntPtr target, bool topmost)
        {
            this.topmost = topmost;
            var cp = new CreateParams
            {
                Caption = "TrafficLight",
                Style = unchecked((int)WS_POPUP),
                ExStyle = (int)(WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | (topmost ? WS_EX_TOPMOST : 0)),
                Parent = target, // owner, since this is a popup
                Width = 1,
                Height = 1,
            };
            CreateHandle(cp);
        }

        public void Destroy() => DestroyHandle();

        protected override void WndProc(ref Message m)
        {
            try
            {
                switch (m.Msg)
                {
                    case WM_APP_UPDATE:
                        var next = owner.TakePending();
                        if (next != null) Apply(next);
                        return;

                    case WM_APP_CLOSE:
                        DestroyHandle();
                        Exit();
                        return;

                    case WM_MOUSEACTIVATE:
                        m.Result = MA_NOACTIVATE;
                        return;

                    case WM_MOUSEMOVE:
                        OnMouseMove(PointFrom(m.LParam));
                        return;

                    case WM_MOUSELEAVE:
                        tracking = false;
                        if (pressed < 0 && groupHover)
                        {
                            groupHover = false;
                            Redraw();
                        }
                        return;

                    case WM_LBUTTONDOWN:
                        OnLeftDown(PointFrom(m.LParam));
                        return;

                    case WM_LBUTTONUP:
                        OnLeftUp(PointFrom(m.LParam));
                        return;

                    case WM_CAPTURECHANGED:
                        if (pressed >= 0)
                        {
                            pressed = -1;
                            Redraw();
                        }
                        break;

                    case WM_RBUTTONUP:
                        if (HitButton(PointFrom(m.LParam)) < 0 && GetCursorPos(out var cur))
                            PostTargetMessage(WM_POPUPSYSTEMMENU, IntPtr.Zero, MakeLParam(cur.X, cur.Y));
                        return;

                    case WM_DESTROY:
                        base.WndProc(ref m);
                        Exit();
                        return;
                }
                base.WndProc(ref m);
            }
            catch (Exception)
            {
                owner.Fail();
                try
                {
                    if (Handle != IntPtr.Zero) DestroyHandle();
                }
                finally
                {
                    Exit();
                }
            }
        }

        private void Exit()
        {
            if (exited) return;
            exited = true;
            Application.ExitThread();
        }

        private void Apply(OverlayState s)
        {
            var previous = state;
            state = s;

            if (!s.Visible)
            {
                if (shown) ShowWindow(Handle, SW_HIDE);
                shown = false;
                groupHover = false;
                pressed = -1;
                owner.ReportReady();
                return;
            }

            buttons = TrafficLightRenderer.Layout(s);

            if (s.Topmost != topmost)
            {
                topmost = s.Topmost;
                if (!SetWindowPos(Handle, topmost ? HWND_TOPMOST : HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            Redraw();

            if (!shown)
            {
                ShowWindow(Handle, SW_SHOWNOACTIVATE);
                shown = true;
                PlaceAboveTarget();
            }
            else if (s.Active && previous is { Active: false })
            {
                PlaceAboveTarget();
            }
            owner.ReportReady();
        }

        /// <summary>Puts the overlay directly above its target, never above unrelated windows.</summary>
        private void PlaceAboveTarget()
        {
            IntPtr prev = GetWindow(owner.Target, GW_HWNDPREV);
            if (prev == Handle) return;

            IntPtr insertAfter = prev;
            bool prevTopmost = prev != IntPtr.Zero && (ExStyle(prev) & WS_EX_TOPMOST) != 0;
            if (prev == IntPtr.Zero || prevTopmost != topmost)
                insertAfter = topmost ? HWND_TOPMOST : HWND_TOP;

            if (!SetWindowPos(Handle, insertAfter, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        private void Redraw()
        {
            var s = state;
            if (s == null || !s.Visible || Handle == IntPtr.Zero) return;

            using var bmp = TrafficLightRenderer.Render(s, buttons, pressed, groupHover);
            IntPtr screen = GetDC(IntPtr.Zero);
            if (screen == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());

            IntPtr mem = IntPtr.Zero;
            IntPtr bitmap = IntPtr.Zero;
            IntPtr old = IntPtr.Zero;
            try
            {
                mem = CreateCompatibleDC(screen);
                if (mem == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());

                var info = new BITMAPINFO
                {
                    Header = new BITMAPINFOHEADER
                    {
                        Size = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                        Width = bmp.Width,
                        Height = -bmp.Height,
                        Planes = 1,
                        BitCount = 32,
                        Compression = BI_RGB,
                    },
                };
                bitmap = CreateDIBSection(screen, ref info, DIB_RGB_COLORS, out IntPtr pixels, IntPtr.Zero, 0);
                if (bitmap == IntPtr.Zero || pixels == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
                CopyPixels(bmp, pixels);

                old = SelectObject(mem, bitmap);
                if (old == IntPtr.Zero || old == new IntPtr(-1)) throw new Win32Exception(Marshal.GetLastWin32Error());

                var dst = new POINT(s.Bounds.Left, s.Bounds.Top);
                var size = new SIZE(bmp.Width, bmp.Height);
                var src = new POINT(0, 0);
                var blend = new BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
                if (!UpdateLayeredWindow(Handle, screen, ref dst, ref size, mem, ref src, 0, ref blend, ULW_ALPHA))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            finally
            {
                if (old != IntPtr.Zero && old != new IntPtr(-1) && mem != IntPtr.Zero) SelectObject(mem, old);
                if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
                if (mem != IntPtr.Zero) DeleteDC(mem);
                ReleaseDC(IntPtr.Zero, screen);
            }
        }

        private static void CopyPixels(Bitmap bitmap, IntPtr destination)
        {
            var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
            var data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                int rowLength = bitmap.Width * 4;
                var row = new byte[rowLength];
                for (int y = 0; y < bitmap.Height; y++)
                {
                    IntPtr sourceRow = IntPtr.Add(data.Scan0, y * data.Stride);
                    Marshal.Copy(sourceRow, row, 0, rowLength);
                    Marshal.Copy(row, 0, IntPtr.Add(destination, y * rowLength), rowLength);
                }
            }
            finally
            {
                bitmap.UnlockBits(data);
            }
        }
        private int HitButton(Point p)
        {
            if (state == null) return -1;
            for (int i = 0; i < buttons.Length; i++)
                if (buttons[i].HitTest(p, 3 * state.Scale)) return i;
            return -1;
        }

        private bool InGroup(Point p) =>
            state != null && buttons.Length > 0 &&
            TrafficLightRenderer.GroupBounds(buttons, 5 * state.Scale).Contains(p);

        private void OnMouseMove(Point p)
        {
            if (!tracking)
            {
                var tme = new TRACKMOUSEEVENT
                {
                    cbSize = System.Runtime.InteropServices.Marshal.SizeOf<TRACKMOUSEEVENT>(),
                    dwFlags = TME_LEAVE,
                    hwndTrack = Handle,
                };
                tracking = TrackMouseEvent(ref tme);
            }

            bool hover = InGroup(p) || pressed >= 0;
            if (hover != groupHover)
            {
                groupHover = hover;
                Redraw();
            }
        }

        private void OnLeftDown(Point p)
        {
            int hit = HitButton(p);
            if (hit >= 0)
            {
                if (!buttons[hit].Enabled) return;
                pressed = hit;
                SetCapture(Handle);
                Redraw();
                return;
            }

            // Empty part of the patch: behave like the title bar it covers.
            long now = Environment.TickCount64;
            var size = SystemInformation.DoubleClickSize;
            bool isDouble = now - lastBlankClick <= GetDoubleClickTime()
                && Math.Abs(p.X - lastBlankPoint.X) <= size.Width
                && Math.Abs(p.Y - lastBlankPoint.Y) <= size.Height;
            lastBlankClick = isDouble ? 0 : now;
            lastBlankPoint = p;

            SetForegroundWindow(owner.Target);
            if (isDouble)
            {
                if (state?.CanMaximize == true) ToggleZoom();
                return;
            }
            ReleaseCapture();
            PostTargetMessage(WM_SYSCOMMAND, (IntPtr)SC_DRAGMOVE, IntPtr.Zero);
        }

        private void OnLeftUp(Point p)
        {
            if (pressed < 0) return;
            int was = pressed;
            pressed = -1;
            ReleaseCapture();

            if (HitButton(p) == was)
            {
                switch (buttons[was].Kind)
                {
                    case ButtonKind.Close:
                        PostTargetMessage(WM_SYSCOMMAND, (IntPtr)SC_CLOSE, IntPtr.Zero);
                        break;
                    case ButtonKind.Minimize:
                        PostTargetMessage(WM_SYSCOMMAND, (IntPtr)SC_MINIMIZE, IntPtr.Zero);
                        break;
                    case ButtonKind.Zoom:
                        ToggleZoom();
                        break;
                }
            }

            groupHover = InGroup(p);
            Redraw();
        }

        private void ToggleZoom()
        {
            int cmd = IsZoomed(owner.Target) ? SC_RESTORE : SC_MAXIMIZE;
            PostTargetMessage(WM_SYSCOMMAND, (IntPtr)cmd, IntPtr.Zero);
        }

        private void PostTargetMessage(int message, IntPtr wParam, IntPtr lParam)
        {
            if (!PostMessage(owner.Target, message, wParam, lParam)) owner.Fail();
        }

        private static Point PointFrom(IntPtr lParam)
        {
            long v = lParam.ToInt64();
            return new Point((short)(v & 0xFFFF), (short)((v >> 16) & 0xFFFF));
        }
    }
}
