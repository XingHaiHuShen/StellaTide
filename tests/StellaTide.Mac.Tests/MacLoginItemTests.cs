using StellaTide.Mac.Infrastructure.AppKit;

namespace StellaTide.Mac.Tests;

public sealed class MacLoginItemTests
{
    private const string App = "/Applications/StellaTide.app/Contents/MacOS/StellaTide";

    [Fact]
    public void ReadsFollowSystemChangesIncludingRevocationWithoutModifyingRegistration()
    {
        nint status = 0;
        var item = new MacLoginItem(() => status, _ => Assert.Fail(), () => Assert.Fail(), () => MacLoginIssue.None);
        foreach (var (raw, expected, enable, disable) in new[]
        {
            (0, MacLoginStatus.NotRegistered, true, false),
            (1, MacLoginStatus.Enabled, false, true),
            (2, MacLoginStatus.RequiresApproval, false, true),
            (3, MacLoginStatus.NotFound, true, false),
            (4, MacLoginStatus.Unavailable, false, false),
            (-1, MacLoginStatus.Unavailable, false, false)
        })
        {
            status = raw;
            var state = item.Read();
            Assert.Equal(new MacLoginState(expected), state);
            Assert.Equal(enable, state.CanEnable);
            Assert.Equal(disable, state.CanDisable);
        }
    }

    [Fact]
    public void ApprovalCanBeCancelledAndOnlyAUserActionOpensSystemSettings()
    {
        nint status = 0;
        int settings = 0;
        var changes = new List<bool>();
        var item = new MacLoginItem(() => status, enabled =>
        {
            changes.Add(enabled);
            status = enabled ? 2 : 0;
            if (enabled) throw new UnauthorizedAccessException("Synthetic approval required.");
        }, () => settings++, () => MacLoginIssue.None);

        Assert.Equal(MacLoginStatus.RequiresApproval, item.SetEnabled(true).Status);
        Assert.Equal(MacLoginStatus.RequiresApproval, item.SetEnabled(true).Status);
        Assert.Equal(0, settings);
        Assert.True(item.OpenSettings());
        Assert.Equal(1, settings);
        Assert.Equal(MacLoginStatus.NotRegistered, item.SetEnabled(false).Status);
        Assert.Equal(MacLoginStatus.NotRegistered, item.SetEnabled(false).Status);
        Assert.Equal([true, false], changes);
    }

    [Fact]
    public void AClickRechecksConsentInsteadOfApplyingAStaleToggle()
    {
        nint status = 0;
        var item = new MacLoginItem(() => status, _ => Assert.Fail(), () => Assert.Fail(), () => MacLoginIssue.None);
        Assert.True(item.Read().CanEnable);
        status = 2;
        Assert.Equal(MacLoginStatus.RequiresApproval, item.SetEnabled(true).Status);
        status = 1;
        Assert.Equal(MacLoginStatus.Enabled, item.SetEnabled(true).Status);
        status = 0;
        Assert.Equal(MacLoginStatus.NotRegistered, item.SetEnabled(false).Status);
        status = 99;
        Assert.Equal(MacLoginStatus.Unavailable, item.SetEnabled(true).Status);
        Assert.Equal(MacLoginStatus.Unavailable, item.SetEnabled(false).Status);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(3, true)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    public void AFailedChangePreservesActualStatusUntilAnExplicitRetry(int original, bool enable)
    {
        nint status = original;
        int requests = 0;
        var item = new MacLoginItem(() => status, requested =>
        {
            Assert.Equal(enable, requested);
            if (++requests == 2) status = requested ? 1 : 0;
        }, () => Assert.Fail(), () => MacLoginIssue.None);
        var before = item.Read();
        Assert.Equal(before with { Issue = MacLoginIssue.ChangeFailed }, item.SetEnabled(enable));
        Assert.Equal(before, item.Read());
        Assert.Equal(1, requests);
        Assert.Equal(new MacLoginState(enable ? MacLoginStatus.Enabled : MacLoginStatus.NotRegistered),
            item.SetEnabled(enable));
        Assert.Equal(2, requests);
    }

    [Fact]
    public void MovedOrTranslocatedCopiesCanRemoveButCannotAddAnItem()
    {
        string? executable = null;
        bool present = false;
        nint status = 0;
        var changes = new List<bool>();
        var item = new MacLoginItem(() => status, enabled =>
        {
            changes.Add(enabled);
            status = enabled ? 1 : 0;
        }, () => Assert.Fail(), () => MacLoginItem.CheckLocation(executable, path =>
        {
            Assert.Equal(App, path);
            return present;
        }));
        Assert.Equal(MacLoginIssue.Location, item.SetEnabled(true).Issue);
        executable = App;
        Assert.Equal(MacLoginIssue.Location, item.SetEnabled(true).Issue);
        executable = "/private/var/test/AppTranslocation/id/d" + App;
        Assert.Equal(MacLoginIssue.Translocated, item.SetEnabled(true).Issue);
        Assert.Empty(changes);
        status = 2;
        Assert.True(item.Read().CanDisable);
        Assert.Equal(MacLoginStatus.NotRegistered, item.SetEnabled(false).Status);
        executable = App;
        present = true;
        Assert.Equal(new MacLoginState(MacLoginStatus.Enabled), item.SetEnabled(true));
        Assert.Equal([false, true], changes);
    }

    [Fact]
    public void LosingAccessToTheInstallationPreservesTheSystemRegistration()
    {
        nint status = 1;
        var item = new MacLoginItem(() => status, enabled =>
        {
            Assert.False(enabled);
            status = 0;
        }, () => Assert.Fail(), () => throw new UnauthorizedAccessException());
        Assert.Equal(new MacLoginState(MacLoginStatus.Enabled, MacLoginIssue.Location), item.Read());
        Assert.Equal(MacLoginStatus.NotRegistered, item.SetEnabled(false).Status);
        Assert.False(item.Read().CanEnable);
    }

    [Fact]
    public void NativeErrorsAndAnUnreadableResultDoNotGuessTheRegistrationState()
    {
        bool available = false;
        int changes = 0;
        var item = new MacLoginItem(() => available ? 0 : throw new DllNotFoundException(), _ =>
        {
            changes++;
            available = false;
        }, () => throw new EntryPointNotFoundException(), () => MacLoginIssue.None);
        Assert.Equal(MacLoginStatus.Unavailable, item.SetEnabled(true).Status);
        Assert.Equal(0, changes);
        Assert.False(item.OpenSettings());
        available = true;
        Assert.Equal(MacLoginStatus.Unavailable, item.SetEnabled(true).Status);
        Assert.Equal(1, changes);
        available = true;
        Assert.Equal(MacLoginStatus.NotRegistered, item.Read().Status);
        Assert.Equal(1, changes);
    }
}
