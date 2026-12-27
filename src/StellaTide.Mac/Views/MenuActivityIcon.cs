using System.Globalization;
using StellaTide.Application;
using StellaTide.Mac.Infrastructure.AppKit;
using static StellaTide.Mac.Infrastructure.AppKit.ObjC;
using Layout = StellaTide.Views.Controls.TaskbarActivityLayout;
using Dot = StellaTide.Views.Controls.TaskbarActivityLayout.Dot;

namespace StellaTide.Mac.Views;

internal sealed class MenuActivityIcon : IDisposable
{
    // Keep the same slot as the template icon, with one point around the Windows pattern.
    internal const int Size = 18;
    private const int FrameCount = Layout.BreathingPeriodMs * Layout.BreathingFramesPerSecond / 1000;
    private readonly nint _button;
    private readonly nint _brand;
    private readonly nint _target;
    private readonly nint _workspaceEvents;
    private readonly nint[] _frames = new nint[FrameCount];
    private nint _timer;
    private CodexTurnStatus[] _states = [];
    private int _running;
    private Dot[] _dots = [];
    private Dot[] _from = [];
    private long _moveStart;
    private bool _dark;
    private bool _motion;
    private bool _disposed;

    internal MenuActivityIcon(nint button)
    {
        _button = button;
        _brand = BrandIcon.Load(template: true);
        Send(button, "setImage:", _brand);
        var cls = NativeClass.Create("STActivityClock", "NSObject", c =>
        {
            NativeClass.Bind<NativeClass.ActionMethod>(c, "drawFrame:", (_, _, _) => Render(tick: true), "v@:@");
            NativeClass.Bind<NativeClass.ActionMethod>(c, "displayOptions:", (_, _, _) => Render(), "v@:@");
            NativeClass.Bind<NativeClass.Observer>(c, "observeValueForKeyPath:ofObject:change:context:",
                (_, _, _, _, _, _) => Render(), "v@:@@@^v");
        });
        _target = Get(cls, "new");
        _workspaceEvents = Get(Get(Class("NSWorkspace"), "sharedWorkspace"), "notificationCenter");
        ObserveAppearance(button, _target);
        ObserveDisplayOptions(_workspaceEvents, _target);
    }

    internal void Update(CodexTurnStatus[] states)
    {
        if (_disposed || _states.AsSpan().SequenceEqual(states)) return;
        var now = Environment.TickCount64;
        if (states.Length != _states.Length)
        {
            var previous = DotsAt(now);
            _dots = states.Length == 0 ? [] : Layout.Create(states.Length);
            _from = [];
            if (previous.Length != 0 && _dots.Length != 0)
            {
                var matches = Layout.Match(previous, _dots);
                _from = _dots.Select((dot, i) => matches[i] < 0
                    ? dot with { Diameter = 0 } : previous[matches[i]]).ToArray();
                _moveStart = now;
            }
        }
        _states = states;
        _running = states.Count(state => state == CodexTurnStatus.Running);
        Render();
    }

    // The panel uses blue for a running thread. On the menu bar, just as on
    // the Windows taskbar, those dots take the primary text color instead.
    internal static nint Color(nint view, CodexTurnStatus status) => status == CodexTurnStatus.Running
        ? Get(Class("NSColor"), "systemBlueColor")
        : ActivityImage.Color(Layout.Color(status, ActivityImage.Dark(view)));

    // A static copy uses the panel's appearance and the same session order as
    // the menu bar. The popover does not start a second animation clock.
    internal static nint PanelImage(nint view, CodexTurnStatus[] states) =>
        Get(ActivityImage.Create(Size, () =>
        {
            if (states.Length > Layout.MaximumDots)
            {
                ActivityImage.DrawNumber(states.Length.ToString(CultureInfo.CurrentCulture), Size, Color(view, states[0]));
                return;
            }
            int index = 0;
            foreach (var dot in Layout.Create(states.Length))
            {
                Send(Color(view, states[index++]), "setFill");
                Send(Rounded(Bounds(dot), dot.Diameter / 2), "fill");
            }
        }), "autorelease");

    private void Render(bool tick = false)
    {
        if (_disposed) return;
        try
        {
            if (!tick && !Flag(Class("NSThread"), "isMainThread"))
            {
                OnMainThread(_target, "displayOptions:");
                return;
            }
            if (!tick) ClearFrames();
            if (_states.Length == 0)
            {
                Stop();
                Send(_button, "setImage:", _brand);
                return;
            }
            if (!tick)
            {
                _dark = ActivityImage.Dark(_button);
                _motion = !Flag(Get(Class("NSWorkspace"), "sharedWorkspace"), "accessibilityDisplayShouldReduceMotion");
                if (!_motion) _from = [];
            }
            long now = Environment.TickCount64;
            var dots = DotsAt(now);
            bool wave = _motion && Layout.HasWave(_states.Length, _running);
            nint image;
            if (_from.Length != 0)
            {
                image = Get(CreateFrame(dots, now, wave), "autorelease");
            }
            else
            {
                // Cache one 2.1 s cycle, lazily. Steady running sessions cost
                // only an image swap. No clock survives a static or idle icon.
                int frame = wave ? (int)(now % Layout.BreathingPeriodMs * FrameCount / Layout.BreathingPeriodMs) : 0;
                if (_frames[frame] == 0)
                    _frames[frame] = CreateFrame(dots, frame * Layout.BreathingPeriodMs / FrameCount, wave);
                image = _frames[frame];
            }
            if (image != Get(_button, "image")) Send(_button, "setImage:", image);
            if (!wave && _from.Length == 0) Stop();
            else if (_timer == 0) _timer = ScheduleTick(_target, "drawFrame:", 1d / Layout.BreathingFramesPerSecond);
        }
        catch (Exception)
        {
            // Never unwind into AppKit. Preserve access to quota and the session list.
            Stop();
            _states = [];
            _dots = [];
            _from = [];
            ClearFrames();
            Send(_button, "setImage:", _brand);
            Console.Error.WriteLine("StellaTide · MAC_ACTIVITY_ICON_FAILED");
        }
    }

    private nint CreateFrame(Dot[] dots, long now, bool wave) =>
        ActivityImage.Create(Size, () => Draw(dots, now, wave));

    private Dot[] DotsAt(long now)
    {
        if (_from.Length == 0) return _dots;
        double progress = (now - _moveStart) / (double)Layout.MoveDurationMs;
        if (progress >= 1)
        {
            _from = [];
            return _dots;
        }
        // Match the WPF cubic motion and sine resize, including interrupted transitions.
        var result = new Dot[_dots.Length];
        var shift = 1 - Math.Pow(1 - progress, 3);
        var grow = (1 - Math.Cos(Math.PI * progress)) / 2;
        for (int i = 0; i < result.Length; i++)
        {
            var start = _from[i];
            var target = _dots[i];
            var x = start.Position.X + (target.Position.X - start.Position.X) * shift;
            var y = start.Position.Y + (target.Position.Y - start.Position.Y) * shift;
            result[i] = new(new(x, y), start.Diameter + (target.Diameter - start.Diameter) * grow, target.Ring);
        }
        return result;
    }

    private void Draw(Dot[] dots, long now, bool wave)
    {
        if (_states.Length > Layout.MaximumDots)
        {
            var color = ActivityImage.Color(Layout.Color(_states[0], _dark), wave ? Opacity(now, 0, _running) : 1);
            ActivityImage.DrawNumber(_states.Length.ToString(CultureInfo.CurrentCulture), Size, color);
            return;
        }
        int runningIndex = 0;
        for (int i = 0; i < dots.Length; ++i)
        {
            var status = _states[i];
            double opacity = wave && status == CodexTurnStatus.Running ? Opacity(now, runningIndex++, _running) : 1;
            var dot = dots[i];
            if (dot.Diameter <= 0) continue;
            Send(ActivityImage.Color(Layout.Color(status, _dark), opacity), "setFill");
            Send(Rounded(Bounds(dot), dot.Diameter / 2), "fill");
        }
    }

    internal static Rect Bounds(Dot dot)
    {
        // Bitmap drawing starts at the bottom left. Keep the first spoke at the top.
        double inset = (Size - Layout.Size - dot.Diameter) / 2;
        return new Rect(inset + dot.Position.X, inset + Layout.Size - dot.Position.Y, dot.Diameter, dot.Diameter);
    }

    internal static double Opacity(long now, int index, int running)
    {
        long phase = Layout.WavePhase(now, index, running);
        return Layout.MinimumOpacity + (1 - Layout.MinimumOpacity) * (1 + Math.Cos(Math.Tau * phase / Layout.BreathingPeriodMs)) / 2;
    }

    private void Stop()
    {
        if (_timer == 0) return;
        Send(_timer, "invalidate");
        _timer = 0;
    }

    private void ClearFrames()
    {
        foreach (var image in _frames)
            if (image != 0) Send(image, "release");
        Array.Clear(_frames);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        Send(_workspaceEvents, "removeObserver:", _target);
        Send(_button, "removeObserver:forKeyPath:", _target, Str("effectiveAppearance"));
        ClearFrames();
        Send(_target, "release");
        Send(_brand, "release");
    }
}
