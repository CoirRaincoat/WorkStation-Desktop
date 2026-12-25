using System;
using System.Text;

namespace WorkStation;

internal static class Pinyin
{
    // GB 2312 level-one Hanzi are ordered by pronunciation. Other characters and
    // alternate readings of polyphonic names can be supplied as explicit aliases.
    internal static string Initials(string name, out int[] positions)
    {
        positions = [];
        if (!name.AsSpan().ContainsAnyInRange('\u4e00', '\u9fff')) return "";
        var gb = CodePagesEncodingProvider.Instance.GetEncoding(936,
            EncoderFallback.ReplacementFallback, DecoderFallback.ReplacementFallback);
        if (gb == null) return "";
        const string letters = "ABCDEFGHJKLMNOPQRSTWXYZ";
        ReadOnlySpan<int> starts = [1601, 1637, 1833, 2078, 2274, 2302, 2433, 2594, 2787, 3106, 3212,
            3472, 3635, 3722, 3730, 3858, 4027, 4086, 4390, 4558, 4684, 4925, 5249];
        Span<byte> bytes = stackalloc byte[2];
        var result = new StringBuilder(name.Length);
        positions = new int[name.Length];
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (char.IsAsciiLetterOrDigit(c))
            {
                positions[result.Length] = i;
                result.Append(c);
                continue;
            }
            if (c is < '\u4e00' or > '\u9fff' || gb.GetBytes(name.AsSpan(i, 1), bytes) != 2 ||
                bytes[0] is < 0xb0 or > 0xd7 || bytes[1] is < 0xa1 or > 0xfe) continue;
            int code = (bytes[0] - 0xa0) * 100 + bytes[1] - 0xa0;
            if (code > 5589) continue;
            int index = starts.BinarySearch(code);
            positions[result.Length] = i;
            result.Append(letters[index >= 0 ? index : ~index - 1]);
        }
        return result.ToString();
    }
}
