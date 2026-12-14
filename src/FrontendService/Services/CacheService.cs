using System.Collections.Concurrent;
using FrontendService.Models;

namespace FrontendService.Services;

public class CacheService
{
    private const int MaxCapacity = 100;
    private readonly ConcurrentDictionary<int, BookInfo> _cache = new();
    private readonly LinkedList<int> _lruList = new();
    private readonly object _lock = new();

    public BookInfo? Get(int id)
    {
        lock (_lock)
        {
            if (_cache.TryGetValue(id, out var book))
            {
                _lruList.Remove(id);
                _lruList.AddFirst(id);
                return book;
            }
            return null;
        }
    }

    public void Put(int id, BookInfo book)
    {
        lock (_lock)
        {
            if (_cache.ContainsKey(id))
            {
                _cache[id] = book;
                _lruList.Remove(id);
                _lruList.AddFirst(id);
                return;
            }

            if (_cache.Count >= MaxCapacity)
            {
                var last = _lruList.Last;
                if (last != null)
                {
                    _lruList.RemoveLast();
                    _cache.TryRemove(last.Value, out _);
                }
            }

            _cache[id] = book;
            _lruList.AddFirst(id);
        }
    }

    public void Invalidate(int id)
    {
        lock (_lock)
        {
            _cache.TryRemove(id, out _);
            _lruList.Remove(id);
        }
    }
}