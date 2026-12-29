using Stanza.Sdk;

namespace Stanza.Core.Lyrics;

internal sealed class PluginHost : IPluginHost
{
    public IReadOnlyList<LyricCandidate> Rank(IEnumerable<LyricCandidate> candidates, LyricsQuery query)
        => LyricsCandidateRanker.Rank(candidates, query);

    public string? StripLeadingBracket(string title) => LyricsMatching.StripLeadingBracket(title);

    public void Log(string level, string message)
    {
        switch (level)
        {
            case "Debug": AppLog.Debug(message); break;
            case "Warn": AppLog.Warn(message); break;
            case "Error": AppLog.Error(message); break;
            default: AppLog.Info(message); break;
        }
    }
}
