using System.IO;
using System.Runtime.Loader;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Stanza.Composition;
using Stanza.Infrastructure.Plugins;
using Stanza.Sdk;
using Stanza.Tests.TestDoubles;
using Xunit;

namespace Stanza.Tests;

internal static class TestPlugins
{
    internal static readonly string Bundled = Path.Combine(AppContext.BaseDirectory, "plugins");
    private static readonly PluginCatalog Catalog = PluginCatalog.Load(Bundled, AppDataPaths.PluginDirectory);
    internal static readonly PlaybackSourceRegistry Registry = new(Catalog.Playback);
}

public sealed class PluginTests
{
    private readonly string _installed = Path.Combine(TestEnvironment.DataDirectory, Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task 真实宿主加载独立插件且与主程序共享契约()
    {
        await using var fixture = new ArchitectureFixture();
        using var host = ApplicationHost.Build(fixture.Dispatcher);
        var registry = host.Services.GetRequiredService<PlaybackSourceRegistry>();
        Assert.Equal("QQ", registry.ResolveBySession("Tencent.QQMusic").Key);
        Assert.Equal("曲目", registry.ResolveBySession("other").NormalizeMetadata(new(" 曲目 ", "", "", null)).Title);
        Assert.Equal(["QQ", "NetEase", "LRCLIB"], host.Services.GetRequiredService<PluginCatalog>().Lyrics.Select(p => p.Key));
        Assert.Empty(host.Services.GetServices<ILyricsProvider>());
        var dependencies = typeof(ApplicationHost).Assembly.GetReferencedAssemblies();
        Assert.DoesNotContain(dependencies, a => a.Name!.StartsWith("Stanza.Plugin."));
        var contexts = AssemblyLoadContext.All.Where(c => c is PluginLoadContext).ToArray();
        foreach (var name in new[] { "Stanza.Plugin.Generic", "Stanza.Plugin.QQMusic", "Stanza.Plugin.NetEase", "Stanza.Plugin.Lrclib" })
        {
            var context = contexts.First(c => c.Assemblies.Any(a => a.GetName().Name == name));
            Assert.True(context.IsCollectible);
            Assert.DoesNotContain(context.Assemblies, a => a.GetName().Name == "Stanza.Sdk");
            Assert.Contains(context.Assemblies.Single(a => a.GetName().Name == name).GetExportedTypes(),
                type => typeof(IStanzaPlugin).IsAssignableFrom(type));
        }
    }

    [Fact]
    public async Task 热切换重新绑定同一会话并同步替换歌词来源()
    {
        var catalog = PluginCatalog.Load(TestPlugins.Bundled, _installed);
        await using var fixture = new ArchitectureFixture(catalog);
        await fixture.StartAsync();
        var loader = fixture.Container.GetRequiredService<LyricsLoader>();
        var first = fixture.Queries.CreateLyricsSelectionContext()!;
        var session = fixture.Gateway.Session;
        Assert.Equal("QQ", first.Query.PreferredSourceKey);

        await Task.Run(() => catalog.SetEnabled("stanza.qqmusic", false));
        await fixture.WaitUntilAsync(() => fixture.Queries.CreateLyricsSelectionContext() is not null);
        var second = fixture.Queries.CreateLyricsSelectionContext()!;
        Assert.Same(session, fixture.Gateway.Session);
        Assert.False(fixture.Queries.IsLyricsSelectionCurrent(first));
        Assert.Null(second.Query.PreferredSourceKey);
        Assert.False(loader.HasSource("QQ"));
        Assert.True(loader.HasSource("NetEase"));

        await Task.Run(() => catalog.SetEnabled("stanza.lrclib", false));
        Assert.False(loader.HasSource("LRCLIB"));
        Assert.False(fixture.Queries.IsLyricsSelectionCurrent(second));
        await Task.Run(() => catalog.SetEnabled("stanza.qqmusic", true));
        await fixture.WaitUntilAsync(() => fixture.Queries.CreateLyricsSelectionContext()?.Query.PreferredSourceKey == "QQ");
        Assert.True(loader.HasSource("QQ"));
    }

    [Fact]
    public async Task 热切换取消旧取词等待且迟到结果不覆盖新版歌词()
    {
        await using var fixture = new ArchitectureFixture();
        var loader = fixture.Container.GetRequiredService<LyricsLoader>();
        var query = new LyricsQuery("测试歌曲", "测试歌手", null);
        var pending = new TaskCompletionSource<LyricsResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Provider.Load = _ => pending.Task;
        var old = loader.LoadAsync(query, loader.Generation);
        await fixture.Provider.LoadStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        loader.ReplaceProviders(new LyricsProviderChain(new TestLyricsProvider()), "test@2.0.0");
        Assert.Equal(LyricsLoadResult.NotFound, await old.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(LyricsLoadResult.Loaded, await loader.LoadAsync(query, loader.Generation));
        pending.SetResult(new LyricsResult(LyricsLoadResult.Loaded, [new(0, "旧版本")]));
        Assert.Equal("测试歌词", Assert.Single(loader.Lines).Text);
    }

    [Fact]
    public async Task 停用后跳过手选缓存且重新启用能取回原记忆并按新版取词()
    {
        await using var fixture = new ArchitectureFixture();
        await fixture.StartAsync();
        var workflow = fixture.Container.GetRequiredService<LyricsWorkflow>();
        var query = fixture.Queries.CreateLyricsSelectionContext()!.Query;
        var chosen = TestLyricsProvider.Candidate(query) with { Id = "manual" };
        Assert.True(await workflow.ApplyCandidateAsync(query, chosen));
        workflow.Lyrics.ReplaceProviders(new LyricsProviderChain(), "");
        workflow.Lyrics.Clear();
        Assert.Equal(LyricsLoadResult.NotFound, await workflow.LoadAsync(query));
        Assert.Empty(workflow.Lyrics.Lines);
        fixture.Provider.Load = c => Task.FromResult(new LyricsResult(LyricsLoadResult.Loaded, [new(0, c.Id)]));
        workflow.Lyrics.ReplaceProviders(new LyricsProviderChain(fixture.Provider), "test@2.0.0");
        Assert.Equal(LyricsLoadResult.Loaded, await workflow.LoadAsync(query));
        Assert.Equal("manual", Assert.Single(workflow.Lyrics.Lines).Text);
    }

    [Fact]
    public void 用户包升级优先且坏版本不阻断旧版和其它插件()
    {
        InstallGeneric("upgrade", "1.1.0");
        InstallGeneric("broken", "1.2.0", entry: "missing.dll");
        InstallGeneric("future", "2.0.0", apiVersion: 2);
        InstallGeneric("escape", "3.0.0", entry: "../upgrade/Stanza.Plugin.Generic.dll");
        using var catalog = PluginCatalog.Load(TestPlugins.Bundled, _installed);
        Assert.Equal(3, catalog.Playback.Count);
        Assert.Equal(["QQ", "NetEase", "LRCLIB"], catalog.Lyrics.Select(p => p.Key));
        Assert.Contains(AssemblyLoadContext.All, c => c is PluginLoadContext &&
            c.Name == Path.Combine(_installed, "upgrade", "Stanza.Plugin.Generic.dll"));
        Assert.DoesNotContain(AssemblyLoadContext.All, c => c.Name?.StartsWith(Path.Combine(_installed, "future")) == true);
    }

    [Fact]
    public void 独立安装禁用移除与无插件降级()
    {
        var empty = Path.Combine(_installed, "empty");
        InstallGeneric("manual", "1.0.0");
        using (var standalone = PluginCatalog.Load(empty, _installed))
            Assert.Equal("Generic", Assert.Single(standalone.Playback).Key);
        File.WriteAllText(Path.Combine(_installed, "stanza.generic.disabled"), "");
        File.WriteAllText(Path.Combine(_installed, "stanza.qqmusic.disabled"), "");
        File.WriteAllText(Path.Combine(_installed, "stanza.netease.disabled"), "");
        File.WriteAllText(Path.Combine(_installed, "stanza.lrclib.disabled"), "");
        using var disabled = PluginCatalog.Load(TestPlugins.Bundled, _installed);
        Assert.Empty(disabled.Lyrics);
        Assert.Empty(disabled.Playback);
        var registry = new PlaybackSourceRegistry(disabled.Playback);
        Assert.Equal("Generic", registry.ResolveBySession("QQMusic.exe").Key);
        Assert.Null(registry.ResolveBySession("Tencent.QQMusic").PreferredLyricsSource);
        Assert.Equal("Generic", registry.ResolveBySession("cloudmusic.exe").Key);
        using var absent = PluginCatalog.Load(empty, empty);
        Assert.Empty(absent.Playback);
    }

    [Fact]
    public async Task 歌词插件同步执行的部分也不占用状态线程()
    {
        await using var fixture = new ArchitectureFixture();
        var query = new LyricsQuery("测试", "歌手", null);
        var candidate = TestLyricsProvider.Candidate(query);
        bool? searchOnDispatcher = null, loadOnDispatcher = null;
        var provider = new TestLyricsProvider
        {
            Search = _ =>
            {
                searchOnDispatcher = fixture.Dispatcher.CheckAccess();
                return Task.FromResult<IReadOnlyList<LyricCandidate>>([candidate]);
            },
            Load = _ =>
            {
                loadOnDispatcher = fixture.Dispatcher.CheckAccess();
                return Task.FromResult(new LyricsResult(LyricsLoadResult.Instrumental, []));
            }
        };
        var chain = new LyricsProviderChain(new PluginLyricsProvider(provider));
        await fixture.StateDispatcher.InvokeAsync(async () =>
        {
            await chain.GetCandidatesAsync(query);
            await chain.LoadCandidateAsync(candidate);
        });
        Assert.False(searchOnDispatcher);
        Assert.False(loadOnDispatcher);
    }

    [Fact]
    public async Task 插件候选不能冒用其他来源且坏结果不能作为成功取词()
    {
        var query = new LyricsQuery("测试", "歌手", null);
        var valid = TestLyricsProvider.Candidate(query);
        var provider = new TestLyricsProvider
        {
            Search = _ => Task.FromResult<IReadOnlyList<LyricCandidate>>([valid, valid with { SourceKey = "QQ" }]),
            Load = _ => Task.FromResult(new LyricsResult(LyricsLoadResult.Loaded, []))
        };
        var chain = new LyricsProviderChain(new PluginLyricsProvider(provider));
        Assert.Equal("test", Assert.Single(await chain.GetCandidatesAsync(query)).SourceKey);
        Assert.Equal(LyricsLoadResult.NotFound, (await chain.LoadCandidateAsync(valid)).Status);
    }

    [Fact]
    public void 异常解析不干扰其余会话()
    {
        var policy = new PluginPlaybackPolicy(new BrokenPolicy());
        var metadata = new PlaybackMetadata("test", "", "", null);
        Assert.Equal(metadata, policy.NormalizeMetadata(metadata));
        var registry = new PlaybackSourceRegistry([policy, TestPlugins.Registry.ResolveByKey("NetEase")]);
        Assert.Equal("Generic", registry.ResolveBySession("other").Key);
        Assert.Equal("NetEase", registry.ResolveBySession("cloudmusic.exe").Key);
    }

    private void InstallGeneric(string folder, string version, int apiVersion = 1, string entry = "Stanza.Plugin.Generic.dll")
    {
        var destination = Directory.CreateDirectory(Path.Combine(_installed, folder)).FullName;
        foreach (var file in Directory.GetFiles(Path.Combine(TestPlugins.Bundled, "generic")))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        File.WriteAllText(Path.Combine(destination, "plugin.json"),
            JsonSerializer.Serialize(new { id = "stanza.generic", version, apiVersion, entry }));
    }

    private sealed class BrokenPolicy : IPlaybackSourcePolicy
    {
        public string Key => "broken";
        public string DisplayName => "异常源";
        public PlaybackSwitchPolicy Switch => PlaybackSwitchPolicy.Default;
        public PlaybackTimingPolicy Timing => PlaybackTimingPolicy.Default;
        public PlaybackCapabilities Capabilities => new(false, false, false, false, false);
        public bool Matches(string? sourceAppUserModelId) => throw new InvalidOperationException();
        public PlaybackMetadata NormalizeMetadata(PlaybackMetadata raw) => throw new InvalidOperationException();
    }
}
