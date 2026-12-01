using Microsoft.Extensions.DependencyInjection;
using Stanza.Core.Ports;
using Stanza.Tests.TestDoubles;
using Xunit;

namespace Stanza.Tests;

[Collection("SqliteStorage")]
public sealed class CoverWorkflowTests
{
    [Fact]
    public async Task 同曲同修订的新轮次不会被旧轮次抢占封面缓存()
    {
        await using var fixture = new ArchitectureFixture();
        var workflow = fixture.Container.GetRequiredService<CoverWorkflow>();
        var oldRead = new GatedCover();
        var newRead = new GatedCover();
        var published = new List<byte[]>();
        await fixture.InStateAsync(() =>
        {
            workflow.SetEnabled(true);
            fixture.Gateway.Session.Cover = [1, 2, 3];
            workflow.Changed += () => published.Add(workflow.Data.ToArray());
        });

        var oldRefresh = await StartRefreshAsync(fixture, workflow, oldRead.Media);
        await oldRead.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var newRefresh = await StartRefreshAsync(fixture, workflow, newRead.Media);
        await newRead.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        oldRead.Result.SetResult([1, 2, 3]);
        await oldRefresh.WaitAsync(TimeSpan.FromSeconds(5));
        await fixture.InStateAsync(() => Assert.Empty(workflow.Data));
        newRead.Result.SetResult([1, 2, 3]);
        await newRefresh.WaitAsync(TimeSpan.FromSeconds(5));

        await fixture.InStateAsync(() =>
        {
            Assert.Equal(new byte[] { 1, 2, 3 }, workflow.Data.ToArray());
            Assert.Contains(published, bytes => bytes.SequenceEqual(new byte[] { 1, 2, 3 }));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 清空或禁用后旧读取不能阻止同曲同图恢复(bool disable)
    {
        await using var fixture = new ArchitectureFixture();
        var workflow = fixture.Container.GetRequiredService<CoverWorkflow>();
        var oldRead = new GatedCover();
        await fixture.InStateAsync(() =>
        {
            workflow.SetEnabled(true);
            fixture.Gateway.Session.Cover = [1, 2, 3];
        });
        var oldRefresh = await StartRefreshAsync(fixture, workflow, oldRead.Media);
        await oldRead.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await fixture.InStateAsync(() =>
        {
            if (disable) workflow.SetEnabled(false);
            else workflow.Clear();
        });
        oldRead.Result.SetResult([1, 2, 3]);
        await oldRefresh.WaitAsync(TimeSpan.FromSeconds(5));
        await fixture.InStateAsync(() =>
        {
            Assert.Empty(workflow.Data);
            workflow.SetEnabled(true);
        });
        var media = await fixture.Gateway.Session.ReadMediaAsync();
        var refresh = await StartRefreshAsync(fixture, workflow, media);
        await refresh.WaitAsync(TimeSpan.FromSeconds(5));

        await fixture.InStateAsync(() => Assert.Equal(new byte[] { 1, 2, 3 }, workflow.Data.ToArray()));
    }

    [Fact]
    public async Task 首次快照无图时重读会话可补齐封面()
    {
        await using var fixture = new ArchitectureFixture();
        var workflow = fixture.Container.GetRequiredService<CoverWorkflow>();
        await fixture.InStateAsync(() =>
        {
            workflow.SetEnabled(true);
            fixture.Gateway.Session.Cover = [1, 2, 3];
        });
        var emptyMedia = new PlaybackMedia("测试歌曲", "测试歌手", "测试专辑", _ => Task.FromResult<byte[]?>(null));
        var refresh = await StartRefreshAsync(fixture, workflow, emptyMedia);
        await refresh.WaitAsync(TimeSpan.FromSeconds(5));

        await fixture.InStateAsync(() =>
        {
            Assert.True(fixture.Gateway.Session.MediaReads > 0);
            Assert.Equal(new byte[] { 1, 2, 3 }, workflow.Data.ToArray());
        });
    }

    private static async Task<Task> StartRefreshAsync(ArchitectureFixture fixture, CoverWorkflow workflow, PlaybackMedia media)
    {
        Task refresh = Task.CompletedTask;
        await fixture.InStateAsync(() => refresh = workflow.RefreshWithRetryAsync(
            fixture.Gateway.Session, media, "测试歌曲|测试歌手", 1, () => true, () => 1));
        return refresh;
    }

    private sealed class GatedCover
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<byte[]?> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public PlaybackMedia Media => new("测试歌曲", "测试歌手", "测试专辑", _ =>
        {
            Started.TrySetResult();
            // 模拟无法中断的系统读流，必须由真实适配器在返回后检查取消。
            return Result.Task;
        });
    }
}
