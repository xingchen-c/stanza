namespace Stanza.Core.Playback;

/// <summary>匹配用时长的曲目归属；无法确认的快照不参与歌词排序。</summary>
internal sealed class TrackDurationEvidence
{
    private string? _key;
    private long _confirmedUtcMs;
    private int? _previousDurationMs;
    private int? _durationMs;
    private long _pendingSnapshotUtcMs;

    internal int? Read(string key, int? durationMs, long snapshotUtcMs, long nowUtcMs)
    {
        if (_key != key)
        {
            // 首次接入没有上一曲；后续换曲只能信任元数据确认之后发布的时间线。
            var firstTrack = _key is null;
            _key = key;
            _confirmedUtcMs = firstTrack ? 0 : nowUtcMs;
            _previousDurationMs = _durationMs;
            _durationMs = null;
            _pendingSnapshotUtcMs = 0;
        }
        if (durationMs is not > 0 || snapshotUtcMs <= 0 || snapshotUtcMs < _confirmedUtcMs)
            return null;

        // 新时间戳也可能携带上一曲的 EndTime；真正同长时由下一份独立快照确认。
        if (_durationMs is null && durationMs == _previousDurationMs)
        {
            if (_pendingSnapshotUtcMs == 0)
                _pendingSnapshotUtcMs = snapshotUtcMs;
            if (snapshotUtcMs <= _pendingSnapshotUtcMs)
                return null;
        }
        _durationMs = durationMs;
        return durationMs;
    }

    internal void Reset()
    {
        _key = null;
        _confirmedUtcMs = 0;
        _previousDurationMs = null;
        _durationMs = null;
        _pendingSnapshotUtcMs = 0;
    }
}
