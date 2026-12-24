using System.Runtime.InteropServices;
using System.Security.Cryptography;
using StellaTide.Mac.Infrastructure;

namespace StellaTide.Mac.Tests;

[CollectionDefinition(nameof(MacUpdateKeychainTests), DisableParallelization = true)]
public sealed class KeychainTestIsolation;

[Collection(nameof(MacUpdateKeychainTests))]
public sealed class MacUpdateKeychainTests
{
    [Fact]
    public void RejectsMalformedOrOversizedValuesBeforeOpeningAKeychain()
    {
        var store = new MacUpdateKeychain(() => throw new Xunit.Sdk.XunitException("Unexpected keychain access."));
        foreach (var token in new[] { "", " leading", "trailing ", "line\nbreak", "null\0byte", "a\u007f", "星", new string('a', 4097) })
        {
            Assert.False(MacUpdateKeychain.IsValid(token));
            Assert.False(store.TrySave(token));
        }
        Assert.True(MacUpdateKeychain.IsValid("github_pat_Synthetic_1"));
        Assert.True(MacUpdateKeychain.IsValid(new string('a', 4096)));
    }

    [MacRunnerFact]
    public void SilentLookupRestoresInteractionEvenWhenOpeningFails()
    {
        var initial = Interaction();
        var called = false;
        var store = new MacUpdateKeychain(() =>
        {
            called = true;
            Assert.Equal(0, Interaction());
            throw new InvalidOperationException("Synthetic open failure.");
        });
        Assert.Null(store.Read(allowInteraction: false));
        Assert.True(called);
        Assert.Equal(initial, Interaction());
    }

    [MacRunnerFact]
    public void UsesOnlyTheDisposableKeychainWhileLockedOrUnlocked()
    {
        var root = Environment.GetEnvironmentVariable("RUNNER_TEMP");
        Assert.True(Path.IsPathFullyQualified(root!));
        var path = Path.Combine(root!, $"stellatide-{Guid.NewGuid():N}.keychain");
        var password = RandomNumberGenerator.GetBytes(32);
        var initial = Interaction();
        Assert.Equal(0, SecKeychainSetUserInteractionAllowed(0));
        try
        {
            Assert.Equal(0, SecKeychainCreate(path, (uint)password.Length, password, 0, 0, out var chain));
            Assert.NotEqual(0, chain);
            try
            {
                // No default or search-list changes. Each operation receives an
                // owned reference to this private keychain, including on failure.
                var store = new MacUpdateKeychain(() => CFRetain(chain));
                Assert.Null(store.Read(allowInteraction: false));
                Assert.True(store.TryRemove());
                Assert.True(store.TrySave("ghp_Synthetic1"));
                Assert.Equal("ghp_Synthetic1", store.Read(allowInteraction: false));
                Assert.True(store.TrySave("github_pat_Synthetic_2"));
                Assert.Equal("github_pat_Synthetic_2", store.Read(allowInteraction: true));
                Assert.Equal(0, SecKeychainLock(chain));
                Assert.Null(store.Read(allowInteraction: false));
                Assert.False(store.TrySave("ghp_Rejected"));
                Assert.Equal(0, Interaction());
                Assert.Equal(0, SecKeychainUnlock(chain, (uint)password.Length, password, 1));
                Assert.Equal("github_pat_Synthetic_2", store.Read(allowInteraction: false));
                Assert.True(store.TryRemove());
                Assert.Null(store.Read(allowInteraction: false));
                Assert.True(store.TryRemove());
            }
            finally
            {
                int status = SecKeychainDelete(chain);
                CFRelease(chain);
                Assert.Equal(0, status);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(password);
            Assert.Equal(0, SecKeychainSetUserInteractionAllowed(initial));
        }
    }

    private static byte Interaction()
    {
        Assert.Equal(0, SecKeychainGetUserInteractionAllowed(out var value));
        return value;
    }

    private sealed class MacRunnerFactAttribute : FactAttribute
    {
        public MacRunnerFactAttribute()
        {
            if (!OperatingSystem.IsMacOSVersionAtLeast(15) || RuntimeInformation.ProcessArchitecture != Architecture.Arm64 ||
                Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
                Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
                Skip = "Requires an ephemeral GitHub-hosted Apple silicon runner.";
        }
    }

    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    [DllImport(Security, ExactSpelling = true, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int SecKeychainCreate([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint length,
        [In] byte[] password, byte promptUser, nint access, out nint keychain);
    [DllImport(Security)]
    private static extern int SecKeychainLock(nint keychain);
    [DllImport(Security)]
    private static extern int SecKeychainUnlock(nint keychain, uint length, [In] byte[] password, byte usePassword);
    [DllImport(Security)]
    private static extern int SecKeychainDelete(nint keychain);
    [DllImport(Security)]
    private static extern int SecKeychainGetUserInteractionAllowed(out byte allowed);
    [DllImport(Security)]
    private static extern int SecKeychainSetUserInteractionAllowed(byte allowed);
    [DllImport(CoreFoundation)]
    private static extern nint CFRetain(nint value);
    [DllImport(CoreFoundation)]
    private static extern void CFRelease(nint value);
}
