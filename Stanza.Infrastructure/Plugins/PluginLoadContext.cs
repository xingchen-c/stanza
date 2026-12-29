using System.Reflection;
using System.Runtime.Loader;
using Stanza.Sdk;

namespace Stanza.Infrastructure.Plugins;

/// <summary>一个包一个依赖上下文。只隔离依赖版本，不隔离进程权限。</summary>
internal sealed class PluginLoadContext(string entry) : AssemblyLoadContext(entry, isCollectible: true)
{
    private readonly AssemblyDependencyResolver _resolver = new(entry);

    protected override Assembly? Load(AssemblyName name)
    {
        var sdk = typeof(IStanzaPlugin).Assembly;
        if (string.Equals(name.Name, sdk.GetName().Name, StringComparison.OrdinalIgnoreCase))
            return sdk;

        var path = _resolver.ResolveAssemblyToPath(name);
        return path is null ? null : LoadFromAssemblyPath(path);
    }

    protected override nint LoadUnmanagedDll(string name)
    {
        var path = _resolver.ResolveUnmanagedDllToPath(name);
        return path is null ? 0 : LoadUnmanagedDllFromPath(path);
    }
}
