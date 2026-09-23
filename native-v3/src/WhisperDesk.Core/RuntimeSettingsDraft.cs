using System.Collections.ObjectModel;

namespace WhisperDesk.Core;

public sealed class RuntimeSettingsPending
{
    private readonly RuntimeSettingsDraft _owner;
    internal readonly long Epoch;
    internal readonly IReadOnlyDictionary<string, long> Generations;

    internal RuntimeSettingsPending(RuntimeSettingsDraft owner, long epoch,
        Dictionary<string, string> settings, Dictionary<string, long> generations)
    {
        _owner = owner;
        Epoch = epoch;
        Settings = new ReadOnlyDictionary<string, string>(settings);
        Generations = new ReadOnlyDictionary<string, long>(generations);
    }

    public IReadOnlyDictionary<string, string> Settings { get; }
    internal bool IsOwnedBy(RuntimeSettingsDraft draft) => ReferenceEquals(_owner, draft);
}

public sealed class RuntimeSettingsDraft
{
    private static readonly HashSet<string> KnownKeys = new(
        RuntimeSetupPolicy.EditKeys.Append(RuntimeSetupPolicy.SelectionKey), StringComparer.Ordinal);
    private Dictionary<string, string?> _committed;
    private readonly Dictionary<string, DirtyValue> _dirty = new(StringComparer.Ordinal);
    private long _nextGeneration;
    private long _epoch;

    public RuntimeSettingsDraft(IReadOnlyDictionary<string, string?> committed) =>
        _committed = CopyKnown(committed);

    public IReadOnlyDictionary<string, string?> Raw
    {
        get
        {
            var snapshot = new Dictionary<string, string?>(_committed, StringComparer.Ordinal);
            foreach (var (key, value) in _dirty) snapshot[key] = value.Value;
            return new ReadOnlyDictionary<string, string?>(snapshot);
        }
    }

    public bool HasPendingChanges => _dirty.Count != 0;

    public void Edit(IReadOnlyDictionary<string, string> changedRawFields)
    {
        var patch = RuntimeSetupPolicy.BuildEditPatch(changedRawFields);
        foreach (var (key, value) in patch) _dirty[key] = new(value, ++_nextGeneration);
    }

    public RuntimeSettingsPending CapturePending()
    {
        var settings = _dirty.ToDictionary(static pair => pair.Key, static pair => pair.Value.Value, StringComparer.Ordinal);
        var generations = _dirty.ToDictionary(static pair => pair.Key, static pair => pair.Value.Generation, StringComparer.Ordinal);
        return new(this, _epoch, settings, generations);
    }

    public void Acknowledge(RuntimeSettingsPending saved)
    {
        ArgumentNullException.ThrowIfNull(saved);
        if (!saved.IsOwnedBy(this) || saved.Epoch != _epoch)
            throw new ArgumentException("The pending settings snapshot belongs to a different draft state.", nameof(saved));
        foreach (var (key, generation) in saved.Generations)
        {
            if (!_dirty.TryGetValue(key, out var current) || current.Generation != generation) continue;
            _committed[key] = saved.Settings[key];
            _dirty.Remove(key);
        }
    }

    public void ResetCommitted(IReadOnlyDictionary<string, string?> committed)
    {
        if (_dirty.Count != 0) throw new InvalidOperationException("Pending edits must be saved before resetting committed settings.");
        _committed = CopyKnown(committed);
        _epoch++;
    }

    private static Dictionary<string, string?> CopyKnown(IReadOnlyDictionary<string, string?> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (key, value) in source)
            if (KnownKeys.Contains(key)) result[key] = value;
        return result;
    }

    private sealed record DirtyValue(string Value, long Generation);
}
