namespace ScreenTranslator.Services;

/// <summary>
/// Bounded, thread-safe in-memory LRU cache for recent translation results.
/// Caps both entry count and per-entry text size so memory footprint stays under ~150 KB.
/// </summary>
internal sealed class TranslationResultCache
{
  internal const int DefaultCapacity = 96;
  internal const int DefaultMaxTextLength = 4000;

  private readonly int _capacity;
  private readonly int _maxTextLength;
  private readonly object _sync = new();
  private readonly Dictionary<CacheKey, LinkedListNode<CacheEntry>> _map;
  private readonly LinkedList<CacheEntry> _lru = new();

  internal TranslationResultCache(int capacity = DefaultCapacity, int maxTextLength = DefaultMaxTextLength)
  {
    _capacity = Math.Max(1, capacity);
    _maxTextLength = Math.Max(64, maxTextLength);
    _map = new Dictionary<CacheKey, LinkedListNode<CacheEntry>>(_capacity);
  }

  internal int Count
  {
    get
    {
      lock (_sync)
      {
        return _map.Count;
      }
    }
  }

  internal bool TryGet(string providerId, string from, string to, string text, out string translated)
  {
    translated = string.Empty;
    if (string.IsNullOrWhiteSpace(text) || text.Length > _maxTextLength)
    {
      return false;
    }

    var key = CacheKey.Create(providerId, from, to, text);
    lock (_sync)
    {
      if (!_map.TryGetValue(key, out var node))
      {
        return false;
      }

      if (!ReferenceEquals(node, _lru.First))
      {
        _lru.Remove(node);
        _lru.AddFirst(node);
      }

      translated = node.Value.Translated;
      return true;
    }
  }

  internal void Set(string providerId, string from, string to, string text, string translated)
  {
    if (string.IsNullOrWhiteSpace(text) ||
        string.IsNullOrWhiteSpace(translated) ||
        text.Length > _maxTextLength ||
        translated.Length > _maxTextLength * 2)
    {
      return;
    }

    var key = CacheKey.Create(providerId, from, to, text);
    lock (_sync)
    {
      if (_map.TryGetValue(key, out var existing))
      {
        existing.Value = new CacheEntry(key, translated);
        if (!ReferenceEquals(existing, _lru.First))
        {
          _lru.Remove(existing);
          _lru.AddFirst(existing);
        }

        return;
      }

      var node = new LinkedListNode<CacheEntry>(new CacheEntry(key, translated));
      _lru.AddFirst(node);
      _map[key] = node;

      while (_map.Count > _capacity && _lru.Last is { } oldest)
      {
        _lru.RemoveLast();
        _map.Remove(oldest.Value.Key);
      }
    }
  }

  internal void Clear()
  {
    lock (_sync)
    {
      _map.Clear();
      _lru.Clear();
    }
  }

  private readonly record struct CacheEntry(CacheKey Key, string Translated);

  private readonly struct CacheKey : IEquatable<CacheKey>
  {
    private readonly string _providerId;
    private readonly string _from;
    private readonly string _to;
    private readonly string _text;

    private CacheKey(string providerId, string from, string to, string text)
    {
      _providerId = providerId;
      _from = from;
      _to = to;
      _text = text;
    }

    public static CacheKey Create(string providerId, string from, string to, string text)
    {
      return new CacheKey(
        (providerId ?? string.Empty).Trim().ToLowerInvariant(),
        (from ?? string.Empty).Trim().ToLowerInvariant(),
        (to ?? string.Empty).Trim().ToLowerInvariant(),
        text);
    }

    public bool Equals(CacheKey other)
    {
      return string.Equals(_providerId, other._providerId, StringComparison.Ordinal) &&
             string.Equals(_from, other._from, StringComparison.Ordinal) &&
             string.Equals(_to, other._to, StringComparison.Ordinal) &&
             string.Equals(_text, other._text, StringComparison.Ordinal);
    }

    public override bool Equals(object? obj) => obj is CacheKey other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(_providerId, _from, _to, _text);
  }
}
