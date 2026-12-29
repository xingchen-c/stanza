using Lyricify.Lyrics.Helpers;
using Lyricify.Lyrics.Models;

// 共享源码在各自程序集内使用独立名称空间，避免同时引用多个插件时类型重名。
#if STANZA_QQMUSIC_PLUGIN
namespace Stanza.Plugin.QQMusic;
#elif STANZA_NETEASE_PLUGIN
namespace Stanza.Plugin.NetEase;
#else
namespace Stanza.Plugin.Lrclib;
#endif

/// <summary>QQ 与网易云共用的翻译解析和时间对齐规则。</summary>
internal static class LyricsTranslation
{
    /// <summary>解析 QRC 或 LRC 翻译，返回开始时间到译文的映射。</summary>
    internal static Dictionary<int, string> BuildTranslationMap(string? transRaw)
    {
        var map = new Dictionary<int, string>();
        if (string.IsNullOrWhiteSpace(transRaw))
            return map;

        foreach (var rawType in new[] { LyricsRawTypes.Qrc, LyricsRawTypes.Lrc })
        {
            try
            {
                var data = ParseHelper.ParseLyrics(transRaw, rawType);
                if (data?.Lines is not null)
                    foreach (var line in data.Lines)
                        if (LyricParsing.TryGetTiming(line, out var start, out var text, out _) &&
                            !string.IsNullOrWhiteSpace(text) &&
                            !string.Equals(text.Trim(), "//", StringComparison.Ordinal) &&
                            !map.ContainsKey(start))
                            map[start] = text;
            }
            catch
            {
                // 某种格式解析失败就试下一种。
            }

            if (map.Count > 0)
                break;
        }

        return map;
    }

    /// <summary>按开始时间匹配翻译：先精确，再在 ±300ms 内取最近。</summary>
    internal static string? MatchByTime(int startTime, Dictionary<int, string> map)
    {
        if (map.TryGetValue(startTime, out var exact))
            return exact;

        string? best = null;
        var bestDelta = int.MaxValue;
        foreach (var kv in map)
        {
            var delta = Math.Abs(kv.Key - startTime);
            if (delta <= 300 && delta < bestDelta)
            {
                best = kv.Value;
                bestDelta = delta;
            }
        }

        return best;
    }
}
