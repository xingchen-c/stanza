namespace Stanza.Core.Lyrics;

internal interface ILyricsOffsetStore
{
    const int MaximumOffsetMs = 10_000;
    void Initialize();
    int Get(string key, string? correctionKey = null);
    bool Set(string key, int offsetMs, bool keepZero = false);
}
