using System;
using System.Collections.Generic;
using System.Linq;

internal sealed partial class SyncedLyrics
{
    internal bool QualitySelection;

    internal void ResetSelectionCache()
    {
        DropPreload();
        // A user-requested next version belongs to both modes. Let it finish once.
        if (lookup != null && VariantFor(activeTrack) == 0)
        {
            CancelLookup();
            if (HasLyrics) Remember(activeTrack, Lines, DateTime.UtcNow);
        }
        // Do not interrupt the current cue or discard a manually applied version.
        foreach (var key in cache.Keys.Where(k => k != activeTrack && VariantFor(k) == 0).ToArray())
            cache.Remove(key);
    }

    internal sealed class Quality
    {
        internal int Total, Match, Sync, Coverage, Words, Translation, References;
        internal bool NeedsTranslation;
        internal double TranslationCoverage;
        internal string Summary
        {
            get
            {
                return string.Format("版本 {0}/30　同步 {1}/30（{2}）　完整 {3}/15　原始逐字 {4}/15　翻譯 {5}",
                    Match, Sync, References == 0 ? "證據不足" : References + " 個來源比對",
                    Coverage, Words, NeedsTranslation ? Translation + "/10" : "不適用");
            }
        }
    }

    // Candidates have already passed title, artist and version matching. Agreement
    // between independent catalog clocks is evidence, not a measurement of audio.
    internal static Quality RateVersion(List<Line> rows, double duration, IEnumerable<List<Line>> peers,
        bool japaneseArtist = false, bool translations = true)
    {
        var score = new Quality();
        if (rows == null) return score;
        var sung = rows.Where(x => !string.IsNullOrWhiteSpace(x.Text)).ToArray();
        if (sung.Length == 0) return score;
        double length = rows[0].RecordingLength;
        score.Match = duration > 0 && length > 0 ?
            (int)Math.Max(0, 30 - Math.Round(Math.Abs(duration - length) * 5)) : 15;
        double span = sung.Last().Seconds - sung[0].Seconds;
        double coverage = duration > 0 ? span / (duration * .65) : .5;
        score.Coverage = (int)Math.Round(15 * Math.Max(0, Math.Min(1, coverage)));
        score.Words = (int)Math.Round(15 * TimedShare(rows));
        bool japanese = japaneseArtist || sung.Any(x => ContainsKana(x.Text));
        var needed = sung.Where(x => translations && CueLanguage(x.Text, japanese) != null).ToArray();
        score.NeedsTranslation = needed.Length != 0;
        if (score.NeedsTranslation)
        {
            var useful = needed.Where(x => UsefulTranslation(x, japanese) != null).ToArray();
            score.TranslationCoverage = (double)useful.Length / needed.Length;
            // A single repeated placeholder across unrelated lines is weak evidence.
            bool collapsed = useful.Length >= 3 && useful.Select(x => Compact(x.Text)).Distinct().Take(3).Count() == 3 &&
                useful.Select(x => Compact(x.Chinese)).Distinct().Take(2).Count() == 1;
            score.Translation = collapsed ? 0 : (int)Math.Round(10 * score.TranslationCoverage);
        }

        var anchors = Anchors(rows);
        var votes = new Dictionary<int,double>();
        foreach (var other in peers)
        {
            if (!ValidRecording(other, duration) || other[0].Source == 0 || other[0].Source == rows[0].Source) continue;
            var reference = Anchors(other);
            var pairs = anchors.Where(p => reference.ContainsKey(p.Key) &&
                !double.IsNaN(p.Value + reference[p.Key])).ToArray();
            if (pairs.Length < 6 || pairs.Length < .6 * Math.Max(anchors.Count, reference.Count) ||
                pairs.Max(p => p.Value) - pairs.Min(p => p.Value) < 20) continue;
            double agreement = pairs.Average(p => Math.Max(0, 1 - Math.Abs(p.Value - reference[p.Key]) / 1.5));
            int id = other[0].Source;
            if (!votes.ContainsKey(id) || votes[id] < agreement) votes[id] = agreement;
        }
        score.References = votes.Count;
        int collisions = sung.Zip(sung.Skip(1), (a,b) => b.Seconds - a.Seconds < .08).Count(x => x);
        score.Sync = (int)Math.Round((votes.Count == 0 ? 15 : 30 * votes.Values.Average()) *
            (1 - (double)collisions / sung.Length));
        if (duration > 0 && sung.Last().Seconds > duration + 2) score.Sync = 0;
        int points = score.Match + score.Sync + score.Coverage + score.Words + score.Translation;
        score.Total = (int)Math.Round(points * 100.0 / (score.NeedsTranslation ? 100 : 90));
        return score;
    }

    internal static List<Line> ChooseQuality(List<Line> selected, List<List<Line>> candidates,
        double duration, int translation, bool japanese)
    {
        if (!ValidRecording(selected, duration) || selected[0].Source == 0 || candidates.Count < 2) return selected;
        var best = selected;
        var baseline = RateVersion(selected, duration, candidates, japanese, translation != OriginalOnly);
        int high = baseline.Total;
        foreach (var rows in candidates)
        {
            if (rows == selected || !ValidRecording(rows, duration) || rows[0].Source == 0) continue;
            var rating = RateVersion(rows, duration, candidates, japanese, translation != OriginalOnly);
            // A close call stays in the configured order. Never promote a different cut.
            if (rating.Total <= high || rating.Total < baseline.Total + 5 || rating.Sync < 18 ||
                RateVersion(rows, duration, new[] { selected }, japanese, false).Sync < 18) continue;
            high = rating.Total;
            best = rows;
        }
        return best;
    }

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

    // A single can omit the album intro even when both catalogs report the
    // right duration. Do not extend the small clock correction to such edits.
    // Require matching words across the recording before replacing the timeline.
    internal static bool PossibleSingleEdit(Track track, List<Line> rows)
    {
        if (track == null || track.Length < 60 || rows == null || rows.Count < 10 ||
            rows[0].Source != Lrclib || rows[0].AutomaticOffset != 0 ||
            rows.Any(x => x.Words != null || x.Source != Lrclib)) return false;
        string album = NormalizeMetadata(track.Album), title = NormalizeMetadata(track.Title);
        if (title.Length == 0 || !(album == title || album.StartsWith(title + " ", StringComparison.Ordinal) ||
            title == album + " radio edit" || title == album + " single edit")) return false;
        var first = rows.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.Text));
        return first != null && first.Seconds >= 30;
    }

    internal static double IntroDifference(List<Line> original, List<Line> other, double duration)
    {
        if (original == null || original.Count < 10 || !ValidRecording(other, duration) || other[0].Source != QQMusic ||
            Math.Abs(other[0].RecordingLength - duration) > 1.5) return 0;
        var a = Anchors(original);
        var b = Anchors(other);
        var pairs = a.Where(p => !double.IsNaN(p.Value) && b.ContainsKey(p.Key) &&
            !double.IsNaN(b[p.Key])).OrderBy(p => p.Value).ToArray();
        // Reject partial overlaps and edits with an unmatched middle section.
        if (pairs.Length < 10 || pairs.Length < 0.7 * Math.Min(a.Count, b.Count) ||
            pairs.Zip(pairs.Skip(1), (x,y) => y.Value - x.Value).Any(gap => gap > duration * 0.35) || pairs[0].Value > duration * 0.35 ||
            pairs.Last().Value - pairs[0].Value < duration * 0.50) return 0;
        var delta = pairs.Select(p => p.Value - b[p.Key]).OrderBy(v => v).ToArray();
        double median = delta[delta.Length / 2];
        if (median < 5 || median > 35 || delta.Any(v => Math.Abs(v - median) > 1.25) ||
            delta.Count(v => Math.Abs(v - median) <= 0.65) < delta.Length * 0.9) return 0;
        return median;
    }

    internal static double RecordingScore(List<Line> rows, double duration)
    {
        double score = SourceQuality(rows);
        if (duration <= 0 || rows == null || rows.Count == 0) return score;
        if (rows[0].RecordingLength > 0)
            score -= Math.Min(15, 3 * Math.Abs(duration - rows[0].RecordingLength));
        var sung = rows.Where(r => !string.IsNullOrWhiteSpace(r.Text)).ToArray();
        if (sung.Length == 0) return 0;
        if (sung.Last().Seconds > duration + 2) score -= 25;
        // Penalize fragments only, not ordinary instrumental introductions.
        if (duration > 90 && sung.Last().Seconds - sung[0].Seconds < duration * 0.25) score -= 12;
        return score;
    }

    private static List<Line> CheckSingleEdit(List<Line> original, Track track, CatalogBatch batch,
        System.Threading.CancellationToken token, bool translations)
    {
        List<Line> other;
        try { other = StripCredits(batch.Read(QQMusic, token), track); }
        catch (System.IO.IOException) { return original; }
        double difference = IntroDifference(original, other, track.Length);
        if (difference == 0) return original;
        // Use the matched catalog's own timestamps, including its actual ending.
        var shifted = original.Select(row => new Line { Seconds = row.Seconds - difference,
            Text = row.Text, Chinese = row.Chinese, Reading = row.Reading }).ToList();
        FillExtras(other, shifted, translations);
        return other;
    }

    // Fit selected timestamp = reference + intercept + rate * reference.
    // Two independent sources must agree across the whole recording. Never
    // stretch individual words or infer a slope from repeated refrains.
    internal static bool FitDrift(List<Line> selected, IEnumerable<List<Line>> alternatives, double duration)
    {
        if (duration < 90 || selected == null || selected.Count < 12 ||
            selected.Any(r => r.Source == 0 || r.Words != null)) return false;
        var anchors = Anchors(selected);
        var seen = new HashSet<int> { selected[0].Source };
        var fits = new List<Tuple<double,double>>();
        foreach (var other in alternatives)
        {
            if (!ValidRecording(other, duration) || other[0].Source == 0 || !seen.Add(other[0].Source)) continue;
            var pairs = Anchors(other).Where(p => !double.IsNaN(p.Value) && anchors.ContainsKey(p.Key) &&
                !double.IsNaN(anchors[p.Key])).OrderBy(p => p.Value).ToArray();
            if (pairs.Length < 12 || pairs.Length < anchors.Count * 0.75 ||
                pairs[0].Value > duration * .3 || pairs.Last().Value < duration * .75 ||
                pairs.Last().Value - pairs[0].Value < duration * .6) continue;
            double x = pairs.Average(p => p.Value), y = pairs.Average(p => anchors[p.Key] - p.Value);
            double variance = pairs.Sum(p => (p.Value - x) * (p.Value - x));
            double slope = pairs.Sum(p => (p.Value - x) * (anchors[p.Key] - p.Value - y)) / variance;
            double start = y - slope * x, end = start + duration * slope;
            if (Math.Abs(slope) > .01 || Math.Abs(end-start) < .45 || Math.Max(Math.Abs(start), Math.Abs(end)) > 1.5 ||
                pairs.Any(p => Math.Abs(anchors[p.Key] - p.Value - start - slope * p.Value) > .14)) return false;
            fits.Add(Tuple.Create(start, end));
        }
        if (fits.Count < 2 || fits.Max(f => f.Item1) - fits.Min(f => f.Item1) > .12 ||
            fits.Max(f => f.Item2) - fits.Min(f => f.Item2) > .12) return false;
        double intercept = fits.Average(f => f.Item1);
        double rate = (fits.Average(f => f.Item2) - intercept) / duration;
        foreach (var row in selected) { row.AutomaticOffset = intercept; row.AutomaticRate = rate; }
        return true;
    }

    // A continuous clock with a hinge at mid-song. Both halves need independent
    // evidence. A cut or isolated bad timestamp must not warp the whole recording.
    internal static bool FitSegments(List<Line> selected, IEnumerable<List<Line>> alternatives, double duration)
    {
        if (duration < 90 || !ValidRecording(selected, duration) || selected.Count < 12 ||
            selected.Any(r => r.Source == 0 || r.Words != null)) return false;
        var src = Anchors(selected);
        var seen = new HashSet<int> { selected[0].Source };
        var fits = new List<double[]>();
        double mid = duration / 2;
        foreach (var other in alternatives)
        {
            if (!ValidRecording(other, duration) || other[0].Source == 0 || !seen.Add(other[0].Source)) continue;
            var points = Anchors(other).Where(p => src.ContainsKey(p.Key) && !double.IsNaN(src[p.Key] + p.Value))
                .OrderBy(p => p.Value).ToArray();
            if (points.Length < Math.Max(12, src.Count * .75) || points[0].Value > duration * .2 ||
                points.Last().Value < duration * .8 || !points.Any(p => Math.Abs(p.Value-mid) < .08*duration)) continue;
            var fit = new double[4];
            for (int side = 0; side < 2; side++)
            {
                var group = points.Where(p => side == 0 ? p.Value <= mid : p.Value >= mid).ToArray();
                if (group.Length < 5) return false;
                double x = group.Average(p => p.Value), y = group.Average(p => src[p.Key] - p.Value);
                double variance = group.Sum(p => (p.Value-x)*(p.Value-x));
                if (variance < 1) return false;
                double rate = group.Sum(p => (p.Value-x)*(src[p.Key]-p.Value-y)) / variance;
                if (Math.Abs(rate) > .010001) return false;
                fit[side] = rate;
                fit[2+side] = y + rate*(mid-x);
            }
            if (Math.Abs(fit[2]-fit[3]) > .09 || Math.Abs(fit[0]-fit[1])*mid < .35) return false;
            double center = (fit[2]+fit[3])/2;
            if (points.Any(p => Math.Abs(src[p.Key]-p.Value-center-(p.Value-mid)*fit[p.Value < mid ? 0 : 1]) > .12))
                return false;
            var knots = new[] { center-mid*fit[0], center, center+mid*fit[1] };
            if (knots.Any(k => Math.Abs(k) > 1.5)) return false;
            fits.Add(knots);
        }
        if (fits.Count < 2 || Enumerable.Range(0,3).Any(i => fits.Max(f=>f[i])-fits.Min(f=>f[i]) > .12)) return false;
        double a = fits.Average(f=>f[0]), b = fits.Average(f=>f[1]), c = fits.Average(f=>f[2]);
        foreach (var row in selected)
        {
            row.AutomaticOffset = a;
            row.AutomaticRate = (b-a)/mid;
            row.RateChange = (c-2*b+a)/mid;
            row.RatePivot = mid;
        }
        return true;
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
