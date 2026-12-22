using System.Collections.Concurrent;

namespace GalForge.Core.Operations;

public interface IDiagnosticSink
{
    void Report(DiagnosticMessage message);
}

public sealed class NullDiagnosticSink : IDiagnosticSink
{
    public static readonly NullDiagnosticSink Instance = new();
    public void Report(DiagnosticMessage message) { }
}

public sealed class ListDiagnosticSink : IDiagnosticSink
{
    private readonly ConcurrentQueue<DiagnosticMessage> _items = new();

    public void Report(DiagnosticMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        _items.Enqueue(message);
    }

    public IReadOnlyList<DiagnosticMessage> Snapshot() => _items.ToArray();

    public void Clear()
    {
        while (_items.TryDequeue(out _)) { }
    }
}
