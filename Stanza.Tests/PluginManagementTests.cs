using System.IO;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using Stanza.Core.Lyrics;
using Stanza.Core.Models;
using Stanza.Core.Ports;
using Stanza.Infrastructure.Plugins;
using Stanza.Sdk;
using Xunit;

namespace Stanza.Tests;

public sealed class PluginManagementTests : IDisposable
{
    private readonly string _root = Path.Combine(TestEnvironment.DataDirectory, "plugin-management", Guid.NewGuid().ToString("N"));
    private string Installed => Path.Combine(_root, "installed");
    private string Bundled => Path.Combine(_root, "bundled");
    private static string Generic => Path.Combine(AppContext.BaseDirectory, "plugins", "generic");

    [Fact]
    public void 检查只读元数据而损坏版本安装失败且不进入列表()
    {
        using var catalog = Load();
        var zip = CreateZip("2.0.0", prefix: "package/", realDll: false);
        var inspected = catalog.Inspect(zip);
        Assert.Equal("通用播放器", inspected.Name);
        Assert.Equal(64, inspected.Sha256.Length);
        Assert.Empty(catalog.List());
        Assert.Contains("加载失败", Assert.Throws<InvalidOperationException>(() => catalog.Install(inspected)).Message);
        Assert.Empty(catalog.List());
        Assert.Empty(catalog.Playback);
        using var restart = Load();
        Assert.Empty(restart.List());
    }

    [Fact]
    public void 真实安装即时加载且同版随附优先不触发切换()
    {
        CopyGeneric(Bundled, "generic", "1.0.0");
        using (var catalog = Load())
        {
            var original = Assert.Single(catalog.Playback);
            var changes = 0;
            catalog.Changed += () => changes++;
            catalog.Install(catalog.Inspect(CreateZip("1.0.0")));
            var versions = Assert.Single(catalog.List()).Versions;
            Assert.True(Assert.Single(versions, p => p.Bundled).Active);
            Assert.False(Assert.Single(versions, p => !p.Bundled).Active);
            Assert.Same(original, Assert.Single(catalog.Playback));
            Assert.Equal(0, changes);
        }
        using var restart = Load();
        Assert.Equal("Generic", Assert.Single(restart.Playback).Key);
        Assert.True(Assert.Single(Assert.Single(restart.List()).Versions, p => p.Bundled).Active);
    }

    [Fact]
    public void 损坏及不兼容版本可见并回退到真实旧版本()
    {
        CopyGeneric(Bundled, "generic", "1.0.0");
        CopyGeneric(Installed, "upgrade", "1.1.0");
        CopyGeneric(Installed, "broken", "1.2.0", entry: "missing.dll");
        CopyGeneric(Installed, "future", "2.0.0", apiVersion: 2);
        using var catalog = Load();
        var plugin = Assert.Single(catalog.List());
        Assert.Equal(4, plugin.Versions.Count);
        Assert.True(plugin.HasPlayback);
        Assert.Equal(new Version("1.1.0"), Assert.Single(plugin.Versions, p => p.Active).Version);
        Assert.Contains("不兼容", plugin.Versions.Single(p => p.Version == new Version("2.0.0")).Error);
        Assert.Contains("加载失败", plugin.Versions.Single(p => p.Version == new Version("1.2.0")).Error);
    }

    [Fact]
    public void 禁用即时停止而重新启用即时恢复且重复操作不通知()
    {
        CopyGeneric(Bundled, "generic", "1.0.0");
        using var catalog = Load();
        var original = Assert.Single(catalog.Playback);
        var changes = 0;
        catalog.Changed += () => changes++;
        catalog.SetEnabled("stanza.generic", false);
        Assert.Empty(catalog.Playback);
        Assert.False(Assert.Single(catalog.List()).Enabled);
        Assert.False(Assert.Single(Assert.Single(catalog.List()).Versions).Active);
        Assert.False(original.Matches("player"));
        Assert.Equal(1, changes);
        catalog.SetEnabled("stanza.generic", false);
        Assert.Equal(1, changes);
        using (var disabled = Load())
        {
            Assert.Empty(disabled.Playback);
            Assert.False(Assert.Single(disabled.List()).Enabled);
            Assert.True(Assert.Single(disabled.List()).HasPlayback);
        }
        catalog.SetEnabled("stanza.generic", true);
        Assert.True(Assert.Single(catalog.List()).Enabled);
        Assert.True(Assert.Single(Assert.Single(catalog.List()).Versions).Active);
        Assert.NotSame(original, Assert.Single(catalog.Playback));
        Assert.Equal(2, changes);
        catalog.SetEnabled("stanza.generic", true);
        Assert.Equal(2, changes);
    }

    [Fact]
    public void 审阅后包内容变化必须重新确认()
    {
        using var catalog = Load();
        var zip = CreateZip("1.0.0");
        var inspected = catalog.Inspect(zip);
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Update))
        using (var writer = new StreamWriter(archive.CreateEntry("added.txt").Open()))
            writer.Write("changed");
        Assert.Contains("重新选择并确认信任", Assert.Throws<InvalidOperationException>(() => catalog.Install(inspected)).Message);
        Assert.Empty(catalog.List());
    }

    [Fact]
    public void 检查真实包拒绝点开头插件标识()
    {
        using var catalog = Load();
        var zip = CreateZip("1.0.0");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Update))
        {
            archive.GetEntry("plugin.json")!.Delete();
            using var writer = new StreamWriter(archive.CreateEntry("plugin.json").Open());
            writer.Write(JsonSerializer.Serialize(new
            {
                id = ".demo", name = "隐藏插件", version = "1.0.0", apiVersion = 1, entry = "Stanza.Plugin.Generic.dll"
            }));
        }
        Assert.Contains("插件标识不能以点开头", Assert.Throws<InvalidOperationException>(() => catalog.Inspect(zip)).Message);
        Assert.Empty(catalog.List());
        Assert.False(Directory.Exists(Installed));
    }

    [Fact]
    public void 安装不能覆盖既有用户版本()
    {
        using var catalog = Load();
        var inspected = catalog.Inspect(CreateZip("1.0.0"));
        catalog.Install(inspected);
        Assert.Contains("不能覆盖", Assert.Throws<InvalidOperationException>(() => catalog.Install(inspected)).Message);
        Assert.Single(Assert.Single(catalog.List()).Versions);
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("package/../../outside.txt")]
    [InlineData("package\\..\\outside.txt")]
    [InlineData("/outside.txt")]
    [InlineData("C:/outside.txt")]
    [InlineData("file.txt:alternate")]
    [InlineData("package/../")]
    public void 拒绝越界及不安全的压缩路径(string entry)
    {
        using var catalog = Load();
        var zip = CreateZip("1.0.0", extraEntry: entry);
        Assert.Contains("不安全的路径", Assert.Throws<InvalidOperationException>(() => catalog.Inspect(zip)).Message);
        Assert.False(File.Exists(Path.Combine(_root, "outside.txt")));
        Assert.Empty(catalog.List());
    }

    [Fact]
    public void 拒绝包目录外文件及符号链接()
    {
        using var catalog = Load();
        var zip = CreateZip("1.0.0", prefix: "package/", extraEntry: "other.txt");
        Assert.Contains("以外的文件", Assert.Throws<InvalidOperationException>(() => catalog.Inspect(zip)).Message);
        zip = CreateZip("1.0.0");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Update))
            archive.CreateEntry("link").ExternalAttributes = unchecked((int)0xa1ff0000);
        Assert.Contains("不安全的路径", Assert.Throws<InvalidOperationException>(() => catalog.Inspect(zip)).Message);
    }

    [Fact]
    public void 已加载的手工版本卸载即时回退并保留手工目录()
    {
        var manual = CopyGeneric(Installed, "manual", "1.1.0");
        CopyGeneric(Bundled, "generic", "1.0.0");
        using var catalog = Load();
        var original = Assert.Single(catalog.Playback);
        catalog.Uninstall("stanza.generic", new Version("1.1.0"));
        var current = Assert.Single(catalog.List());
        Assert.True(Assert.Single(current.Versions).Bundled);
        Assert.True(Assert.Single(current.Versions).Active);
        Assert.Single(catalog.Playback);
        Assert.NotSame(original, Assert.Single(catalog.Playback));
        Assert.False(original.Matches("player"));
        using var restart = Load();
        var versions = Assert.Single(restart.List()).Versions;
        Assert.True(Assert.Single(versions).Bundled);
        Assert.True(Assert.Single(versions).Active);
        Assert.True(Directory.Exists(manual));
    }

    [Fact]
    public async Task 管理器安装且确认卸载的包立即移出列表并在下次启动清理()
    {
        using var catalog = Load();
        catalog.Install(catalog.Inspect(CreateZip("1.0.0")));
        var directory = InstalledPackageDirectory();
        var (context, unloaded) = TrackContext(Path.Combine(directory, "Stanza.Plugin.Generic.dll"));
        catalog.Uninstall("stanza.generic", new Version("1.0.0"));
        Assert.Empty(catalog.List());
        Assert.Empty(catalog.Playback);
        Assert.True(Directory.Exists(directory));
        await unloaded.WaitAsync(TimeSpan.FromSeconds(5));
        await CollectContext(context);
        using var restart = Load();
        Assert.False(Directory.Exists(directory));
        Assert.Empty(restart.List());
    }

    [Fact]
    public void 安装凭据改变时禁止自动删除但仍跳过已卸载包()
    {
        using var catalog = Load();
        catalog.Install(catalog.Inspect(CreateZip("1.0.0")));
        var directory = InstalledPackageDirectory();
        catalog.Uninstall("stanza.generic", new Version("1.0.0"));
        File.WriteAllText(Path.Combine(directory, ".stanza-install-receipt"), "not-owned");
        using var restart = Load();
        Assert.True(Directory.Exists(directory));
        Assert.Empty(restart.Playback);
        Assert.Empty(restart.List());
    }

    [Fact]
    public async Task 已卸载目录清理受占用阻止时保留凭据并可在释放后重试()
    {
        using var catalog = Load();
        catalog.Install(catalog.Inspect(CreateZip("1.0.0")));
        var directory = InstalledPackageDirectory();
        var dll = Path.Combine(directory, "Stanza.Plugin.Generic.dll");
        var (context, unloaded) = TrackContext(dll);
        catalog.Uninstall("stanza.generic", new Version("1.0.0"));
        using (var held = new FileStream(dll, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var retry = Load())
        {
            Assert.Empty(retry.List());
            Assert.True(File.Exists(Path.Combine(directory, ".stanza-install-receipt")));
            Assert.True(File.Exists(dll));
        }
        await unloaded.WaitAsync(TimeSpan.FromSeconds(5));
        await CollectContext(context);
        using var cleared = Load();
        Assert.False(Directory.Exists(directory));
        Assert.Empty(cleared.List());
    }

    [Fact]
    public void 手工目录逻辑卸载后可立即重新安装同一版本()
    {
        var manual = CopyGeneric(Installed, "manual", "1.0.0");
        using (var catalog = Load())
        {
            catalog.Uninstall("stanza.generic", new Version("1.0.0"));
            Assert.Empty(catalog.List());
            catalog.Install(catalog.Inspect(CreateZip("1.0.0")));
            Assert.True(Assert.Single(Assert.Single(catalog.List()).Versions).Active);
        }
        using var loaded = Load();
        Assert.True(Assert.Single(Assert.Single(loaded.List()).Versions).Active);
        Assert.True(Directory.Exists(manual));
        Assert.True(File.Exists(Path.Combine(manual, "Stanza.Plugin.Generic.dll")));
    }

    [Fact]
    public void 入口同名空目录不能冒充插件文件()
    {
        using var catalog = Load();
        var zip = CreateZip("1.0.0", realDll: false);
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Update))
        {
            archive.GetEntry("Stanza.Plugin.Generic.dll")!.Delete();
            archive.CreateEntry("Stanza.Plugin.Generic.dll/");
        }
        Assert.Contains("缺少清单指定的入口 DLL", Assert.Throws<InvalidOperationException>(() => catalog.Inspect(zip)).Message);
    }

    [Fact]
    public void 不能卸载随附包且未知标识不写入路径()
    {
        var bundled = CopyGeneric(Bundled, "generic", "1.0.0");
        using var catalog = Load();
        Assert.Contains("随附插件不能卸载", Assert.Throws<InvalidOperationException>(() => catalog.Uninstall("stanza.generic", new Version("1.0.0"))).Message);
        Assert.Contains("找不到", Assert.Throws<InvalidOperationException>(() => catalog.SetEnabled("../other", false)).Message);
        Assert.True(Directory.Exists(bundled));
        Assert.False(File.Exists(Path.Combine(_root, "other.disabled")));
    }

    [Fact]
    public void 真实安装升级及卸载回退只替换受影响包并保持来源顺序()
    {
        CopyGeneric(Bundled, "generic", "1.0.0");
        CopyPlugin("qqmusic", Bundled, "qq");
        CopyPlugin("netease", Bundled, "net");
        CopyPlugin("lrclib", Bundled, "lrc");
        using var catalog = Load();
        var original = Assert.Single(catalog.Playback, p => p.Key == "Generic");
        var others = catalog.Lyrics.ToArray();
        var revision = catalog.LyricsRevision;
        var changes = 0;
        bool? oldUsableDuringChange = null;
        Version? versionDuringChange = null;
        catalog.Changed += () =>
        {
            changes++;
            if (changes == 1)
            {
                oldUsableDuringChange = original.Matches("player");
                versionDuringChange = catalog.List().Single(p => p.Id == "stanza.generic").Versions.Single(p => p.Active).Version;
            }
        };
        catalog.Install(catalog.Inspect(CreateZip("2.0.0")));
        Assert.Equal(1, changes);
        Assert.True(oldUsableDuringChange);
        Assert.Equal(new Version("2.0.0"), versionDuringChange);
        Assert.False(original.Matches("player"));
        Assert.Equal(others, catalog.Lyrics);
        Assert.Equal(revision, catalog.LyricsRevision);
        Assert.Equal(new[] { "QQ", "NetEase", "LRCLIB" }, catalog.Lyrics.Select(p => p.Key));
        var upgraded = catalog.Playback.Single(p => p.Key == "Generic");
        catalog.Uninstall("stanza.generic", new Version("2.0.0"));
        Assert.Equal(2, changes);
        Assert.NotSame(upgraded, catalog.Playback.Single(p => p.Key == "Generic"));
        Assert.False(upgraded.Matches("player"));
        Assert.Equal(others, catalog.Lyrics);
        Assert.Equal(new Version("1.0.0"), catalog.List().Single(p => p.Id == "stanza.generic").Versions.Single(p => p.Active).Version);
    }

    [Fact]
    public void 升级加载失败保留旧实例而重试同版成功()
    {
        CopyGeneric(Bundled, "generic", "1.0.0");
        using var catalog = Load();
        var original = Assert.Single(catalog.Playback);
        var changes = 0;
        catalog.Changed += () => changes++;
        Assert.Contains("加载失败", Assert.Throws<InvalidOperationException>(() => catalog.Install(catalog.Inspect(CreateZip("2.0.0", realDll: false)))).Message);
        Assert.Same(original, Assert.Single(catalog.Playback));
        Assert.True(original.Matches("player"));
        Assert.Equal(0, changes);
        Assert.True(Assert.Single(Assert.Single(catalog.List()).Versions).Active);
        catalog.Install(catalog.Inspect(CreateZip("2.0.0")));
        Assert.Equal(1, changes);
        Assert.Equal(new Version("2.0.0"), Assert.Single(catalog.List()).Versions.Single(p => p.Active).Version);
    }

    [Fact]
    public void 启用准备失败保持禁用而卸载回退准备失败保持当前版本()
    {
        CopyGeneric(Bundled, "broken", "1.0.0", entry: "missing.dll");
        Directory.CreateDirectory(Installed);
        var marker = Path.Combine(Installed, "stanza.generic.disabled");
        File.WriteAllText(marker, "");
        using (var catalog = Load())
        {
            Assert.Throws<InvalidOperationException>(() => catalog.SetEnabled("stanza.generic", true));
            Assert.False(Assert.Single(catalog.List()).Enabled);
            Assert.True(File.Exists(marker));
            Assert.Empty(catalog.Playback);
        }
        File.Delete(marker);
        CopyGeneric(Installed, "working", "2.0.0");
        using var loaded = Load();
        var original = Assert.Single(loaded.Playback);
        var changes = 0;
        loaded.Changed += () => changes++;
        Assert.Throws<InvalidOperationException>(() => loaded.Uninstall("stanza.generic", new Version("2.0.0")));
        Assert.Same(original, Assert.Single(loaded.Playback));
        Assert.Equal(0, changes);
        Assert.Equal(new Version("2.0.0"), Assert.Single(loaded.List()).Versions.Single(p => p.Active).Version);
        using var restart = Load();
        Assert.Equal(new Version("2.0.0"), Assert.Single(restart.List()).Versions.Single(p => p.Active).Version);
    }

    [Fact]
    public void 禁用时安装不加载而启用后选择最新版本()
    {
        CopyGeneric(Bundled, "generic", "1.0.0");
        using var catalog = Load();
        catalog.SetEnabled("stanza.generic", false);
        var changes = 0;
        catalog.Changed += () => changes++;
        catalog.Install(catalog.Inspect(CreateZip("2.0.0")));
        Assert.Empty(catalog.Playback);
        Assert.Equal(0, changes);
        catalog.SetEnabled("stanza.generic", true);
        Assert.Equal(1, changes);
        Assert.Equal(new Version("2.0.0"), Assert.Single(catalog.List()).Versions.Single(p => p.Active).Version);
    }

    [Fact]
    public void 新包来源冲突拒绝激活且保留其他包实例()
    {
        var manual = CopyGeneric(Bundled, "generic", "1.0.0");
        File.WriteAllText(Path.Combine(manual, "plugin.json"), JsonSerializer.Serialize(new
        {
            id = "other.generic", name = "其他包", version = "1.0.0", apiVersion = 1, entry = "Stanza.Plugin.Generic.dll"
        }));
        using var catalog = Load();
        var original = Assert.Single(catalog.Playback);
        Assert.Contains("来源标识无效或重复", Assert.Throws<InvalidOperationException>(() => catalog.Install(catalog.Inspect(CreateZip("2.0.0")))).Message);
        Assert.Same(original, Assert.Single(catalog.Playback));
        Assert.Equal("other.generic", Assert.Single(catalog.List()).Id);
    }

    [Fact]
    public async Task 变更回调读取完整新快照且退出不等待回调()
    {
        CopyGeneric(Bundled, "generic", "1.0.0");
        using var catalog = Load();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        catalog.Changed += () =>
        {
            Assert.Empty(catalog.Playback);
            Assert.False(Assert.Single(catalog.List()).Enabled);
            entered.SetResult();
            resume.Wait(TimeSpan.FromSeconds(5));
        };
        var disable = Task.Run(() => catalog.SetEnabled("stanza.generic", false));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Run(catalog.Dispose).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(disable.IsCompleted);
        }
        finally { resume.Set(); }
        await disable.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 外层超时后退役拒绝新调用而真实任务结束才释放和卸载(bool loadCandidate)
    {
        var source = new DelayedLyrics();
        var entry = new DisposablePlugin();
        var context = new PluginLoadContext(Path.Combine(Generic, "Stanza.Plugin.Generic.dll"));
        context.LoadFromAssemblyPath(Path.Combine(Generic, "Stanza.Plugin.Generic.dll"));
        var unloaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Unloading += _ => unloaded.TrySetResult();
        var lifetime = new PluginLifetime(context, entry, lyrics: source);
        var provider = new PluginLyricsProvider(source, lifetime);
        var candidate = new LyricCandidate(source.Key, source.Name, "1", "Song", "Artist", null, null, null);
        var chain = new LyricsProviderChain(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100), [provider]);
        Task timed = loadCandidate ? chain.LoadCandidateAsync(candidate) : chain.GetCandidatesAsync(new LyricsQuery("Song", "Artist", null));
        try
        {
            await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await timed.WaitAsync(TimeSpan.FromSeconds(5));
            lifetime.Retire();
            Assert.False(entry.Disposed.Task.IsCompleted);
            Assert.False(unloaded.Task.IsCompleted);
            Assert.Empty(await provider.GetCandidatesAsync(new LyricsQuery("Song", "Artist", null)));
            Assert.Equal(LyricsLoadResult.NotFound, (await provider.LoadCandidateAsync(candidate)).Status);
            Assert.Equal(1, source.Calls);
        }
        finally
        {
            lifetime.Retire();
            source.Complete.TrySetResult();
        }
        await entry.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await unloaded.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, entry.DisposeCalls);
    }

    [Fact]
    public async Task 保留退役适配器不会保留插件加载上下文()
    {
        CopyGeneric(Bundled, "generic", "1.0.0");
        using var catalog = Load();
        var (context, provider, unloaded) = RetireGeneric(catalog);
        await unloaded.WaitAsync(TimeSpan.FromSeconds(5));
        await CollectContext(context);
        Assert.False(provider.Matches("player"));
        GC.KeepAlive(provider);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private (WeakReference Context, Stanza.Core.Playback.IPlaybackSourcePolicy Provider, Task Unloaded) RetireGeneric(PluginCatalog catalog)
    {
        var provider = Assert.Single(catalog.Playback);
        var (context, unloaded) = TrackContext(Path.Combine(Bundled, "generic", "Stanza.Plugin.Generic.dll"));
        catalog.SetEnabled("stanza.generic", false);
        return (context, provider, unloaded);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Context, Task Unloaded) TrackContext(string path)
    {
        var context = Assert.Single(AssemblyLoadContext.All, c => c.IsCollectible && c.Name == path);
        var unloaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Unloading += _ => unloaded.TrySetResult();
        return (new WeakReference(context), unloaded.Task);
    }

    private static async Task CollectContext(WeakReference context)
    {
        for (var attempt = 0; attempt < 20 && context.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(10);
        }
        Assert.False(context.IsAlive);
    }

    private static string CopyPlugin(string name, string root, string directory)
    {
        var target = Directory.CreateDirectory(Path.Combine(root, directory)).FullName;
        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "plugins", name)))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
        return target;
    }

    private sealed class DisposablePlugin : IStanzaPlugin, IDisposable
    {
        internal TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int DisposeCalls { get; private set; }
        public PluginFeatures Create(IPluginHost host) => new();
        public void Dispose()
        {
            DisposeCalls++;
            Disposed.TrySetResult();
        }
    }

    private sealed class DelayedLyrics : ILyricsProvider
    {
        public string Key => "Delayed";
        public string Name => "延迟歌词源";
        internal int Calls { get; private set; }
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Complete { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IReadOnlyList<LyricCandidate>> GetCandidatesAsync(LyricsQuery query)
        {
            Calls++;
            Started.TrySetResult();
            await Complete.Task;
            return [];
        }

        public async Task<LyricsResult> LoadCandidateAsync(LyricCandidate candidate)
        {
            Calls++;
            Started.TrySetResult();
            await Complete.Task;
            return new LyricsResult(LyricsLoadResult.NotFound, []);
        }
    }

    private PluginCatalog Load() => PluginCatalog.Load(Bundled, Installed);

    private string InstalledPackageDirectory() => Assert.Single(Directory.GetDirectories(Installed), p => !Path.GetFileName(p).StartsWith('.'));

    private string CopyGeneric(string root, string name, string version, int apiVersion = 1, string entry = "Stanza.Plugin.Generic.dll")
    {
        var destination = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        foreach (var file in Directory.GetFiles(Generic)) File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        File.WriteAllText(Path.Combine(destination, "plugin.json"), Manifest(version, apiVersion, entry));
        return destination;
    }

    private string CreateZip(string version, string prefix = "", bool realDll = true, string? extraEntry = null)
    {
        Directory.CreateDirectory(_root);
        var zip = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".zip");
        using var archive = ZipFile.Open(zip, ZipArchiveMode.Create);
        using (var writer = new StreamWriter(archive.CreateEntry(prefix + "plugin.json").Open())) writer.Write(Manifest(version));
        if (realDll)
        {
            foreach (var file in Directory.GetFiles(Generic).Where(p => Path.GetFileName(p) != "plugin.json"))
                archive.CreateEntryFromFile(file, prefix + Path.GetFileName(file));
        }
        else
            using (var writer = new StreamWriter(archive.CreateEntry(prefix + "Stanza.Plugin.Generic.dll").Open())) writer.Write("not an assembly");
        if (extraEntry is not null)
            using (var writer = new StreamWriter(archive.CreateEntry(extraEntry).Open())) writer.Write("must not escape");
        return zip;
    }

    private static string Manifest(string version, int apiVersion = 1, string entry = "Stanza.Plugin.Generic.dll") =>
        JsonSerializer.Serialize(new { id = "stanza.generic", name = "通用播放器", version, apiVersion, entry, capabilities = new[] { "playback" } });

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
