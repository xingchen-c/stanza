using Stanza.Core.Lyrics;
using Stanza.Core.Models;
using Stanza.Core.Playback;

namespace Stanza.Sdk;

/// <summary>每个插件程序集公开一个无参入口，每次加载时创建新实例。</summary>
public interface IStanzaPlugin
{
    PluginFeatures Create(IPluginHost host);
}

public sealed record PluginFeatures(IPlaybackSourcePolicy? Playback = null, ILyricsProvider? Lyrics = null);

/// <summary>搜索时可借助宿主的统一规则决定是否继续召回，最终选词仍由宿主完成。</summary>
public interface IPluginHost
{
    IReadOnlyList<LyricCandidate> Rank(IEnumerable<LyricCandidate> candidates, LyricsQuery query);
    string? StripLeadingBracket(string title);
    void Log(string level, string message);
}
