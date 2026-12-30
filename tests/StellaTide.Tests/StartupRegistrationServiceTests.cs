using StellaTide.Infrastructure.Windows;

namespace StellaTide.Tests;

public sealed class StartupRegistrationServiceTests
{
    private const string ExecutablePath = @"C:\Apps\StellaTide Portable\StellaTide.exe";
    private const string StartupCommand = "\"C:\\Apps\\StellaTide Portable\\StellaTide.exe\"";

    [Fact]
    public void MissingRegistrationIsDisabled()
    {
        var service = new StartupRegistrationService(ExecutablePath, new FakeStore());

        Assert.False(service.IsEnabled);
    }

    [Fact]
    public void EnablingWritesQuotedExecutablePath()
    {
        var store = new FakeStore();
        var service = new StartupRegistrationService(ExecutablePath, store);

        var result = service.TrySetEnabled(enabled: true);

        Assert.True(result);
        Assert.Equal(StartupCommand, store.Command);
        Assert.True(service.IsEnabled);
    }

    [Fact]
    public void DisablingDeletesRegistration()
    {
        var store = new FakeStore { Command = StartupCommand };
        var service = new StartupRegistrationService(ExecutablePath, store);

        var result = service.TrySetEnabled(enabled: false);

        Assert.True(result);
        Assert.Null(store.Command);
        Assert.False(service.IsEnabled);
    }

    [Fact]
    public void RefreshUpdatesMovedPortableExecutablePath()
    {
        var store = new FakeStore { Command = "\"C:\\Old location\\StellaTide.exe\"" };
        var service = new StartupRegistrationService(ExecutablePath, store);

        var result = service.TryRefreshExecutablePathIfEnabled();

        Assert.True(result);
        Assert.Equal(StartupCommand, store.Command);
    }

    [Fact]
    public void FrameworkHostQuotesBothPathsWhenEnablingOrRefreshingAnExistingEntry()
    {
        const string host = @"C:\Program Files\dotnet\DOTNET.exe";
        var entry = Path.Combine(AppContext.BaseDirectory, "StellaTide.dll");
        var expected = $"\"{host}\" \"{entry}\"";
        var store = new FakeStore();
        var service = new StartupRegistrationService(host, store);

        Assert.True(service.TryRefreshExecutablePathIfEnabled());
        Assert.Null(store.Command);
        Assert.True(service.TrySetEnabled(true));
        Assert.Equal(expected, store.Command);
        Assert.True(service.TryRefreshExecutablePathIfEnabled());
        Assert.Equal(1, store.SaveCount);

        store.Command = $"\"{host}\"";
        Assert.True(service.TryRefreshExecutablePathIfEnabled());
        Assert.Equal(expected, store.Command);
        Assert.True(new StartupRegistrationService(ExecutablePath, store).TryRefreshExecutablePathIfEnabled());
        Assert.Equal(StartupCommand, store.Command);
    }

    [Fact]
    public void RefreshDoesNotCreateMissingRegistration()
    {
        var store = new FakeStore();
        var service = new StartupRegistrationService(ExecutablePath, store);

        var result = service.TryRefreshExecutablePathIfEnabled();

        Assert.True(result);
        Assert.Null(store.Command);
        Assert.Equal(0, store.SaveCount);
    }

    [Fact]
    public void RegistryFailureDoesNotEscapeIntoTheUi()
    {
        var store = new FakeStore { WriteException = new UnauthorizedAccessException() };
        var service = new StartupRegistrationService(ExecutablePath, store);

        var result = service.TrySetEnabled(enabled: true);

        Assert.False(result);
        Assert.False(service.IsEnabled);
    }

    private sealed class FakeStore : IStartupRegistrationStore
    {
        public string? Command { get; set; }

        public Exception? WriteException { get; init; }

        public int SaveCount { get; private set; }

        public string? LoadCommand() => Command;

        public void SaveCommand(string command)
        {
            if (WriteException is not null)
            {
                throw WriteException;
            }

            Command = command;
            SaveCount++;
        }

        public void DeleteCommand() => Command = null;
    }
}
