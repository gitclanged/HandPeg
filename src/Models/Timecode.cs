using System.Globalization;

namespace HandPegApp.Models;

/// <summary>
/// HH:MM:SS:FF timecodes, where FF counts whole frames into the second at the source's frame rate.
/// </summary>
public static class Timecode
{
    /// <summary>Highest value FF can take: frames 0 to this fit in one second.</summary>
    public static int MaxFrame(double frameRate) => Math.Max((int)Math.Ceiling(frameRate) - 1, 0);

    /// <summary>
    /// TotalSeconds = (HH * 3600) + (MM * 60) + SS + (FF / frame rate).
    /// </summary>
    public static bool TryParse(string text, double frameRate, out double seconds, out string error)
    {
        seconds = 0;
        error = "";

        var parts = text.Trim().Split(':');
        var values = new int[4];
        if (parts.Length != 4 || !parts.Select((p, i) => int.TryParse(p, out values[i]) && values[i] >= 0).All(ok => ok))
        {
            error = "Use the form HH:MM:SS:FF, for example 00:01:30:12.";
            return false;
        }

        var (hours, minutes, wholeSeconds, frames) = (values[0], values[1], values[2], values[3]);
        if (minutes > 59 || wholeSeconds > 59)
        {
            error = "Minutes and seconds go up to 59.";
            return false;
        }

        if (frames > MaxFrame(frameRate))
        {
            error = $"The frame number goes up to {MaxFrame(frameRate)} at this frame rate.";
            return false;
        }

        seconds = hours * 3600 + minutes * 60 + wholeSeconds + frames / frameRate;
        return true;
    }

    public static string Format(double seconds, double frameRate)
    {
        seconds = Math.Max(seconds, 0);
        var whole = (long)Math.Floor(seconds);

        // Rounded to the nearest frame: timestamps are rarely exact multiples of the frame duration.
        var frames = (int)Math.Round((seconds - whole) * frameRate);
        if (frames > MaxFrame(frameRate))
        {
            frames = 0;
            whole++;
        }

        // Single-allocation formatting via Span<char> (avoids intermediate frames.ToString() string on every 60 Hz tick).
        var digits = MaxFrame(frameRate) switch { < 100 => 2, < 1000 => 3, _ => 4 };
        var hours = whole / 3600;
        var hourDigits = hours < 100 ? 2 : hours < 1000 ? 3 : hours < 10000 ? 4 : (int)Math.Floor(Math.Log10(hours)) + 1;
        return string.Create(hourDigits + 7 + digits, (hours, (int)(whole / 60 % 60), (int)(whole % 60), frames, hourDigits, digits), static (span, state) =>
        {
            WritePadded(span[..state.hourDigits], state.hours);
            var pos = state.hourDigits;
            span[pos++] = ':';
            WriteTwo(span, pos, state.Item2);
            pos += 2;
            span[pos++] = ':';
            WriteTwo(span, pos, state.Item3);
            pos += 2;
            span[pos++] = ':';
            WritePadded(span[pos..], state.frames);
        });
    }

    private static void WriteTwo(Span<char> span, int offset, int value)
    {
        span[offset] = (char)('0' + value / 10);
        span[offset + 1] = (char)('0' + value % 10);
    }

    private static void WritePadded(Span<char> dest, long value)
    {
        for (var i = dest.Length - 1; i >= 0; i--)
        {
            dest[i] = (char)('0' + value % 10);
            value /= 10;
        }
    }

    /// <summary>
    /// FF digit count: enough for the highest frame number, minimum two (above 100 fps always three, e.g. 00:32:01:059), so width is stable.
    /// </summary>
    public static string FrameDigits(double frameRate) => MaxFrame(frameRate) switch
    {
        >= 1000 => "D4",
        >= 100 => "D3",
        _ => "D2",
    };
}
