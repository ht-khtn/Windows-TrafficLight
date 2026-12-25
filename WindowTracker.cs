using System.Collections.Concurrent;
using System.Drawing;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using static TrafficLight.Native;

namespace TrafficLight;

/// <summary>
/// Watches every top-level window and keeps one <see cref="Overlay"/> on top of the
/// caption buttons of each eligible window. Runs entirely on the UI thread.
/// </summary>
internal sealed class WindowTracker : IDisposable
{
    private sealed record Geometry(RECT Frame, RECT Cover, float Scale, bool Maximized, bool CanMinimize, bool CanMaximize,
        bool CloseOnly, bool Topmost);

    private sealed record OverlayRetry(int Failures, long RetryAt, bool Eligible);

    private sealed class Transition
    {
        public long StartedAt;
        public bool RestorePending;
        public Geometry? StartGeometry;
        public Geometry? LastGeometry;
        public Geometry? TargetGeometry;
        public long LastGeometryChangeAt;
        public int UnchangedSamples;
        public int PlacementChanges;
        public bool HasIntermediateGeometry;
        public bool IsInterpolating;
        public long InterpolationStartedAt;
        public bool InterpolationCompleted;
    }

    /// <summary>Caption button position learned through WM_NCHITTEST, relative to the frame's top-right corner.</summary>
    private sealed record Probe(bool Maximized, uint Dpi, bool Found, int LeftFromRight, int TopOffset, int Height,
        bool HasMinimize, bool HasMaximize, long Time, int Misses = 0);

    private sealed record CaptionTopOffset(uint Dpi, bool Maximized, int OffsetY);

    private const int TransitionInterpolationDurationMs = 200;
    private static readonly OverlayState Hidden = new(false, default, Color.Empty, false, false, false, false, false, 1, false);

    private readonly Dictionary<IntPtr, Overlay> overlays = new();
    private readonly Dictionary<IntPtr, OverlayRetry> retries = new();
    private readonly Dictionary<IntPtr, Geometry> measured = new();
    private readonly Dictionary<IntPtr, Transition> transitions = new();
    private readonly Dictionary<IntPtr, Probe> probes = new();
    private readonly Dictionary<IntPtr, CaptionTopOffset> captionTopOffsets = new();
    private readonly Dictionary<uint, bool> elevatedPids = new();
    private readonly HashSet<IntPtr> moving = new();
    private readonly HashSet<IntPtr> minimizing = new();
    private readonly Dictionary<IntPtr, long> resampleExpirations = new();
    private readonly List<IntPtr> hooks = new();
    private readonly ConcurrentQueue<(Overlay Overlay, OverlayNotificationKind Kind)> overlayNotifications = new();
    private readonly WinEventProc eventProc;
    private readonly System.Windows.Forms.Timer heartbeat = new() { Interval = 1000 };
    private readonly System.Windows.Forms.Timer resampleTimer = new() { Interval = 16 };
    private readonly System.Windows.Forms.Timer retryTimer = new();
    private readonly System.Windows.Forms.Timer transitionTimer = new() { Interval = 16 };
    private readonly uint ownPid = (uint)Environment.ProcessId;
    private readonly bool selfElevated;
    private IntPtr foreground;
    private int ticks;
    private bool running;

    public WindowTracker()
    {
        eventProc = OnWinEvent; // keep the delegate alive while hooks exist
        selfElevated = IsProcessElevated(ownPid);
        heartbeat.Tick += (_, _) => Heartbeat();
        resampleTimer.Tick += (_, _) => FlushResamples();
        retryTimer.Tick += (_, _) => RetryTick();
        transitionTimer.Tick += (_, _) => TransitionTick();
    }

    public void Start()
    {
        if (running) return;
        running = true;
        ProcessOverlayNotifications();

        (uint, uint)[] ranges =
        {
            (EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND),
            (EVENT_SYSTEM_MOVESIZESTART, EVENT_SYSTEM_MOVESIZEEND),
            (EVENT_SYSTEM_MINIMIZESTART, EVENT_SYSTEM_MINIMIZEEND),
            (EVENT_OBJECT_DESTROY, EVENT_OBJECT_HIDE),
            (EVENT_OBJECT_LOCATIONCHANGE, EVENT_OBJECT_LOCATIONCHANGE),
            (EVENT_OBJECT_CLOAKED, EVENT_OBJECT_UNCLOAKED),
        };
        foreach (var (min, max) in ranges)
        {
            IntPtr hook = SetWinEventHook(min, max, IntPtr.Zero, eventProc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
            if (hook != IntPtr.Zero) hooks.Add(hook);
        }

        foreground = GetForegroundWindow();
        heartbeat.Start();
        SyncAll(resampleAll: true);
    }

    public void Stop()
    {
        if (!running) return;
        running = false;
        heartbeat.Stop();
        resampleTimer.Stop();
        retryTimer.Stop();
        transitionTimer.Stop();
        foreach (var hook in hooks) UnhookWinEvent(hook);
        hooks.Clear();
        foreach (var overlay in overlays.Values) overlay.Dispose();
        overlays.Clear();
        retries.Clear();
        measured.Clear();
        transitions.Clear();
        probes.Clear();
        captionTopOffsets.Clear();
        moving.Clear();
        minimizing.Clear();
        resampleExpirations.Clear();
    }

    public void Dispose()
    {
        Stop();
        heartbeat.Dispose();
        resampleTimer.Dispose();
        retryTimer.Dispose();
        transitionTimer.Dispose();
    }

    // ---------------------------------------------------------------- events

    private void OnWinEvent(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (!running || hwnd == IntPtr.Zero || idObject != OBJID_WINDOW || idChild != 0) return;

        switch (evt)
        {
            case EVENT_SYSTEM_FOREGROUND:
            {
                IntPtr old = foreground;
                foreground = hwnd;
                if (old != hwnd) SyncWindow(old, resample: false);
                SyncWindow(hwnd, resample: false);
                // Title bars repaint with their active/inactive colours a moment later.
                QueueResample(old);
                QueueResample(hwnd);
                return;
            }
            case EVENT_OBJECT_DESTROY:
                Forget(hwnd);
                return;
            case EVENT_SYSTEM_MOVESIZESTART:
                moving.Add(hwnd);
                transitions.Remove(hwnd);
                UpdateTransitionTimer();
                return;
            case EVENT_SYSTEM_MINIMIZESTART:
                minimizing.Add(hwnd);
                transitions.Remove(hwnd);
                UpdateTransitionTimer();
                return;
            case EVENT_SYSTEM_MOVESIZEEND:
                moving.Remove(hwnd);
                SyncWindow(hwnd, resample: true);
                return;
            case EVENT_SYSTEM_MINIMIZEEND:
                minimizing.Add(hwnd);
                BeginTransition(hwnd, restorePending: true);
                return;
        }

        if (!overlays.ContainsKey(hwnd) && GetAncestor(hwnd, GA_ROOT) != hwnd) return;

        if (evt == EVENT_OBJECT_LOCATIONCHANGE)
        {
            SyncWindow(hwnd, resample: false);
            return;
        }

        SyncWindow(hwnd, resample: false);
        if (evt is EVENT_OBJECT_SHOW or EVENT_OBJECT_UNCLOAKED)
            QueueResample(hwnd);
    }

    private void Heartbeat()
    {
        ticks++;
        foreground = GetForegroundWindow();
        ProcessOverlayNotifications();
        SyncAll(resampleAll: ticks % 4 == 0);
    }

    private void QueueResample(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        resampleExpirations[hwnd] = Environment.TickCount64 + 250;
        if (!resampleTimer.Enabled) resampleTimer.Start();
    }

    private void FlushResamples()
    {
        long now = Environment.TickCount64;
        foreach (var (hwnd, expiresAt) in resampleExpirations.ToArray())
        {
            if (expiresAt <= now || !IsWindow(hwnd) || !overlays.ContainsKey(hwnd))
            {
                resampleExpirations.Remove(hwnd);
                continue;
            }

            SyncWindow(hwnd, resample: true);
        }

        if (resampleExpirations.Count == 0) resampleTimer.Stop();
    }

    private void OnOverlayNotification(Overlay overlay, OverlayNotificationKind kind) =>
        overlayNotifications.Enqueue((overlay, kind));

    private void ProcessOverlayNotifications()
    {
        while (overlayNotifications.TryDequeue(out var notification))
        {
            var overlay = notification.Overlay;
            IntPtr hwnd = overlay.Target;
            if (!overlays.TryGetValue(hwnd, out var current) || !ReferenceEquals(current, overlay))
            {
                if (notification.Kind == OverlayNotificationKind.Failed) overlay.Dispose();
                continue;
            }

            if (notification.Kind == OverlayNotificationKind.Ready)
            {
                retries.Remove(hwnd);
                ScheduleRetryTimer();
                continue;
            }

            overlays.Remove(hwnd);
            resampleExpirations.Remove(hwnd);
            overlay.Dispose();
            if (!running || !IsWindow(hwnd)) continue;
            if (GetWindowThreadProcessId(hwnd, out uint pid) == 0 || pid != overlay.TargetProcessId)
            {
                retries.Remove(hwnd);
                measured.Remove(hwnd);
                probes.Remove(hwnd);
                captionTopOffsets.Remove(hwnd);
                ScheduleRetryTimer();
                continue;
            }

            int failures = retries.TryGetValue(hwnd, out var retry) ? Math.Min(retry.Failures + 1, 7) : 1;
            long interval = Math.Min(500L << (failures - 1), 30_000);
            bool eligible = !IsIconic(hwnd) && Measure(hwnd) != null;
            retries[hwnd] = new OverlayRetry(failures, Environment.TickCount64 + interval, eligible);
            ScheduleRetryTimer();
        }
    }

    private void RetryTick()
    {
        retryTimer.Stop();
        ProcessOverlayNotifications();
        long now = Environment.TickCount64;
        foreach (var hwnd in retries.Where(kv => kv.Value.Eligible && kv.Value.RetryAt <= now).Select(kv => kv.Key).ToArray())
            SyncWindow(hwnd, resample: false);
        ScheduleRetryTimer();
    }

    private void ScheduleRetryTimer()
    {
        retryTimer.Stop();
        var next = retries.Values.Where(r => r.Eligible).Select(r => r.RetryAt).DefaultIfEmpty(long.MaxValue).Min();
        if (next == long.MaxValue) return;
        retryTimer.Interval = (int)Math.Clamp(next - Environment.TickCount64, 1, int.MaxValue);
        retryTimer.Start();
    }

    private void BeginTransition(IntPtr hwnd, bool restorePending)
    {
        if (moving.Contains(hwnd) || !IsWindow(hwnd)) return;
        long now = Environment.TickCount64;
        bool wasRestorePending = transitions.TryGetValue(hwnd, out var existing) && existing.RestorePending;
        transitions[hwnd] = new Transition
        {
            StartedAt = now,
            RestorePending = restorePending || wasRestorePending,
            StartGeometry = measured.TryGetValue(hwnd, out var previous) ? previous : null,
            LastGeometry = previous,
            LastGeometryChangeAt = now,
        };
        UpdateTransitionTimer();
    }

    private void TransitionTick()
    {
        ProcessOverlayNotifications();
        long now = Environment.TickCount64;
        foreach (var (hwnd, transition) in transitions.ToArray())
        {
            if (!IsWindow(hwnd))
            {
                Forget(hwnd);
                continue;
            }

            var geo = IsWindowVisible(hwnd) && !IsIconic(hwnd) ? Measure(hwnd) : null;
            if (geo != null)
            {
                var previous = transition.LastGeometry;
                transition.LastGeometry = geo;
                if (previous != null && !SamePlacement(previous, geo))
                {
                    transition.PlacementChanges++;
                    transition.LastGeometryChangeAt = now;
                    transition.UnchangedSamples = 0;
                    bool targetChanged = transition.TargetGeometry == null ||
                        !SamePlacement(transition.TargetGeometry, geo);
                    transition.TargetGeometry = geo;

                    if (transition.IsInterpolating)
                    {
                        if (targetChanged)
                        {
                            transition.IsInterpolating = false;
                            transition.HasIntermediateGeometry = true;
                            transition.InterpolationCompleted = false;
                            if (overlays.TryGetValue(hwnd, out var overlay))
                                UpdateOverlay(overlay, hwnd, geo, resample: false, sampleIfMissing: false);
                        }
                    }
                    else if (transition.PlacementChanges > 1)
                    {
                        transition.HasIntermediateGeometry = true;
                        if (overlays.TryGetValue(hwnd, out var overlay))
                            UpdateOverlay(overlay, hwnd, geo, resample: false, sampleIfMissing: false);
                    }
                }
                else
                {
                    if (previous != null)
                    {
                        transition.UnchangedSamples++;
                        if (transition.TargetGeometry != null &&
                            SamePlacement(transition.TargetGeometry, geo))
                            transition.TargetGeometry = geo;
                    }

                    if (!transition.HasIntermediateGeometry &&
                        !transition.IsInterpolating &&
                        !transition.InterpolationCompleted &&
                        transition.PlacementChanges == 1 &&
                        transition.UnchangedSamples >= 2 &&
                        transition.StartGeometry != null &&
                        transition.TargetGeometry != null)
                    {
                        transition.IsInterpolating = true;
                        transition.InterpolationStartedAt = now;
                        transition.InterpolationCompleted = false;
                    }
                }
            }

            if (transition.IsInterpolating && transition.StartGeometry != null &&
                transition.TargetGeometry != null && overlays.TryGetValue(hwnd, out var transitioningOverlay))
            {
                long elapsed = now - transition.InterpolationStartedAt;
                float t = Math.Clamp(elapsed / (float)TransitionInterpolationDurationMs, 0f, 1f);
                if (t >= 1f)
                {
                    UpdateOverlay(transitioningOverlay, hwnd, transition.TargetGeometry,
                        resample: false, sampleIfMissing: false);
                    transition.IsInterpolating = false;
                    transition.InterpolationCompleted = true;
                }
                else
                {
                    UpdateOverlay(transitioningOverlay, hwnd,
                        InterpolateGeometry(transition.StartGeometry, transition.TargetGeometry, EaseOutCubic(t)),
                        resample: false, sampleIfMissing: false);
                }
            }

            bool stable = transition.UnchangedSamples >= 4 &&
                now - transition.LastGeometryChangeAt >= TransitionInterpolationDurationMs &&
                !transition.IsInterpolating;
            bool watchdogExpired = now - transition.StartedAt >= 2000;
            if (stable || watchdogExpired)
                CompleteTransition(hwnd, geo);
        }
        UpdateTransitionTimer();
    }

    private void CompleteTransition(IntPtr hwnd, Geometry? geo)
    {
        transitions.Remove(hwnd);
        minimizing.Remove(hwnd);
        if (geo != null)
        {
            measured[hwnd] = geo;
            SyncWindow(hwnd, resample: true, measuredGeometry: geo, transitionCommit: true);
        }
        else
        {
            if (overlays.TryGetValue(hwnd, out var overlay))
                overlay.Update(Hidden);
            measured.Remove(hwnd);
            SyncWindow(hwnd, resample: false, transitionCommit: true);
        }
    }

    private static float EaseOutCubic(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        float inverse = 1f - t;
        return 1f - inverse * inverse * inverse;
    }

    private static Geometry InterpolateGeometry(Geometry start, Geometry target, float t)
    {
        RECT frame = InterpolateRect(start.Frame, target.Frame, t);
        RECT cover = InterpolateRect(start.Cover, target.Cover, t);
        float scale = start.Scale + (target.Scale - start.Scale) * t;
        return new Geometry(frame, cover, scale, target.Maximized, target.CanMinimize,
            target.CanMaximize, target.CloseOnly, target.Topmost);
    }

    private static RECT InterpolateRect(RECT start, RECT target, float t)
    {
        int left = InterpolateCoordinate(start.Left, target.Left, t);
        int top = InterpolateCoordinate(start.Top, target.Top, t);
        int right = Math.Max(left, InterpolateCoordinate(start.Right, target.Right, t));
        int bottom = Math.Max(top, InterpolateCoordinate(start.Bottom, target.Bottom, t));
        return new RECT(left, top, right, bottom);
    }

    private static int InterpolateCoordinate(int start, int target, float t) =>
        (int)Math.Round(start + ((double)target - start) * t);

    private static bool SamePlacement(Geometry first, Geometry second) =>
        first.Frame.Left == second.Frame.Left &&
        first.Frame.Top == second.Frame.Top &&
        first.Frame.Right == second.Frame.Right &&
        first.Frame.Bottom == second.Frame.Bottom &&
        first.Cover.Left == second.Cover.Left &&
        first.Cover.Top == second.Cover.Top &&
        first.Cover.Right == second.Cover.Right &&
        first.Cover.Bottom == second.Cover.Bottom &&
        first.Scale == second.Scale;

    private void UpdateTransitionTimer()
    {
        if (transitions.Count == 0) transitionTimer.Stop();
        else if (!transitionTimer.Enabled) transitionTimer.Start();
    }

    private void SyncAll(bool resampleAll)
    {
        ProcessOverlayNotifications();
        var seen = new HashSet<IntPtr>();
        var pids = new HashSet<uint>();
        EnumWindows((hwnd, _) =>
        {
            seen.Add(hwnd);
            GetWindowThreadProcessId(hwnd, out uint pid);
            pids.Add(pid);
            if (overlays.ContainsKey(hwnd) || retries.ContainsKey(hwnd) || IsWindowVisible(hwnd))
                SyncWindow(hwnd, resampleAll || hwnd == foreground);
            return true;
        }, IntPtr.Zero);

        foreach (var hwnd in overlays.Keys.Concat(retries.Keys).Concat(transitions.Keys)
                     .Distinct().Where(h => !seen.Contains(h) || !IsWindow(h)).ToArray())
            Forget(hwnd);
        foreach (var hwnd in probes.Keys.Where(h => !seen.Contains(h)).ToList())
            probes.Remove(hwnd);
        // PIDs get reused, so forget the elevation of processes that no longer own a window.
        foreach (var pid in elevatedPids.Keys.Where(p => !pids.Contains(p)).ToList())
            elevatedPids.Remove(pid);
    }

    private void Forget(IntPtr hwnd)
    {
        if (overlays.Remove(hwnd, out var overlay)) overlay.Dispose();
        probes.Remove(hwnd);
        moving.Remove(hwnd);
        minimizing.Remove(hwnd);
        retries.Remove(hwnd);
        measured.Remove(hwnd);
        transitions.Remove(hwnd);
        captionTopOffsets.Remove(hwnd);
        resampleExpirations.Remove(hwnd);
        ScheduleRetryTimer();
        UpdateTransitionTimer();
    }

    // ---------------------------------------------------------------- sync

    private bool SyncWindow(IntPtr hwnd, bool resample, Geometry? measuredGeometry = null, bool transitionCommit = false)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return false;
        if (!transitionCommit && transitions.ContainsKey(hwnd)) return false;

        bool iconic = IsIconic(hwnd);
        bool visible = IsWindowVisible(hwnd);
        bool restorePending = transitions.TryGetValue(hwnd, out var transition) && transition.RestorePending;
        if (iconic || (!visible && (minimizing.Contains(hwnd) || restorePending)))
        {
            SetRetryEligibility(hwnd, false);
            return false;
        }

        if (!transitionCommit && visible && !iconic &&
            measured.TryGetValue(hwnd, out var previous) && previous.Maximized != IsZoomed(hwnd))
        {
            BeginTransition(hwnd, restorePending: false);
            return false;
        }

        GetWindowThreadProcessId(hwnd, out uint pid);
        overlays.TryGetValue(hwnd, out var overlay);
        if (overlay != null && overlay.TargetProcessId != pid)
        {
            overlays.Remove(hwnd);
            overlay.Dispose();
            retries.Remove(hwnd);
            probes.Remove(hwnd);
            measured.Remove(hwnd);
            captionTopOffsets.Remove(hwnd);
            resampleExpirations.Remove(hwnd);
            overlay = null;
        }

        var geo = measuredGeometry ?? Measure(hwnd);
        if (geo == null)
        {
            overlay?.Update(Hidden);
            measured.Remove(hwnd);
            SetRetryEligibility(hwnd, false);
            return false;
        }

        if (restorePending)
        {
            transition!.RestorePending = false;
            QueueResample(hwnd);
        }
        minimizing.Remove(hwnd);
        bool geometryChanged = !measured.TryGetValue(hwnd, out var previousGeometry) || previousGeometry != geo;
        measured[hwnd] = geo;

        if (overlay == null)
        {
            if (retries.TryGetValue(hwnd, out var retry) && retry.RetryAt > Environment.TickCount64)
            {
                retries[hwnd] = retry with { Eligible = true };
                ScheduleRetryTimer();
                return geometryChanged;
            }
            if (retries.TryGetValue(hwnd, out retry))
                retries[hwnd] = retry with { Eligible = false };
            ScheduleRetryTimer();
            overlay = new Overlay(hwnd, geo.Topmost, OnOverlayNotification);
            overlays[hwnd] = overlay;
            resample = true;
        }

        UpdateOverlay(overlay, hwnd, geo, resample);
        return geometryChanged;
    }

    private void UpdateOverlay(Overlay overlay, IntPtr hwnd, Geometry geo, bool resample, bool sampleIfMissing = true)
    {
        if ((resample || (sampleIfMissing && overlay.Background == null)) && !moving.Contains(hwnd))
        {
            var color = SampleTitleBar(hwnd, geo);
            if (color.HasValue) overlay.Background = color;
        }

        overlay.Update(new OverlayState(
            Visible: true,
            Bounds: geo.Cover,
            Background: overlay.Background ?? DefaultTitleBarColor(),
            Active: hwnd == foreground,
            Maximized: geo.Maximized,
            CanMinimize: geo.CanMinimize,
            CanMaximize: geo.CanMaximize,
            CloseOnly: geo.CloseOnly,
            Scale: geo.Scale,
            Topmost: geo.Topmost));
    }

    private void SetRetryEligibility(IntPtr hwnd, bool eligible)
    {
        if (!retries.TryGetValue(hwnd, out var retry) || retry.Eligible == eligible) return;
        retries[hwnd] = retry with { Eligible = eligible };
        ScheduleRetryTimer();
    }

    private Geometry? Measure(IntPtr hwnd)
    {
        if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return null;

        long style = Style(hwnd), ex = ExStyle(hwnd);
        if ((style & WS_CHILD) != 0 || (style & WS_CAPTION) != WS_CAPTION) return null;
        if ((ex & WS_EX_TOOLWINDOW) != 0) return null;
        if (IsCloaked(hwnd)) return null;

        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == ownPid) return null;
        if (!selfElevated && IsElevated(pid)) return null; // UIPI would block our clicks anyway

        RECT frame = FrameBounds(hwnd);
        uint dpi = GetDpiForWindow(hwnd);
        if (dpi == 0) dpi = 96;
        float scale = dpi / 96f;
        if (frame.Width < 120 * scale || frame.Height < 40 * scale) return null;

        bool maximized = IsZoomed(hwnd);
        if (!maximized && IsFullscreen(hwnd, frame)) return null;

        RECT cover;
        bool hasMin, hasMax;
        bool usingDwmFallback = false;
        var probe = GetProbe(hwnd, frame, dpi, scale, maximized);
        if (probe is { Found: true })
        {
            int coverTop = frame.Top + probe.TopOffset;
            cover = new RECT(frame.Right - probe.LeftFromRight, coverTop, frame.Right, coverTop + probe.Height);
            hasMin = probe.HasMinimize;
            hasMax = probe.HasMaximize;
        }
        else
        {
            usingDwmFallback = true;
            // Windows whose caption buttons are drawn by DWM (e.g. File Explorer) don't answer
            // WM_NCHITTEST with button codes, but DWM knows where it drew them.
            if ((style & WS_SYSMENU) == 0) return null;
            if (DwmGetWindowAttribute(hwnd, DWMWA_CAPTION_BUTTON_BOUNDS, out RECT b, Marshal.SizeOf<RECT>()) != 0) return null;
            if (b.Width < 20 * scale || b.Height < 10 * scale) return null;
            if (!GetWindowRect(hwnd, out RECT wr)) return null;
            cover = new RECT(wr.Left + b.Left, wr.Top + b.Top, wr.Left + b.Right, wr.Top + b.Bottom);
            int topOffset = GetCaptionTopOffset(hwnd, dpi, maximized, wr, b, scale);
            cover.Top += topOffset;
            cover.Bottom += topOffset;
            hasMin = hasMax = (style & (WS_MINIMIZEBOX | WS_MAXIMIZEBOX)) != 0;
        }

        if (!usingDwmFallback)
        {
            // Stay inside the visible frame and leave the 1px window border alone.
            int border = maximized ? 0 : 1;
            cover.Top = Math.Max(cover.Top, frame.Top + border);
            cover.Right = Math.Min(cover.Right, frame.Right - border);
            cover.Left = Math.Max(cover.Left, frame.Left);
        }
        if (cover.Width < 20 * scale || cover.Height < 10 * scale || cover.Height > 90 * scale) return null;

        bool hasSysMenu = (style & WS_SYSMENU) != 0;
        bool canMin = hasMin && (!hasSysMenu || (style & WS_MINIMIZEBOX) != 0);
        bool canMax = hasMax && (!hasSysMenu || (style & WS_MAXIMIZEBOX) != 0);

        return new Geometry(frame, cover, scale, maximized, canMin, canMax,
            CloseOnly: !hasMin && !hasMax,
            Topmost: (ex & WS_EX_TOPMOST) != 0);
    }

    private int GetCaptionTopOffset(IntPtr hwnd, uint dpi, bool maximized, RECT windowRect, RECT buttonBounds, float scale)
    {
        bool hasCachedOffset = false;
        int cachedOffset = 0;
        if (captionTopOffsets.TryGetValue(hwnd, out var cached))
        {
            if (cached.Dpi == dpi && cached.Maximized == maximized)
            {
                hasCachedOffset = true;
                cachedOffset = cached.OffsetY;
            }
            else
            {
                captionTopOffsets.Remove(hwnd);
            }
        }

        if (hwnd != foreground) return hasCachedOffset ? cachedOffset : 0;

        int size = Marshal.SizeOf<TITLEBARINFOEX>();
        IntPtr infoPtr = Marshal.AllocHGlobal(size);
        try
        {
            var info = new TITLEBARINFOEX
            {
                cbSize = (uint)size,
                rgstate = new uint[CCHILDREN_TITLEBAR + 1],
                rgrect = new RECT[CCHILDREN_TITLEBAR + 1],
            };
            Marshal.StructureToPtr(info, infoPtr, fDeleteOld: false);
            IntPtr sent = SendMessageTimeout(hwnd, WM_GETTITLEBARINFOEX, IntPtr.Zero, infoPtr,
                SMTO_ABORTIFHUNG, 50, out _);
            if (sent != IntPtr.Zero)
            {
                var result = Marshal.PtrToStructure<TITLEBARINFOEX>(infoPtr);
                const int minimizeButtonIndex = 2;
                if (result.rgstate is { Length: > minimizeButtonIndex } &&
                    result.rgrect is { Length: > minimizeButtonIndex })
                {
                    RECT minimizeButton = result.rgrect[minimizeButtonIndex];
                    uint unavailableStates = STATE_SYSTEM_INVISIBLE | STATE_SYSTEM_OFFSCREEN |
                        STATE_SYSTEM_UNAVAILABLE;
                    bool withinWindow = !minimizeButton.IsEmpty &&
                        minimizeButton.Left >= windowRect.Left &&
                        minimizeButton.Top >= windowRect.Top &&
                        minimizeButton.Right <= windowRect.Right &&
                        minimizeButton.Bottom <= windowRect.Bottom;
                    int offset = minimizeButton.Top - (windowRect.Top + buttonBounds.Top);
                    if (withinWindow && (result.rgstate[minimizeButtonIndex] & unavailableStates) == 0 &&
                        Math.Abs((long)offset) <= 32f * scale)
                    {
                        captionTopOffsets[hwnd] = new CaptionTopOffset(dpi, maximized, offset);
                        return offset;
                    }
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(infoPtr);
        }

        return hasCachedOffset ? cachedOffset : 0;
    }

    private static bool IsFullscreen(IntPtr hwnd, RECT frame)
    {
        var mon = Screen.FromHandle(hwnd).Bounds;
        return frame.Left <= mon.Left && frame.Top <= mon.Top && frame.Right >= mon.Right && frame.Bottom >= mon.Bottom;
    }

    private bool IsElevated(uint pid)
    {
        if (!elevatedPids.TryGetValue(pid, out bool elevated))
        {
            elevated = IsProcessElevated(pid);
            elevatedPids[pid] = elevated;
        }
        return elevated;
    }

    // ---------------------------------------------------------------- caption button discovery

    private Probe? GetProbe(IntPtr hwnd, RECT frame, uint dpi, float scale, bool maximized)
    {
        probes.TryGetValue(hwnd, out var cached);
        bool sameState = cached != null && cached.Maximized == maximized && cached.Dpi == dpi;
        if (sameState)
        {
            // Positive results stay valid; negative ones are retried now and then
            // because apps often finish building their title bar after first showing.
            // Windows that never answer (File Explorer, DWM-drawn buttons) are retried less and less often.
            if (cached!.Found || Environment.TickCount64 - cached.Time < RetryDelay(cached.Misses)) return cached;
        }
        if (moving.Contains(hwnd)) return cached is { Found: true } ? cached : null;

        var probe = RunProbe(hwnd, frame, dpi, scale, maximized);
        if (probe is { Found: false } && sameState && !cached!.Found)
            probe = probe with { Misses = cached.Misses + 1 };
        if (probe != null) probes[hwnd] = probe;
        return probe;
    }

    /// <summary>5 s, 10 s, 20 s, 40 s, then once a minute.</summary>
    private static long RetryDelay(int misses) => Math.Min(5000L << Math.Min(misses, 4), 60_000);

    /// <summary>
    /// Asks the window itself where its caption buttons are, by hit-testing along the top of
    /// the frame. Custom title bars (Chromium, VS Code, UWP, WinUI) report HTMINBUTTON /
    /// HTMAXBUTTON / HTCLOSE for Snap Layouts support, so this finds their real size.
    /// </summary>
    private static Probe? RunProbe(IntPtr hwnd, RECT frame, uint dpi, float scale, bool maximized)
    {
        long now = Environment.TickCount64;
        var notFound = new Probe(maximized, dpi, false, 0, 0, 0, false, false, now);

        // Every hit test is a cross-process round trip and buttons are dozens of pixels wide,
        // so sample every few pixels and go pixel by pixel only to pin down the edges.
        // The step is also the widest gap between two buttons that still counts as one group.
        int step = Math.Max(3, (int)(4 * scale));
        int y = frame.Top + (int)(10 * scale);
        int scanLimit = Math.Max(frame.Left, frame.Right - (int)(320 * scale));

        int left = int.MinValue, closeX = int.MinValue, miss = 0;
        bool hasMin = false, hasMax = false;
        for (int x = frame.Right - 1; x > scanLimit; x -= step)
        {
            int ht = HitTest(hwnd, x, y);
            if (ht == int.MinValue) return null; // hung or timed out: try again later
            if (IsCaptionButton(ht))
            {
                left = x;
                miss = 0;
                if (ht == HTCLOSE && closeX == int.MinValue) closeX = x;
                hasMin |= ht == HTMINBUTTON;
                hasMax |= ht == HTMAXBUTTON;
            }
            else if (left != int.MinValue && ++miss > 1)
            {
                break;
            }
        }
        if (closeX == int.MinValue) return notFound;

        // The real edges lie less than one step beyond the outermost hits.
        for (int x = left - 1, stop = Math.Max(left - step, scanLimit); x > stop; x--)
        {
            int ht = HitTest(hwnd, x, y);
            if (ht == int.MinValue) return null;
            if (!IsCaptionButton(ht)) break;
            left = x;
            hasMin |= ht == HTMINBUTTON;
            hasMax |= ht == HTMAXBUTTON;
        }
        for (int x = closeX + 1, stop = Math.Min(closeX + step, frame.Right); x < stop; x++)
        {
            int ht = HitTest(hwnd, x, y);
            if (ht == int.MinValue) return null;
            if (ht != HTCLOSE) break;
            closeX = x;
        }

        int probeX = closeX - (int)(12 * scale);
        int limit = frame.Top + (int)(90 * scale);
        int firstHit = int.MinValue, lastHit = int.MinValue;
        for (int yy = frame.Top; yy < limit; yy += step)
        {
            int ht = HitTest(hwnd, probeX, yy);
            if (ht == int.MinValue) return null;
            if (ht == HTCLOSE)
            {
                if (firstHit == int.MinValue) firstHit = yy;
                lastHit = yy;
            }
            else if (lastHit != int.MinValue) break;
        }
        if (firstHit == int.MinValue) return notFound;

        int top = firstHit;
        for (int yy = firstHit - 1, stop = Math.Max(firstHit - step, frame.Top); yy >= stop; yy--)
        {
            int ht = HitTest(hwnd, probeX, yy);
            if (ht == int.MinValue) return null;
            if (ht != HTCLOSE) break;
            top = yy;
        }

        int bottom = lastHit + 1;
        for (int yy = lastHit + 1, stop = Math.Min(lastHit + step, limit); yy < stop; yy++)
        {
            int ht = HitTest(hwnd, probeX, yy);
            if (ht == int.MinValue) return null;
            if (ht != HTCLOSE) break;
            bottom = yy + 1;
        }

        return new Probe(maximized, dpi, true, frame.Right - left, top - frame.Top,
            bottom - top, hasMin, hasMax, now);
    }

    private static bool IsCaptionButton(int ht) => ht is HTCLOSE or HTMAXBUTTON or HTMINBUTTON;

    private static int HitTest(IntPtr hwnd, int x, int y)
    {
        IntPtr ok = SendMessageTimeout(hwnd, WM_NCHITTEST, IntPtr.Zero, MakeLParam(x, y), SMTO_ABORTIFHUNG, 50, out IntPtr result);
        return ok == IntPtr.Zero ? int.MinValue : (int)result.ToInt64();
    }

    // ---------------------------------------------------------------- colour

    /// <summary>Reads the title bar colour just left of the caption buttons, if that spot is visible.</summary>
    private static Color? SampleTitleBar(IntPtr hwnd, Geometry geo)
    {
        int x = geo.Cover.Left - Math.Max(2, (int)(3 * geo.Scale)) - 1;
        int y = geo.Cover.Top + geo.Cover.Height / 3;

        IntPtr at = WindowFromPoint(new POINT(x, y));
        if (at == IntPtr.Zero || GetAncestor(at, GA_ROOT) != hwnd) return null;

        IntPtr dc = GetDC(IntPtr.Zero);
        uint c = GetPixel(dc, x, y);
        ReleaseDC(IntPtr.Zero, dc);
        if (c == CLR_INVALID) return null;
        return Color.FromArgb((int)(c & 0xFF), (int)((c >> 8) & 0xFF), (int)((c >> 16) & 0xFF));
    }

    private static Color DefaultTitleBarColor()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int light && light == 0)
                return Color.FromArgb(0x20, 0x20, 0x20);
        }
        catch { }
        return Color.FromArgb(0xF3, 0xF3, 0xF3);
    }
}
