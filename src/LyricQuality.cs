using System;
using System.Collections.Generic;
using System.Linq;

internal sealed partial class SyncedLyrics
{
    // Recording identity has already passed the provider's matching rules.
    // Use timing quality to break incomplete translation ties, never to turn
    // a failed title/artist match into a candidate.
    internal static double SourceQuality(List<Line> rows)
    {
        if (rows == null || rows.Count == 0) return 0;
        int sung = 0, collisions = 0, readings = 0;
        double last = -1;
        foreach (var row in rows)
        {
            if (string.IsNullOrWhiteSpace(row.Text)) continue;
            if (row.Seconds - last < 0.08) collisions++;
            if (!string.IsNullOrWhiteSpace(row.Reading)) readings++;
            last = row.Seconds;
            sung++;
        }
        return sung == 0 ? 0 : 50 * TimedShare(rows) + 30 * TranslationShare(rows) +
            10.0 * readings / sung + 10.0 * (sung - collisions) / sung;
    }

    private static Dictionary<string, double> Anchors(List<Line> rows)
    {
        var result = new Dictionary<string,double>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            string key = Compact(row.Text);
            if (key.Length < 3) continue;
            result[key] = result.ContainsKey(key) ? double.NaN : row.Seconds;
        }
        return result;
    }

    // Positive means show the selected lyrics earlier. A cover, remix, repeated
    // chorus or different cut must not produce a global clock adjustment.
    internal static double ConsensusOffset(List<Line> selected, IEnumerable<List<Line>> alternatives)
    {
        if (selected == null || selected.Count < 6 || selected.Any(x => x.Source == 0 || x.Words != null)) return 0;
        var anchors = Anchors(selected);
        int unique = anchors.Values.Count(x => !double.IsNaN(x));
        if (unique < 6) return 0;
        var offsets = new List<double>();
        var sources = new HashSet<int> { selected[0].Source };
        bool timed = false;
        foreach (var other in alternatives)
        {
            if (other == null || other.Count < 6 || other[0].Source == 0 || !sources.Add(other[0].Source)) continue;
            var reference = Anchors(other);
            var matches = anchors.Where(p => !double.IsNaN(p.Value) && reference.ContainsKey(p.Key) &&
                !double.IsNaN(reference[p.Key])).OrderBy(p => p.Value).ToArray();
            if (matches.Length < 6 || matches.Length < unique * 0.7 ||
                matches.Length < reference.Values.Count(x => !double.IsNaN(x)) * 0.7 ||
                matches.Last().Value - matches.First().Value < 20) continue;
            var differences = matches.Select(p => p.Value - reference[p.Key]).OrderBy(x => x).ToArray();
            double median = differences[differences.Length/2];
            if (Math.Abs(median) > 1.5 || differences.Any(d => Math.Abs(d-median) > 0.25) ||
                differences.Count(d => Math.Abs(d-median) <= 0.1) < differences.Length * 0.85) return 0;
            offsets.Add(median);
            timed |= TimedShare(other) >= 0.9;
        }
        if (offsets.Count == 0 || (offsets.Count == 1 && !timed) || offsets.Max()-offsets.Min() > 0.12) return 0;
        double correction = offsets.Average();
        return Math.Abs(correction) < 0.18 ? 0 : Math.Round(correction, 3);
    }
}
