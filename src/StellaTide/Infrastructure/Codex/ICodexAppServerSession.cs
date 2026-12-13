using System.Text.Json;

namespace StellaTide.Infrastructure.Codex;

public interface ICodexAppServerSession : IAsyncDisposable
{
    event EventHandler<string>? NotificationReceived;

    event EventHandler<string>? DiagnosticMessage;

    Task<JsonElement> RequestAsync(
        string method,
        object? parameters,
        CancellationToken cancellationToken);

    // An optional read timing out should not invalidate other in-flight requests.
    Task<JsonElement> RequestOptionalAsync(
        string method,
        object? parameters,
        CancellationToken cancellationToken) => RequestAsync(method, parameters, cancellationToken);
}
