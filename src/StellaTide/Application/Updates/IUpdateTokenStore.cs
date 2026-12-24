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
