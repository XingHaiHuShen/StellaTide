using StellaTide.Infrastructure.Preview;

namespace StellaTide.Tests;

public sealed class PreviewStartupRegistrationStoreTests
{
    [Fact]
    public void StartupRegistrationDoesNotPersistOutsideThePreviewInstance()
    {
        var previewStore = new PreviewStartupRegistrationStore();

        previewStore.SaveCommand(@"C:\Preview\StellaTide.exe");

        Assert.Equal(@"C:\Preview\StellaTide.exe", previewStore.LoadCommand());
        Assert.Null(new PreviewStartupRegistrationStore().LoadCommand());
    }
}
