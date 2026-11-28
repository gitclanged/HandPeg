using HandPegApp.Compositor;

namespace HandPegGoldenTests;

/// <summary>
/// Pass 6.0B live RIFE scheduling (SceneRenderer.NextRifeMoment): each RIFE draw asks for the moment the clip is drawn at next, one draw
/// ahead, across frame pairs too, skipping moments on a frame (those draws show the frame itself). The plays below step a clip's media time
/// display by display and check that every RIFE draw finds the in-between asked one draw before.
/// </summary>
public static class RifeSchedule60BTests
{
    public static IEnumerable<GraphResult> All()
    {
        yield return GoldenKit.Case("rife-schedule-midpoints", "# Live RIFE asks one draw ahead across frame pairs (NextRifeMoment): slow motion consumes the in-betweens it asked for.", Midpoints);
    }

    private static void Midpoints(Action<bool, string> expect)
    {
        var half = Play(rate: 0.5, displayFps: 30, sourceFps: 30, displays: 120);
        expect(half.Draws == 60 && half.Asked == half.Draws && half.Midpoints == half.Asked && half.Consumed == half.Draws - 1,
            "0.5x at matching rates: every RIFE draw asks the next pair's midpoint and every later one consumes it");

        var quarter = Play(rate: 0.25, displayFps: 30, sourceFps: 30, displays: 240);
        expect(quarter.Draws == 180 && quarter.Asked == quarter.Draws && quarter.Consumed == quarter.Draws - 1,
            "0.25x: the in-betweens inside a pair and across into the next are asked and consumed alike");

        const double Span = 1 / 30.0;
        expect(SceneRenderer.NextRifeMoment(0.75 * Span, 0.5 * Span, 0, Span, 2 * Span) is { NextPair: true } skip && Math.Abs(skip.Phi - 0.25) < 1e-9,
            "a moment on a frame is skipped: from phase 0.75 a quarter step on asks the next pair's 0.25");

        expect(SceneRenderer.NextRifeMoment(0.5 * Span, null, 0, Span, 2 * Span) is null && SceneRenderer.NextRifeMoment(0.5 * Span, 0.75 * Span, 0, Span, 2 * Span) is null
               && SceneRenderer.NextRifeMoment(0.5 * Span, 0.5 * Span - 2 * Span, 0, Span, 2 * Span) is null,
            "no history, a seek back, or a moment past the next pair: nothing is asked");
    }

    // One clip played at `rate` x: display k shows media k / displayFps x rate, and every display notes its media time (as
    // SceneRenderer.NoteRifeMoment does). A moment on a source frame draws the frame itself (no RIFE); each RIFE draw first takes the
    // in-between asked before when it is for this pair and phase, then asks the next one.
    private static (int Draws, int Asked, int Consumed, int Midpoints) Play(double rate, double displayFps, double sourceFps, int displays)
    {
        var span = 1 / sourceFps;
        double? last = null;
        (double Pair, double Phi)? pending = null;
        var (draws, asked, consumed, midpoints) = (0, 0, 0, 0);
        for (var k = 0; k < displays; k++)
        {
            var media = k / displayFps * rate;
            var pair = Math.Floor(media / span + 1e-9) * span;
            var phi = (media - pair) / span;
            if (!(phi > 1e-3 && phi < 1))
            {
                last = media;
                continue;
            }

            draws++;
            if (pending is { } wanted && Math.Abs(wanted.Pair - pair) < 1e-9 && Math.Abs(wanted.Phi - phi) < 1e-3)
                consumed++;
            pending = null;
            if (SceneRenderer.NextRifeMoment(media, last, pair, pair + span, pair + 2 * span) is { } moment)
            {
                asked++;
                if (Math.Abs(moment.Phi - 0.5) < 1e-6)
                    midpoints++;
                pending = (moment.NextPair ? pair + span : pair, moment.Phi);
            }

            last = media;
        }

        return (draws, asked, consumed, midpoints);
    }
}
