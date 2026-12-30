using StellaTide.Application;
using StellaTide.Infrastructure.Settings;

namespace StellaTide;

// A new Codex run must use the shell's choice even if the file was locked.
internal sealed class WindowsTimeFormat(TimeFormatPreferenceStore store)
{
    internal TimeFormatPreference Current { get; private set; } = store.Load();

    internal void Select(TimeFormatPreference preference)
    {
        Current = preference;
        store.Save(preference);
    }
}
