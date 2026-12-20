namespace Jolti.Services;

/// <summary>Signal level of the existing 16-bit little-endian microphone buffer.</summary>
internal static class Pcm16AudioLevel
{
    public static double Rms(ReadOnlySpan<byte> pcm)
    {
        var count = pcm.Length / 2;
        if (count == 0) return 0;
        double squares = 0;
        for (var i = 0; i < count; i++)
        {
            var sample = (short)(pcm[i * 2] | (pcm[i * 2 + 1] << 8));
            var normalized = sample / 32768d;
            squares += normalized * normalized;
        }
        return Math.Sqrt(squares / count);
    }

    // A square-root scale makes quiet speech visible without exaggerating silence.
    public static double BarHeight(double rms) =>
        double.IsFinite(rms) ? 1 + 11 * Math.Sqrt(Math.Clamp(rms, 0, 1)) : 1;
}
