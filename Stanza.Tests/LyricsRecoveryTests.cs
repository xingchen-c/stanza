using System.Collections.Concurrent;
using Stanza.Core.Models;
using Stanza.Core.Lyrics;
using Stanza.Tests.TestDoubles;
using Xunit;

namespace Stanza.Tests;

public class LyricsRecoveryTests
{
    private static readonly LyricsQuery Query = new("测试歌曲", "测试歌手", 180_000);

    [Theory]
    [InlineData(LyricsLoadResult.NotFound, "未找到歌词")]
    [InlineData(LyricsLoadResult.Ambiguous, "歌词匹配不确定，可手动选择")]
    [InlineData(LyricsLoadResult.Loaded, "")]
    [InlineData(LyricsLoadResult.Instrumental, "此歌曲为没有填词的纯音乐，请您欣赏")]
    public void 关闭状态提示仍应发布业务结果且默认调用立即提示(LyricsLoadResult result, string expectedStatus)
    {
        var coordinator = CreateCoordinator(new CountingLyricsProvider(result), () => Query.Key, 500, 10, [10]);
        var results = new List<LyricsLoadResult>();
        var statuses = new List<string>();
        coordinator.ResultApplied += (_, applied) => results.Add(applied);
        coordinator.StatusChanged += statuses.Add;

        coordinator.ApplyResult(Query.Key, result, showStatus: false);

        Assert.Equal([result], results);
        Assert.Empty(statuses);

        coordinator.ApplyResult(Query.Key, result);

        Assert.Equal([result, result], results);
        Assert.Equal([expectedStatus], statuses);
    }

    [Fact]
    public async Task 暂停期间补抓应重试而非终止()
    {
        var provider = new CountingLyricsProvider(LyricsLoadResult.NotFound);
        var coordinator = CreateCoordinator(
            provider,
            () => Query.Key,
            recoveryLifetimeMs: 1000,
            idlePollIntervalMs: 10,
            recoveryBackoffMs: [10]);
        var probes = new ConcurrentQueue<RecoveryProbe>([
            RecoveryProbe.Retry(),
            RecoveryProbe.Ready(Query),
            RecoveryProbe.Abort()
        ]);

        coordinator.ScheduleRecovery(
            Query.Key,
            Query,
            _ => Task.FromResult(
                probes.TryDequeue(out var probe) ? probe : RecoveryProbe.Abort()));

        await WaitUntilAsync(() => provider.LoadCount >= 2, TimeSpan.FromSeconds(2));
        coordinator.CancelRecovery();

        Assert.True(provider.LoadCount >= 2);
    }

    [Fact]
    public async Task 探测持续不可读应最终落地为未找到而非静默退出()
    {
        var provider = new CountingLyricsProvider(LyricsLoadResult.NotFound);
        var coordinator = CreateCoordinator(
            provider,
            () => Query.Key,
            recoveryLifetimeMs: 40,
            idlePollIntervalMs: 10,
            recoveryBackoffMs: [10]);
        var status = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.StatusChanged += text =>
        {
            if (text == "未找到歌词")
                status.TrySetResult(text);
        };

        coordinator.ScheduleRecovery(Query.Key, Query, _ => Task.FromResult(RecoveryProbe.Retry()));

        Assert.Equal("未找到歌词", await status.Task.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task 探测返回终止时不应再改动状态()
    {
        var provider = new CountingLyricsProvider(LyricsLoadResult.NotFound);
        var coordinator = CreateCoordinator(
            provider,
            () => Query.Key,
            recoveryLifetimeMs: 500,
            idlePollIntervalMs: 10,
            recoveryBackoffMs: [10]);
        var resultCount = 0;
        var statusCount = 0;
        coordinator.ResultApplied += (_, _) => Interlocked.Increment(ref resultCount);
        coordinator.StatusChanged += _ => Interlocked.Increment(ref statusCount);

        var probeCount = 0;
        coordinator.ScheduleRecovery(Query.Key, Query, _ =>
        {
            probeCount++;
            return Task.FromResult(RecoveryProbe.Abort());
        });
        await coordinator.RecoveryCompletion.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(1, probeCount);
        Assert.Equal(0, provider.LoadCount);
        Assert.Equal(0, resultCount);
        Assert.Equal(0, statusCount);
    }

    [Fact]
    public async Task 迟到的候选应用应整体放弃且不产生任何副作用()
    {
        var provider = new GatedLyricsProvider();
        var choiceStore = new RecordingLyricsChoiceStore();
        var currentKey = Query.Key;
        var coordinator = CreateCoordinator(
            provider,
            () => currentKey,
            choiceStore: choiceStore,
            recoveryLifetimeMs: 500,
            idlePollIntervalMs: 10,
            recoveryBackoffMs: [10]);
        var candidate = new LyricCandidate(
            provider.Key,
            provider.Name,
            "old-candidate",
            "旧候选",
            Query.Artist,
            null,
            null,
            null);
        var gate = provider.Gate(candidate.Title);
        var resultCount = 0;
        var statuses = new List<string>();
        coordinator.ResultApplied += (_, _) => Interlocked.Increment(ref resultCount);
        coordinator.StatusChanged += statuses.Add;

        var applyTask = coordinator.ApplyCandidateAsync(Query, candidate);
        currentKey = "新歌\u0001新歌手";
        coordinator.Lyrics.InvalidateInFlight();
        gate.SetResult(new LyricsResult(
            LyricsLoadResult.Loaded,
            [new LyricLine(0, "旧候选第一行")]));

        Assert.False(await applyTask);
        Assert.Empty(choiceStore.WrittenKeys);
        Assert.Equal(0, resultCount);
        Assert.Equal(["正在应用所选歌词…"], statuses);
    }

    [Fact]
    public async Task 取消恢复循环属于正常终止()
    {
        var provider = new CountingLyricsProvider(LyricsLoadResult.NotFound);
        var coordinator = CreateCoordinator(
            provider,
            () => Query.Key,
            recoveryLifetimeMs: 1000,
            idlePollIntervalMs: 10,
            recoveryBackoffMs: [10]);
        var resultCount = 0;
        var statuses = new List<string>();
        coordinator.ResultApplied += (_, _) => Interlocked.Increment(ref resultCount);
        coordinator.StatusChanged += statuses.Add;

        coordinator.ScheduleRecovery(Query.Key, Query, _ => Task.FromResult(RecoveryProbe.Retry()));
        coordinator.CancelRecovery();
        await coordinator.RecoveryCompletion.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(0, resultCount);
        Assert.Empty(statuses);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 歧义候选等待可信时长且最终状态保留歧义或确定歌词(bool durationBecomesReady)
    {
        var provider = new AmbiguousProvider();
        var query = Query with { DurationMs = null };
        var coordinator = CreateCoordinator(provider, () => Query.Key, 1000, 10, [10]);
        var results = new List<LyricsLoadResult>();
        var statuses = new List<string>();
        coordinator.ResultApplied += (_, result) => results.Add(result);
        coordinator.StatusChanged += statuses.Add;
        var probeCount = 0;

        coordinator.ScheduleRecovery(Query.Key, query, _ => Task.FromResult(RecoveryProbe.Ready(
            durationBecomesReady && ++probeCount > 1 ? Query : query)));
        await coordinator.RecoveryCompletion.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(LyricsLoadResult.Ambiguous, results[0]);
        Assert.Equal(durationBecomesReady ? LyricsLoadResult.Loaded : LyricsLoadResult.Ambiguous, results[^1]);
        Assert.Equal(durationBecomesReady ? ["确定版本"] : [], coordinator.Lyrics.Lines.Select(l => l.Text));
        Assert.Equal(durationBecomesReady ? ["歌词匹配不确定，可手动选择", ""] : ["歌词匹配不确定，可手动选择"], statuses);
    }

    [Fact]
    public async Task 歧义后的元数据持续不可读不应改称未找到歌词()
    {
        var coordinator = CreateCoordinator(new AmbiguousProvider(), () => Query.Key, 40, 10, [10]);
        var query = Query with { DurationMs = null };
        var results = new List<LyricsLoadResult>();
        coordinator.ResultApplied += (_, result) => results.Add(result);
        var firstProbe = true;
        coordinator.ScheduleRecovery(Query.Key, query, _ =>
        {
            var probe = firstProbe ? RecoveryProbe.Ready(query) : RecoveryProbe.Retry();
            firstProbe = false;
            return Task.FromResult(probe);
        });

        await coordinator.RecoveryCompletion.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.NotEmpty(results);
        Assert.All(results, result => Assert.Equal(LyricsLoadResult.Ambiguous, result));
    }

    [Fact]
    public async Task 首次歧义在快速重试确定后应直接清除状态()
    {
        var coordinator = CreateCoordinator(new AmbiguousProvider(), () => Query.Key, 1000, 10, [10]);
        var query = Query with { DurationMs = null };
        var statuses = new List<string>();
        coordinator.StatusChanged += statuses.Add;

        var initialResult = await coordinator.LoadAsync(query);
        Assert.Equal(LyricsLoadResult.Ambiguous, initialResult);
        coordinator.ApplyResult(Query.Key, initialResult, showStatus: false);
        Assert.Empty(statuses);

        coordinator.ScheduleRecovery(Query.Key, query, _ => Task.FromResult(RecoveryProbe.Ready(Query)), initialResult);
        await coordinator.RecoveryCompletion.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal([""], statuses);
        Assert.Equal(["确定版本"], coordinator.Lyrics.Lines.Select(line => line.Text));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 任一轮歧义证据不应被后续未找到降级或重复提示(bool initiallyAmbiguous)
    {
        ILyricsProvider provider = initiallyAmbiguous
            ? new CountingLyricsProvider(LyricsLoadResult.NotFound)
            : new AmbiguousProvider(candidateSearchCount: 1);
        var query = Query with { DurationMs = null };
        var coordinator = CreateCoordinator(provider, () => Query.Key, 1000, 10, [10, 10]);
        var results = new List<LyricsLoadResult>();
        var statuses = new List<string>();
        coordinator.ResultApplied += (_, result) => results.Add(result);
        coordinator.StatusChanged += statuses.Add;

        coordinator.ScheduleRecovery(Query.Key, query, _ => Task.FromResult(RecoveryProbe.Ready(query)),
            initiallyAmbiguous ? LyricsLoadResult.Ambiguous : LyricsLoadResult.NotFound);
        await coordinator.RecoveryCompletion.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.NotEmpty(results);
        Assert.All(results, result => Assert.Equal(LyricsLoadResult.Ambiguous, result));
        Assert.Equal(["歌词匹配不确定，可手动选择"], statuses);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task 有效恢复异常包括非主动取消应发布终态(bool afterQuickRetry, bool unexpectedCancellation)
    {
        var query = Query with { DurationMs = null };
        var coordinator = CreateCoordinator(new AmbiguousProvider(), () => Query.Key, 1000, 10, [10]);
        var results = new List<LyricsLoadResult>();
        var statuses = new List<string>();
        coordinator.ResultApplied += (_, result) => results.Add(result);
        coordinator.StatusChanged += statuses.Add;
        var probeCount = 0;

        coordinator.ScheduleRecovery(Query.Key, query, _ =>
        {
            if (afterQuickRetry && ++probeCount == 1)
                return Task.FromResult(RecoveryProbe.Ready(query));
            throw unexpectedCancellation ? new OperationCanceledException("探测自行取消") : new InvalidOperationException("探测失败");
        });
        await coordinator.RecoveryCompletion.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(afterQuickRetry ? LyricsLoadResult.Ambiguous : LyricsLoadResult.NotFound, results[^1]);
        Assert.Equal(afterQuickRetry ? ["歌词匹配不确定，可手动选择"] : ["未找到歌词"], statuses);
    }

    private sealed class AmbiguousProvider(int candidateSearchCount = int.MaxValue) : ILyricsProvider
    {
        private int _searchCount;
        public string Key => "Ambiguous";
        public string Name => "歧义测试源";
        public Task<LyricsResult> LoadAsync(LyricsQuery query) => throw new InvalidOperationException();
        public Task<IReadOnlyList<LyricCandidate>> GetCandidatesAsync(LyricsQuery query)
            => Task.FromResult<IReadOnlyList<LyricCandidate>>(++_searchCount > candidateSearchCount ? [] : [
                new(Key, Name, "180", Query.Title, Query.Artist, "甲录音", 180000, null),
                new(Key, Name, "200", Query.Title, Query.Artist, "乙录音", 200000, null)]);
        public Task<LyricsResult> LoadCandidateAsync(LyricCandidate candidate)
            => Task.FromResult(new LyricsResult(LyricsLoadResult.Loaded, [new(0, "确定版本")]));
    }

    private static LyricsWorkflow CreateCoordinator(
        ILyricsProvider provider,
        Func<string> currentKey,
        int recoveryLifetimeMs,
        int idlePollIntervalMs,
        int[] recoveryBackoffMs,
        ILyricsChoiceStore? choiceStore = null)
        => new(
            new RecordingLyricsCacheStore(),
            choiceStore ?? new RecordingLyricsChoiceStore(),
            currentKey,
            recoveryLifetimeMs,
            idlePollIntervalMs,
            recoveryBackoffMs,
            provider);

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return;

            await Task.Delay(10);
        }

        Assert.True(condition(), $"等待条件超时：{timeout}");
    }
}
