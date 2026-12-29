using Stanza.Sdk;

namespace Stanza.Infrastructure.Plugins;

/// <summary>退役只阻止新调用；来源真正返回后才释放入口与加载上下文。</summary>
internal sealed class PluginLifetime(PluginLoadContext? context = null, IStanzaPlugin? entry = null,
    IPlaybackSourcePolicy? playback = null, ILyricsProvider? lyrics = null)
{
    private readonly object _gate = new();
    private PluginLoadContext? _context = context;
    private IStanzaPlugin? _entry = entry;
    private IPlaybackSourcePolicy? _playback = playback;
    private ILyricsProvider? _lyrics = lyrics;
    private int _calls;
    private bool _retired;

    internal bool TryEnterPlayback(out IPlaybackSourcePolicy? source)
    {
        lock (_gate)
        {
            source = _retired ? null : _playback;
            if (source is null) return false;
            _calls++;
            return true;
        }
    }

    internal bool TryEnterLyrics(out ILyricsProvider? source)
    {
        lock (_gate)
        {
            source = _retired ? null : _lyrics;
            if (source is null) return false;
            _calls++;
            return true;
        }
    }

    internal void Exit()
    {
        lock (_gate)
        {
            _calls--;
            if (_retired && _calls == 0) QueueRelease();
        }
    }

    internal void Retire()
    {
        lock (_gate)
        {
            _retired = true;
            _playback = null;
            _lyrics = null;
            if (_calls == 0) QueueRelease();
        }
    }

    private void QueueRelease()
    {
        var context = _context;
        var entry = _entry;
        _context = null;
        _entry = null;
        if (context is null && entry is null) return;
        // 不在 Dispatcher 或最后一个调用者的线程上等待插件退出。
        _ = Task.Run(() =>
        {
            try { (entry as IDisposable)?.Dispose(); }
            catch (Exception ex) { AppLog.Warn($"插件释放失败: {ex.Message}"); }
            try { context?.Unload(); }
            catch (Exception ex) { AppLog.Warn($"插件上下文卸载失败: {ex.Message}"); }
        });
    }
}
