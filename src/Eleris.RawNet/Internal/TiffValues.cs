using System.Globalization;

namespace Eleris.RawNet.Internal;

/// <summary>Reading helpers shared by the structure readers of the formats that are TIFF based.</summary>
internal static class TiffValues
{
    // The previews, largest first, each place once (a preview can be listed by several directories).
    internal static ByteRange[] LargestFirst(List<ByteRange> previews)
    {
        previews.Sort(static (a, b) => b.Length != a.Length ? b.Length.CompareTo(a.Length) : a.Offset.CompareTo(b.Offset));
        int kept = 0;
        for (int i = 0; i < previews.Count; i++)
        {
            if (kept == 0 || previews[i] != previews[kept - 1])
            {
                previews[kept++] = previews[i];
            }
        }

        if (kept == 0)
        {
            return [];
        }

        var result = new ByteRange[kept];
        previews.CopyTo(0, result, 0, kept);
        return result;
    }

    internal static long? Integer(TiffReader reader, Ifd directory, ushort tag) =>
        directory.TryGet(tag, out IfdEntry entry) && reader.TryReadInteger(entry, 0, out long value) ? value : null;

    internal static string? Text(TiffReader reader, Ifd? directory, ushort tag)
    {
        if (directory is null || !directory.TryGet(tag, out IfdEntry entry))
        {
            return null;
        }

        string? text = reader.ReadText(entry);
        return string.IsNullOrEmpty(text) ? null : text;
    }

    internal static double? Rational(TiffReader reader, Ifd? directory, ushort tag) =>
        directory is not null && directory.TryGet(tag, out IfdEntry entry) && reader.TryReadRational(entry, 0, out double value) && double.IsFinite(value) && value > 0 ? value : null;

    internal static DateTime? ParseDateTime(string? text)
    {
        if (text is null || text.Length < 19)
        {
            return null;
        }

        return DateTime.TryParseExact(text.AsSpan(0, 19), "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime value) ? value : null;
    }

    internal static TimeSpan? ParseOffset(string? text)
    {
        // "+01:00" or "-05:30".
        if (text is not { Length: 6 } || (text[0] != '+' && text[0] != '-') || text[3] != ':'
            || !int.TryParse(text.AsSpan(1, 2), NumberStyles.None, CultureInfo.InvariantCulture, out int hours)
            || !int.TryParse(text.AsSpan(4, 2), NumberStyles.None, CultureInfo.InvariantCulture, out int minutes)
            || hours > 14 || minutes > 59)
        {
            return null;
        }

        var offset = new TimeSpan(hours, minutes, 0);
        return text[0] == '-' ? -offset : offset;
    }

    /// <summary>
    /// Maps the colours of a 2 x 2 pattern, in reading order (0 red, 1 green, 2 blue), to a named pattern; any other
    /// combination is <see cref="CfaPattern.Unknown"/>.
    /// </summary>
    internal static CfaPattern NamedPattern(int c0, int c1, int c2, int c3) => (c0, c1, c2, c3) switch
    {
        (0, 1, 1, 2) => CfaPattern.Rggb,
        (1, 0, 2, 1) => CfaPattern.Grbg,
        (1, 2, 0, 1) => CfaPattern.Gbrg,
        (2, 1, 1, 0) => CfaPattern.Bggr,
        _ => CfaPattern.Unknown,
    };
}
