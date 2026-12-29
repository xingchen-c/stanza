using Stanza.Core.Playback.Policies;
using Stanza.Sdk;

namespace Stanza.Plugin.NetEase;

/// <summary>网易云音乐插件入口，提供播放策略与歌词源。</summary>
public sealed class NeteasePlugin : IStanzaPlugin
{
    public PluginFeatures Create(IPluginHost host)
        => new(new NeteasePlaybackSourcePolicy(), new NeteaseLyricsProvider(host));
}
