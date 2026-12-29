namespace Stanza.Infrastructure.Plugins;

/// <summary>在插件边界检查返回数据，避免错误的来源标识把候选路由给其他插件。</summary>
internal sealed class PluginLyricsProvider : ILyricsProvider
{
    private readonly PluginLifetime _lifetime;
    public string Key { get; }
    public string Name { get; }

    internal PluginLyricsProvider(ILyricsProvider source, PluginLifetime? lifetime = null)
    {
        Key = source.Key;
        Name = source.Name;
        _lifetime = lifetime ?? new PluginLifetime(lyrics: source);
    }

    public async Task<IReadOnlyList<LyricCandidate>> GetCandidatesAsync(LyricsQuery query)
    {
        if (!_lifetime.TryEnterLyrics(out var source)) return [];
        try
        {
            // 计数覆盖真实 Task，外层搜索超时不会提前释放插件。
            var results = await Task.Run(() => source!.GetCandidatesAsync(query)).ConfigureAwait(false);
            return results.Where(c => c is { Title: not null, Artist: not null } && c.SourceKey == Key &&
                !string.IsNullOrWhiteSpace(c.Id)).ToArray();
        }
        finally
        {
            source = null;
            _lifetime.Exit();
        }
    }

    public async Task<LyricsResult> LoadCandidateAsync(LyricCandidate candidate)
    {
        if (!_lifetime.TryEnterLyrics(out var source)) return new LyricsResult(LyricsLoadResult.NotFound, []);
        try
        {
            var result = await Task.Run(() => source!.LoadCandidateAsync(candidate)).ConfigureAwait(false);
            if (result.Status == LyricsLoadResult.Instrumental)
                return new LyricsResult(LyricsLoadResult.Instrumental, []);
            if (result.Status == LyricsLoadResult.Loaded && result.Lines is { Count: > 0 } &&
                result.Lines.All(line => line is { Text: not null }))
                return new LyricsResult(LyricsLoadResult.Loaded, result.Lines.ToArray());
            return new LyricsResult(LyricsLoadResult.NotFound, []);
        }
        finally
        {
            source = null;
            _lifetime.Exit();
        }
    }
}
