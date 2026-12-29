namespace Stanza.Core.Ports;

/// <summary>管理本地插件，操作完成后即可查询当前生效的版本。</summary>
public interface IPluginManager
{
    IReadOnlyList<PluginInfo> List();
    PluginInstallInfo Inspect(string zipPath);
    void Install(PluginInstallInfo package);
    void SetEnabled(string id, bool enabled);
    void Uninstall(string id, Version version);
}

public sealed record PluginInfo(string Id, string Name, bool Enabled,
    bool HasPlayback, bool HasLyrics, IReadOnlyList<PluginVersionInfo> Versions);

public sealed record PluginVersionInfo(Version Version, bool Bundled, bool Active, string? Error);

/// <summary>确认安装时核对摘要，确保写入的是用户刚刚审阅的包。</summary>
public sealed record PluginInstallInfo(string ZipPath, string Id, string Name, Version Version, string Sha256);
