namespace StellaTide.Application;

public interface ICodexActivitySignalSource : IAsyncDisposable
{
    event Action<CodexActivitySignal>? SignalReceived;

    Task StartAsync(CancellationToken cancellationToken = default);

    void AcknowledgeCompletion(CodexActivitySignal start);
}
