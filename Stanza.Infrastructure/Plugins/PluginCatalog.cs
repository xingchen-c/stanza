using System.Text.Json;
using Stanza.Core.Ports;
using Stanza.Sdk;

namespace Stanza.Infrastructure.Plugins;

/// <summary>管理操作由调用方串行执行，运行期以完整快照切换来源。</summary>
internal sealed partial class PluginCatalog : IPluginManager, IDisposable
{
    private sealed record Manifest(string Id, Version Version, int ApiVersion, string Entry,
        string? Name = null, string[]? Capabilities = null);
    private sealed class Package(Manifest manifest, string directory, bool bundled, string? error = null)
    {
        public Manifest Manifest { get; } = manifest;
        public string Directory { get; } = directory;
        public string Path => System.IO.Path.Combine(Directory, Manifest.Entry);
        public bool Bundled { get; } = bundled;
        public string? Error { get; set; } = error;
        public bool? HasPlayback { get; set; }
        public bool? HasLyrics { get; set; }
    }
    private sealed record LoadedPlugin(Package Package, PluginLifetime Lifetime, PluginPlaybackPolicy? Playback, PluginLyricsProvider? Lyrics);
    private sealed record CatalogSnapshot(LoadedPlugin[] Active, IPlaybackSourcePolicy[] Playback, ILyricsProvider[] Lyrics, string LyricsRevision)
    {
        internal static readonly CatalogSnapshot Empty = new([], [], [], "");
    }
    private CatalogSnapshot _snapshot = CatalogSnapshot.Empty;
    private int _disposed;

    internal event Action? Changed;
    public IReadOnlyList<IPlaybackSourcePolicy> Playback => Volatile.Read(ref _snapshot).Playback;
    public IReadOnlyList<ILyricsProvider> Lyrics => Volatile.Read(ref _snapshot).Lyrics;
    public string LyricsRevision => Volatile.Read(ref _snapshot).LyricsRevision;

    public static PluginCatalog Load(string bundled, string installed)
    {
        var catalog = new PluginCatalog();
        catalog._installed = Path.GetFullPath(installed);
        catalog.ReadManagementState();
        catalog.CleanupRemovedPackages(Path.GetFullPath(bundled));
        catalog._packages.AddRange(Discover(bundled, true).Concat(Discover(installed, false))
            .Where(p => p.Bundled || !catalog.IsRemovedDirectory(p.Directory)));
        var groups = catalog._packages
            .GroupBy(p => p.Manifest.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            if (catalog.IsDisabled(group.Key))
            {
                AppLog.Info($"插件已禁用: {group.Key}");
                continue;
            }
            // 同版本优先随附包；新版本损坏时继续尝试旧包。
            foreach (var package in group.OrderByDescending(p => p.Manifest.Version).ThenByDescending(p => p.Bundled))
                if (catalog.TryPrepare(package, null, out var prepared))
                {
                    catalog.Publish(null, prepared, false);
                    break;
                }
        }
        catalog.RefreshInventory();
        return catalog;
    }

    private static IEnumerable<Package> Discover(string root, bool bundled)
    {
        if (!Directory.Exists(root)) yield break;
        string[] directories;
        try { directories = Directory.GetDirectories(root); }
        catch (Exception ex)
        {
            AppLog.Warn($"插件目录不可读: {root} {ex.Message}");
            yield break;
        }
        foreach (var directory in directories.Order(StringComparer.OrdinalIgnoreCase))
        {
            if (System.IO.Path.GetFileName(directory).StartsWith('.')) continue;
            var path = Path.Combine(directory, "plugin.json");
            if (!File.Exists(path)) continue;
            Manifest? manifest;
            string? error = null;
            try
            {
                manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(path), JsonSerializerOptions.Web);
                ValidateIdentity(manifest);
                try { ValidateManifest(manifest!); }
                catch (Exception ex) { error = ex.Message; }
            }
            catch (Exception ex)
            {
                AppLog.Warn($"跳过插件清单: {path} {ex.Message}");
                continue;
            }
            yield return new Package(manifest!, Path.GetFullPath(directory), bundled, error);
        }
    }

    private bool TryPrepare(Package package, LoadedPlugin? replacing, out LoadedPlugin? prepared)
    {
        prepared = null;
        PluginLoadContext? context = null;
        IStanzaPlugin? entry = null;
        PluginLifetime? lifetime = null;
        try
        {
            ValidateManifest(package.Manifest);
            context = new PluginLoadContext(package.Path);
            var assembly = context.LoadFromAssemblyPath(package.Path);
            var type = assembly.GetExportedTypes().Single(t => !t.IsAbstract && typeof(IStanzaPlugin).IsAssignableFrom(t));
            entry = (IStanzaPlugin)Activator.CreateInstance(type)!;
            var features = entry.Create(new PluginHost());
            lifetime = new PluginLifetime(context, entry, features.Playback, features.Lyrics);
            var playback = features.Playback is null ? null : new PluginPlaybackPolicy(features.Playback, lifetime);
            var lyrics = features.Lyrics is null ? null : new PluginLyricsProvider(features.Lyrics, lifetime);
            if (playback is null && lyrics is null)
                throw new InvalidDataException("未提供播放源或歌词源");
            var others = Volatile.Read(ref _snapshot).Active.Where(p => !ReferenceEquals(p, replacing)).ToArray();
            if (playback is not null)
                CheckKey(playback.Key, others.Where(p => p.Playback is not null).Select(p => p.Playback!.Key), PlaybackSourceIds.Auto);
            if (lyrics is not null)
                CheckKey(lyrics.Key, others.Where(p => p.Lyrics is not null).Select(p => p.Lyrics!.Key));

            package.HasPlayback = playback is not null;
            package.HasLyrics = lyrics is not null;
            package.Error = null;
            prepared = new LoadedPlugin(package, lifetime, playback, lyrics);
            return true;
        }
        catch (Exception ex)
        {
            package.Error = $"加载失败：{ex.GetBaseException().Message}";
            AppLog.Warn($"插件加载失败: {package.Path} {ex.GetBaseException().Message}");
            (lifetime ?? new PluginLifetime(context, entry)).Retire();
            return false;
        }
    }

    private static void CheckKey(string key, IEnumerable<string> existing, params string[] reserved)
    {
        if (string.IsNullOrWhiteSpace(key) || key.StartsWith(PlaybackSourceIds.AppPrefix, StringComparison.OrdinalIgnoreCase) ||
            existing.Concat(reserved).Contains(key, StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException($"来源标识无效或重复: {key}");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Changed = null;
        var previous = Interlocked.Exchange(ref _snapshot, CatalogSnapshot.Empty);
        Volatile.Write(ref _inventory, []);
        foreach (var plugin in previous.Active) plugin.Lifetime.Retire();
    }

    private LoadedPlugin? Current(string id) => Volatile.Read(ref _snapshot).Active
        .FirstOrDefault(p => p.Package.Manifest.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    private LoadedPlugin? PrepareBest(IEnumerable<Package> packages, LoadedPlugin? current, Package? required = null)
    {
        var candidates = packages.OrderByDescending(p => p.Manifest.Version).ThenByDescending(p => p.Bundled).ToArray();
        foreach (var package in candidates)
        {
            if (ReferenceEquals(package, current?.Package)) return current;
            if (TryPrepare(package, current, out var prepared)) return prepared;
            if (ReferenceEquals(package, required)) throw new InvalidOperationException(package.Error);
        }
        if (candidates.Length > 0) throw new InvalidOperationException($"没有可用的插件版本：{string.Join("；", candidates.Select(p => p.Error))}");
        return null;
    }

    private void Publish(LoadedPlugin? previous, LoadedPlugin? prepared, bool notify = true)
    {
        if (ReferenceEquals(previous, prepared))
        {
            RefreshInventory();
            return;
        }
        var before = Volatile.Read(ref _snapshot);
        var active = before.Active.Where(p => !ReferenceEquals(p, previous)).ToList();
        if (prepared is not null) active.Add(prepared);
        var ordered = active.OrderBy(p => p.Package.Manifest.Id.ToLowerInvariant() switch
            {
                "stanza.netease" => 1,
                "stanza.lrclib" => 2,
                _ => 0
            })
            .ThenBy(p => _packages.FindIndex(candidate => candidate.Manifest.Id.Equals(p.Package.Manifest.Id, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        var next = new CatalogSnapshot(ordered, ordered.Where(p => p.Playback is not null).Select(p => (IPlaybackSourcePolicy)p.Playback!).ToArray(),
            ordered.Where(p => p.Lyrics is not null).Select(p => (ILyricsProvider)p.Lyrics!).ToArray(),
            string.Join(';', ordered.Where(p => p.Lyrics is not null).Select(p => $"{p.Package.Manifest.Id}@{p.Package.Manifest.Version}")));
        if (Volatile.Read(ref _disposed) != 0 || !ReferenceEquals(Interlocked.CompareExchange(ref _snapshot, next, before), before))
        {
            if (!ReferenceEquals(prepared, previous)) prepared?.Lifetime.Retire();
            throw new ObjectDisposedException(nameof(PluginCatalog), "插件管理器已退出。");
        }
        if (Volatile.Read(ref _disposed) != 0)
        {
            Interlocked.CompareExchange(ref _snapshot, CatalogSnapshot.Empty, next);
            prepared?.Lifetime.Retire();
            throw new ObjectDisposedException(nameof(PluginCatalog), "插件管理器已退出。");
        }
        RefreshInventory();
        if (prepared is not null)
            AppLog.Info($"已加载插件: {prepared.Package.Manifest.Id} {prepared.Package.Manifest.Version} 播放源={prepared.Playback?.Key} 歌词源={prepared.Lyrics?.Key}");
        try
        {
            if (notify && Volatile.Read(ref _disposed) == 0)
                Changed?.Invoke();
        }
        catch (Exception ex) { AppLog.Warn($"插件来源变更通知失败: {ex.Message}"); }
        finally { previous?.Lifetime.Retire(); }
    }

    private void EnsureRunning()
    {
        if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(PluginCatalog), "插件管理器已退出。");
    }
}
