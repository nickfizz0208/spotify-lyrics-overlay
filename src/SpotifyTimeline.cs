using System;
using Track = SyncedLyrics.Track;

// Spotify's metadata, playback state and timeline are not an atomic snapshot.
// Keep raw Windows values for comparison and a separate anchor for the lyric clock.
internal sealed class SpotifyTimeline
{
    private const double GraceSeconds = 2;
    private Track previous;
    private string pendingSong;
    private DateTimeOffset pendingSince, restartedAt;
    private bool refreshAnchor;
    internal bool Waiting { get; private set; }

    internal void Resync()
    {
        refreshAnchor = true;
    }

    internal bool Accept(Track track, DateTimeOffset now)
    {
        Waiting = false;
        if (track == null) return false;

        if (!(track.Rate > 0) || double.IsInfinity(track.Rate)) track.Rate = 1;
        bool changed = previous != null && (track.Title != previous.Title || track.Artist != previous.Artist ||
            (track.Album != previous.Album && !string.IsNullOrEmpty(track.Album) && !string.IsNullOrEmpty(previous.Album)));
        bool sameStamp = previous != null && track.Updated == previous.Updated;
        bool samePosition = previous != null && track.Position == previous.Position;
        bool sameValues = samePosition && track.Duration == previous.Duration;
        bool reset = previous != null && !samePosition && track.Position <= 2 &&
            previous.PositionAt(now) - track.Position >= 3;
        bool earlyReset = sameStamp && (now - restartedAt).TotalSeconds < 3;
        bool expired = !changed && previous != null && previous.Length > 0 &&
            previous.PositionAt(now) >= previous.Length && track.Position < previous.Length;
        bool restartClock = expired && (refreshAnchor || (track.Updated > previous.Updated && track.Position <= 2));

        // A near-identical sample can still be the previous song even if Windows
        // has just refreshed its timestamp. Never query with that song's duration.
        bool oldTimeline = changed && !earlyReset && !reset &&
            ((track.Updated <= previous.Updated && track.Duration == previous.Duration &&
              Math.Abs(track.Position - previous.Position) < 3) ||
             (samePosition && track.Position > 2 && (sameValues || sameStamp)));
        if (oldTimeline)
        {
            if (pendingSong != track.Song)
            {
                pendingSong = track.Song;
                pendingSince = now;
            }
            if ((now - pendingSince).TotalSeconds < GraceSeconds)
            {
                Waiting = true;
                return false;
            }
        }
        pendingSong = null;

        // If Windows stays frozen, start at the observed song change with unknown
        // duration. The next distinct timeline replaces this estimate immediately.
        track.Estimated = oldTimeline || (!changed && samePosition && previous.Estimated &&
            ((sameValues && sameStamp) || track.Position > 2));
        if (oldTimeline)
        {
            track.Anchor = 0;
            track.PositionTime = track.Playing ? pendingSince : now;
        }
        else if ((!changed || earlyReset) && !restartClock && samePosition && track.Estimated == previous.Estimated &&
            (sameStamp || (track.Playing && previous.Playing)))
        {
            if (track.Playing == previous.Playing && track.Rate == previous.Rate)
            {
                track.Anchor = previous.Anchor;
                track.PositionTime = previous.PositionTime;
                track.Correction = previous.Correction;
                track.CorrectionStart = previous.CorrectionStart;
            }
            else
            {
                // A pause with no timeline update freezes the projected position.
                track.Anchor = previous.PositionAt(now);
                track.PositionTime = now;
            }
        }
        else
        {
            track.Anchor = track.Position;
            track.PositionTime = track.Updated;
            // A stale timestamp can already put the very first poll past the
            // outro. Re-anchor only once, never once per unchanged sample.
            bool staleResume = previous != null && !changed && !previous.Playing && track.Playing &&
                (now - track.Updated).TotalSeconds > 2;
            if (staleResume || sameStamp || track.Updated.Year < 2000 || track.Updated > now ||
                (previous != null && track.Updated < previous.Updated) ||
                (track.Duration > 0 && track.Position < track.Duration && track.PositionAt(now) >= track.Duration))
                track.PositionTime = now;
        }

        // Only ease small discrepancies on fresh, advancing playback reports.
        // Never smooth seeks, starts, pauses, rate changes or estimated samples.
        if (previous != null && !changed && !samePosition && !refreshAnchor && !restartClock &&
            track.Playing && previous.Playing && track.Rate == previous.Rate && !previous.Estimated &&
            !track.Estimated && track.Updated > previous.Updated && track.Position > previous.Position &&
            track.Updated <= now && (now - track.Updated).TotalSeconds < 1)
        {
            double drift = previous.PositionAt(now) - track.PositionAt(now);
            if (Math.Abs(drift) >= 0.015 && Math.Abs(drift) <= Math.Min(0.18, track.Rate * 0.35))
            {
                track.CorrectionStart = now;
                track.Correction = drift;
            }
        }
        if (changed) restartedAt = default(DateTimeOffset);
        else if (reset) restartedAt = now;
        else if (!samePosition && track.Position > 2) restartedAt = default(DateTimeOffset);
        refreshAnchor = false;
        previous = track;
        return true;
    }
}
