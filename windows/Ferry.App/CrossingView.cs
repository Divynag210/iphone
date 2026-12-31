using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using Ferry.Core;

namespace Ferry.Desktop;

/// <summary>
/// The picture at the top: a phone and a PC on two quays with a small ferry between them.
/// A cable lies under the water when the USB cable is in use, waves of signal show Wi-Fi,
/// and the ferry's position is the progress of the running transfer.
/// ios/Ferry/UI/CrossingView.swift draws the same scene.
/// </summary>
public sealed class CrossingView : FrameworkElement
{
    const double Water = 56, Left = 206, Right = 236; // Height of the water, widths of the quays.

    public static readonly DependencyProperty KindProperty = Register(nameof(Kind), LinkKind.None);
    public static readonly DependencyProperty IsMovingProperty = Register(nameof(IsMoving), false);
    public static readonly DependencyProperty ToPhoneProperty = Register(nameof(ToPhone), false);
    public static readonly DependencyProperty ProgressProperty = Register(nameof(Progress), 0.0);

    public LinkKind Kind { get => (LinkKind)GetValue(KindProperty); set => SetValue(KindProperty, value); }
    public bool IsMoving { get => (bool)GetValue(IsMovingProperty); set => SetValue(IsMovingProperty, value); }
    public bool ToPhone { get => (bool)GetValue(ToPhoneProperty); set => SetValue(ToPhoneProperty, value); }
    public double Progress { get => (double)GetValue(ProgressProperty); set => SetValue(ProgressProperty, value); }

    static readonly Brush Sky = Frozen(new LinearGradientBrush(Hex("#0A2F3C"), Hex("#17707E"), 90));
    static readonly Brush Glow = Frozen(new RadialGradientBrush(Color.FromArgb(70, 255, 214, 170), Color.FromArgb(0, 255, 214, 170)));
    static readonly Brush WaveBack = Solid("#1F8793"), WaveMid = Solid("#D9176F7D"), WaveFront = Solid("#E60E5563");
    static readonly Brush Quay = Solid("#08242E"), Body = Solid("#0B2B37"), Screen = Solid("#123F4D"), White = Solid("#F6FBFB");
    static readonly Brush Coral = Solid("#F2643A"), CoralDark = Solid("#CF4B25"), Sand = Solid("#F8DDA8"), Mint = Solid("#9ADBD6"), Teal = Solid("#2F9BA6");
    static readonly Brush[] Cargo = [Sand, Mint, White, Coral, Teal];
    static readonly Pen Outline = Line(White, 2), QuayEdge = Line(Solid("#3FA3AE"), 2), CableLine = Line(White, 3);
    static readonly Geometry Hull = Geometry.Parse("M-44,-10 L46,-10 C41,4 35,10 26,10 L-32,10 C-39,10 -43,2 -44,-10 Z");

    readonly Stopwatch _clock = Stopwatch.StartNew();
    double _time, _boat;
    bool _animating;

    public CrossingView()
    {
        ClipToBounds = true;
        IsVisibleChanged += (_, _) => Animate(IsVisible);
        Unloaded += (_, _) => Animate(false);
    }

    void Animate(bool on)
    {
        on &= SystemParameters.ClientAreaAnimation; // People who turned animations off get a still picture.
        if (on == _animating) return;
        _animating = on;
        if (on) CompositionTarget.Rendering += OnFrame;
        else CompositionTarget.Rendering -= OnFrame;
    }

    void OnFrame(object? sender, EventArgs e)
    {
        double now = _clock.Elapsed.TotalSeconds, passed = now - _time;
        if (passed < (IsMoving ? 0.015 : 0.032)) return; // Half the frames are plenty while nothing moves.
        if (Window.GetWindow(this)?.WindowState == WindowState.Minimized) return;
        _time = now;
        _boat += (BoatGoal - _boat) * (1 - Math.Exp(-Math.Min(passed, 0.1) * 2.5));
        InvalidateVisual();
    }

    double BoatGoal => IsMoving ? (ToPhone ? 1 - Progress : Progress) : _boat < 0.5 ? 0 : 1;

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight, water = h - Water;
        if (w < Left + Right) return;
        if (!_animating) _boat = BoatGoal;
        double phoneX = Left / 2, pcX = w - Right / 2;

        dc.DrawRectangle(Sky, null, new Rect(0, 0, w, h));
        dc.DrawEllipse(Glow, null, new Point(w / 2, water + 10), w * 0.36, h * 0.6);

        dc.DrawGeometry(WaveBack, null, Wave(w, h, water, 5, 230, 0.07, 0));
        DrawQuays(dc, w, h, water);
        if (Kind == LinkKind.Cable) DrawCable(dc, w, water, phoneX, pcX);
        else if (Kind == LinkKind.None) DrawRoute(dc, w, water);
        DrawBoat(dc, w, water);
        dc.DrawGeometry(WaveMid, null, Between(Wave(w, h, water + 12, 4, 180, -0.09, 1.3), w, h));
        dc.DrawGeometry(WaveFront, null, Between(Wave(w, h, water + 27, 4, 260, 0.11, 2.1), w, h));

        if (Kind == LinkKind.Cable) DrawSubmerged(dc, w, water);

        DrawPhone(dc, phoneX, water - 4);
        DrawPc(dc, pcX, water - 4);
        if (Kind == LinkKind.Wifi)
        {
            DrawSignal(dc, new Point(phoneX + 36, water - 88), 1);
            DrawSignal(dc, new Point(pcX - 80, water - 88), -1);
        }
    }

    double Swell(double x, double amplitude, double length, double speed, double phase) =>
        amplitude * (Math.Sin((x / length + _time * speed) * Math.Tau + phase) + 0.4 * Math.Sin((x / length * 2.3 - _time * speed) * Math.Tau));

    Geometry Wave(double w, double h, double top, double amplitude, double length, double speed, double phase)
    {
        var shape = new StreamGeometry();
        using (var g = shape.Open())
        {
            g.BeginFigure(new Point(0, h), true, true);
            for (double x = 0; x <= w + 8; x += 8) g.LineTo(new Point(x, top + Swell(x, amplitude, length, speed, phase)), false, false);
            g.LineTo(new Point(w + 8, h), false, false);
        }
        shape.Freeze();
        return shape;
    }

    /// <summary>The nearer waves stay between the quays.</summary>
    static Geometry Between(Geometry wave, double w, double h) =>
        new CombinedGeometry(GeometryCombineMode.Intersect, wave, new RectangleGeometry(new Rect(Left, 0, Math.Max(0, w - Left - Right), h)));

    static void DrawQuays(DrawingContext dc, double w, double h, double water)
    {
        dc.DrawRoundedRectangle(Quay, null, new Rect(-20, water - 4, Left + 20, h), 10, 10);
        dc.DrawRoundedRectangle(Quay, null, new Rect(w - Right, water - 4, Right + 20, h), 10, 10);
        dc.DrawLine(QuayEdge, new Point(0, water - 4), new Point(Left - 10, water - 4));
        dc.DrawLine(QuayEdge, new Point(w - Right + 10, water - 4), new Point(w, water - 4));
    }

    void DrawCable(DrawingContext dc, double w, double water, double phoneX, double pcX)
    {
        var path = new StreamGeometry();
        using (var g = path.Open())
        {
            g.BeginFigure(new Point(phoneX + 28, water - 14), false, false);
            g.BezierTo(new Point(phoneX + 70, water - 14), new Point(Left - 6, water - 20), new Point(Left + 8, water + 6), true, true);
            g.BezierTo(new Point(Left + 22, water + 34), new Point(Left + 50, water + 34), new Point(Left + 80, water + 34), true, true);
            g.LineTo(new Point(w - Right - 80, water + 34), true, true);
            g.BezierTo(new Point(w - Right - 50, water + 34), new Point(w - Right - 22, water + 34), new Point(w - Right - 8, water + 6), true, true);
            g.BezierTo(new Point(w - Right + 6, water - 20), new Point(pcX - 60, water - 10), new Point(pcX - 34, water - 10), true, true);
        }
        dc.DrawGeometry(null, CableLine, path);
        dc.DrawRoundedRectangle(White, null, new Rect(phoneX + 26, water - 19, 12, 10), 2, 2);
    }

    void DrawSubmerged(DrawingContext dc, double w, double water)
    {
        dc.PushOpacity(0.4);
        dc.DrawLine(CableLine, new Point(Left + 70, water + 34), new Point(w - Right - 70, water + 34));
        dc.Pop();
        if (!IsMoving) return;
        // Little packets run along the cable while something is being copied.
        double from = Left + 60, span = w - Left - Right - 120;
        for (int i = 0; i < 6; i++)
        {
            double at = (_time * 0.35 + i / 6.0) % 1;
            double x = from + span * (ToPhone ? 1 - at : at);
            dc.PushOpacity(Math.Sin(at * Math.PI));
            dc.DrawRoundedRectangle(Cargo[i % 3], null, new Rect(x - 6, water + 30, 12, 8), 3, 3);
            dc.Pop();
        }
    }

    void DrawRoute(DrawingContext dc, double w, double water)
    {
        dc.PushOpacity(0.35);
        for (double x = Left + 24; x < w - Right - 16; x += 18) dc.DrawEllipse(White, null, new Point(x, water + 8 + Swell(x, 5, 230, 0.07, 0)), 1.7, 1.7);
        dc.Pop();
    }

    void DrawSignal(DrawingContext dc, Point at, int direction)
    {
        for (int i = 0; i < 3; i++)
        {
            double r = 10 + i * 9;
            dc.PushOpacity(_animating ? 0.3 + 0.7 * Math.Max(0, Math.Sin(_time * 3 - i * 0.9)) : 0.8);
            var arc = new StreamGeometry();
            using (var g = arc.Open())
            {
                g.BeginFigure(new Point(at.X + direction * r * 0.7, at.Y - r * 0.7), false, false);
                g.ArcTo(new Point(at.X + direction * r * 0.7, at.Y + r * 0.7), new Size(r, r), 0, false, direction > 0 ? SweepDirection.Clockwise : SweepDirection.Counterclockwise, true, false);
            }
            dc.DrawGeometry(null, CableLine, arc);
            dc.Pop();
        }
    }

    void DrawBoat(DrawingContext dc, double w, double water)
    {
        double from = Left + 62, to = w - Right - 62, x = from + (to - from) * _boat;
        double y = water + 4 + Swell(x, 5, 230, 0.07, 0), tilt = (Swell(x + 20, 5, 230, 0.07, 0) - Swell(x - 20, 5, 230, 0.07, 0)) * 0.8;
        bool toLeft = IsMoving ? ToPhone : _boat > 0.5;
        dc.PushTransform(new TranslateTransform(x, y));
        dc.PushTransform(new RotateTransform(tilt));
        dc.PushTransform(new ScaleTransform(toLeft ? -1 : 1, 1));

        if (IsMoving && _animating)
            for (int i = 0; i < 3; i++)
            {
                double age = (_time * 0.6 + i / 3.0) % 1;
                dc.PushOpacity(0.35 * (1 - age));
                dc.DrawEllipse(White, null, new Point(2 - age * 26, -40 - age * 16), 3 + age * 5, 3 + age * 5);
                dc.Pop();
            }
        dc.DrawRoundedRectangle(Teal, null, new Rect(-2, -36, 8, 26), 2, 2);
        dc.DrawRectangle(White, null, new Rect(-2, -31, 8, 4));
        dc.DrawRoundedRectangle(White, null, new Rect(9, -26, 26, 17), 3, 3);
        dc.DrawRoundedRectangle(White, null, new Rect(16, -34, 14, 11), 3, 3);
        dc.DrawRectangle(Body, null, new Rect(20, -31, 8, 4));
        for (int i = 0; i < 3; i++) dc.DrawEllipse(Body, null, new Point(15 + i * 7, -17), 2, 2);
        if (IsMoving)
            for (int i = 0; i < 5; i++) dc.DrawRoundedRectangle(Cargo[(i + 1) % 3], null, new Rect(-38 + i % 3 * 12 + i / 3 * 6, -21 - i / 3 * 12, 11, 11), 2, 2);
        dc.DrawGeometry(Coral, null, Hull);
        dc.DrawRectangle(CoralDark, null, new Rect(-42, -3, 84, 3));
        dc.Pop(); dc.Pop(); dc.Pop();
    }

    void DrawPhone(DrawingContext dc, double x, double ground)
    {
        var body = new Rect(x - 28, ground - 112, 56, 112);
        dc.DrawRoundedRectangle(Body, Outline, body, 13, 13);
        dc.DrawRoundedRectangle(Screen, null, new Rect(body.X + 5, body.Y + 5, 46, 102), 8, 8);
        dc.PushOpacity(Kind == LinkKind.None ? 0.35 : 1);
        for (int i = 0; i < 15; i++)
            dc.DrawRoundedRectangle(Cargo[(i * 7 + i / 4) % 5], null, new Rect(body.X + 8 + i % 3 * 14, body.Y + 20 + i / 3 * 14, 12, 12), 2.5, 2.5);
        dc.Pop();
        dc.DrawRoundedRectangle(Body, null, new Rect(x - 8, body.Y + 9, 16, 5), 2.5, 2.5);
        dc.DrawRoundedRectangle(White, null, new Rect(x - 9, body.Bottom - 10, 18, 2), 1, 1);
    }

    void DrawPc(DrawingContext dc, double x, double ground)
    {
        dc.DrawRectangle(White, null, new Rect(x - 9, ground - 20, 18, 18));
        dc.DrawRoundedRectangle(White, null, new Rect(x - 32, ground - 5, 64, 5), 2, 2);
        var body = new Rect(x - 72, ground - 112, 144, 94);
        dc.DrawRoundedRectangle(Body, Outline, body, 9, 9);
        var screen = new Rect(body.X + 6, body.Y + 6, 132, 82);
        dc.DrawRoundedRectangle(Screen, null, screen, 5, 5);
        dc.DrawRoundedRectangle(Teal, null, new Rect(screen.X, screen.Y, screen.Width, 10), 4, 4);
        dc.PushOpacity(Kind == LinkKind.None ? 0.35 : 1);
        for (int i = 0; i < 12; i++)
            dc.DrawRoundedRectangle(Cargo[(i * 3 + i / 5) % 5], null, new Rect(screen.X + 9 + i % 6 * 20, screen.Y + 20 + i / 6 * 28, 15, 20), 2.5, 2.5);
        dc.Pop();
    }

    static DependencyProperty Register<T>(string name, T initial) => DependencyProperty.Register(
        name, typeof(T), typeof(CrossingView), new FrameworkPropertyMetadata(initial, FrameworkPropertyMetadataOptions.AffectsRender));

    static Color Hex(string hex) => (Color)ColorConverter.ConvertFromString(hex);
    static Brush Solid(string hex) => Frozen(new SolidColorBrush(Hex(hex)));
    static Pen Line(Brush brush, double width) => Frozen(new Pen(brush, width) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });
    static T Frozen<T>(T value) where T : Freezable { value.Freeze(); return value; }
}
