namespace Stanza.Core.Models;

/// <summary>
///     播放曲目基础键（歌名 + 歌手）；手选记忆与偏移另按专辑区分。
///     单点定义，避免各调用处对 null/空白歌手处理不一致导致缓存 key 错位。
/// </summary>
public static class TrackKey
{
    /// <summary>用不可见分隔符组合歌名和歌手，避免字符串拼接歧义。</summary>
    public static string Of(string title, string? artist)
    {
        return $"{title}\u0001{artist ?? string.Empty}";
    }
}
