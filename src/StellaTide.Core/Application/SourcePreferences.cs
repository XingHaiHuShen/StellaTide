using System.Text.Json;
using System.Text.Json.Serialization;
using StellaTide.Domain;

namespace StellaTide.Application;

internal enum QuotaSource { Codex, Antigravity }

// A viewed tab is transient. Only an explicit pin (or disabling the last pin)
// changes the source shown in the taskbar / menu bar.
internal sealed record SourcePreferences(
    [property: JsonRequired] bool CodexEnabled,
    [property: JsonRequired] bool AntigravityEnabled,
    [property: JsonRequired] QuotaSource Pinned = QuotaSource.Codex,
    [property: JsonRequired] AntigravityGroup Group = AntigravityGroup.Gemini,
    [property: JsonRequired] DisplayedLimitPreference Window = DisplayedLimitPreference.FiveHour,
    [property: JsonRequired] string? AgyPath = null,
    [property: JsonRequired] bool SetupComplete = true,
    // Until the first explicit selection, honor the platform's existing Codex window.
    [property: JsonRequired] DisplayedLimitPreference? CodexWindow = null)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static SourcePreferences NewInstall { get; } = new(false, false, SetupComplete: false);
    internal static SourcePreferences Legacy { get; } = new(true, false);

    internal bool HasAny => CodexEnabled || AntigravityEnabled;
    internal bool BothEnabled => CodexEnabled && AntigravityEnabled;

    internal bool IsEnabled(QuotaSource source) => source switch
    {
        QuotaSource.Codex => CodexEnabled,
        QuotaSource.Antigravity => AntigravityEnabled,
        _ => false
    };

    internal SourcePreferences Enable(QuotaSource source, bool enabled)
    {
        var next = source switch
        {
            QuotaSource.Codex => this with { CodexEnabled = enabled },
            QuotaSource.Antigravity => this with { AntigravityEnabled = enabled },
            _ => throw new ArgumentOutOfRangeException(nameof(source))
        };
        return next with
        {
            Pinned = next.IsEnabled(Pinned) ? Pinned :
                next.AntigravityEnabled ? QuotaSource.Antigravity : QuotaSource.Codex,
            SetupComplete = true
        };
    }

    internal SourcePreferences Pin(QuotaSource source) => IsEnabled(source) ? this with { Pinned = source } : this;

    internal SourcePreferences PinCodex(DisplayedLimitPreference window) =>
        CodexEnabled && Enum.IsDefined(window)
            ? this with { Pinned = QuotaSource.Codex, CodexWindow = window }
            : this;

    internal SourcePreferences Pin(AntigravityGroup group, DisplayedLimitPreference window) =>
        AntigravityEnabled && Enum.IsDefined(group) && Enum.IsDefined(window)
            ? this with { Pinned = QuotaSource.Antigravity, Group = group, Window = window }
            : this;

    internal string Serialize() => JsonSerializer.Serialize(this, Json);

    // Each host establishes migration from its own settings or update handoff.
    // An unreadable selection must never restart either CLI on its own.
    internal static bool TryParse(string? json, out SourcePreferences preferences)
    {
        preferences = NewInstall;
        if (json is null or { Length: > 65536 }) return false;
        try
        {
            var value = JsonSerializer.Deserialize<SourcePreferences>(json, Json);
            if (value is null || !Enum.IsDefined(value.Pinned) || !Enum.IsDefined(value.Group) ||
                !Enum.IsDefined(value.Window) || (value.CodexWindow is { } codex && !Enum.IsDefined(codex)) ||
                (value.HasAny && (!value.SetupComplete || !value.IsEnabled(value.Pinned))) ||
                (value.AgyPath is { } path && (path.Contains('\0') || !Path.IsPathFullyQualified(path))))
                return false;

            preferences = value;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
