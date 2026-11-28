namespace Orchestrator.Application.Common.Interfaces;

public sealed record ExecutionStreamEvent(
    string EventType,
    Guid RunId,
    string? NodeId,
    string? NodeLabel,
    string Status,
    string? OutputChunk,
    long? DurationMs,
    DateTimeOffset TimestampUtc);

public interface IWorkflowExecutionQueue
{
    ValueTask EnqueueAsync(Guid runId, CancellationToken cancellationToken = default);
    IAsyncEnumerable<Guid> ReadAllAsync(CancellationToken cancellationToken = default);
}

public interface IWorkflowEventStream
{
    void Publish(ExecutionStreamEvent streamEvent);
    void CompleteRun(Guid runId);
    IAsyncEnumerable<ExecutionStreamEvent> SubscribeAsync(Guid runId, CancellationToken cancellationToken = default);
}
