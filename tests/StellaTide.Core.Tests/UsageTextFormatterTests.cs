using System.Globalization;
using StellaTide.Application;
using StellaTide.Localization;

namespace StellaTide.Tests;

[Collection("Localization")]
public sealed class UsageTextFormatterTests : IDisposable
{
    [Theory]
    [InlineData("Free", "Free")]
    [InlineData("GO", "Go")]
    [InlineData("Plus", "Plus")]
    [InlineData("  PRO  ", "Pro")]
    [InlineData("ProLite", "Pro")]
    [InlineData("team", "Business")]
    [InlineData("business", "Business")]
    [InlineData(" self_serve_business_usage_based ", "Business")]
    [InlineData("Enterprise", "Enterprise")]
    [InlineData("ENTERPRISE_CBP_USAGE_BASED", "Enterprise")]
    [InlineData("ENT26", "Enterprise")]
    [InlineData("Edu", "Edu")]
    [InlineData("unrecognized", null)]
    [InlineData(" ", null)]
    [InlineData(null, null)]
    public void CodexPlanAliasesUseOnlyKnownNames(string? plan, string? name) =>
        Assert.Equal(name, UsageTextFormatter.CodexPlanName(plan));

    [Theory]
    [InlineData("codex executable not found", "Codex CLI was not found on PATH.")]
    [InlineData("unauthorized: login required", "Run codex login, then refresh.")]
    [InlineData(
        "Codex app-server error -32603: failed to fetch codex rate limits: error sending request for url",
        "Could not reach ChatGPT to read usage. It will retry automatically.")]
    [InlineData(
        "Codex app-server error -32603: unexpected error",
        "Codex usage could not be read. Codex app-server error -32603: unexpected error")]
    public void DescribeErrorMapsCommonFailures(string input, string expected) =>
        Assert.Equal(expected, UsageTextFormatter.DescribeError(input).Format());

    [Fact]
    public void FormatResetUsesCeilingForRemainingHours()
    {
        var region = CultureInfo.GetCultureInfo("en-US");
        Strings.Current.SetCulture(region, region);
        var now = new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var reset = now.AddHours(2).AddMinutes(10);

        var result = UsageTextFormatter.FormatReset(reset, now);

        Assert.Equal($"Resets in 3h · {reset.ToString("t", region)}", result);
    }

    [Fact]
    public void FormatResetHonorsTwentyFourHourPreference()
    {
        var now = new DateTimeOffset(2030, 8, 31, 12, 0, 0, TimeSpan.Zero);
        var reset = now.AddHours(2).AddMinutes(10);

        var result = UsageTextFormatter.FormatReset(
            reset,
            now,
            TimeFormatPreference.TwentyFourHour);

        Assert.Equal("Resets in 3h · 14:10", result);
    }

    [Theory]
    [InlineData(-1, "Reset time reached · Awaiting update")]
    [InlineData(0, "Reset time reached · Awaiting update")]
    [InlineData(59, "Resets in under 1m · 12:00")]
    [InlineData(60, "Resets in 1m · 12:01")]
    [InlineData(3599, "Resets in 59m · 12:59")]
    [InlineData(3600, "Resets in 1h · 13:00")]
    [InlineData(3659, "Resets in 1h · 13:00")]
    [InlineData(3660, "Resets in 1h 1m · 13:01")]
    [InlineData(7800, "Resets in 2h 10m · 14:10")]
    [InlineData(86399, "Resets in 23h 59m · 11:59")]
    [InlineData(86400, "Resets Wed 12:00")]
    public void FormatResetWithPreciseCountdownHandlesTimeBoundaries(int secondsRemaining, string expected)
    {
        var culture = CultureInfo.GetCultureInfo("en-US");
        Strings.Current.SetCulture(culture, culture);
        var now = new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);

        var result = UsageTextFormatter.FormatReset(
            now.AddSeconds(secondsRemaining),
            now,
            TimeFormatPreference.TwentyFourHour,
            preciseCountdown: true);

        Assert.Equal(expected, result);
    }

    [Fact]
    public void CountdownReuseMatchesFormattedTextAcrossClockJumpsInBothDirections()
    {
        var reset = new DateTimeOffset(2030, 1, 8, 14, 0, 0, TimeSpan.Zero);
        var tick = TimeSpan.FromTicks(1);
        var day = TimeSpan.FromDays(1);
        var hour = TimeSpan.FromHours(1);
        var minute = TimeSpan.FromMinutes(1);
        TimeSpan[] samples = [TimeSpan.FromDays(7), day, day - tick, hour + tick, hour, hour - tick,
            minute + tick, minute, minute - tick, tick, TimeSpan.Zero];

        foreach (var (before, after) in samples.Zip(samples.Skip(1)))
        {
            var unchanged = Format(before) == Format(after);
            Assert.Equal(unchanged, UsageTextFormatter.CanReusePreciseCountdown(before, after));
            Assert.Equal(unchanged, UsageTextFormatter.CanReusePreciseCountdown(after, before));
        }

        string Format(TimeSpan remaining) => UsageTextFormatter.FormatReset(
            reset, reset - remaining, TimeFormatPreference.TwentyFourHour, preciseCountdown: true);
    }

    [Fact]
    public void FormatResetWithPreciseCountdownHonorsTwelveHourPreference()
    {
        var culture = CultureInfo.GetCultureInfo("en-US");
        Strings.Current.SetCulture(culture, culture);
        var now = new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);

        var result = UsageTextFormatter.FormatReset(
            now.AddMinutes(42),
            now,
            TimeFormatPreference.TwelveHour,
            preciseCountdown: true);

        Assert.Equal("Resets in 42m · 12:42 PM", result);
    }

    [Theory]
    [InlineData(10, "#E16D76")]
    [InlineData(25, "#DDA56D")]
    [InlineData(26, "#E7E7E7")]
    public void ColorForRemainingUsesThresholds(double remaining, string expected) =>
        Assert.Equal(expected, UsageTextFormatter.ColorForRemaining(remaining));

    public void Dispose() =>
        Strings.Current.SetCulture(CultureInfo.GetCultureInfo("en-US"));
}
