using System.Drawing.Imaging;
using Tokra.Models;
using Tokra.UI.Controls;
using Tokra.UI.Views;
using Tokra.UI.Win32;

namespace Tokra.Tests;

internal static partial class Program
{
    private static Task TestShareCardLevelsAsync()
    {
        long[] limits = [0, 1_000_000, 5_000_000, 10_000_000, 50_000_000, 100_000_000, 150_000_000, 200_000_000];
        for (int i = 0; i < limits.Length - 1; i++)
        {
            var start = new ShareCardLevel(limits[i]);
            AssertEqual((ShareCharacter)(i + 1), start.Form, $"at threshold {limits[i]}");
            AssertEqual(limits[i + 1], start.Target, "next boundary");
            AssertEqual(0d, start.Fraction, "new level starts at 0%");
            var mid = new ShareCardLevel((limits[i] + limits[i + 1]) / 2);
            AssertEqual(.5d, mid.Fraction, "progress relative to the current band");
            var last = new ShareCardLevel(limits[i + 1] - 1);
            AssertEqual(start.Form, last.Form, "one short must not advance");
            AssertEqual(1L, last.Remaining, "one token remaining");
            AssertTrue(last.Fraction < 1 && !last.IsMax, "never show max early");
        }
        foreach (long value in new[] { 200_000_000L, 290_000_000L, long.MaxValue })
        {
            var level = new ShareCardLevel(value);
            AssertTrue(level.IsMax && level.Form == ShareCharacter.Instinct, "retain final form");
            AssertEqual(1d, level.Fraction, "capped progress");
            AssertEqual(0L, level.Remaining, "no negative distance");
            AssertEqual(value, level.Tokens, "never cap the actual usage");
        }
        return Task.CompletedTask;
    }

    private static Task TestShareCardDailyBindingAsync()
    {
        DateOnly today = DateOnly.FromDateTime(DateTime.Today);
        var usage = new TokenSnapshot(TimeRangePreset.Today, DateTimeOffset.Now, 0, 5,
            10_000_000, 20_000_000, 30_000_000, 15_000_000, 9_000_000,
            [], [], [], [], From: today, To: today);
        AssertEqual(75_000_000L, ShareCardLevel.ReadToday(usage, today), "use existing total, no double counting");
        AssertTrue(ShareCardLevel.ReadToday(usage, today.AddDays(1)) is null, "stale snapshot after midnight");
        var single = usage with { ToolFilter = ToolSource.Codex, UncachedInputTokens = 120_000_000 };
        AssertTrue(ShareCardLevel.ReadToday(single, today) is null, "ignore tool-specific totals");
        var week = usage with { Range = TimeRangePreset.Last7Days, From = today.AddDays(-6), UncachedInputTokens = 200_000_000 };
        AssertTrue(ShareCardLevel.ReadToday(week, today) is null, "ignore selected period total");
        var day = new DailyBucketSummary(today.Year * 10000 + today.Month * 100 + today.Day,
            today.ToString("yyyy-MM-dd"), 1, 500, 20, 3, 10, 2, 0, 533, 0, 0, 0);
        var withHistory = week with { Analytics = AnalyticsSummary.Empty with { DailyHistory = [day] } };
        AssertEqual(533L, ShareCardLevel.ReadToday(withHistory, today), "use today's bucket on historical startup");

        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var tip = new ThemedToolTip();
                using var view = new ShareCardPageView(tip);
                ShareCharacter Selected() => GetNonPublicField<ShareCardFormSlider>(view, "_characterBar").Selected;
                ShareCardLevel Level() => GetNonPublicField<ShareCardLevel>(view, "_level");
                view.UpdateData(usage, TokenUnitMode.Chinese);
                AssertEqual(ShareCharacter.Blue, Selected(), "automatic by default");
                var meter = GetNonPublicField<ShareCardMeter>(view, "_meter");
                var rail = GetNonPublicField<ShareCardFormSlider>(view, "_characterBar");
                AssertEqual("50", meter.AccessibilityObject.Value, "readable progress agrees with the visual bar");
                AssertEqual("5", rail.AccessibilityObject.Value, "readable selected form");
                view.UpdateData(single, TokenUnitMode.English);
                AssertEqual(ShareCharacter.Blue, Selected(), "filter and units leave daily level alone");
                view.SetCharacter(ShareCharacter.Super2);
                view.UpdateDailyUsage(usage with { UncachedInputTokens = 75_000_000 });
                AssertEqual(ShareCharacter.Super2, Selected(), "manual preview survives refresh");
                AssertEqual(ShareCharacter.Daima, Level().Form, "true level still advances");
                view.CheckDailyReset(today.AddDays(1));
                AssertEqual(ShareCharacter.Super1, Selected(), "manual preview resets at midnight");
                AssertEqual(0L, Level().Tokens, "daily level resets at midnight");
                AssertEqual("0", meter.AccessibilityObject.Value, "readable progress resets at midnight");
                AssertTrue(GetNonPublicField<PillActionButton>(view, "_automaticButton").IsActive, "automatic restored");
            }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error != null) throw error;
        return Task.CompletedTask;
    }

    private static Task TestShareCardCharactersAsync()
    {
        var forms = Enum.GetValues<ShareCharacter>().Where(c => c != ShareCharacter.None).ToArray();
        AssertEqual(7, forms.Length, "seven selectable characters");
        AssertEqual(2250, ShareCardAnimation.LoopMs, "original loop at full speed");
        Span<byte> header = stackalloc byte[8];
        for (int i = 0; i < forms.Length; i++)
        {
            var character = forms[i];
            AssertEqual(i + 1, (int)character, $"numeric shortcut for {character}");
            using var clip = typeof(ShareCardAnimation).Assembly.GetManifestResourceStream(
                $"Tokra.ShareCard.{character}.mp4") ?? throw new InvalidDataException($"Missing {character} clip");
            clip.ReadExactly(header);
            AssertTrue(header[4..].SequenceEqual("ftyp"u8), $"{character} contains an MP4");

            // Capture mode also exercises the no-codec path on Windows N.
            using var still = new ShareCardAnimation(character, animate: false);
            still.Advance(ShareCardAnimation.LoopMs);
            AssertTrue(!still.HasMotion, $"{character} frozen for capture");
            AssertEqual(PosterVideoReader.Width, still.Frame.Width, $"{character} width");
            AssertEqual(PosterVideoReader.Height, still.Frame.Height, $"{character} height");
            AssertEqual(PixelFormat.Format32bppPArgb, still.Frame.PixelFormat, $"{character} premultiplied alpha");
            AssertEqual((byte)0, still.Frame.GetPixel(0, 0).A, $"{character} transparent background");
            AssertTrue(still.Frame.GetPixel(still.Frame.Width / 2, still.Frame.Height / 2).A > 200,
                $"{character} visible foreground");
        }
        return Task.CompletedTask;
    }
}
