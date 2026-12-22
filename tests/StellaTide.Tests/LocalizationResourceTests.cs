using System.Collections;
using System.Globalization;
using System.Resources;
using System.Text.RegularExpressions;
using StellaTide.Localization;

namespace StellaTide.Tests;

public sealed partial class LocalizationResourceTests
{
    private static readonly ResourceManager Resources = new(
        "StellaTide.Resources.Strings",
        typeof(Strings).Assembly);

    [Theory]
    [InlineData("en-US")]
    [InlineData("zh-CN")]
    public void LocalizedIdentityMatchesTheExecutable(string language)
    {
        var culture = CultureInfo.GetCultureInfo(language);
        Assert.Equal("StellaTide", typeof(Program).Assembly.GetName().Name);
        Assert.Equal("StellaTide.Core", typeof(Strings).Assembly.GetName().Name);
        Assert.Equal("StellaTide", Resources.GetString("App_MainTitle", culture));
        Assert.Contains("StellaTide", Resources.GetString("Settings_AboutName", culture));
    }

    [Theory]
    [InlineData("en-US", "STARTUP", "INTEGRATION", "UPDATES", "ABOUT", "MODULES", "USAGE")]
    [InlineData("zh-CN", "启动", "集成", "更新", "关于", "模块", "用量")]
    public void RunAndPluginsUseShortGroupHeadings(
        string language, string startup, string integration, string updates, string about, string modules, string usage)
    {
        var culture = CultureInfo.GetCultureInfo(language);
        Assert.Equal(startup, Resources.GetString("Settings_GroupStartup", culture));
        Assert.Equal(integration, Resources.GetString("Settings_GroupCodex", culture));
        Assert.Equal(updates, Resources.GetString("Settings_GroupSoftwareUpdate", culture));
        Assert.Equal(about, Resources.GetString("Settings_GroupAbout", culture));
        Assert.Equal(modules, Resources.GetString("Settings_GroupDetailedModules", culture));
        Assert.Equal(usage, Resources.GetString("Settings_GroupUsageDisplay", culture));
    }

    [Fact]
    public void EnglishAndSimplifiedChineseHaveMatchingKeysAndPlaceholders()
    {
        var english = ReadResources(CultureInfo.InvariantCulture);
        var chinese = ReadResources(CultureInfo.GetCultureInfo("zh-CN"));

        Assert.Equal(english.Keys.Order(), chinese.Keys.Order());
        foreach (var key in english.Keys)
        {
            Assert.Equal(
                ReadPlaceholders(english[key]),
                ReadPlaceholders(chinese[key]));
        }
    }

    [Fact]
    public void ResourceManagerUsesChineseAndFallsBackToEnglish()
    {
        Assert.Equal(
            "设置",
            Resources.GetString("Common_Settings", CultureInfo.GetCultureInfo("zh-CN")));
        Assert.Equal(
            "Settings",
            Resources.GetString("Common_Settings", CultureInfo.GetCultureInfo("fr-FR")));
    }

    private static Dictionary<string, string> ReadResources(CultureInfo culture)
    {
        var resourceSet = Resources.GetResourceSet(
            culture,
            createIfNotExists: true,
            tryParents: false)!;
        return resourceSet.Cast<DictionaryEntry>().ToDictionary(
            entry => (string)entry.Key,
            entry => (string)entry.Value!);
    }

    private static string[] ReadPlaceholders(string value) => PlaceholderRegex()
        .Matches(value)
        .Select(match => match.Groups[1].Value)
        .Distinct(StringComparer.Ordinal)
        .Order(StringComparer.Ordinal)
        .ToArray();

    [GeneratedRegex(@"\{(\d+)(?:[^}]*)\}")]
    private static partial Regex PlaceholderRegex();
}
