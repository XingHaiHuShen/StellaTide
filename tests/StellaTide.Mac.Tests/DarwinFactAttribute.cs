namespace StellaTide.Mac.Tests;

internal sealed class DarwinFactAttribute : FactAttribute
{
    public DarwinFactAttribute()
    {
        if (!OperatingSystem.IsMacOS()) Skip = "Requires native macOS file or socket behavior.";
    }
}
