namespace HVO.SkyMonitor.CameraAgent.Common.RawIngress;

internal readonly record struct StageRowRange(long First, long Last);

/// <summary>
/// A bounded, ordered set of raw capture row IDs. When it reaches its bound it joins the closest ranges, so it can
/// then contain rows that were never added. It never loses one that was.
/// </summary>
internal sealed class StageAdmissionRowRanges
{
    internal const int MaximumRanges = 16_384;
    private readonly List<StageRowRange> _ranges = [];

    internal int Count => _ranges.Count;

    internal StageRowRange[] ToArray() => _ranges.ToArray();

    internal void Add(long rowId)
    {
        // Row IDs ascend, so this seldom looks past the last range.
        var next = _ranges.Count;
        while (next > 0 && _ranges[next - 1].First > rowId) next--;
        if (next > 0 && rowId <= _ranges[next - 1].Last) return;
        var extendsPrevious = next > 0 && _ranges[next - 1].Last == rowId - 1;
        var extendsNext = next < _ranges.Count && _ranges[next].First == rowId + 1;
        if (extendsPrevious && extendsNext)
        {
            _ranges[next - 1] = new(_ranges[next - 1].First, _ranges[next].Last);
            _ranges.RemoveAt(next);
        }
        else if (extendsPrevious) _ranges[next - 1] = _ranges[next - 1] with { Last = rowId };
        else if (extendsNext) _ranges[next] = _ranges[next] with { First = rowId };
        else
        {
            _ranges.Insert(next, new(rowId, rowId));
            if (_ranges.Count > MaximumRanges) JoinClosest();
        }
    }

    /// <summary>Removes every row up to and including <paramref name="rowId"/>.</summary>
    internal void RemoveThrough(long rowId)
    {
        _ranges.RemoveAll(range => range.Last <= rowId);
        if (_ranges.Count > 0 && _ranges[0].First <= rowId) _ranges[0] = _ranges[0] with { First = rowId + 1 };
    }

    // Halving the count spreads the cost of the sort over many additions.
    private void JoinClosest()
    {
        var gaps = new long[_ranges.Count - 1];
        for (var i = 0; i < gaps.Length; i++) gaps[i] = _ranges[i + 1].First - _ranges[i].Last;
        Array.Sort(gaps);
        var excess = _ranges.Count - MaximumRanges / 2;
        var widest = gaps[excess - 1];
        var joined = new List<StageRowRange>(MaximumRanges / 2) { _ranges[0] };
        foreach (var range in _ranges.Skip(1))
        {
            if (excess > 0 && range.First - joined[^1].Last <= widest)
            {
                joined[^1] = joined[^1] with { Last = range.Last };
                excess--;
            }
            else joined.Add(range);
        }
        _ranges.Clear();
        _ranges.AddRange(joined);
    }
}
