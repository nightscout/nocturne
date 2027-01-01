using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Drawing;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;
using Theme = Nocturne.Tv.Core.Drawing.Theme;

namespace Nocturne.Tv;

/// <summary>
/// A movement on the screen. Whoever started it ends it, also once it is over: the library is still busy with an
/// animation while it tells that.
/// </summary>
internal sealed class Transition : IDisposable
{
    private readonly Animation _animation;
    private readonly Action _after;

    private Transition(int milliseconds, Action<Animation> add, Action after)
    {
        (_animation, _after) = (new Animation(milliseconds), after);
        add(_animation);
        _animation.Finished += (_, _) => IsOver = true;
        _animation.Play();
    }

    public bool IsOver { get; private set; }

    /// <summary>Brings <paramref name="view"/> up over what is under it.</summary>
    public static Transition FadeIn(View view, int milliseconds, Action after)
    {
        view.Opacity = 0;
        return new Transition(milliseconds, a => a.AnimateTo(view, "Opacity", 1f, Ease(AlphaFunction.BuiltinFunctions.EaseInOut)), () =>
        {
            view.Opacity = 1;
            after();
        });
    }

    /// <summary>A new glucose: a soft light over its field, which takes its time to go, and a ring that leaves its dot once.</summary>
    /// <param name="on">What to draw it on.</param>
    /// <param name="arrivals">What each field stands for and where it is, with the place of the dot when it is shown.</param>
    /// <param name="theme">The colors.</param>
    public static Transition Arrive(View on, IReadOnlyList<(GlucoseField Field, int Top, int Height, Place? Newest)> arrivals, Theme theme)
    {
        const int Whole = 6000;
        const int LightUp = 900;
        const int RingFrom = 300;
        const int RingTo = 1900;
        const int RingSize = 28;
        var views = new List<View>();
        return new Transition(Whole, a =>
        {
            foreach (var (field, top, height, newest) in arrivals)
            {
                var light = Look.Box(GlucoseView.FieldLeft, top, GlucoseView.FieldWidth, height, Look.Of(theme.OnField(field)), GlucoseView.Radius);
                light.Opacity = 0;
                a.AnimateTo(light, "Opacity", 0.14f, 0, LightUp, Ease(AlphaFunction.BuiltinFunctions.EaseOut));
                a.AnimateTo(light, "Opacity", 0f, LightUp, Whole, Ease(AlphaFunction.BuiltinFunctions.EaseOut));
                views.Add(light);
                if (newest is not { } place)
                    continue;
                var ring = Look.Box(
                    (int)place.X - (RingSize / 2), (int)place.Y - (RingSize / 2), RingSize, RingSize, Look.Of(theme.Newest(field)), RingSize / 2f);
                ring.Opacity = 0;
                a.AnimateTo(ring, "Opacity", 0.45f, 0, RingFrom, Ease(AlphaFunction.BuiltinFunctions.Linear));
                a.AnimateTo(ring, "Opacity", 0f, RingFrom, RingTo, Ease(AlphaFunction.BuiltinFunctions.EaseOut));
                a.AnimateTo(ring, "Scale", new Vector3(3.2f, 3.2f, 1), RingFrom, RingTo, Ease(AlphaFunction.BuiltinFunctions.EaseOut));
                views.Add(ring);
            }

            foreach (var view in views)
                on.Add(view);
        }, () =>
        {
            foreach (var view in views)
            {
                on.Remove(view);
                view.Dispose();
            }
        });
    }

    /// <summary>Ends it, with everything where it is at its end.</summary>
    public void Dispose()
    {
        _animation.Stop();
        _animation.Dispose();
        _after();
    }

    private static AlphaFunction Ease(AlphaFunction.BuiltinFunctions function) => new(function);
}
