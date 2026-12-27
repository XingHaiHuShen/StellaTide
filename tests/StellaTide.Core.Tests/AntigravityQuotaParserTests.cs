using System.Text;
using System.Text.Json;
using StellaTide.Domain;
using StellaTide.Infrastructure.Antigravity;

namespace StellaTide.Tests;

public sealed class AntigravityQuotaParserTests
{
    private const string Weekly = """{"id":"gemini-weekly","window":"weekly","remaining_fraction":0.75}""";

    [Fact]
    public void UsesGroupAndWindowRegardlessOfOrderOrDisplayName()
    {
        var quota = AntigravityQuotaParser.Parse("""
            {
              "status":"SUCCESS", "usage":{"total_tokens":123},
              "command":{"name":"usage","data":{"groups":[
                {"name":"Claude and GPT models","buckets":[
                  {"id":"3p-weekly","window":"weekly","name":"Five hours","remaining_fraction":0.53},
                  {"id":"3p-5h","window":"5h","name":"Weekly","remaining_fraction":0.85}
                ]},
                {"name":"Gemini Models","buckets":[
                  {"id":"gemini-5h","window":"5h","remaining_fraction":0,"reset_time":"2030-01-02T02:00:00.123456789Z"},
                  {"id":"gemini-weekly","window":"weekly","remaining_fraction":1,"reset_time":"2030-01-02T10:00:00+08:00"}
                ]}
              ]}}
            }
            """u8);

        Assert.True(quota.HasBuckets);
        var gemini = quota.GetBuckets(AntigravityGroup.Gemini);
        Assert.Equal([AntigravityPeriod.FiveHours, AntigravityPeriod.Weekly], gemini.Select(x => x.Period));
        Assert.Equal(0, gemini[0].RemainingFraction);
        Assert.True(gemini[0].Available);
        Assert.Equal(1, gemini[1].RemainingFraction);
        var reset = new DateTimeOffset(2030, 1, 2, 2, 0, 0, TimeSpan.Zero);
        Assert.Equal(reset.AddTicks(1234567), gemini[0].ResetsAt);
        Assert.Equal(reset, gemini[1].ResetsAt);
        var thirdParty = quota.GetBuckets(AntigravityGroup.ThirdParty);
        Assert.Equal(["3p-5h", "3p-weekly"], thirdParty.Select(x => x.Id));
        Assert.Equal([0.85, 0.53], thirdParty.Select(x => x.RemainingFraction));
        Assert.All(thirdParty, bucket => Assert.Null(bucket.ResetsAt));
    }

    [Fact]
    public void KeepsCountsIncludingZeroAndRecognizesAWeeklyOnlyGroup()
    {
        var quota = Groups("""
            {"name":"Gemini models","buckets":[{"id":"opaque-a","window":"weekly","remaining_amount":0}]},
            {"name":"Claude and GPT Models","buckets":[{"id":"opaque-b","window":"5h","remaining_amount":4294967296}]}
            """);
        var weekly = Assert.Single(quota.Gemini);
        Assert.Equal(AntigravityPeriod.Weekly, weekly.Period);
        Assert.True(weekly.Available);
        Assert.Null(weekly.RemainingFraction);
        Assert.Equal(0, weekly.RemainingAmount);
        Assert.Equal(4294967296, Assert.Single(quota.ThirdParty).RemainingAmount);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("0")]
    [InlineData("\"invalid\"")]
    [InlineData("\"\\uD800\"")]
    [InlineData("\"2030-01-02\"")]
    [InlineData("\"2030-01-02T10:00:00\"")]
    [InlineData("\"1970-01-01T00:00:00Z\"")]
    [InlineData("\"0001-01-01T00:00:00Z\"")]
    public void InvalidOrUnscheduledResetDoesNotLoseTheReading(string timestamp)
    {
        var quota = Gemini($$"""{"id":"gemini-5h","window":"5h","remaining_fraction":0.5,"reset_time":{{timestamp}}}""");
        var bucket = Assert.Single(quota.Gemini);
        Assert.Equal(0.5, bucket.RemainingFraction);
        Assert.Null(bucket.ResetsAt);
    }

    [Theory]
    [InlineData("\"remaining_fraction\":0,\"disabled\":true", true)]
    [InlineData("\"remaining_fraction\":1,\"disabled\":\"false\"")]
    [InlineData("\"remaining_fraction\":-0.01")]
    [InlineData("\"remaining_fraction\":1.01")]
    [InlineData("\"remaining_fraction\":1.00000000000000001")]
    [InlineData("\"remaining_fraction\":1e999")]
    [InlineData("\"remaining_fraction\":-1e-999")]
    [InlineData("\"remaining_fraction\":\"0.4\"")]
    [InlineData("\"remaining_fraction\":0.4,\"remaining_amount\":1")]
    [InlineData("\"remaining_amount\":-1")]
    [InlineData("\"remaining_amount\":1.5")]
    [InlineData("\"remaining_amount\":9223372036854775808")]
    [InlineData("\"remaining_amount\":null")]
    [InlineData("\"name\":\"Weekly\"")]
    public void UnavailableFiveHoursIsNotAbsent(string fields, bool disabled = false)
    {
        var quota = Gemini($$"""{"id":"gemini-5h","window":"5h",{{fields}}},{{Weekly}}""");
        Assert.True(quota.HasBuckets);
        Assert.Equal(AntigravityPeriod.FiveHours, quota.Gemini[0].Period);
        Assert.False(quota.Gemini[0].Available);
        Assert.Equal(disabled, quota.Gemini[0].Disabled);
        Assert.Null(quota.Gemini[0].RemainingFraction);
        Assert.Null(quota.Gemini[0].RemainingAmount);
        Assert.Equal(0.75, quota.Gemini[1].RemainingFraction);
    }

    [Theory]
    [InlineData("""{"window":"5h","remaining_fraction":1}""")]
    [InlineData("""{"id":"\uD800","window":"5h","remaining_fraction":1}""")]
    [InlineData("""{"id":"opaque\nid","window":"5h","remaining_fraction":1}""")]
    [InlineData("""{"id":"gemini-5h","remaining_fraction":1}""")]
    [InlineData("""{"id":"3p-5h","window":"5h","remaining_fraction":1}""")]
    [InlineData("""{"id":"gemini-5h","window":"daily","remaining_fraction":1}""")]
    [InlineData("""{"id":"a","window":"5h","remaining_fraction":1},{"id":"b","window":"5h","remaining_fraction":0}""")]
    public void InconsistentOrAmbiguousIdentityCannotTriggerWeeklyFallback(string row)
    {
        var quota = Gemini(row + "," + Weekly);
        Assert.False(quota.Gemini[0].Available);
        Assert.Equal(0.75, quota.Gemini[1].RemainingFraction);
        Assert.Empty(quota.ThirdParty);
    }

    [Fact]
    public void DuplicateIdsAcrossGroupsInvalidateOnlyTheAffectedWindows()
    {
        var quota = Groups($$"""
            {"name":"Gemini Models","buckets":[{{Weekly}},{"id":"shared","window":"5h","remaining_fraction":1}]},
            {"name":"Claude and GPT models","buckets":[{"id":"shared","window":"weekly","remaining_fraction":0}]}
            """);
        Assert.False(quota.Gemini[0].Available);
        Assert.True(quota.Gemini[1].Available);
        Assert.False(Assert.Single(quota.ThirdParty).Available);
    }

    [Theory]
    [InlineData("")]
    [InlineData("""{"name":"Gemini Models","description":"No metered quota"}""")]
    public void EmptyPlansHaveNoQuota(string groups) => Assert.False(Groups(groups).HasBuckets);

    [Theory]
    [InlineData("""{"name":"Gemini Lunar","buckets":[{"id":"gemini-5h","window":"5h","remaining_fraction":1}]}""")]
    [InlineData("""{"name":"Gemini Models","buckets":[{"id":"x","window":"daily","remaining_amount":1}]}""")]
    [InlineData("""{"name":"Gemini Models","buckets":[{"id":"x","window":"5h","remaining_amount":1}]},{"name":"Gemini models"}""")]
    public void DoesNotGuessUnknownOrDuplicateGroups(string groups) =>
        Assert.Throws<JsonException>(() => Groups(groups));

    [Fact]
    public void ExplicitlyDisabledIsStillAnIdentifiableWindow() =>
        Assert.True(Assert.Single(Gemini("""{"id":"gemini-5h","window":"5h","disabled":true}""").Gemini).Disabled);

    [Theory]
    [InlineData("null")]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("""{"status":"ERROR","command":{"name":"usage","data":{"groups":[]}}}""")]
    [InlineData("""{"status":"SUCCESS","command":{"name":"other","data":{"groups":[]}}}""")]
    [InlineData("""{"status":"SUCCESS","command":{"name":"usage","data":{"groups":[]}},"\uD800":1}""")]
    [InlineData("""{"status":"SUCCESS","command":{"name":"usage","data":{"groups":{}}}}""")]
    [InlineData("""{"status":"SUCCESS","command":{"name":"usage","data":{"groups":[{"buckets":false}]}}}""")]
    [InlineData("""{"status":"ERROR","status":"SUCCESS","command":{"name":"usage","data":{"groups":[]}}}""")]
    public void RejectsInvalidCommandOrStructure(string json) =>
        Assert.Throws<JsonException>(() => AntigravityQuotaParser.Parse(Encoding.UTF8.GetBytes(json)));

    private static AntigravityQuota Gemini(string buckets) =>
        Groups($$"""{"name":"Gemini Models","buckets":[{{buckets}}]}""");

    private static AntigravityQuota Groups(string groups) => AntigravityQuotaParser.Parse(
        Encoding.UTF8.GetBytes($$"""{"status":"SUCCESS","command":{"name":"usage","data":{"groups":[{{groups}}]} } }"""));
}
