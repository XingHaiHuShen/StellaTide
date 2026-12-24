using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using static StellaTide.Mac.Infrastructure.AppKit.ObjC;

namespace StellaTide.Mac.Infrastructure;

internal interface IMacUpdateKeychain
{
    string? Read(bool allowInteraction);
    bool TrySave(string token);
    bool TryRemove();
}

// Ad hoc builds have no provisioned keychain access group. Use a local generic
// password in the user's file-based keychain (Apple TN3137), with its default ACL.
internal sealed class MacUpdateKeychain(Func<nint> copyKeychain) : IMacUpdateKeychain
{
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const int ItemNotFound = -25300;
    private const int MaximumTokenBytes = 4096;
    private static readonly Lock Gate = new();
    private static readonly nint Framework = OperatingSystem.IsMacOS() &&
        NativeLibrary.TryLoad(Security, out var library) ? library : 0;

    internal MacUpdateKeychain() : this(CopyUserKeychain) { }

    public string? Read(bool allowInteraction) => Access(ReadItem, null, allowInteraction);

    public bool TrySave(string token) => IsValid(token) && Access(chain => SaveItem(chain, token), false);

    public bool TryRemove() => Access(chain => SecItemDelete(Query(chain)) is 0 or ItemNotFound, false);

    internal static bool IsValid(string token) => token is { Length: > 0 and <= MaximumTokenBytes } &&
        token.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    private static nint CopyUserKeychain() =>
        SecKeychainCopyDomainDefault(0 /* kSecPreferencesDomainUser */, out var chain) == 0 ? chain : 0;

    private T Access<T>(Func<nint, T> operation, T unavailable, bool allowInteraction = true)
    {
        if (Framework == 0) return unavailable;
        // File-based keychain prompts use a process-wide switch. Keep the
        // synchronous scope short and never enable UI that was already disabled.
        lock (Gate)
        {
            byte previous = 0;
            nint pool = 0, chain = 0;
            try
            {
                if (!allowInteraction)
                {
                    if (SecKeychainGetUserInteractionAllowed(out var allowed) != 0) return unavailable;
                    if (allowed != 0 && SecKeychainSetUserInteractionAllowed(0) != 0) return unavailable;
                    previous = allowed;
                }
                pool = New("NSAutoreleasePool");
                chain = copyKeychain();
                return chain == 0 ? unavailable : operation(chain);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
            {
                return unavailable;
            }
            finally
            {
                if (previous != 0) _ = SecKeychainSetUserInteractionAllowed(previous);
                if (chain != 0) CFRelease(chain);
                if (pool != 0) Send(pool, "drain");
            }
        }
    }

    private static nint Key(string name) => Marshal.ReadIntPtr(NativeLibrary.GetExport(Framework, name));

    private static nint Query(nint chain, bool adding = false)
    {
        var query = Get(Class("NSMutableDictionary"), "dictionary");
        Send(query, "setObject:forKey:", Key("kSecClassGenericPassword"), Key("kSecClass"));
        Send(query, "setObject:forKey:", Str("com.xinghaihushen.stellatide.mac.preview.github-updates"), Key("kSecAttrService"));
        Send(query, "setObject:forKey:", Str("StellaTide"), Key("kSecAttrAccount"));
        // The default search list can also include System and other keychains.
        if (adding)
            Send(query, "setObject:forKey:", chain, Key("kSecUseKeychain"));
        else
            Send(query, "setObject:forKey:", Get(Class("NSArray"), "arrayWithObject:", chain), Key("kSecMatchSearchList"));
        return query;
    }

    private static string? ReadItem(nint chain)
    {
        var query = Query(chain);
        Send(query, "setObject:forKey:", Get(Class("NSNumber"), "numberWithBool:", 1), Key("kSecReturnData"));
        if (SecItemCopyMatching(query, out var data) != 0 || data == 0) return null;
        try
        {
            if (!Flag(data, "isKindOfClass:", Class("NSData"))) return null;
            var length = Get(data, "length");
            if (length is <= 0 or > MaximumTokenBytes) return null;
            var bytes = new byte[(int)length];
            try
            {
                Marshal.Copy(Get(data, "bytes"), bytes, 0, bytes.Length);
                var token = Encoding.ASCII.GetString(bytes);
                return IsValid(token) ? token : null;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
        finally
        {
            CFRelease(data);
        }
    }

    private static bool SaveItem(nint chain, string token)
    {
        var data = Get(Class("NSMutableData"), "dataWithLength:", token.Length);
        var buffer = Get(data, "mutableBytes");
        if (buffer == 0) return false;
        var bytes = Encoding.ASCII.GetBytes(token);
        try
        {
            Marshal.Copy(bytes, 0, buffer, bytes.Length);
            var value = Get(Class("NSDictionary"), "dictionaryWithObject:forKey:", data, Key("kSecValueData"));
            // Replace in place. Refusal or a locked keychain must leave the old item intact.
            int status = SecItemUpdate(Query(chain), value);
            if (status != ItemNotFound) return status == 0;
            var item = Query(chain, adding: true);
            Send(item, "addEntriesFromDictionary:", value);
            return SecItemAdd(item, 0) == 0;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            Marshal.Copy(bytes, 0, buffer, bytes.Length);
        }
    }

    [DllImport(Security)]
    private static extern int SecKeychainCopyDomainDefault(int domain, out nint keychain);
    [DllImport(Security)]
    private static extern int SecKeychainGetUserInteractionAllowed(out byte allowed);
    [DllImport(Security)]
    private static extern int SecKeychainSetUserInteractionAllowed(byte allowed);
    [DllImport(Security)]
    private static extern int SecItemCopyMatching(nint query, out nint result);
    [DllImport(Security)]
    private static extern int SecItemUpdate(nint query, nint attributes);
    [DllImport(Security)]
    private static extern int SecItemAdd(nint attributes, nint result);
    [DllImport(Security)]
    private static extern int SecItemDelete(nint query);
    [DllImport(CoreFoundation)]
    private static extern void CFRelease(nint value);
}
