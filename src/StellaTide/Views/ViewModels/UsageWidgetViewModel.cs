using System.Globalization;
using System.Windows.Media;
using StellaTide.Application;
using StellaTide.Domain;
using StellaTide.Localization;

namespace StellaTide.Views.ViewModels;

public sealed record UsageWidgetViewModel
{
    // The Codex header uses the English base resources. Other text follows the UI language.
    private static readonly CultureInfo HeaderCulture = CultureInfo.InvariantCulture;

    private UsageWidgetViewModel()
    {
    }

    public string StatusText { get; private init; } = Strings.GetForCulture("Status_Connecting", HeaderCulture);

    public System.Windows.Media.Brush StatusBrush { get; private init; } = BrushFromHex("#D6A15F");

    public string HeadlineRemainingText { get; private init; } = "--%";

    public string HeadlineLabel { get; private init; } = Strings.Get("Status_WaitingForCodex");

    public string UpdatedText { get; private init; } = Strings.Get("Status_Waiting");

    public string? WarningText { get; private init; }

    public IReadOnlyList<UsageLimitViewModel> GeneralLimits { get; private init; } =
        Array.Empty<UsageLimitViewModel>();

    public IReadOnlyList<UsageLimitViewModel> ModelLimits { get; private init; } =
        Array.Empty<UsageLimitViewModel>();

    public IReadOnlyList<DetailMetricViewModel> AccountMetrics { get; private init; } =
        Array.Empty<DetailMetricViewModel>();

    public RateLimitResetSummaryViewModel? ResetCredits { get; private init; }

    public bool HasWarning => WarningText is not null;

    public bool HasModelLimits => ModelLimits.Count > 0;

    public bool HasAccountMetrics => AccountMetrics.Count > 0 || ResetCredits is not null;

    public bool HasResetCredits => ResetCredits is not null;

    public double? HeadlineRemainingPercent { get; private init; }

    public DateTimeOffset? HeadlineResetsAt { get; private init; }

    public static UsageWidgetViewModel Loading(string? updatedText = null) => new()
    {
        UpdatedText = updatedText ?? Strings.Get("Status_Waiting")
    };

    public static UsageWidgetViewModel Error(string message) => new()
    {
        StatusText = Strings.GetForCulture("Status_Offline", HeaderCulture),
        StatusBrush = BrushFromHex("#E16D76"),
        HeadlineLabel = string.Empty,
        UpdatedText = Strings.Get("Status_Retry"),
        WarningText = message
    };

    public UsageWidgetViewModel Stale(string message) => this with
    {
        StatusText = Strings.GetForCulture("Status_Stale", HeaderCulture),
        StatusBrush = BrushFromHex("#D6A15F"),
        WarningText = message,
        ResetCredits = null
    };

    public UsageWidgetViewModel Syncing() => this with
    {
        StatusText = Strings.GetForCulture("Status_Syncing", HeaderCulture),
        StatusBrush = BrushFromHex("#D6A15F")
    };

    public static UsageWidgetViewModel FromSnapshot(
        UsageSnapshot snapshot,
        UsageWindow? displayedWindow,
        TimeFormatPreference timeFormatPreference = TimeFormatPreference.Automatic)
    {
        var generalLimits = BuildLimitViewModels(
            snapshot.GeneralLimits,
            includeBucketLabel: false,
            timeFormatPreference);
        var partial = snapshot.RateLimits.HasMalformedWindows;
        if (generalLimits.Length == 0 || displayedWindow is not { } displayed)
        {
            return Error(Strings.Get(partial ? "Diagnostics_InvalidReply" : "Status_NoLimits"));
        }

        var modelLimits = BuildLimitViewModels(
            snapshot.RateLimits.Limits.Where(limit => !limit.IsGeneral),
            includeBucketLabel: true,
            timeFormatPreference);
        var warning = BuildWarning(snapshot.RateLimits.Limits);
        if (partial)
        {
            var message = Strings.Get("Warning_PartialQuota");
            warning = warning == null ? message : warning + "\n" + message;
        }

        return new UsageWidgetViewModel
        {
            StatusText = partial ? Strings.GetForCulture("Status_PartialQuota", HeaderCulture)
                : Strings.FormatForCulture(HeaderCulture, "Status_SyncedPlan", FormatPlan(snapshot.RateLimits.PlanType) ?? "ChatGPT"),
            StatusBrush = BrushFromHex(partial ? "#D6A15F" : "#68B88A"),
            HeadlineRemainingText = $"{Math.Round(displayed.RemainingPercent):0}%",
            HeadlineLabel = Strings.Format(
                "Status_HeadlineRemaining",
                UsageLabelLocalizer.Localize(displayed.Label)),
            HeadlineRemainingPercent = displayed.RemainingPercent,
            HeadlineResetsAt = displayed.ResetsAt,
            UpdatedText = Strings.Format(
                "Status_Updated",
                TimeTextFormatter.FormatTimeWithSeconds(
                    snapshot.FetchedAt,
                    timeFormatPreference)),
            WarningText = warning,
            GeneralLimits = generalLimits,
            ModelLimits = modelLimits,
            AccountMetrics = BuildAccountMetrics(snapshot.RateLimits, timeFormatPreference),
            ResetCredits = BuildResetCredits(snapshot, timeFormatPreference)
        };
    }

    private static UsageLimitViewModel[] BuildLimitViewModels(
        IEnumerable<UsageLimitBucket> limits,
        bool includeBucketLabel,
        TimeFormatPreference timeFormatPreference) => limits
        .SelectMany(limit => limit.Windows.Select(window => new UsageLimitViewModel(
            includeBucketLabel
                ? $"{limit.Label} · {UsageLabelLocalizer.Localize(window.Label)}"
                : UsageLabelLocalizer.Localize(window.Label),
            window,
            timeFormatPreference,
            includeWeeklyReference: !includeBucketLabel)))
        .ToArray();

    private static List<DetailMetricViewModel> BuildAccountMetrics(
        UsageRateLimits rateLimits,
        TimeFormatPreference timeFormatPreference)
    {
        var metrics = new List<DetailMetricViewModel>();
        var general = rateLimits.Limits.FirstOrDefault(limit => limit.IsGeneral);

        if (general?.Credits is { } credits)
        {
            var value = credits.Unlimited
                ? Strings.Get("Common_Unlimited")
                : !string.IsNullOrWhiteSpace(credits.Balance)
                    ? Strings.Format("Usage_CreditsRemaining", credits.Balance)
                    : credits.HasCredits
                        ? Strings.Get("Common_Available")
                        : Strings.Get("Common_NoneAvailable");
            metrics.Add(new DetailMetricViewModel(Strings.Get("Usage_ChatGptCredits"), value));
        }

        if (general?.IndividualLimit is { } spendLimit)
        {
            metrics.Add(new DetailMetricViewModel(
                Strings.Get("Usage_IndividualSpendLimit"),
                Strings.Format(
                    "Usage_SpendLimitValue",
                    spendLimit.Used,
                    spendLimit.Limit,
                    Math.Round(spendLimit.RemainingPercent))));
            metrics.Add(new DetailMetricViewModel(
                Strings.Get("Usage_SpendLimitResets"),
                TimeTextFormatter.FormatDayAndTime(
                    spendLimit.ResetsAt,
                    timeFormatPreference)));
        }

        return metrics;
    }

    private static RateLimitResetSummaryViewModel? BuildResetCredits(
        UsageSnapshot snapshot,
        TimeFormatPreference timeFormatPreference)
    {
        var limits = snapshot.ResetLimits;
        if (limits.ResetCredits is not { } resetCredits)
        {
            return null;
        }

        var availableCount = Math.Max(0, resetCredits.AvailableCount);
        var details = (resetCredits.Credits ?? [])
            .Where(credit => string.Equals(
                credit.Status,
                "available",
                StringComparison.OrdinalIgnoreCase))
            .OrderBy(credit => credit.ExpiresAt is null)
            .ThenBy(credit => credit.ExpiresAt)
            .Take((int)Math.Min(availableCount, int.MaxValue))
            .Select(credit => new RateLimitResetCreditViewModel(
                credit.Id,
                credit.ExpiresAt,
                credit.ExpiresAt is { } expiresAt
                    ? Strings.Format(
                        "Usage_ResetExpires",
                        expiresAt,
                        TimeTextFormatter.FormatTime(expiresAt, timeFormatPreference))
                    : Strings.Get("Usage_ResetExpirationUnavailable"),
                Strings.Get("Usage_UseReset")) { AccountKey = limits.AccountKey, SelectedCredit = credit })
            .ToList();

        if (availableCount > details.Count && snapshot.CanUseNextReset)
        {
            details.Add(new RateLimitResetCreditViewModel(
                CreditId: null,
                ExpiresAt: null,
                ExpirationText: Strings.Get("Usage_ResetExpirationUnavailable"),
                UseButtonText: Strings.Get("Usage_UseNextReset")) { AccountKey = limits.AccountKey });
        }

        var nextExpiration = details
            .Select(detail => detail.ExpiresAt)
            .OfType<DateTimeOffset>()
            .FirstOrDefault();
        return new RateLimitResetSummaryViewModel(
            Strings.Format(
                "Usage_CountAvailable",
                availableCount.ToString("N0", CultureInfo.CurrentCulture)),
            nextExpiration == default
                ? null
                : Strings.Format(
                    "Usage_ResetNextExpires",
                    nextExpiration,
                    TimeTextFormatter.FormatTime(nextExpiration, timeFormatPreference)),
            details);
    }

    private static string? BuildWarning(IEnumerable<UsageLimitBucket> limits)
    {
        var reached = limits.FirstOrDefault(limit => limit.ReachedState is not null);
        if (reached?.ReachedState is { } reachedState)
        {
            return reachedState switch
            {
                "workspace_owner_credits_depleted" or "workspace_member_credits_depleted" =>
                    Strings.Get("Warning_WorkspaceCreditsDepleted"),
                "workspace_owner_usage_limit_reached" or "workspace_member_usage_limit_reached" =>
                    Strings.Get("Warning_WorkspaceUsageLimitReached"),
                _ => Strings.Get("Warning_UsageLimitReached")
            };
        }

        return limits.Any(limit => limit.SpendControlReached == true)
            ? Strings.Get("Warning_SpendControlReached")
            : null;
    }

    private static string? FormatPlan(string? planType) => planType switch
    {
        null => null,
        "free" => "Free",
        "go" => "Go",
        "plus" => "Plus",
        "pro" or "prolite" => "Pro",
        "team" or "business" or "self_serve_business_usage_based" => "Business",
        "enterprise" or "enterprise_cbp_usage_based" or "ent26" => "Enterprise",
        "edu" => "Edu",
        "preview" => "Preview",
        _ => "ChatGPT"
    };

    private static SolidColorBrush BrushFromHex(string color) =>
        new((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(color));
}
