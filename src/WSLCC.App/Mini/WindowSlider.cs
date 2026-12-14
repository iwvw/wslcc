using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Windows.Graphics;

namespace WSLCC.App.Mini;

internal enum SlideDirection
{
    BottomUp,
    RightToLeft,
}

internal static class SlideMath
{
    public const int Overshoot = 20;

    public static RectInt32 Hidden(RectInt32 target, SlideDirection direction) => direction switch
    {
        SlideDirection.BottomUp => new RectInt32(
            target.X, target.Y + target.Height + Overshoot, target.Width, target.Height),
        SlideDirection.RightToLeft => new RectInt32(
            target.X + target.Width + Overshoot, target.Y, target.Width, target.Height),
        _ => target,
    };

    public static double EaseOutCubic(double t)
    {
        double inv = 1 - t;
        return 1 - inv * inv * inv;
    }

    public static double EaseInQuad(double t) => t * t;
}

internal sealed class WindowSlider : IDisposable
{
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_NOOWNERZORDER = 0x0200;
    private const uint SWP_NOSENDCHANGING = 0x0400;
    private const uint SWP_ASYNCWINDOWPOS = 0x4000;

    private const int MinDurationMs = 140;

    private readonly IntPtr _hwnd;
    private readonly DispatcherQueue _dispatcher;
    private readonly object _gate = new();
    private readonly AutoResetEvent _signal = new(false);
    private readonly Thread _worker;

    private RectInt32 _to;
    private int _durationMs;
    private bool _easeIn;
    private Action? _onCompleted;
    private int _generation;
    private volatile bool _hasRequest;
    private volatile bool _disposed;

    public WindowSlider(IntPtr hwnd, DispatcherQueue dispatcher)
    {
        _hwnd = hwnd;
        _dispatcher = dispatcher;
        _worker = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = "WSLCC.MiniSlide",
        };
        _worker.Start();
    }

    public bool IsRunning => _hasRequest;

    public void Animate(RectInt32 to, int durationMs, bool easeIn, Action? onCompleted)
    {
        lock (_gate)
        {
            _generation++;
            _to = to;
            _durationMs = durationMs <= 0 ? 0 : Math.Max(MinDurationMs, durationMs);
            _easeIn = easeIn;
            _onCompleted = onCompleted;
            _hasRequest = true;
        }
        _signal.Set();
    }

    public void Cancel()
    {
        lock (_gate)
        {
            _generation++;
            _hasRequest = false;
            _onCompleted = null;
        }
        _signal.Set();
    }

    public void Dispose()
    {
        _disposed = true;
        _signal.Set();
        _worker.Join(500);
        _signal.Dispose();
    }

    private void WorkerLoop()
    {
        while (!_disposed)
        {
            if (!_hasRequest)
            {
                _signal.WaitOne(250);
                continue;
            }

            RectInt32 to;
            int durationMs;
            int generation;
            bool easeIn;
            Action? onCompleted;

            lock (_gate)
            {
                if (!_hasRequest || _disposed) continue;
                to = _to;
                durationMs = _durationMs;
                easeIn = _easeIn;
                generation = _generation;
                onCompleted = _onCompleted;
            }

            bool finished = RunAnimation(generation, to, durationMs, easeIn);

            if (!finished)
            {
                _signal.Reset();
                continue;
            }

            lock (_gate)
            {
                if (generation != _generation) continue;
                _hasRequest = false;
                _onCompleted = null;
            }

            if (onCompleted is not null)
                _ = _dispatcher.TryEnqueue(() => onCompleted());
        }
    }

    private bool RunAnimation(int generation, RectInt32 to, int durationMs, bool easeIn)
    {
        RectInt32 from = DpiLayout.GetCurrentRect(_hwnd);
        if (from.Width <= 0 || from.Height <= 0) from = to;

        double dx = to.X - from.X;
        double dy = to.Y - from.Y;
        double dw = to.Width - from.Width;
        double dh = to.Height - from.Height;

        bool sizeFixed = dw == 0 && dh == 0;

        if (Math.Abs(dx) < 1 && Math.Abs(dy) < 1 && Math.Abs(dw) < 1 && Math.Abs(dh) < 1)
        {
            ApplyFrame(to, async: false, sizeFixed);
            return true;
        }

        if (durationMs <= 0)
        {
            ApplyFrame(to, async: false, sizeFixed);
            return true;
        }

        bool vertical = Math.Abs(dy) >= Math.Abs(dx);
        double reference = vertical
            ? to.Height + SlideMath.Overshoot
            : to.Width + SlideMath.Overshoot;

        double distance = vertical ? Math.Abs(dy) : Math.Abs(dx);
        double ratio = reference > 0 ? Math.Min(1.0, distance / reference) : 1.0;
        int effective = Math.Clamp((int)Math.Round(durationMs * ratio), MinDurationMs, durationMs);

        _ = timeBeginPeriod(1);
        try
        {
            WaitNextVSync();

            var clock = Stopwatch.StartNew();
            RectInt32 lastRect = from;

            while (true)
            {
                lock (_gate)
                {
                    if (generation != _generation || _disposed) return false;
                }

                double progress = clock.Elapsed.TotalMilliseconds / effective;
                if (progress >= 1.0)
                {
                    ApplyFrame(to, async: false, sizeFixed);
                    return true;
                }

                double eased = easeIn ? SlideMath.EaseInQuad(progress) : SlideMath.EaseOutCubic(progress);

                var rect = new RectInt32(
                    (int)Math.Round(from.X + dx * eased),
                    (int)Math.Round(from.Y + dy * eased),
                    (int)Math.Round(from.Width + dw * eased),
                    (int)Math.Round(from.Height + dh * eased));

                if (rect.X != lastRect.X || rect.Y != lastRect.Y
                    || rect.Width != lastRect.Width || rect.Height != lastRect.Height)
                {
                    ApplyFrame(rect, async: true, sizeFixed);
                    lastRect = rect;
                }

                WaitNextVSync();
            }
        }
        finally
        {
            _ = timeEndPeriod(1);
        }
    }

    private static void WaitNextVSync()
    {
        long start = Stopwatch.GetTimestamp();
        int hr = DwmFlush();
        if (hr != 0)
        {
            Thread.Sleep(4);
            return;
        }

        double elapsedMs = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
        if (elapsedMs < 1.5)
            Thread.Sleep(4);
    }

    private void ApplyFrame(RectInt32 rect, bool async, bool sizeFixed)
    {
        uint flags = SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER;
        if (async) flags |= SWP_ASYNCWINDOWPOS | SWP_NOSENDCHANGING;
        if (sizeFixed) flags |= SWP_NOSIZE;

        _ = SetWindowPos(_hwnd, IntPtr.Zero, rect.X, rect.Y, rect.Width, rect.Height, flags);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint uPeriod);
}
