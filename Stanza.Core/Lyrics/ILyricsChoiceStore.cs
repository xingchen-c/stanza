using Stanza.Core.Models;

namespace Stanza.Core.Lyrics;

internal interface ILyricsChoiceStore
{
    void Initialize();
    bool TryGet(string key, out LyricCandidate? candidate);
    // 命中但候选为 null 表示本专辑显式使用自动匹配，不回退到旧版通用手选。
    void Put(string key, LyricCandidate? candidate);
    void Remove(string key);
    void Clear();
}
