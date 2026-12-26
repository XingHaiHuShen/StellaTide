namespace StellaTide.Application.Plugins;

// One stable bit per plugin. The default mask enables new plugins and retains
// the persisted meaning of the original overview (1), limits (2) and tokens (4).
internal readonly record struct PluginSelection(int DisabledMask)
{
    public bool IsEnabled(int id)
    {
        ValidateId(id);
        return (DisabledMask & id) == 0;
    }

    public PluginSelection WithEnabled(int id, bool enabled)
    {
        ValidateId(id);
        return new PluginSelection(enabled ? DisabledMask & ~id : DisabledMask | id);
    }

    private static void ValidateId(int id)
    {
        if (!int.IsPow2(id))
        {
            throw new ArgumentOutOfRangeException(nameof(id), id, "A plugin ID must be a positive power of two.");
        }
    }
}
