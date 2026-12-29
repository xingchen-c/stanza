using System.Diagnostics;
using Stanza.Core.Models;

namespace Stanza.Core.Workflows;

/// <summary>歌词加载、候选选择和未找到/歧义结果的恢复编排。</summary>
/// <remarks>歌词行和世代由共享 LyricsContext 持有，本类只管理流程、恢复任务及结果发布。</remarks>
internal sealed class LyricsWorkflow
{
    private const int DefaultRecoveryLifetimeMs = 30_000;
    private const int DefaultIdlePollIntervalMs = 250;
    private static readonly int[] DefaultRecoveryBackoffMs = [100, 300, 500, 700, 900];

    private readonly ILyricsChoiceStore _choiceStore;
    private readonly WorkflowTasks? _tasks;
    private readonly MediaRequestIdentity? _requests;
    private readonly Func<string> _currentKey;
    private readonly int[] _recoveryBackoffMs;
    private readonly int _recoveryLifetimeMs;
    private readonly int _idlePollIntervalMs;
    private CancellationTokenSource? _recoveryCts;
    private LyricsQuery? _lastQuery;

    public LyricsWorkflow(
        ILyricsCacheStore cacheStore,
        ILyricsChoiceStore choiceStore,
        Func<string> currentKey,
        params ILyricsProvider[] providers)
        : this(
            cacheStore,
            choiceStore,
            currentKey,
            DefaultRecoveryLifetimeMs,
            DefaultIdlePollIntervalMs,
            DefaultRecoveryBackoffMs,
            providers)
    {
    }

    internal LyricsWorkflow(
        ILyricsCacheStore cacheStore,
        ILyricsChoiceStore choiceStore,
        Func<string> currentKey,
        int recoveryLifetimeMs,
        int idlePollIntervalMs,
        int[] recoveryBackoffMs,
        params ILyricsProvider[] providers)
    {
        _choiceStore = choiceStore;
        _currentKey = currentKey;
        _recoveryLifetimeMs = recoveryLifetimeMs;
        _idlePollIntervalMs = idlePollIntervalMs;
        _recoveryBackoffMs = recoveryBackoffMs;
        Lyrics = new LyricsLoader(cacheStore, providers);
    }

    internal LyricsWorkflow(LyricsLoader loader, ILyricsChoiceStore choices, PlaybackContext playback, WorkflowTasks tasks)
    {
        Lyrics = loader;
        _choiceStore = choices;
        _currentKey = () => playback.CurrentKey;
        _recoveryLifetimeMs = DefaultRecoveryLifetimeMs;
        _idlePollIntervalMs = DefaultIdlePollIntervalMs;
        _recoveryBackoffMs = DefaultRecoveryBackoffMs;
        _tasks = tasks;
        _requests = playback.Requests;
    }

    public LyricsLoader Lyrics { get; }
    internal Task RecoveryCompletion { get; private set; } = Task.CompletedTask;

    public event Action<string, LyricsLoadResult>? ResultApplied;
    public event Action<string>? StatusChanged;

    public Task<LyricsLoadResult> LoadAsync(LyricsQuery query)
    {
        _lastQuery = query;
        return LoadAsync(query, Lyrics.Generation, _tasks?.Token ?? default);
    }

    private async Task<LyricsLoadResult> LoadAsync(
        LyricsQuery query, int generation, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var revision = _requests?.Revision;
        if (FindChoice(query) is { } choice && Lyrics.HasSource(choice.SourceKey))
        {
            // 旧版普通曲目缓存可能仍是错误自动歌词，只信任明确属于此候选的缓存。
            if (await Lyrics.TryLoadCachedAsync(
                    Lyrics.CurrentCandidateCacheKey(query.Key, choice), generation, cancellationToken, query.Key) is { } cached)
                return cached;
            if (!Lyrics.IsCurrentGeneration(generation))
                return LyricsLoadResult.NotFound;

            var chosenResult = await Lyrics.LoadCandidateAsync(choice, generation, query.Key, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (chosenResult != LyricsLoadResult.NotFound || !Lyrics.IsCurrentGeneration(generation))
                return chosenResult;
            AppLog.Warn("记忆的歌词候选加载失败，退回自动匹配");
        }

        return await Lyrics.LoadAsync(query, generation, cancellationToken,
            latestQuery: () => LatestConfirmedQuery(query, generation, revision));
    }

    private LyricsQuery LatestConfirmedQuery(LyricsQuery query, int generation, long? revision)
    {
        if (IsCurrent(query.Key, generation, CancellationToken.None) &&
            _requests?.CreateContext() is { } current && current.Revision == revision &&
            current.Query.CorrectionKey == query.CorrectionKey && current.Query.DurationMs is { } durationMs)
        {
            var latestQuery = query with { DurationMs = durationMs };
            _lastQuery = latestQuery;
            return latestQuery;
        }

        return query;
    }

    private LyricCandidate? FindChoice(LyricsQuery query)
        => _choiceStore.TryGet(query.CorrectionKey, out var choice) ? choice : FindLegacyChoice(query);

    private LyricCandidate? FindLegacyChoice(LyricsQuery query)
    {
        // 旧版绑定只有歌名和歌手，已知专辑冲突时不跨版本沿用。
        if (query.CorrectionKey != query.Key && _choiceStore.TryGet(query.Key, out var legacy) &&
            (string.IsNullOrWhiteSpace(legacy?.Album) || legacy.Album.Trim() == query.Album?.Trim()))
            return legacy;
        return null;
    }

    public void ApplyResult(
        string key,
        LyricsLoadResult result,
        bool showStatus = true)
    {
        ResultApplied?.Invoke(key, result);
        if (showStatus)
            StatusChanged?.Invoke(StatusTextFor(result));
    }

    public Task<IReadOnlyList<LyricCandidate>> GetCandidatesAsync(
        LyricsQuery query, CancellationToken cancellationToken = default)
        => Lyrics.GetCandidatesAsync(query, cancellationToken);

    public async Task<bool> ApplyCandidateAsync(
        LyricsQuery query, LyricCandidate candidate, CancellationToken cancellationToken = default)
    {
        var key = query.Key;
        if (_currentKey() != key || cancellationToken.IsCancellationRequested)
            return false;

        CancelRecovery();
        var generation = Lyrics.BeginManualSelection(key);
        StatusChanged?.Invoke("正在应用所选歌词…");
        LyricsLoadResult result;
        try
        {
            result = await Lyrics.LoadCandidateAsync(candidate, generation, key, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ResumeAutomaticLoading(key, generation);
            return false;
        }

        // 世代闸门保住了 _lines，但下面每一条副作用都会污染新歌状态。
        if (!IsCurrent(key, generation, cancellationToken))
        {
            AppLog.Debug($"候选加载已过期，丢弃旧候选结果: '{candidate.Title}'");
            return false;
        }

        if (result == LyricsLoadResult.NotFound)
        {
            AppLog.Warn($"候选无歌词: '{candidate.Title}'（来源={candidate.SourceName}）");
            StatusChanged?.Invoke("所选歌词版本没有歌词，请换一个试试");
            ResumeAutomaticLoading(key, generation);
            return false;
        }

        if (result == LyricsLoadResult.Instrumental)
        {
            AppLog.Warn($"候选为纯音乐: '{candidate.Title}'（来源={candidate.SourceName}）");
            ApplyResult(key, result);
            return true;
        }

        _choiceStore.Put(query.CorrectionKey, candidate);
        ApplyResult(key, result);
        AppLog.Info(
            $"已应用用户选择的歌词: '{candidate.Title}' / {candidate.Artist}（{result}）");
        return true;
    }

    public async Task<bool> RestoreAutomaticAsync(
        LyricsQuery query, CancellationToken cancellationToken = default)
    {
        if (_currentKey() != query.Key || cancellationToken.IsCancellationRequested)
            return false;

        if (FindLegacyChoice(query) is not null)
            _choiceStore.Put(query.CorrectionKey, null);
        else
            _choiceStore.Remove(query.CorrectionKey);
        CancelRecovery();
        var generation = Lyrics.BeginManualSelection(query.Key);
        _lastQuery = query;
        Lyrics.Clear();
        StatusChanged?.Invoke("正在重新匹配歌词…");
        try
        {
            var result = await Lyrics.ReloadAutomaticAsync(query, generation, cancellationToken);
            if (!IsCurrent(query.Key, generation, cancellationToken))
                return false;
            ApplyResult(query.Key, result);
            AppLog.Info($"已恢复本曲自动歌词匹配: '{query.Title}' / {query.Artist}（{result}）");
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ResumeAutomaticLoading(query.Key, generation);
            return false;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"恢复本曲自动歌词匹配失败: {ex.Message}");
            if (IsCurrent(query.Key, generation, cancellationToken))
                StatusChanged?.Invoke("重新匹配失败，请重试");
            return false;
        }
    }

    private void ResumeAutomaticLoading(string key, int generation)
    {
        if (!IsCurrent(key, generation, CancellationToken.None) || Lyrics.Lines.Count > 0 ||
            _lastQuery is not { } query || query.Key != key)
            return;

        // 手选已作废原自动请求；失败或关闭选择器后，用当前世代重新加载。
        ScheduleRecovery(key, query, _ => Task.FromResult(RecoveryProbe.Ready(query)));
    }

    public void ScheduleRecovery(
        string key,
        LyricsQuery fallbackQuery,
        Func<CancellationToken, Task<RecoveryProbe>> readCurrentQuery,
        LyricsLoadResult initialResult = LyricsLoadResult.NotFound)
    {
        CancelRecovery();
        _lastQuery = fallbackQuery;
        var cts = new CancellationTokenSource();
        _recoveryCts = cts;
        var generation = Lyrics.Generation;
        RecoveryCompletion = _tasks is null
            ? RunRecoveryAsync(key, fallbackQuery, readCurrentQuery, generation, cts, initialResult)
            : _tasks.Run(() => RunRecoveryAsync(key, fallbackQuery, readCurrentQuery, generation, cts, initialResult));
    }

    public void CancelRecovery()
    {
        var cts = _recoveryCts;
        _recoveryCts = null;
        cts?.Cancel();
    }

    private async Task RunRecoveryAsync(
        string key,
        LyricsQuery fallbackQuery,
        Func<CancellationToken, Task<RecoveryProbe>> readCurrentQuery,
        int generation,
        CancellationTokenSource cts,
        LyricsLoadResult initialResult)
    {
        var token = cts.Token;
        var lastResult = initialResult;
        var ambiguityStatusShown = false;
        try
        {
            var stopwatch = Stopwatch.StartNew();

            await Task.Delay(300, token);
            if (!IsCurrent(key, generation, token))
                return;

            var quickProbe = await readCurrentQuery(token);
            if (!IsCurrent(key, generation, token) || quickProbe.Kind == RecoveryProbeKind.Abort)
                return;

            var quickQuery = quickProbe.Kind == RecoveryProbeKind.Ready
                ? quickProbe.Query!
                : fallbackQuery;
            AppLog.Debug($"NotFound 快速重试: {quickQuery.Title} / {quickQuery.Artist}");
            var quickResult = await LoadAsync(quickQuery, generation, token);
            if (!IsCurrent(key, generation, token))
                return;

            if (quickResult is not (LyricsLoadResult.NotFound or LyricsLoadResult.Ambiguous))
            {
                ApplyResult(key, quickResult);
                return;
            }

            if (quickResult == LyricsLoadResult.Ambiguous)
                lastResult = quickResult;
            ambiguityStatusShown = lastResult == LyricsLoadResult.Ambiguous;
            ApplyResult(key, lastResult, showStatus: ambiguityStatusShown);
            var attempt = 0;
            while (attempt < _recoveryBackoffMs.Length)
            {
                await Task.Delay(_recoveryBackoffMs[attempt], token);
                token.ThrowIfCancellationRequested();

                if (Lyrics.Lines.Count > 0 || !IsCurrent(key, generation, token))
                    return;

                var probe = await readCurrentQuery(token);
                if (!IsCurrent(key, generation, token) || probe.Kind == RecoveryProbeKind.Abort)
                    return;

                if (probe.Kind == RecoveryProbeKind.Retry)
                {
                    if (stopwatch.ElapsedMilliseconds > _recoveryLifetimeMs)
                    {
                        AppLog.Info(
                            $"歌词恢复等待超过 {_recoveryLifetimeMs}ms 仍不可读，保留结果={lastResult}: key={key}");
                        ApplyResult(key, lastResult, showStatus: !ambiguityStatusShown);
                        return;
                    }

                    await Task.Delay(_idlePollIntervalMs, token);
                    if (!IsCurrent(key, generation, token))
                        return;
                    continue;
                }

                attempt++;
                var query = probe.Query!;
                AppLog.Debug($"NotFound 后台补抓第 {attempt} 次: {query.Title} / {query.Artist}");
                var result = await LoadAsync(query, generation, token);
                if (!IsCurrent(key, generation, token))
                    return;

                if (result is LyricsLoadResult.NotFound or LyricsLoadResult.Ambiguous)
                {
                    if (result == LyricsLoadResult.Ambiguous)
                        lastResult = result;
                    continue;
                }

                AppLog.Info($"NotFound 后台补抓得到确定结果: {result}");
                ApplyResult(key, result);
                return;
            }

            if (!IsCurrent(key, generation, token))
                return;
            AppLog.Info($"歌词补抓 {_recoveryBackoffMs.Length} 次未确定，保留结果={lastResult}");
            ApplyResult(key, lastResult, showStatus: !ambiguityStatusShown);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // 切歌/断开/手选导致的正常取消，占位由取消发起方负责重设。
        }
        catch (Exception ex)
        {
            AppLog.Error($"NotFound 恢复调度异常: {ex.Message}");
            if (IsCurrent(key, generation, token))
                ApplyResult(key, lastResult, showStatus: !ambiguityStatusShown);
        }
        finally
        {
            cts.Dispose();
            if (ReferenceEquals(_recoveryCts, cts))
                _recoveryCts = null;
        }
    }

    private bool IsCurrent(string key, int generation, CancellationToken token)
        => !token.IsCancellationRequested && _currentKey() == key && Lyrics.IsCurrentGeneration(generation);

    private static string StatusTextFor(LyricsLoadResult result)
    {
        return result switch
        {
            LyricsLoadResult.Loaded => string.Empty,
            LyricsLoadResult.Ambiguous => "歌词匹配不确定，可手动选择",
            LyricsLoadResult.Instrumental => "此歌曲为没有填词的纯音乐，请您欣赏",
            _ => "未找到歌词"
        };
    }
}
