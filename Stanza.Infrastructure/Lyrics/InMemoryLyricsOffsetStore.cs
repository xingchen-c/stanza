namespace Stanza.Infrastructure.Lyrics;

/// <summary>数据库不可用时保留本次运行中的单曲偏移。</summary>
internal sealed class InMemoryLyricsOffsetStore : ILyricsOffsetStore
{
    private readonly Dictionary<string, int> _items = [];

    public void Initialize() { }

    public int Get(string key, string? correctionKey = null) =>
        correctionKey is not null && _items.TryGetValue(correctionKey, out var value) ? value : _items.GetValueOrDefault(key);

    public bool Set(string key, int offsetMs, bool keepZero = false)
    {
        if (offsetMs == 0 && !keepZero)
            _items.Remove(key);
        else
            _items[key] = offsetMs;
        return true;
    }
}
