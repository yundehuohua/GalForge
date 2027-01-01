using GalForge.App.ViewModels;
using GalForge.Application;
using GalForge.Core.Studio;

namespace GalForge.App.Services;

/// <summary>History owns only immutable encoded bytes. Decoded images stay in the session cache.</summary>
internal sealed class StudioUndoHistory(int capacity = 64)
{
    internal abstract record Edit;
    internal sealed record Move(StudioLayerViewModel Layer, int Index) : Edit;
    internal sealed record Offset(StudioLayerViewModel Layer, int X, int Y) : Edit;
    internal sealed record Fit(int Width, int Height, Offset[] Positions) : Edit;
    internal sealed record Visibility((StudioLayerViewModel Layer, bool Visible)[] States) : Edit;
    internal sealed record Removal(StudioLayerViewModel Layer, int Index, SpriteGroupDefinition? Group,
        int GroupIndex, string Title, int Width, int Height, string? BaseDir) : Edit;

    private readonly LinkedList<Edit> _entries = new();
    private readonly Dictionary<string, byte[]> _assets = new(StringComparer.OrdinalIgnoreCase);
    public bool CanUndo => _entries.Count != 0;

    public void Push(Edit edit, StudioSessionManager session)
    {
        if (edit is Removal r && session.ImageCache.TryGetValue(r.Layer.SourceRef, out var encoded))
            _assets.TryAdd(r.Layer.SourceRef, encoded);
        _entries.AddLast(edit);
        if (_entries.Count > capacity)
        {
            var expired = _entries.First!.Value;
            _entries.RemoveFirst();
            ReleaseIfUnused(expired);
        }
    }

    public Edit? Pop(StudioSessionManager session)
    {
        if (_entries.Last is not { } last) return null;
        _entries.RemoveLast();
        if (last.Value is Removal r && _assets.TryGetValue(r.Layer.SourceRef, out var bytes))
            session.ImageCache.TryAdd(r.Layer.SourceRef, bytes);
        ReleaseIfUnused(last.Value);
        return last.Value;
    }

    private void ReleaseIfUnused(Edit edit)
    {
        if (edit is Removal r && !_entries.OfType<Removal>().Any(other =>
            StringComparer.OrdinalIgnoreCase.Equals(r.Layer.SourceRef, other.Layer.SourceRef)))
            _assets.Remove(r.Layer.SourceRef);
    }

    public void Clear()
    {
        _entries.Clear();
        _assets.Clear();
    }
}
