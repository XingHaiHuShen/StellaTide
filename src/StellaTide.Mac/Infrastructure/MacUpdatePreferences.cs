using StellaTide.Application.Updates;

namespace StellaTide.Mac.Infrastructure;

// Defaults holds just a menu choice. Remembering that a token was saved lets
// anonymous checks and the settings page leave even a locked keychain alone.
internal sealed class MacUpdatePreferences(IMacUpdateKeychain keychain, int choice, Action<int> saveChoice)
{
    private const int Anonymous = 0;
    private const int Personal = 1;
    private const int AnonymousWithToken = 2;

    internal UpdateAccess InitialAccess { get; } = new(choice is Personal or AnonymousWithToken,
        choice == Personal ? UpdateChannel.GitHubPersonal : UpdateChannel.GitHubAnonymous);

    internal string? ReadToken(bool allowInteraction) => keychain.Read(allowInteraction);

    internal void Select(UpdateChannel channel) =>
        saveChoice(channel == UpdateChannel.GitHubPersonal ? Personal : AnonymousWithToken);

    internal bool TrySave(string candidate)
    {
        if (!keychain.TrySave(candidate)) return false;
        saveChoice(Personal);
        return true;
    }

    internal bool TryRemove()
    {
        if (!keychain.TryRemove()) return false;
        saveChoice(Anonymous);
        return true;
    }
}
