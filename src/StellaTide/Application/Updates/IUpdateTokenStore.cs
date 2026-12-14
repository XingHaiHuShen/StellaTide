namespace StellaTide.Application.Updates;

internal interface IUpdateTokenStore
{
    bool HasToken { get; }
    bool UsePersonal { get; }
    string? ReadToken();
    bool TrySave(string token);
    bool TrySelect(bool personal);
    bool TryRemove();
}

internal sealed record PersonalUpdateChannel(IPersonalUpdateSource Source, IUpdateTokenStore Store);

internal enum UpdateChannel
{
    GitHubAnonymous,
    GitHubPersonal
}

// The preference survives a failed check. Only the check that fell back uses the anonymous source.
internal sealed record UpdateAccess(bool HasToken, UpdateChannel Preferred, bool Verified = false,
    UpdateQueryFailure? Fallback = null)
{
    internal UpdateChannel Effective => Fallback is null ? Preferred : UpdateChannel.GitHubAnonymous;
}
