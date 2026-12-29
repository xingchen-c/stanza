using Stanza.Core.Playback.Policies;
using Stanza.Sdk;

namespace Stanza.Plugin.QQMusic;

/// <summary>QQ 音乐插件入口，提供播放策略与歌词源。</summary>
public sealed class QqMusicPlugin : IStanzaPlugin
{
    public PluginFeatures Create(IPluginHost host)
        => new(new QqMusicPlaybackSourcePolicy(), new QqMusicLyricsProvider(host));
}
