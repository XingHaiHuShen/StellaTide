namespace StellaTide.Application.Plugins;

// Persist deviations from defaults. Bits 1/2/4 still mean disabled. Analysis
// requires an explicit opt-in, so no existing selection starts collecting it.
internal readonly record struct PluginSelection(int DisabledMask)
{
    public bool IsEnabled(int id)
    {
        ValidateId(id);
        return ((DisabledMask ^ PluginOption.UsageAnalysis.Id) & id) == 0;
    }

    public PluginSelection WithEnabled(int id, bool enabled)
    {
        return IsEnabled(id) == enabled ? this : new PluginSelection(DisabledMask ^ id);
    }

    private static void ValidateId(int id)
    {
        if (!int.IsPow2(id))
        {
            throw new ArgumentOutOfRangeException(nameof(id), id, "A plugin ID must be a positive power of two.");
        }
    }
}
