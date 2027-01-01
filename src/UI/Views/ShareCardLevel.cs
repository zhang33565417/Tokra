using System.Globalization;
using Tokra.Models;

namespace Tokra.UI.Views;

/// <summary>Presentation bands only. The total comes from the existing local usage snapshot.</summary>
internal readonly record struct ShareCardLevel
{
    private readonly record struct Band(string Name, long Start, Color Aura, Color LightInk);
    private static readonly Band[] Bands =
    [
        new("超赛一",              0, Color.FromArgb(255, 187,  55), Color.FromArgb(159,  91,   0)),
        new("超赛二",      1_000_000, Color.FromArgb(113, 199, 255), Color.FromArgb(  0, 100, 175)),
        new("超赛三",      5_000_000, Color.FromArgb(255, 218,  65), Color.FromArgb(147, 102,   0)),
        new("超赛之神",   10_000_000, Color.FromArgb(255, 113,  73), Color.FromArgb(192,  56,  25)),
        new("超赛蓝",     50_000_000, Color.FromArgb( 39, 219, 250), Color.FromArgb(  0, 112, 148)),
        new("超赛四",    100_000_000, Color.FromArgb(255, 111, 168), Color.FromArgb(181,  39, 102)),
        new("自在极意功",150_000_000, Color.FromArgb(190, 197, 255), Color.FromArgb( 83,  71, 183))
    ];

    internal const long Cap = 200_000_000;
    internal static int Count => Bands.Length;
    internal long Tokens { get; }
    internal int Index { get; }
    internal ShareCharacter Form => (ShareCharacter)(Index + 1);
    internal long Start => Bands[Index].Start;
    internal long Target => Index + 1 < Count ? Bands[Index + 1].Start : Cap;
    internal long Remaining => Math.Max(0, Target - Tokens);
    internal double Fraction => (Math.Min(Tokens, Target) - Start) / (double)(Target - Start);
    internal bool IsMax => Tokens >= Cap;
    internal string Name => Bands[Index].Name;
    internal string NextName => Index + 1 < Count ? Bands[Index + 1].Name : "满级";

    internal ShareCardLevel(long tokens)
    {
        Tokens = Math.Max(0, tokens);
        int index = 0;
        while (index + 1 < Count && Tokens >= Bands[index + 1].Start) index++;
        Index = index;
    }

    internal static string NameOf(ShareCharacter form) =>
        form == ShareCharacter.None ? "纯数据" : Bands[(int)form - 1].Name;

    internal static Color Accent(ShareCharacter form, bool light = false)
    {
        var band = Bands[(int)form - 1];
        return light ? band.LightInk : band.Aura;
    }

    internal static string RangeLabel(ShareCharacter form, TokenUnitMode units)
    {
        int i = (int)form - 1;
        long end = i + 1 < Count ? Bands[i + 1].Start : Cap;
        return $"{Format(Bands[i].Start, units)} – {Format(end, units)}";
    }

    // Keep the exact remaining amount even when just one token separates
    // two values that would normally round to the same compact label.
    internal static string Format(long tokens, TokenUnitMode units)
    {
        (long divisor, string suffix) = units == TokenUnitMode.Chinese
            ? tokens switch
            {
                >= 100_000_000 => (100_000_000L, "亿"),
                >= 10_000 => (10_000L, "万"),
                _ => (1L, "")
            }
            : tokens switch
            {
                >= 1_000_000_000 => (1_000_000_000L, "B"),
                >= 1_000_000 => (1_000_000L, "M"),
                >= 1_000 => (1_000L, "K"),
                _ => (1L, "")
            };
        decimal amount = (decimal)tokens / divisor;
        return amount.ToString("0.#########", CultureInfo.InvariantCulture) + suffix;
    }

    // A filtered or historical bill must never grant a different form. For an
    // unfiltered multi-day bill the heatmap already contains today's local bucket.
    internal static long? ReadToday(TokenSnapshot? source, DateOnly today)
    {
        if (source is null || source.ToolFilter is not null) return null;
        if (source.Range == TimeRangePreset.Today)
        {
            var day = source.To ?? DateOnly.FromDateTime(source.RefreshedAt.LocalDateTime);
            return day == today ? source.TotalTokens : null;
        }
        if (source.From == today && source.To == today) return source.TotalTokens;
        int dateKey = today.Year * 10000 + today.Month * 100 + today.Day;
        return source.Analytics?.DailyHistory.LastOrDefault(bucket => bucket.DateYmd == dateKey)?.TotalTokens;
    }
}
