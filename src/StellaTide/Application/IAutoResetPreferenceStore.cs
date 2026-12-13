namespace StellaTide.Application;

internal interface IAutoResetPreferenceStore
{
    bool IsEnabled(string accountKey);
    bool TrySetEnabled(string accountKey, bool enabled);
}
