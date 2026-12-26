namespace StellaTide.Application;

internal interface IAutoResetPreferenceStore
{
    // A read failure needs the same fail-closed handling as an unremovable grant.
    bool? IsEnabled(string accountKey);
    bool TrySetEnabled(string accountKey, bool enabled);
}
