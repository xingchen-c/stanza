using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Stanza.Core.Ports;

namespace Stanza.Infrastructure.Plugins;

internal sealed partial class PluginCatalog
{
    private sealed record ManagedDirectory(string Directory, string? Receipt, bool Removed);
    private sealed record ArchivePackage(Manifest Manifest, string Prefix, string Sha256);
    private const string StateName = ".stanza-management.json";
    private const string ReceiptName = ".stanza-install-receipt";
    private string _installed = "";
    private bool _managementStateReadable = true;
    private readonly List<Package> _packages = [];
    private readonly List<ManagedDirectory> _managedDirectories = [];
    private PluginInfo[] _inventory = [];

    public IReadOnlyList<PluginInfo> List() => Volatile.Read(ref _inventory);

    private void RefreshInventory()
    {
        var active = Volatile.Read(ref _snapshot).Active;
        var inventory = _packages
        .GroupBy(p => p.Manifest.Id, StringComparer.OrdinalIgnoreCase)
        .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
        .Select(group =>
        {
            var versions = group.OrderByDescending(p => p.Manifest.Version).ThenByDescending(p => p.Bundled).ToArray();
            var current = active.FirstOrDefault(p => p.Package.Manifest.Id.Equals(group.Key, StringComparison.OrdinalIgnoreCase))?.Package ?? versions[0];
            var enabled = !IsDisabled(group.Key);
            return new PluginInfo(group.Key, DisplayName(current.Manifest), enabled,
                current.HasPlayback ?? HasCapability(current.Manifest, "playback"),
                current.HasLyrics ?? HasCapability(current.Manifest, "lyrics"),
                versions.Select(p => new PluginVersionInfo(p.Manifest.Version, p.Bundled,
                    active.Any(loaded => ReferenceEquals(loaded.Package, p)), p.Error)).ToArray());
        }).ToArray();
        Volatile.Write(ref _inventory, Volatile.Read(ref _disposed) == 0 ? inventory : []);
    }

    public PluginInstallInfo Inspect(string zipPath)
    {
        try
        {
            using var stream = File.Open(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var package = ReadArchive(stream);
            return new PluginInstallInfo(Path.GetFullPath(zipPath), package.Manifest.Id, DisplayName(package.Manifest),
                package.Manifest.Version, package.Sha256);
        }
        catch (Exception ex) { throw ManagementError("无法检查插件包", ex); }
    }

    public void Install(PluginInstallInfo package)
    {
        string? staging = null;
        Package? added = null;
        try
        {
            EnsureRunning();
            EnsureManagementStateReadable();
            using var stream = File.Open(package.ZipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var inspected = ReadArchive(stream);
            var manifest = inspected.Manifest;
            if (!string.Equals(package.Sha256, inspected.Sha256, StringComparison.OrdinalIgnoreCase) ||
                package.Id != manifest.Id || package.Version != manifest.Version || package.Name != DisplayName(manifest))
                throw new InvalidDataException("插件包内容已改变，请重新选择并确认信任后安装。");
            if (_packages.Any(p => !p.Bundled && p.Manifest.Id.Equals(manifest.Id, StringComparison.OrdinalIgnoreCase) &&
                                   p.Manifest.Version == manifest.Version))
                throw new InvalidOperationException("此插件的该用户版本已经存在，不能覆盖安装。");

            Directory.CreateDirectory(_installed);
            var directoryName = $"{manifest.Id}-{manifest.Version}-{Guid.NewGuid():N}";
            var destination = Path.Combine(_installed, directoryName);
            staging = Path.Combine(_installed, ".staging", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            ExtractArchive(stream, inspected.Prefix, staging);
            var receipt = Guid.NewGuid().ToString("N");
            File.WriteAllText(Path.Combine(staging, ReceiptName), receipt);
            var registration = new ManagedDirectory(directoryName, receipt, false);
            _managedDirectories.Add(registration);
            try
            {
                SaveManagementState();
                Directory.Move(staging, destination);
            }
            catch
            {
                _managedDirectories.Remove(registration);
                SaveManagementState();
                throw;
            }
            staging = null;
            added = new Package(manifest, destination, false);
            _packages.Add(added);
            var current = Current(manifest.Id);
            var prepared = IsDisabled(manifest.Id) ? current : PrepareBest(FindPackages(manifest.Id), current, added);
            Publish(current, prepared);
            added = null;
        }
        catch (Exception ex)
        {
            if (added is not null)
            {
                _packages.Remove(added);
                var index = _managedDirectories.FindIndex(p => p.Directory.Equals(Path.GetFileName(added.Directory), StringComparison.OrdinalIgnoreCase));
                if (index >= 0) _managedDirectories[index] = _managedDirectories[index] with { Removed = true };
                try { SaveManagementState(); }
                catch (Exception stateError) { AppLog.Warn($"插件安装回滚记录保存失败: {stateError.Message}"); }
            }
            RefreshInventory();
            throw ManagementError("安装插件失败", ex);
        }
        finally
        {
            if (staging is not null && Directory.Exists(staging))
                try { Directory.Delete(staging, true); }
                catch (Exception ex) { AppLog.Warn($"插件暂存目录清理失败: {ex.Message}"); }
        }
    }

    public void SetEnabled(string id, bool enabled)
    {
        LoadedPlugin? prepared = null;
        LoadedPlugin? current = null;
        try
        {
            EnsureRunning();
            var packages = FindPackages(id);
            current = Current(id);
            prepared = enabled ? PrepareBest(packages, current) : null;
            Directory.CreateDirectory(_installed);
            var marker = Path.Combine(_installed, packages[0].Manifest.Id + ".disabled");
            if (enabled) File.Delete(marker);
            else File.WriteAllText(marker, "");
            Publish(current, prepared);
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(prepared, current)) prepared?.Lifetime.Retire();
            RefreshInventory();
            throw ManagementError("修改插件状态失败", ex);
        }
    }

    public void Uninstall(string id, Version version)
    {
        LoadedPlugin? prepared = null;
        LoadedPlugin? current = null;
        try
        {
            EnsureRunning();
            EnsureManagementStateReadable();
            var versions = FindPackages(id).Where(p => p.Manifest.Version == version).ToArray();
            if (versions.Length == 0) throw new InvalidOperationException("找不到指定插件版本。");
            var removable = versions.Where(p => !p.Bundled).ToArray();
            if (removable.Length == 0) throw new InvalidOperationException("随附插件不能卸载，可以禁用整个插件。");
            current = Current(id);
            prepared = current is not null && removable.Contains(current.Package)
                ? PrepareBest(FindPackages(id).Except(removable), current)
                : current;
            var previous = _managedDirectories.ToArray();
            foreach (var entry in removable)
            {
                var name = Path.GetFileName(entry.Directory);
                var registration = _managedDirectories.FirstOrDefault(p => p.Directory.Equals(name, StringComparison.OrdinalIgnoreCase));
                _managedDirectories.RemoveAll(p => p.Directory.Equals(name, StringComparison.OrdinalIgnoreCase));
                _managedDirectories.Add(new ManagedDirectory(name, registration?.Receipt, true));
            }
            try { SaveManagementState(); }
            catch
            {
                _managedDirectories.Clear();
                _managedDirectories.AddRange(previous);
                throw;
            }
            foreach (var entry in removable)
            {
                _packages.Remove(entry);
                var registration = _managedDirectories.First(p => p.Directory.Equals(Path.GetFileName(entry.Directory), StringComparison.OrdinalIgnoreCase));
                if (registration.Receipt is null) AppLog.Info($"插件已逻辑卸载，手工安装目录已保留，请自行删除: {entry.Directory}");
            }
            Publish(current, prepared);
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(prepared, current)) prepared?.Lifetime.Retire();
            RefreshInventory();
            throw ManagementError("卸载插件失败", ex);
        }
    }

    private Package[] FindPackages(string id)
    {
        var packages = _packages.Where(p => p.Manifest.Id.Equals(id, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (packages.Length == 0) throw new InvalidOperationException("找不到指定插件。");
        return packages;
    }

    private bool IsDisabled(string id) => File.Exists(Path.Combine(_installed, id + ".disabled"));
    private static string DisplayName(Manifest manifest) => string.IsNullOrWhiteSpace(manifest.Name) ? manifest.Id : manifest.Name;
    private static bool HasCapability(Manifest manifest, string name) => manifest.Capabilities?.Contains(name, StringComparer.OrdinalIgnoreCase) == true;
    private static InvalidOperationException ManagementError(string action, Exception ex) => new($"{action}：{ex.GetBaseException().Message}", ex);

    private static void ValidateIdentity(Manifest? manifest)
    {
        if (manifest?.Version is null || string.IsNullOrWhiteSpace(manifest.Id) ||
            !manifest.Id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') ||
            manifest.Id is "." or "..")
            throw new InvalidDataException("清单缺少有效的插件标识或版本号。");
        if (manifest.Id.StartsWith('.'))
            throw new InvalidDataException("插件标识不能以点开头。");
    }

    private static void ValidateManifest(Manifest manifest)
    {
        if (manifest.ApiVersion != 1)
            throw new InvalidDataException($"插件 API 版本 {manifest.ApiVersion} 不兼容，当前仅支持版本 1。");
        if (string.IsNullOrWhiteSpace(manifest.Entry) || manifest.Entry.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            !manifest.Entry.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("插件入口必须是包根目录中的 DLL 文件名。");
    }

    private static ArchivePackage ReadArchive(Stream stream)
    {
        stream.Position = 0;
        var digest = Convert.ToHexString(SHA256.HashData(stream));
        stream.Position = 0;
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, true);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            ValidateArchivePath(entry);
            if (!names.Add(entry.FullName.Replace('\\', '/').TrimEnd('/')))
                throw new InvalidDataException("插件包包含重复的文件或目录路径。");
        }
        var manifests = archive.Entries.Where(e => e.FullName.Replace('\\', '/').Split('/') is var parts &&
            parts.Length is 1 or 2 && parts[^1].Equals("plugin.json", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (manifests.Length != 1) throw new InvalidDataException("插件包必须在根目录或单个子文件夹内包含唯一的 plugin.json。");
        var manifestEntry = manifests[0];
        var manifestPath = manifestEntry.FullName.Replace('\\', '/');
        var prefix = manifestPath[..^"plugin.json".Length];
        if (archive.Entries.Any(e => !e.FullName.Replace('\\', '/').StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("插件包包含所选插件目录以外的文件。");
        using var content = manifestEntry.Open();
        var manifest = JsonSerializer.Deserialize<Manifest>(content, JsonSerializerOptions.Web);
        ValidateIdentity(manifest);
        ValidateManifest(manifest!);
        if (!archive.Entries.Any(e => !e.FullName.EndsWith('/') && !e.FullName.EndsWith('\\') &&
                                     e.FullName.Replace('\\', '/').Equals(prefix + manifest!.Entry, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("插件包缺少清单指定的入口 DLL。");
        if (names.Contains(prefix + ReceiptName)) throw new InvalidDataException("插件包不能包含管理器的安装凭据。");
        return new ArchivePackage(manifest!, prefix, digest);
    }

    private static void ValidateArchivePath(ZipArchiveEntry entry)
    {
        var name = entry.FullName.Replace('\\', '/');
        var parts = name.TrimEnd('/').Split('/');
        if (name.StartsWith('/') || parts.Any(p => p.Length == 0 || p is "." or ".." ||
            p.EndsWith('.') || p.EndsWith(' ') || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) ||
            ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000)
            throw new InvalidDataException($"插件包包含不安全的路径：{entry.FullName}");
    }

    private static void ExtractArchive(Stream stream, string prefix, string staging)
    {
        stream.Position = 0;
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, true);
        foreach (var entry in archive.Entries)
        {
            var relative = entry.FullName.Replace('\\', '/')[prefix.Length..];
            if (relative.Length == 0) continue;
            var destination = Path.Combine(staging, relative.Replace('/', Path.DirectorySeparatorChar));
            if (relative.EndsWith('/')) Directory.CreateDirectory(destination);
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                using var source = entry.Open();
                using var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write);
                source.CopyTo(target);
            }
        }
    }

    private void ReadManagementState()
    {
        var path = Path.Combine(_installed, StateName);
        if (!File.Exists(path)) return;
        try
        {
            var state = JsonSerializer.Deserialize<ManagedDirectory[]>(File.ReadAllText(path), JsonSerializerOptions.Web)
                ?? throw new InvalidDataException("管理记录为空。");
            if (state.Any(p => string.IsNullOrWhiteSpace(p.Directory) || p.Directory is "." or ".." ||
                               p.Directory.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
                throw new InvalidDataException("管理记录包含无效目录。");
            _managedDirectories.AddRange(state);
        }
        catch (Exception ex)
        {
            _managementStateReadable = false;
            AppLog.Warn($"插件管理记录不可读，已停止管理操作及自动清理: {ex.Message}");
        }
    }

    private void EnsureManagementStateReadable()
    {
        if (!_managementStateReadable) throw new InvalidOperationException("插件管理记录损坏，请恢复记录后重试；现有目录不会被自动删除。");
    }

    private void SaveManagementState()
    {
        Directory.CreateDirectory(_installed);
        var path = Path.Combine(_installed, StateName);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(_managedDirectories, JsonSerializerOptions.Web));
        File.Move(temporary, path, true);
    }

    private bool IsRemovedDirectory(string directory) => _managedDirectories.Any(p => p.Removed &&
        p.Directory.Equals(Path.GetFileName(directory), StringComparison.OrdinalIgnoreCase));

    private void CleanupRemovedPackages(string bundled)
    {
        foreach (var registration in _managedDirectories.Where(p => p.Removed && p.Receipt is not null).ToArray())
        {
            var directory = Path.Combine(_installed, registration.Directory);
            try
            {
                if (Directory.Exists(directory))
                {
                    if (directory.StartsWith(bundled.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("目录位于随附插件目录内，已保留，请手动检查。");
                    // 安装记录与包内凭据同时匹配才可删除，链接目录及其子项一律保留。
                    var receipt = Path.Combine(directory, ReceiptName);
                    if (HasReparsePoint(directory) || File.ReadAllText(receipt) != registration.Receipt)
                        throw new InvalidDataException("安装凭据不匹配或包含链接，已保留目录，请手动删除。");
                    // DLL 仍被占用时保留根凭据，后续启动才能继续核验并重试清理。
                    foreach (var path in Directory.EnumerateFileSystemEntries(directory))
                    {
                        if (path.Equals(receipt, StringComparison.OrdinalIgnoreCase)) continue;
                        if (Directory.Exists(path)) Directory.Delete(path, true);
                        else File.Delete(path);
                    }
                    File.Delete(receipt);
                    Directory.Delete(directory);
                }
                _managedDirectories.Remove(registration);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"插件卸载清理未完成: {directory} {ex.Message}");
            }
        }
        // 清理后的记录无需立即落盘：目录已不存在的旧记录下次启动仍可安全忽略。
    }

    private static bool HasReparsePoint(string directory)
    {
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return true;
        foreach (var path in Directory.EnumerateFileSystemEntries(directory))
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0) return true;
            if ((attributes & FileAttributes.Directory) != 0 && HasReparsePoint(path)) return true;
        }
        return false;
    }
}
