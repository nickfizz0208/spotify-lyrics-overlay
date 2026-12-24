using System;
using System.Collections.Generic;
using System.Drawing;

internal static partial class OverlayUpdateTests
{
    private static void CheckLineWrap()
    {
        var latin = LineWrap.Split("I keep on running through the night until the morning light");
        Assert(latin != null && latin.Length == 2 && !latin[0].EndsWith(" ") && !latin[1].StartsWith(" ") &&
            string.Join(" ", latin) == "I keep on running through the night until the morning light" &&
            Math.Abs(latin[0].Length - latin[1].Length) < 12, "split a long English line at a space near the middle");
        var cjk = LineWrap.Split("我們一起走過的那些日子，還在心裡不停地閃耀著光芒");
        Assert(cjk != null && cjk[0] + cjk[1] == "我們一起走過的那些日子，還在心裡不停地閃耀著光芒" &&
            "，。、」".IndexOf(cjk[1][0]) < 0, "split CJK lyrics without starting a row on closing punctuation");
        var spaced = LineWrap.Split("君の名前を呼んだ あの日の空はとても青かった");
        Assert(spaced != null && spaced[0] == "君の名前を呼んだ" && spaced[1] == "あの日の空はとても青かった",
            "prefer the singer's phrase space near the middle over a kana boundary");
        var uneven = LineWrap.Split("夜に 君の手を引いて遠くまで行こうよ");
        Assert(uneven != null && uneven[0] != "夜に" && Math.Abs(uneven[0].Length - uneven[1].Length) <= 2,
            "do not accept a lopsided split just because it has a space");
        var emoji = LineWrap.Split("\U0001F3B5\U0001F3B5\U0001F3B5\U0001F3B5\U0001F3B5\U0001F3B5");
        Assert(emoji == null || (!char.IsHighSurrogate(emoji[0][emoji[0].Length - 1]) && !char.IsLowSurrogate(emoji[1][0])),
            "never tear a surrogate pair across rows");
        Assert(LineWrap.Split("A") == null && LineWrap.Split("") == null, "leave a single character alone");
        int[] breaks = SyncedLyrics.RowBreaks("Blue sky above", new[] { "Blue sky", "above" });
        Assert(breaks != null && breaks.Length == 1 && breaks[0] == 9, "map wrapped rows back to the original text");
        Assert(SyncedLyrics.RowBreaks("Blue sky", new[] { "Red", "sky" }) == null, "reject rows that are not from the line");
    }

    // Rows of nontransparent pixels, as [top, bottom) pairs.
    private static List<int[]> InkRows(Bitmap frame)
    {
        var rows = new List<int[]>();
        int start = -1, last = -10;
        for (int y = 0; y < frame.Height; y++)
        {
            bool ink = false;
            for (int x = 0; x < frame.Width && !ink; x++) ink = frame.GetPixel(x, y).A > 64;
            if (!ink) continue;
            if (y - last > 4)
            {
                if (start >= 0) rows.Add(new[] { start, last + 1 });
                start = y;
            }
            last = y;
        }
        if (start >= 0) rows.Add(new[] { start, last + 1 });
        return rows;
    }

    private static int Brightest(Bitmap frame, int[] row)
    {
        int best = 0;
        for (int y = row[0]; y < row[1]; y++)
            for (int x = 0; x < frame.Width; x++) best = Math.Max(best, frame.GetPixel(x, y).A);
        return best;
    }

    private static void CheckWrappedRender()
    {
        string verse = "君と出会ったあの夏の日の記憶が今もずっと胸の奥で静かに光り続けている";
        var rows = SyncedLyrics.Parse("[00:00]前の行\n[00:04]" + verse + "\n[00:14]次の行");
        var engine = new SyncedLyrics();
        var now = DateTimeOffset.UtcNow;
        var sample = Sample("Wrap", 4.2, now, 200);
        engine.Remember(sample.Key, rows, now.UtcDateTime);
        engine.ApplyTrack(sample).GetAwaiter().GetResult();
        var size = new Size(600, 330);
        using (var frame = engine.Render(size, 1))
        {
            var ink = InkRows(frame);
            var mask = frame.Tag as KaraokeMask;
            Assert(frame.Width <= size.Width && frame.Height <= size.Height && ink.Count == 4,
                "wrap an overlong current line onto two rows between its neighbours (" + ink.Count + ")");
            int primary = ink[1][1] - ink[1][0];
            Assert(primary >= 18, "keep the wrapped line at a readable height (" + primary + "px)");
            Assert(mask != null && mask.Rows == 2, "attach one KTV band per wrapped row");
            // Early in the phrase only the first row may be lit.
            mask.Advance(frame, 5.5);
            Assert(Brightest(frame, ink[1]) > 200 && Brightest(frame, ink[2]) <= 150,
                "sweep the first row before touching the second");
            mask.Advance(frame, 13.5);
            Assert(Brightest(frame, ink[1]) > 240 && Brightest(frame, ink[2]) > 200,
                "carry the sweep onto the second row");
            mask.Advance(frame, 4.0);
            Assert(Brightest(frame, ink[1]) <= 150 && Brightest(frame, ink[2]) <= 150,
                "seeking back restores both rows to white-dim");
            Assert(Brightest(frame, ink[0]) < 200 && Brightest(frame, ink[3]) < 200,
                "the highlight never touches the neighbouring lines");
        }

        rows[1].Chinese = "和你相遇的那個夏天的記憶，至今仍在心底深處靜靜地持續發著光，從未褪色";
        var translated = new SyncedLyrics { Single = true, Translation = SyncedLyrics.ExistingTranslation };
        translated.Remember(sample.Key, rows, now.UtcDateTime);
        translated.ApplyTrack(sample).GetAwaiter().GetResult();
        using (var frame = translated.Render(new Size(420, 330), 1))
        {
            var ink = InkRows(frame);
            Assert(ink.Count >= 3 && ink.Count <= 4 && frame.Tag is KaraokeMask && ((KaraokeMask)frame.Tag).Rows == 2,
                "wrap a long single-line lyric and keep its translation below (" + ink.Count + ")");
            Assert(Brightest(frame, ink[ink.Count - 1]) < 240, "the translation keeps its softer ink");
        }

        var shortRows = SyncedLyrics.Parse("[00:00]Short\n[00:04]Still short\n[00:14]End");
        var plain = new SyncedLyrics();
        plain.Remember(sample.Key, shortRows, now.UtcDateTime);
        plain.ApplyTrack(sample).GetAwaiter().GetResult();
        using (var frame = plain.Render(size, 1))
            Assert(InkRows(frame).Count == 3 && ((KaraokeMask)frame.Tag).Rows == 1, "short lines stay on one row");
    }

    private static void CheckFiveRows()
    {
        var rows = SyncedLyrics.Parse("[00:00]One\n[00:03]Two\n[00:06]Three\n[00:09]Four\n[00:12]Five\n[00:15]Six");
        rows[2].Chinese = "第三句";
        var engine = new SyncedLyrics { RowCount = 5 };
        var now = DateTimeOffset.UtcNow;
        var sample = Sample("Five", 6.5, now, 60);
        engine.Remember(sample.Key, rows, now.UtcDateTime);
        engine.ApplyTrack(sample).GetAwaiter().GetResult();
        var size = new Size(600, 400);
        using (var frame = engine.Render(size, 1))
        {
            var ink = InkRows(frame);
            Assert(ink.Count == 5 && Brightest(frame, ink[2]) > 240 && Brightest(frame, ink[1]) < 200 &&
                Brightest(frame, ink[0]) < Brightest(frame, ink[1]) && Brightest(frame, ink[4]) < Brightest(frame, ink[3]),
                "five rows centre the current line and fade the outer neighbours (" + ink.Count + ")");
            Assert(ink[2][1] - ink[2][0] > ink[0][1] - ink[0][0], "the current line stays larger than the outer rows");
        }
        engine.Translation = SyncedLyrics.ExistingTranslation;
        engine.Tick(now);
        using (var frame = engine.Render(size, 1))
            Assert(InkRows(frame).Count == 6, "the translation sits under the centre row in five-line mode");
        engine.Translation = SyncedLyrics.OriginalOnly;

        // At the start only the following lines exist; nothing is drawn above the current line.
        var start = new SyncedLyrics { RowCount = 5 };
        var early = Sample("Early", 0.5, now, 60);
        start.Remember(early.Key, rows, now.UtcDateTime);
        start.ApplyTrack(early).GetAwaiter().GetResult();
        using (var frame = start.Render(size, 1))
        {
            var ink = InkRows(frame);
            Assert(ink.Count == 3 && start.LineIndex == 0, "the first line shows only the next two lines (" + ink.Count + ")");
        }

        // Slide between adjacent five-row frames without dropping the text.
        using (var before = engine.Render(size, 1))
        {
            engine.Tick(now.AddSeconds(3));
            using (var after = engine.Render(size, 1))
            using (var surface = new Bitmap(size.Width, size.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
            using (var g = Graphics.FromImage(surface))
            using (var attributes = new System.Drawing.Imaging.ImageAttributes())
            {
                var from = LyricsFrame.Fit(size, before, 1, true, engine.Centered);
                var to = LyricsFrame.Fit(size, after, 1, true, engine.Centered);
                // The edge rows take turns fading, as in three-line mode, so mid-way one row is out.
                var counts = new List<int>();
                foreach (float progress in new[] { 0f, 0.5f, 1f })
                {
                    g.Clear(Color.Transparent);
                    LyricsFrame.DrawTransition(g, size, before, after, from, to, progress, 1, true, attributes);
                    counts.Add(InkRows(surface).Count);
                }
                Assert(counts[0] == 5 && counts[1] >= 4 && counts[2] == 5,
                    "a five-row slide starts and ends with five rows (" + string.Join(",", counts) + ")");
            }
        }
        engine.RowCount = 4;
        Assert(engine.RowCount == 3, "unsupported row counts fall back to three");
    }

    private static void CheckVideoHiding()
    {
        const string app = "Chrome._crx_cinhimbnkkghhklpknlkffjgod";
        Assert(SyncedLyrics.IsCompetingVideo("Chrome", true, app) && SyncedLyrics.IsCompetingVideo("MSEdge", true, "Spotify.exe"),
            "a playing browser tab next to the music counts as a video");
        Assert(!SyncedLyrics.IsCompetingVideo("Chrome", false, app) && !SyncedLyrics.IsCompetingVideo("Chrome", true, "Chrome") &&
            !SyncedLyrics.IsCompetingVideo(app, true, "Spotify.exe") && !SyncedLyrics.IsCompetingVideo("Spotify.exe", true, app) &&
            !SyncedLyrics.IsCompetingVideo("com.riotgames.RiotGames.RiotClient", true, app),
            "paused tabs, the followed tab itself, music apps and other programs never hide the lyrics");
        RunWindowsForms(async delegate
        {
            var source = new SyncedLyrics((track, token) => SyncedLyrics.Parse("[00:00]Lyrics\n[00:30]Next"), key => null);
            using (var overlay = new Overlay(new IntPtr(1), new string[0], source))
            {
                overlay.Bounds = new Rectangle(60, 120, 480, 220);
                overlay.Show();
                try
                {
                    await source.ApplyTrack(Sample("Video", 1, DateTimeOffset.UtcNow, 60));
                    await WaitForFrame(overlay, true, "show lyrics before a video starts");
                    source.SetVideoPlaying(true);
                    await WaitForFrame(overlay, true, "keep the lyrics while the setting is off");
                    source.HideDuringVideo = true;
                    source.SetVideoPlaying(false);
                    source.SetVideoPlaying(true);
                    await WaitForFrame(overlay, false, "fade the lyrics out while a video plays");
                    Assert(source.Suppressed && source.Status.Contains("影片") && source.Lines != null && source.LineIndex == 0,
                        "explain the hidden lyrics and keep them loaded at the same line");
                    source.SetVideoPlaying(false);
                    await WaitForFrame(overlay, true, "bring the lyrics back when the video stops");
                }
                finally { overlay.Close(); }
            }
        });
    }

    private static void CheckPlayers()
    {
        Assert(SyncedLyrics.PlayerKind("Spotify.exe", false) == SyncedLyrics.SpotifyPlayer &&
            SyncedLyrics.PlayerKind("SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify", false) == SyncedLyrics.SpotifyPlayer,
            "recognise both Spotify desktop builds");
        // Observed on Windows 11 with the app installed from Chrome while a video played in a tab.
        Assert(SyncedLyrics.PlayerKind("Chrome._crx_cinhimbnkkghhklpknlkffjgod", false) == SyncedLyrics.YouTubeMusicPlayer &&
            SyncedLyrics.PlayerKind("MSEdge._crx_cinhimbnkkghhklpknlkffjgod", false) == SyncedLyrics.YouTubeMusicPlayer &&
            SyncedLyrics.PlayerKind("com.github.th-ch.youtube-music", false) == SyncedLyrics.YouTubeMusicPlayer,
            "recognise the YouTube Music app without enabling browsers");
        Assert(SyncedLyrics.PlayerKind("Chrome", false) == SyncedLyrics.NoPlayer &&
            SyncedLyrics.PlayerKind("MSEdge", false) == SyncedLyrics.NoPlayer &&
            SyncedLyrics.PlayerKind("Chrome._crx_otherapp", false) == SyncedLyrics.NoPlayer,
            "ignore ordinary browser media by default");
        Assert(SyncedLyrics.PlayerKind("Chrome", true) == SyncedLyrics.BrowserPlayer &&
            SyncedLyrics.PlayerKind("MSEdge", true) == SyncedLyrics.BrowserPlayer &&
            SyncedLyrics.PlayerKind("VLC", true) == SyncedLyrics.NoPlayer && SyncedLyrics.PlayerKind(null, true) == SyncedLyrics.NoPlayer,
            "follow browsers only after opting in, never unrelated players");

        int app = SyncedLyrics.SessionRank(SyncedLyrics.YouTubeMusicPlayer, true, false);
        Assert(app > SyncedLyrics.SessionRank(SyncedLyrics.BrowserPlayer, true, false) &&
            app == SyncedLyrics.SessionRank(SyncedLyrics.SpotifyPlayer, true, false),
            "a playing app wins over a video playing in a browser tab");
        Assert(SyncedLyrics.SessionRank(SyncedLyrics.BrowserPlayer, true, false) >
            SyncedLyrics.SessionRank(SyncedLyrics.YouTubeMusicPlayer, false, false),
            "an opted-in browser tab still wins once the app is paused");
        Assert(SyncedLyrics.SessionRank(SyncedLyrics.BrowserPlayer, false, true) >
            SyncedLyrics.SessionRank(SyncedLyrics.SpotifyPlayer, true, false),
            "playback keys stay on the player whose lyrics are shown");

        var fresh = new SyncedLyrics();
        Assert(fresh.Translation == SyncedLyrics.OriginalOnly && !fresh.IncludeBrowsers && fresh.Karaoke && fresh.Provider == 0,
            "the lyric engine itself keeps neutral defaults");
        Overlay.ApplyDefaults(fresh);
        Assert(fresh.Translation == SyncedLyrics.ExistingTranslation && !fresh.IncludeBrowsers && fresh.Karaoke &&
            fresh.Provider == SyncedLyrics.Automatic && fresh.RowCount == 3,
            "a new install starts with existing translations, KTV and automatic sources, browsers off");

        string title = "Song (Live) - Remastered", artist = "Band";
        SyncedLyrics.CleanMetadata(SyncedLyrics.SpotifyPlayer, ref title, ref artist);
        Assert(title == "Song (Live) - Remastered" && artist == "Band", "keep Spotify metadata and local keys unchanged");
        Check("Lemon (Official Music Video)", "米津玄師 - Topic", "Lemon", "米津玄師");
        Check("YOASOBI「夜に駆ける」 Official Music Video", "Ayase / YOASOBI", "YOASOBI「夜に駆ける」", "Ayase / YOASOBI");
        Check("Adele - Hello [MV]", "Adele", "Hello", "Adele");
        Check("Cover - Hello", "Adele", "Cover - Hello", "Adele");
        Check("Shape of You (feat. Someone) (Live)", "Ed Sheeran", "Shape of You (feat. Someone) (Live)", "Ed Sheeran");
        Check("晴天 - YouTube", "周杰倫 Jay Chou", "晴天", "周杰倫 Jay Chou");
        Check("告白氣球【官方完整版MV】", "周杰倫 Jay Chou", "告白氣球", "周杰倫 Jay Chou");
        Check("(Official Video)", "Band", "(Official Video)", "Band");
    }

    private static void Check(string title, string artist, string expectedTitle, string expectedArtist)
    {
        string t = title, a = artist;
        SyncedLyrics.CleanMetadata(SyncedLyrics.YouTubeMusicPlayer, ref t, ref a);
        Assert(t == expectedTitle && a == expectedArtist,
            "clean video metadata for lyric search: " + title + " -> " + t + " / " + a);
    }
}
