namespace FrontendService.Services;

// Both search arrays and info objects retain their original JSON on a cache hit.
public record CachedResponse(string Json, string Replica);

public class CacheService(IConfiguration config)
{
    private readonly int _capacity = Math.Max(1, config.GetValue("CACHE_CAPACITY", 100));
    private readonly Dictionary<string, CachedResponse> _entries = new();
    private readonly LinkedList<string> _lru = new();
    private readonly HashSet<string> _writing = new();
    private readonly object _lock = new();
    private long _generation, _hits, _misses;

    public CachedResponse? Get(string key, out long generation)
    {
        lock (_lock)
        {
            generation = _generation;
            if (_entries.TryGetValue(key, out var entry))
            {
                _hits++;
                _lru.Remove(key);
                _lru.AddFirst(key);
                return entry;
            }
            _misses++;
            return null;
        }
    }

    public void Put(string key, CachedResponse entry, long generation)
    {
        lock (_lock)
        {
            // Drop in-flight fills that crossed an invalidation or clear.
            if (generation != _generation || _writing.Contains(key)) return;
            _entries[key] = entry;
            _lru.Remove(key);
            _lru.AddFirst(key);
            if (_entries.Count > _capacity)
            {
                _entries.Remove(_lru.Last!.Value);
                _lru.RemoveLast();
            }
        }
    }

    public void Invalidate(string key, string? phase)
    {
        lock (_lock)
        {
            _generation++;
            _entries.Remove(key);
            _lru.Remove(key);
            if (phase == "begin") _writing.Add(key);
            if (phase == "end") _writing.Remove(key);
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _generation++;
            _entries.Clear();
            _lru.Clear();
        }
    }

    // Counters span the process lifetime, including explicit clears.
    public object Stats()
    {
        lock (_lock) return new { count = _entries.Count, capacity = _capacity, hits = _hits, misses = _misses };
    }
}
