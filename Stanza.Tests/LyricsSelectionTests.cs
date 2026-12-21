using Stanza.Core.Models;
using Stanza.Core.Lyrics;
using Stanza.Core.ReadModels;
using Stanza.Core.Messaging;
using Stanza.Tests.TestDoubles;
using Microsoft.Extensions.DependencyInjection;
using System.Windows;
using System.Windows.Controls;
using Xunit;

namespace Stanza.Tests;

public class LyricsSelectionTests
{
    private static readonly LyricsQuery Query = new("当前歌曲", "歌手", 180000);

    [Theory]
    [InlineData("当前歌曲", "歌手", true)]
    [InlineData(" 当前歌曲 ", " 歌手 ", true)]
    [InlineData("修正歌曲", "歌手", false)]
    [InlineData("当前歌曲", "修正歌手", false)]
    [InlineData("当前歌曲", "", false)]
    public void 修正搜索词只在原查询时保留专辑和时长(string title, string artist, bool originalSearch)
    {
        var original = Query with { Album = "原专辑", PreferredSourceKey = "qq" };
        var search = NowPlayingQueries.CreateSearchQuery(original, title, artist);

        Assert.Equal(title.Trim(), search.Title);
        Assert.Equal(artist.Trim(), search.Artist);
        Assert.Equal(originalSearch ? original.Album : null, search.Album);
        Assert.Equal(originalSearch ? original.DurationMs : null, search.DurationMs);
        Assert.Equal(original.PreferredSourceKey, search.PreferredSourceKey);
        Assert.Equal("当前歌曲", original.Title);
    }

    [Fact]
    public async Task 纠错搜索按新词过滤而手选偏移和恢复仍绑定原曲()
    {
        await using var fixture = new ArchitectureFixture();
        await fixture.StartAsync();
        var context = fixture.Queries.CreateLyricsSelectionContext()!;
        LyricsQuery? searched = null;
        fixture.Provider.Search = query =>
        {
            searched = query;
            return Task.FromResult<IReadOnlyList<LyricCandidate>>([
                TestLyricsProvider.Candidate(query),
                TestLyricsProvider.Candidate(context.Query),
                TestLyricsProvider.Candidate(query with { Title = "完全无关的歌" })]);
        };

        var candidates = await fixture.StateDispatcher.InvokeAsync(() =>
            fixture.Queries.GetLyricCandidatesAsync(context, " 修正歌曲 ", " 修正歌手 "));
        var filtered = LyricsPickerWindow.FilterCandidates(candidates, false);

        var candidate = Assert.Single(filtered);
        Assert.Equal("修正歌曲", candidate.Title);
        Assert.Equal("修正歌手", candidate.Artist);
        Assert.Null(searched!.Album);
        Assert.Null(searched.DurationMs);
        Assert.Equal(context.Query.PreferredSourceKey, searched.PreferredSourceKey);
        Assert.True(fixture.Queries.IsLyricsSelectionCurrent(context));
        Assert.Equal(context.Query.Title, fixture.Queries.GetSnapshot().CurrentTitle);
        Assert.True(await fixture.Commands.SendAsync(new SetLyricOffset(context, 300)));
        fixture.Provider.Load = selected => Task.FromResult(Result(selected.Title));
        Assert.True(await fixture.Commands.SendAsync(new ApplyLyricsCandidate(context, candidate)));
        var choices = fixture.Container.GetRequiredService<ILyricsChoiceStore>();
        var cache = fixture.Container.GetRequiredService<ILyricsCacheStore>();
        var reloaded = new LyricsWorkflow(cache, choices, () => context.Key, fixture.Provider);
        Assert.Equal(LyricsLoadResult.Loaded, await reloaded.LoadAsync(context.Query));
        Assert.Equal("修正歌曲", reloaded.Lyrics.Lines.Single().Text);

        fixture.Provider.Search = query =>
        {
            searched = query;
            return Task.FromResult<IReadOnlyList<LyricCandidate>>([TestLyricsProvider.Candidate(query)]);
        };
        Assert.True(await fixture.Commands.SendAsync(new RestoreAutomaticLyrics(context)));
        Assert.Equal(context.Query, searched);
        var restored = new LyricsWorkflow(cache, choices, () => context.Key, fixture.Provider);
        Assert.Equal(LyricsLoadResult.Loaded, await restored.LoadAsync(context.Query));
        Assert.Equal(context.Query.Title, restored.Lyrics.Lines.Single().Text);
        Assert.Equal(300, fixture.Queries.GetSnapshot().LyricOffsetMs);
    }

    [Fact]
    public async Task 纠错查询空歌名和过期上下文不发起搜索()
    {
        await using var fixture = new ArchitectureFixture();
        await fixture.StartAsync();
        var context = fixture.Queries.CreateLyricsSelectionContext()!;
        var searches = 0;
        fixture.Provider.Search = query =>
        {
            searches++;
            return Task.FromResult<IReadOnlyList<LyricCandidate>>([TestLyricsProvider.Candidate(query)]);
        };
        Assert.Empty(await fixture.StateDispatcher.InvokeAsync(() =>
            fixture.Queries.GetLyricCandidatesAsync(context, "   ", "歌手")));
        Assert.Equal(0, searches);
        await fixture.InStateAsync(() => fixture.Gateway.Select(new TestPlaybackSession { Title = "下一首" }));
        var before = searches;
        Assert.Empty(await fixture.StateDispatcher.InvokeAsync(() =>
            fixture.Queries.GetLyricCandidatesAsync(context, "修正歌曲", "歌手")));
        Assert.Equal(before, searches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 纠错查询等待期间切歌或取消不交付候选(bool cancel)
    {
        await using var fixture = new ArchitectureFixture();
        await fixture.StartAsync();
        var context = fixture.Queries.CreateLyricsSelectionContext()!;
        var result = new TaskCompletionSource<IReadOnlyList<LyricCandidate>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Provider.Search = _ => { started.SetResult(); return result.Task; };
        using var cancellation = new CancellationTokenSource();
        var search = fixture.StateDispatcher.InvokeAsync(() =>
            fixture.Queries.GetLyricCandidatesAsync(context, "修正歌曲", "歌手", cancellation.Token));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));

        if (cancel)
        {
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search);
        }
        else
        {
            fixture.Provider.Search = query => Task.FromResult<IReadOnlyList<LyricCandidate>>([TestLyricsProvider.Candidate(query)]);
            await fixture.InStateAsync(() => fixture.Gateway.Select(new TestPlaybackSession { Title = "下一首" }));
        }
        result.SetResult([TestLyricsProvider.Candidate(context.Query with { Title = "修正歌曲" })]);
        if (!cancel)
            Assert.Empty(await search);
    }

    [Fact]
    public async Task 选词窗口改词取消旧搜索并丢弃晚到结果且应用仍传原上下文()
    {
        await using var fixture = new ArchitectureFixture();
        var context = new LyricsSelectionContext(Query, 1);
        var first = new TaskCompletionSource<IReadOnlyList<LyricCandidate>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<IReadOnlyList<LyricCandidate>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var searches = new List<(LyricsSelectionContext Context, string Title, string Artist, CancellationToken Token)>();
        LyricsSelectionContext? appliedContext = null;
        LyricCandidate? appliedCandidate = null;
        LyricsPickerWindow window = null!;
        Task firstSearch = Task.CompletedTask;
        Task secondSearch = Task.CompletedTask;
        try
        {
            await fixture.InStateAsync(() =>
            {
                window = new(context, (selection, title, artist, token) =>
                {
                    searches.Add((selection, title, artist, token));
                    return searches.Count == 1 ? first.Task : second.Task;
                }, (selection, candidate, _) =>
                {
                    appliedContext = selection;
                    appliedCandidate = candidate;
                    return Task.FromResult(false);
                }, _ => true, 0, (_, _, _) => Task.FromResult(true), (_, _) => Task.FromResult(true));
                firstSearch = window.LoadCandidatesAsync();
                ((TextBox)window.FindName("SearchTitleTextBox")).Text = "修正歌曲";
                ((TextBox)window.FindName("SearchArtistTextBox")).Text = "修正歌手";
                Assert.True(searches[0].Token.IsCancellationRequested);
                Assert.False(((Button)window.FindName("ApplyButton")).IsEnabled);
                secondSearch = window.LoadCandidatesAsync();
            });
            var corrected = Candidate with { Title = "修正歌曲", Artist = "修正歌手" };
            second.SetResult([corrected]);
            await secondSearch.WaitAsync(TimeSpan.FromSeconds(3));
            first.SetResult([Candidate]);
            await firstSearch.WaitAsync(TimeSpan.FromSeconds(3));
            await fixture.InStateAsync(() =>
            {
                Assert.Equal("修正歌曲", searches[1].Title);
                Assert.Equal("修正歌手", searches[1].Artist);
                Assert.All(searches, search => Assert.Same(context, search.Context));
                Assert.Single(((ListBox)window.FindName("CandidateList")).Items);
                ((Button)window.FindName("ApplyButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Same(context, appliedContext);
                Assert.Same(corrected, appliedCandidate);
                ((TextBox)window.FindName("SearchTitleTextBox")).Text = "   ";
                Assert.False(((Button)window.FindName("RetryButton")).IsEnabled);
                Assert.Empty(((ListBox)window.FindName("CandidateList")).Items);
                Assert.False(((Button)window.FindName("ApplyButton")).IsEnabled);
            });
            await fixture.StateDispatcher.InvokeAsync(() => window.LoadCandidatesAsync());
            Assert.Equal(2, searches.Count);
        }
        finally
        {
            await fixture.InStateAsync(() => window?.Close());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 选词窗口关闭或原曲过期会取消纠错搜索且忽略晚到结果(bool close)
    {
        await using var fixture = new ArchitectureFixture();
        var result = new TaskCompletionSource<IReadOnlyList<LyricCandidate>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var current = true;
        var token = CancellationToken.None;
        LyricsPickerWindow window = null!;
        Task search = Task.CompletedTask;
        try
        {
            await fixture.InStateAsync(() =>
            {
                window = new(new(Query, 1), (_, _, _, cancellation) =>
                {
                    token = cancellation;
                    return result.Task;
                }, (_, _, _) => Task.FromResult(false), _ => current, 0,
                    (_, _, _) => Task.FromResult(true), (_, _) => Task.FromResult(true));
                ((TextBox)window.FindName("SearchTitleTextBox")).Text = "修正歌曲";
                search = window.LoadCandidatesAsync();
                if (close)
                    window.Close();
                else
                {
                    current = false;
                    window.RefreshTrackContext();
                    Assert.False(((Button)window.FindName("RetryButton")).IsEnabled);
                    Assert.False(((TextBox)window.FindName("SearchTitleTextBox")).IsEnabled);
                }
                Assert.True(token.IsCancellationRequested);
            });
            result.SetResult([Candidate with { Title = "修正歌曲" }]);
            await search.WaitAsync(TimeSpan.FromSeconds(3));
            await fixture.InStateAsync(() => Assert.Empty(((ListBox)window.FindName("CandidateList")).Items));
        }
        finally
        {
            if (!close)
                await fixture.InStateAsync(() => window?.Close());
        }
    }

    [Fact]
    public async Task 同曲迟到自动结果不能覆盖手选行和缓存且记忆可离线读取()
    {
        var store = new Cache();
        var choices = new InMemoryLyricsChoiceStore();
        var provider = new Provider();
        var coordinator = new LyricsWorkflow(store, choices, () => Query.Key, provider);
        var automatic = coordinator.LoadAsync(Query);
        await provider.AutoStarted.Task;
        var manual = coordinator.ApplyCandidateAsync(Query, Candidate);
        provider.Manual.SetResult(Result("手选"));
        Assert.True(await manual);
        provider.Auto.SetResult(Result("自动旧词"));
        await automatic;
        Assert.Equal("手选", coordinator.Lyrics.Lines.Single().Text);
        Assert.Equal("手选", store.Items[Query.Key].Lines.Single().Text);

        var offline = new Provider();
        var restarted = new LyricsWorkflow(store, choices, () => Query.Key, offline);
        Assert.Equal(LyricsLoadResult.Loaded, await restarted.LoadAsync(Query));
        Assert.Equal("手选", restarted.Lyrics.Lines.Single().Text);
        Assert.False(offline.AutoStarted.Task.IsCompleted);
        Assert.Equal(0, offline.CandidateLoads);
    }

    [Fact]
    public async Task 旧记忆候选不复用错误自动缓存且补取后可离线重启()
    {
        var store = new Cache();
        store.Items[Query.Key] = new(LyricsLoadResult.Loaded, [new(0, "旧版错误自动词")]);
        var choices = new InMemoryLyricsChoiceStore();
        choices.Put(Query.Key, Candidate);
        var provider = new Provider();
        var coordinator = new LyricsWorkflow(store, choices, () => Query.Key, provider);

        var load = coordinator.LoadAsync(Query);
        Assert.Equal(1, provider.CandidateLoads);
        provider.Manual.SetResult(Result("正确候选词"));
        Assert.Equal(LyricsLoadResult.Loaded, await load);
        Assert.Equal("正确候选词", coordinator.Lyrics.Lines.Single().Text);
        Assert.Equal("正确候选词", store.Items[Query.Key].Lines.Single().Text);
        Assert.False(provider.AutoStarted.Task.IsCompleted);

        // 普通曲目缓存不能证明所属候选；离线重启必须读候选专用缓存。
        store.Items[Query.Key] = new(LyricsLoadResult.Loaded, [new(0, "仍不可信的自动词")]);
        var offline = new Provider();
        var restarted = new LyricsWorkflow(store, choices, () => Query.Key, offline);
        Assert.Equal(LyricsLoadResult.Loaded, await restarted.LoadAsync(Query).WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal("正确候选词", restarted.Lyrics.Lines.Single().Text);
        Assert.Equal(0, offline.CandidateLoads);
        Assert.False(offline.AutoStarted.Task.IsCompleted);
    }

    [Fact]
    public async Task 取消手选后迟到结果不写行记忆缓存或完成状态()
    {
        var store = new Cache();
        var choices = new InMemoryLyricsChoiceStore();
        var provider = new Provider();
        var coordinator = new LyricsWorkflow(store, choices, () => Query.Key, provider);
        var statuses = new List<string>();
        var applied = 0;
        coordinator.StatusChanged += statuses.Add;
        coordinator.ResultApplied += (_, _) => applied++;
        using var cts = new CancellationTokenSource();
        var manual = coordinator.ApplyCandidateAsync(Query, Candidate, cts.Token);
        cts.Cancel();
        provider.Manual.SetResult(Result("迟到"));
        Assert.False(await manual);
        Assert.Empty(coordinator.Lyrics.Lines);
        Assert.Empty(store.Items);
        Assert.False(choices.TryGet(Query.Key, out _));
        Assert.Equal(0, applied);
        Assert.Equal(["正在应用所选歌词…"], statuses);
    }

    [Fact]
    public async Task 已切到别歌的旧自动结果仍可缓存()
    {
        var store = new Cache();
        var provider = new Provider();
        var service = new LyricsLoader(store, provider);
        var load = service.LoadAsync(Query, service.Generation);
        await provider.AutoStarted.Task;
        service.InvalidateInFlight();
        provider.Auto.SetResult(Result("旧歌"));
        await load;
        Assert.Equal("旧歌", store.Items[LyricsLoader.AutomaticCacheKey(Query)].Lines.Single().Text);
        Assert.Empty(service.Lines);
    }

    [Fact]
    public async Task 手选失败保留已有歌词且过期key不发起请求()
    {
        var store = new Cache();
        store.Items[LyricsLoader.AutomaticCacheKey(Query)] = new LyricsCacheHit(LyricsLoadResult.Loaded, [new(0, "可用词")]);
        var provider = new Provider();
        var coordinator = new LyricsWorkflow(store, new InMemoryLyricsChoiceStore(), () => Query.Key, provider);
        await coordinator.LoadAsync(Query);
        Assert.False(await coordinator.ApplyCandidateAsync(Query with { Title = "旧歌" }, Candidate));
        Assert.Equal(0, provider.CandidateLoads);
        var manual = coordinator.ApplyCandidateAsync(Query, Candidate);
        provider.Manual.SetResult(new(LyricsLoadResult.NotFound, []));
        Assert.False(await manual);
        Assert.Equal("可用词", coordinator.Lyrics.Lines.Single().Text);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task 手选失败或取消后恢复自动取词(bool cancel, bool automaticFinishesFirst)
    {
        var store = new Cache();
        var choices = new InMemoryLyricsChoiceStore();
        var provider = new Provider();
        var coordinator = new LyricsWorkflow(store, choices, () => Query.Key, provider);
        var applied = new List<LyricsLoadResult>();
        coordinator.ResultApplied += (_, result) => applied.Add(result);
        var automatic = coordinator.LoadAsync(Query);
        await provider.AutoStarted.Task;
        using var cts = new CancellationTokenSource();
        var manual = coordinator.ApplyCandidateAsync(Query, Candidate, cts.Token);

        if (automaticFinishesFirst)
        {
            provider.Auto.SetResult(Result("正常自动歌词"));
            await automatic;
        }

        if (cancel)
            cts.Cancel();
        provider.Manual.SetResult(new(LyricsLoadResult.NotFound, []));
        Assert.False(await manual);
        if (!automaticFinishesFirst)
        {
            provider.Auto.SetResult(Result("正常自动歌词"));
            await automatic;
        }

        await coordinator.RecoveryCompletion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("正常自动歌词", coordinator.Lyrics.Lines.Single().Text);
        Assert.Equal("正常自动歌词", store.Items[LyricsLoader.AutomaticCacheKey(Query)].Lines.Single().Text);
        Assert.False(choices.TryGet(Query.Key, out _));
        Assert.Equal([LyricsLoadResult.Loaded], applied);
    }

    [Fact]
    public async Task 切歌后的旧手选失败不恢复旧歌自动加载()
    {
        var key = Query.Key;
        var provider = new Provider();
        var coordinator = new LyricsWorkflow(new Cache(), new InMemoryLyricsChoiceStore(), () => key, provider);
        var automatic = coordinator.LoadAsync(Query);
        var manual = coordinator.ApplyCandidateAsync(Query, Candidate);
        key = "下一首";
        coordinator.Lyrics.InvalidateInFlight();
        provider.Manual.SetResult(new(LyricsLoadResult.NotFound, []));
        Assert.False(await manual);
        provider.Auto.SetResult(Result("旧歌词"));
        await automatic;
        await coordinator.RecoveryCompletion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Empty(coordinator.Lyrics.Lines);
    }

    [Fact]
    public async Task 恢复探测挂起时手选成功不得再发布自动未找到()
    {
        var provider = new Provider();
        var coordinator = new LyricsWorkflow(new Cache(), new InMemoryLyricsChoiceStore(), () => Query.Key, provider);
        var probeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new TaskCompletionSource<RecoveryProbe>(TaskCreationOptions.RunContinuationsAsynchronously);
        var statuses = new List<string>();
        coordinator.StatusChanged += statuses.Add;
        coordinator.ScheduleRecovery(Query.Key, Query, _ =>
        {
            probeEntered.SetResult();
            return probe.Task;
        });
        await probeEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var manual = coordinator.ApplyCandidateAsync(Query, Candidate);
        provider.Manual.SetResult(Result("手选"));
        Assert.True(await manual);
        probe.SetResult(RecoveryProbe.Ready(Query));
        await coordinator.RecoveryCompletion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("手选", coordinator.Lyrics.Lines.Single().Text);
        Assert.DoesNotContain("未找到歌词", statuses);
        Assert.False(provider.AutoStarted.Task.IsCompleted);
    }

    [Fact]
    public async Task 取消恢复中的自动加载不写行或状态()
    {
        var provider = new Provider();
        var store = new Cache();
        var coordinator = new LyricsWorkflow(store, new InMemoryLyricsChoiceStore(), () => Query.Key, provider);
        var statuses = new List<string>();
        coordinator.StatusChanged += statuses.Add;
        coordinator.ScheduleRecovery(Query.Key, Query, _ => Task.FromResult(RecoveryProbe.Ready(Query)));
        await provider.AutoStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        coordinator.CancelRecovery();
        provider.Auto.SetResult(Result("迟到"));
        await coordinator.RecoveryCompletion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Empty(coordinator.Lyrics.Lines);
        Assert.Empty(store.Items);
        Assert.Empty(statuses);
    }

    [Fact]
    public async Task 纯音乐候选只临时显示不记忆或覆盖缓存()
    {
        var store = new Cache();
        var choices = new InMemoryLyricsChoiceStore();
        var provider = new Provider();
        var coordinator = new LyricsWorkflow(store, choices, () => Query.Key, provider);
        var manual = coordinator.ApplyCandidateAsync(Query, Candidate);
        provider.Manual.SetResult(new(LyricsLoadResult.Instrumental, []));
        Assert.True(await manual);
        Assert.False(choices.TryGet(Query.Key, out _));
        Assert.Empty(store.Items);
    }

    [Fact]
    public async Task 后发手选接管先发手选且只记忆后者()
    {
        var provider = new SequentialProvider();
        var choices = new InMemoryLyricsChoiceStore();
        var store = new Cache();
        var coordinator = new LyricsWorkflow(store, choices, () => Query.Key, provider);
        var first = coordinator.ApplyCandidateAsync(Query, Candidate);
        var secondCandidate = Candidate with { Id = "2" };
        var second = coordinator.ApplyCandidateAsync(Query, secondCandidate);
        provider.Second.SetResult(Result("后发"));
        Assert.True(await second);
        provider.First.SetResult(Result("先发"));
        Assert.False(await first);
        Assert.Equal("后发", coordinator.Lyrics.Lines.Single().Text);
        Assert.Equal("后发", store.Items[Query.Key].Lines.Single().Text);
        Assert.True(choices.TryGet(Query.Key, out var choice));
        Assert.Equal("2", choice!.Id);
    }

    private sealed class SequentialProvider : ILyricsProvider
    {
        public string Key => "test";
        public string Name => "测试";
        public TaskCompletionSource<LyricsResult> First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<LyricsResult> Second { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<LyricsResult> LoadAsync(LyricsQuery query) => Task.FromResult(new LyricsResult(LyricsLoadResult.NotFound, []));
        public Task<LyricsResult> LoadCandidateAsync(LyricCandidate candidate) => candidate.Id == "1" ? First.Task : Second.Task;
    }

    private static LyricCandidate Candidate => new("test", "测试", "1", "候选", "歌手", null, null, null);
    private static LyricsResult Result(string text) => new(LyricsLoadResult.Loaded, [new LyricLine(0, text)]);

    private sealed class Provider : ILyricsProvider
    {
        public string Key => "test";
        public string Name => "测试";
        public TaskCompletionSource<LyricsResult> Auto { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<LyricsResult> Manual { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AutoStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int CandidateLoads { get; private set; }
        public Task<LyricsResult> LoadAsync(LyricsQuery query)
        {
            AutoStarted.TrySetResult();
            return Auto.Task;
        }
        public Task<IReadOnlyList<LyricCandidate>> GetCandidatesAsync(LyricsQuery query)
            => Task.FromResult<IReadOnlyList<LyricCandidate>>([
                new(Key, Name, "auto", query.Title, query.Artist, query.Album, query.DurationMs, null)]);
        public Task<LyricsResult> LoadCandidateAsync(LyricCandidate candidate)
        {
            if (candidate.Id == "auto")
            {
                AutoStarted.TrySetResult();
                return Auto.Task;
            }
            CandidateLoads++;
            return Manual.Task;
        }
    }

    private sealed class Cache : ILyricsCacheStore
    {
        public Dictionary<string, LyricsCacheHit> Items { get; } = [];
        public void Initialize() { }
        public void Clear() => Items.Clear();
        public void Remove(string key) => Items.Remove(key);
        public bool TryGet(string key, out LyricsLoadResult status, out List<LyricLine> lines)
        {
            var found = Items.TryGetValue(key, out var hit);
            status = found ? hit.Status : LyricsLoadResult.NotFound;
            lines = found ? hit.Lines : [];
            return found;
        }
        public void Put(string key, LyricsLoadResult status, IReadOnlyList<LyricLine> lines)
            => Items[key] = new(status, [.. lines]);
        public Task<LyricsCacheHit?> GetAsync(string key)
            => Task.FromResult(Items.TryGetValue(key, out var hit) ? (LyricsCacheHit?)hit : null);
        public Task PutAsync(string key, LyricsLoadResult status, IReadOnlyList<LyricLine> lines)
        {
            Put(key, status, lines);
            return Task.CompletedTask;
        }
    }
}
