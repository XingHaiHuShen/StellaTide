using StellaTide.Application.Updates;
using StellaTide.Views;

namespace StellaTide.Tests;

public sealed class MainWindowCloseStateTests
{
    [Fact]
    public void OrdinaryWindowCloseMinimizesToTaskbar()
    {
        var state = new MainWindowCloseState();

        Assert.Equal(MainWindowCloseAction.MinimizeToTaskbar, state.GetCloseAction());
    }

    [Fact]
    public void ExplicitExitClosesAndShutsDownApplication()
    {
        var state = new MainWindowCloseState();

        state.RequestExplicitExit();

        Assert.Equal(MainWindowCloseAction.CloseAndShutdownApplication, state.GetCloseAction());
        Assert.False(state.TryRequestRestart(UpdatePhase.Idle));
        Assert.False(state.ShouldRestart(0, UpdatePhase.Idle));
    }

    [Fact]
    public void RestartIsExplicitAndDoesNotInstallAPendingDownload()
    {
        var state = new MainWindowCloseState();

        Assert.False(state.ShouldRestart(0, UpdatePhase.Idle));
        Assert.True(state.TryRequestRestart(UpdatePhase.Ready));
        Assert.False(state.TryRequestRestart(UpdatePhase.Ready));
        Assert.Equal(MainWindowCloseAction.RestartApplication, state.GetCloseAction());
        Assert.True(state.ShouldRestart(0, UpdatePhase.Ready));
        Assert.False(state.ShouldRestart(-1, UpdatePhase.Ready));
    }

    [Fact]
    public void InstallerOwnsRelaunchEvenIfHandoffFinishesDuringShutdown()
    {
        var state = new MainWindowCloseState();

        Assert.False(state.TryRequestRestart(UpdatePhase.Installing));
        Assert.False(state.TryRequestRestart(UpdatePhase.Restarting));
        Assert.True(state.TryRequestRestart(UpdatePhase.Idle));
        Assert.False(state.ShouldRestart(0, UpdatePhase.Restarting));
    }

    [Fact]
    public void SessionEndingCancelsAndBlocksRestart()
    {
        var state = new MainWindowCloseState();
        Assert.True(state.TryRequestRestart(UpdatePhase.Checking));

        state.NotifySessionEnding();
        state.RequestExplicitExit();

        Assert.False(state.TryRequestRestart(UpdatePhase.Idle));
        Assert.False(state.ShouldRestart(0, UpdatePhase.Idle));
        Assert.Equal(MainWindowCloseAction.CloseForSessionEnding, state.GetCloseAction());
    }

    [Fact]
    public void WindowsSessionEndingClosesWithoutNestedApplicationShutdown()
    {
        var state = new MainWindowCloseState();

        state.NotifySessionEnding();

        Assert.Equal(MainWindowCloseAction.CloseForSessionEnding, state.GetCloseAction());
    }

    [Fact]
    public void WindowsSessionEndingTakesPrecedenceOverConcurrentExplicitExit()
    {
        var state = new MainWindowCloseState();
        state.RequestExplicitExit();

        state.NotifySessionEnding();

        Assert.Equal(MainWindowCloseAction.CloseForSessionEnding, state.GetCloseAction());
    }
}
