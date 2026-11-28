using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Orchestrator.Application.Common.Interfaces;

namespace Orchestrator.Infrastructure.ExecutionEngine;

public sealed class ChannelWorkflowExecutionQueue : IWorkflowExecutionQueue
{
    private readonly Channel<Guid> _channel = Channel.CreateBounded<Guid>(
        new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });

    public ValueTask EnqueueAsync(Guid runId, CancellationToken cancellationToken = default) =>
        _channel.Writer.WriteAsync(runId, cancellationToken);

    public IAsyncEnumerable<Guid> ReadAllAsync(CancellationToken cancellationToken = default) =>
        _channel.Reader.ReadAllAsync(cancellationToken);
}

public sealed class InMemoryWorkflowEventStream : IWorkflowEventStream
{
    private sealed class RunStreamBuffer
    {
        public List<ExecutionStreamEvent> History { get; } = [];
        public List<Channel<ExecutionStreamEvent>> Subscribers { get; } = [];
        public bool IsCompleted { get; set; }
        public object SyncRoot { get; } = new();
    }

    private readonly ConcurrentDictionary<Guid, RunStreamBuffer> _buffers = new();

    public void Publish(ExecutionStreamEvent streamEvent)
    {
        var buffer = _buffers.GetOrAdd(streamEvent.RunId, _ => new RunStreamBuffer());
        lock (buffer.SyncRoot)
        {
            buffer.History.Add(streamEvent);
            foreach (var sub in buffer.Subscribers)
            {
                sub.Writer.TryWrite(streamEvent);
            }
        }
    }

    public void CompleteRun(Guid runId)
    {
        var buffer = _buffers.GetOrAdd(runId, _ => new RunStreamBuffer());
        lock (buffer.SyncRoot)
        {
            buffer.IsCompleted = true;
            foreach (var sub in buffer.Subscribers)
            {
                sub.Writer.TryComplete();
            }

            buffer.Subscribers.Clear();
        }
    }

    public async IAsyncEnumerable<ExecutionStreamEvent> SubscribeAsync(
        Guid runId,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var buffer = _buffers.GetOrAdd(runId, _ => new RunStreamBuffer());
        var clientChannel = Channel.CreateUnbounded<ExecutionStreamEvent>();

        lock (buffer.SyncRoot)
        {
            foreach (var pastEvent in buffer.History)
            {
                clientChannel.Writer.TryWrite(pastEvent);
            }

            if (buffer.IsCompleted)
            {
                clientChannel.Writer.TryComplete();
            }
            else
            {
                buffer.Subscribers.Add(clientChannel);
            }
        }

        try
        {
            await foreach (var evt in clientChannel.Reader.ReadAllAsync(cancellationToken))
            {
                yield return evt;
            }
        }
        finally
        {
            lock (buffer.SyncRoot)
            {
                buffer.Subscribers.Remove(clientChannel);
            }
        }
    }
}
