using Stanza.Sdk;

namespace Stanza.Plugin.Lrclib;

/// <summary>LRCLIB 插件入口，提供歌词源。</summary>
public sealed class LrclibPlugin : IStanzaPlugin
{
    public PluginFeatures Create(IPluginHost host)
        => new(Lyrics: new LrclibLyricsProvider(host));
}
