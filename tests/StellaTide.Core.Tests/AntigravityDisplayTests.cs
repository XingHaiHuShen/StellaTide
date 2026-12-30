using System.Globalization;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Localization;
using StellaTide.Views.ViewModels;

namespace StellaTide.Tests;

[Collection("Localization")]
public sealed class AntigravityDisplayTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 4, 12, 10, TimeSpan.Zero);
    private static readonly SourcePreferences Pinned = new(true, true, QuotaSource.Antigravity);
    private static readonly AntigravityBucket Short = new("short", AntigravityPeriod.FiveHours, .75, null, null, false);
    private static readonly AntigravityBucket Week = new("week", AntigravityPeriod.Weekly, .25, null, null, false);

    [Fact]
    public void DefaultExpansionPrefersAnAvailableGroupIncludingZeroBalances()
    {
        var disabled = Short with { Disabled = true };
        var missing = Week with { RemainingFraction = null };
        var zero = Short with { RemainingFraction = 0 };
        var count = missing with { RemainingAmount = 0 };
        Assert.True(AntigravityDisplay.ExpandThirdParty(new([disabled, missing], [Short])));
        Assert.True(AntigravityDisplay.ExpandThirdParty(new([disabled], [zero])));
        Assert.True(AntigravityDisplay.ExpandThirdParty(new([missing], [count])));
        Assert.False(AntigravityDisplay.ExpandThirdParty(new([zero], [Week])));
        Assert.False(AntigravityDisplay.ExpandThirdParty(new([disabled, count], [Week])));
        Assert.False(AntigravityDisplay.ExpandThirdParty(new([disabled], [missing])));
        Assert.True(AntigravityDisplay.ExpandThirdParty(new([], [disabled])));
        Assert.False(AntigravityDisplay.ExpandThirdParty(null));
    }

    [Fact]
    public void OnlyAnAbsentFiveHourWindowCanBorrowTheSameGroupsWeeklyReading()
    {
        var other = Short with { Id = "other", RemainingFraction = 0 };
        var reading = new AntigravityReading(new([Week], [other]));
        Assert.Same(Week, AntigravityDisplay.Selected(reading, Pinned));
        Assert.Equal(DisplayedLimitPreference.FiveHour, Pinned.Window);
        Assert.Same(Short, AntigravityDisplay.Selected(new(new([Week, Short], [other])), Pinned));
        Assert.Null(AntigravityDisplay.Selected(new(new([], [other])), Pinned));
        Assert.Null(AntigravityDisplay.Selected(reading, Pinned.Pin(AntigravityGroup.ThirdParty,
            DisplayedLimitPreference.Weekly)));
        Assert.Null(AntigravityDisplay.Selected(reading with { Error = AntigravityError.SignedOut }, Pinned));
        Assert.Null(AntigravityDisplay.Selected(reading, SourcePreferences.Legacy));
        Assert.Null(AntigravityDisplay.Selected(new(), Pinned));
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData(0.5, null, true)]
    [InlineData(-0.1, null, false)]
    [InlineData(1.1, null, false)]
    [InlineData(double.NaN, null, false)]
    [InlineData(null, -1L, false)]
    [InlineData(0.5, 4L, false)]
    public void InvalidOrDisabledRowsStayUnknownEvenWithAValidWeek(double? fraction, long? amount, bool disabled)
    {
        var row = Short with { RemainingFraction = fraction, RemainingAmount = amount, Disabled = disabled,
            ResetsAt = Now.AddHours(1) };
        Assert.Null(AntigravityDisplay.Selected(new(new([row, Week], [])), Pinned));
        Assert.Equal("—", AntigravityDisplay.Value(row));
        Assert.Equal(Strings.Get("Usage_ResetUnavailable"),
            AntigravityDisplay.Reset(row, Now, TimeFormatPreference.Automatic));
    }

    [Fact]
    public void LowestRemainingUsesOnlyPercentagesInThePinnedGroupAndIgnoresResponseOrder()
    {
        var lowest = Pinned.Pin(AntigravityGroup.ThirdParty, DisplayedLimitPreference.MostConstrained);
        var count = Short with { RemainingFraction = null, RemainingAmount = 0 };
        var other = Short with { Id = "other", RemainingFraction = 0 };
        var tie = Short with { RemainingFraction = Week.RemainingFraction };
        Assert.Same(Week, AntigravityDisplay.Selected(new(new([other], [Short, Week])), lowest));
        Assert.Same(Week, AntigravityDisplay.Selected(new(new([other], [Week, count])), lowest));
        Assert.Same(tie, AntigravityDisplay.Selected(new(new([other], [Week, tie])), lowest));
        Assert.Same(tie, AntigravityDisplay.Selected(new(new([other], [tie, Week])), lowest));
        Assert.Null(AntigravityDisplay.Selected(new(new([other], [count, Week with { Disabled = true }])), lowest));
        Assert.Same(count, AntigravityDisplay.Selected(new(new([other], [count])), lowest with
            { Window = DisplayedLimitPreference.FiveHour }));
    }

    [Fact]
    public void PeriodPickerSeparatesTheSavedChoiceFromATemporarySubstitute()
    {
        var saved = Pinned with { Window = DisplayedLimitPreference.MostConstrained };
        var count = Short with { RemainingFraction = null, RemainingAmount = 0 };
        var single = AntigravityDisplay.Periods(new(new([count, Week], [Short])), saved);
        Assert.Equal(saved.Window, single.Saved);
        Assert.True(single.ShowPicker);
        Assert.True(single.Includes(saved.Window));
        Assert.False(single.Allows(saved.Window));
        Assert.True(single.Allows(DisplayedLimitPreference.FiveHour));
        Assert.True(single.Allows(DisplayedLimitPreference.Weekly));
        Assert.True(single.IsFallback);
        Assert.Same(Week, single.Selected);

        var both = AntigravityDisplay.Periods(new(new([Week, Short], [])), saved);
        Assert.Same(Week, both.Selected);
        Assert.True(both.Allows(saved.Window));
        Assert.False(both.IsFallback);

        var unavailable = AntigravityDisplay.Periods(new(new([count], [Week])), saved);
        Assert.Null(unavailable.Selected);
        Assert.False(unavailable.IsFallback);
        Assert.False(unavailable.Includes(DisplayedLimitPreference.Weekly));
    }

    [Fact]
    public void AWeekNeedsItsOwnFutureDeadlineAndAPercentageToShowPace()
    {
        var half = Week with { ResetsAt = Now.AddDays(3.5) };
        var pace = AntigravityDisplay.Weekly(half, Now);
        Assert.Equal(50, pace?.ReferenceRemainingPercent);
        Assert.Equal(-25, pace?.Margin);
        Assert.NotNull(AntigravityDisplay.Weekly(Week with { ResetsAt = Now.AddDays(7) }, Now));
        Assert.Null(AntigravityDisplay.Weekly(Week with { ResetsAt = Now.AddDays(7).AddTicks(1) }, Now));
        Assert.Null(AntigravityDisplay.Weekly(Week with { ResetsAt = Now }, Now));
        Assert.Null(AntigravityDisplay.Weekly(half with { Disabled = true }, Now));
        Assert.Null(AntigravityDisplay.Weekly(half with { RemainingFraction = null, RemainingAmount = 8 }, Now));
        Assert.Null(AntigravityDisplay.Weekly(Short with { ResetsAt = Now.AddHours(2) }, Now));
        Assert.Null(AntigravityDisplay.Weekly(Week, Now));
        Assert.Equal("25%", AntigravityDisplay.Value(Week));
        Assert.Equal(Strings.Get("Usage_ResetUnavailable"),
            AntigravityDisplay.Reset(Week, Now, TimeFormatPreference.Automatic));
    }

    [Theory]
    [InlineData("en-US", "0 left", "Third-party models")]
    [InlineData("zh-CN", "剩 0 次", "第三方模型共享额度")]
    public void ZeroCountsTimeAndErrorsUseTheSelectedLanguage(string language, string count, string group)
    {
        var original = Strings.Current.Culture;
        try
        {
            Strings.Current.SetCulture(CultureInfo.GetCultureInfo(language));
            Assert.Equal(group, AntigravityDisplay.GroupName(AntigravityGroup.ThirdParty));
            Assert.Equal("0%", AntigravityDisplay.Value(Short with { RemainingFraction = 0 }));
            Assert.Equal(count, AntigravityDisplay.Value(Short with { RemainingFraction = null, RemainingAmount = 0 }));
            Assert.Equal("—", AntigravityDisplay.Value(null));
            const TimeFormatPreference format = TimeFormatPreference.TwentyFourHour;
            var reset = Now.AddMinutes(37);
            Assert.Equal(Strings.Format("Usage_ResetsInMinutes", 37, TimeTextFormatter.FormatTime(reset.ToLocalTime(), format)),
                AntigravityDisplay.Reset(Short with { ResetsAt = reset }, Now, format));
            Assert.Equal(Strings.Format("Status_Updated", TimeTextFormatter.FormatTimeWithSeconds(Now.ToLocalTime(), format)),
                AntigravityDisplay.Sync(new(FetchedAt: Now), format));
            Assert.Equal(Strings.Get("Status_Syncing"),
                AntigravityDisplay.Sync(new(Error: AntigravityError.Timeout, Refreshing: true), format));
            foreach (var error in Enum.GetValues<AntigravityError>())
            {
                var key = $"Antigravity_{error}";
                var text = AntigravityDisplay.Sync(new(FetchedAt: Now, Error: error), format);
                Assert.NotEqual(key, text);
                Assert.Equal(Strings.Get(key), text);
            }
        }
        finally
        {
            Strings.Current.SetCulture(original);
        }
    }
}
