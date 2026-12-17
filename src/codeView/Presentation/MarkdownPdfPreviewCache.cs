namespace CodeView.Presentation;

internal readonly record struct PdfPreviewPageKey(int PageIndex, int ZoomPercent);

internal sealed class BoundedLruCache<TKey, TValue> : IDisposable
    where TKey : notnull
    where TValue : class, IDisposable
{
    private readonly int _capacity;
    private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> _map = [];
    private readonly LinkedList<(TKey Key, TValue Value)> _lru = [];
    private bool _disposed;

    public BoundedLruCache(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _capacity = capacity;
    }

    public int Capacity => _capacity;
    public int Count => _map.Count;

    public bool TryGet(TKey key, out TValue? value)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_map.TryGetValue(key, out var node))
        {
            _lru.Remove(node);
            _lru.AddLast(node);
            value = node.Value.Value;
            return true;
        }
        value = null;
        return false;
    }

    public void Put(TKey key, TValue value, Action<TKey, TValue>? onEvict = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(value);

        if (_map.TryGetValue(key, out var existing))
        {
            var oldVal = existing.Value.Value;
            _lru.Remove(existing);
            _map.Remove(key);
            if (!ReferenceEquals(oldVal, value))
            {
                onEvict?.Invoke(key, oldVal);
                oldVal.Dispose();
            }
        }

        var node = new LinkedListNode<(TKey Key, TValue Value)>((key, value));
        _lru.AddLast(node);
        _map.Add(key, node);

        while (_map.Count > _capacity && _lru.First is { } oldest)
        {
            _lru.RemoveFirst();
            _map.Remove(oldest.Value.Key);
            onEvict?.Invoke(oldest.Value.Key, oldest.Value.Value);
            oldest.Value.Value.Dispose();
        }
    }

    public void Clear(Action<TKey, TValue>? onEvict = null)
    {
        while (_lru.First is { } first)
        {
            _lru.RemoveFirst();
            _map.Remove(first.Value.Key);
            onEvict?.Invoke(first.Value.Key, first.Value.Value);
            first.Value.Value.Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        Clear();
        _disposed = true;
    }
}
