using StellaTide.Application.Plugins;
using StellaTide.Infrastructure.Settings;

namespace StellaTide;

// The selection outlives individual Codex runs. In particular, rebuilding
// the catalog must not restore analysis from a file we couldn't replace.
internal sealed class WindowsModuleSelection(DetailedViewSectionsStore store)
{
    internal PluginSelection Current { get; private set; } = store.Load();
    internal bool SaveFailed { get; private set; }

    internal void Select(PluginSelection selection)
    {
        Current = selection;
        SaveFailed = !store.TrySave(selection);
    }

    internal bool RetrySave()
    {
        if (SaveFailed) Select(Current);
        return !SaveFailed;
    }
}
