using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;

internal static partial class OverlayUpdateTests
{
    private static void CheckKaraoke()
    {
        var enhanced = SyncedLyrics.Parse("[offset:250]\n[00:01][00:10]<00:01.10>  Blue <00:02.00>sky<00:03>");
        Assert(enhanced.Count == 2 && enhanced[0].Text == "Blue sky" && enhanced[0].Words.Length == 2 &&
            enhanced[0].Words[0].Until == 5 && Math.Abs(enhanced[0].Words[0].Start - 1.35) < 0.001 &&
            enhanced[1].Words[1].Start == 11.25 && enhanced[1].Words[1].End == 12.25,
            "preserve enhanced LRC word timestamps, repeated cues and offsets");
        var invalid = SyncedLyrics.Parse("[00:01]<00:03>a<00:02>b");
        Assert(invalid[0].Text == "ab" && invalid[0].Words == null, "ignore invalid word times without dropping the line");
        var sustained = SyncedLyrics.Parse("[00:01]<00:01>A<00:13>B<00:20>\n[00:40]C");
        Assert(SyncedLyrics.DisplayIndex(sustained, 19.9, 180) == 0 &&
            SyncedLyrics.DisplayIndex(sustained, 27, 180) == SyncedLyrics.Hidden,
            "word times protect held notes before an instrumental");

        var demo = SyncedLyrics.Parse("[00:00]First\n[00:03]WWW, ill\n[00:09]Third");
        demo[1].Chinese = "保持原位";
        SyncedLyrics.AttachYrc(demo, "[3000,4200](3100,1000,0)WWW (6100,1100,0)ill");
        var current = demo[1];
        Assert(current.Words.Length == 2 && current.Words[0].Until == 3 && current.Words[1].Until == 8 &&
            current.Text == "WWW, ill" && current.Chinese == "保持原位", "match YRC across punctuation without replacing text");
        var other = SyncedLyrics.Parse("[00:01]WWW ill\n[00:03]No\n[00:09]Third");
        SyncedLyrics.MatchTiming(other, demo);
        SyncedLyrics.AttachYrc(other, "[9000,3000](9200,300,0)Th(9100,1200,0)ird");
        Assert(other.All(x => x.Words == null), "reject shifted, unrelated or non-monotonic words");
        var alternate = SyncedLyrics.Parse("[00:03.25]www ill");
        SyncedLyrics.MatchTiming(alternate, demo);
        Assert(alternate[0].Words.Length == 2 && alternate[0].Words[1].Start == 6.1 &&
            alternate[0].Seconds == 3.25, "add matched word times while retaining the selected cue time");

        var now = DateTimeOffset.UtcNow;
        var source = new SyncedLyrics(null, key => demo);
        var sample = Sample("Timing", 3.1, now);
        source.Remember(sample.Key, demo, now.UtcDateTime);
        source.ApplyTrack(sample).GetAwaiter().GetResult();
        var size = new Size(680, 328);
        foreach (bool single in new[] { false, true })
        foreach (bool centered in new[] { false, true })
        foreach (int translation in new[] { 0, 1 })
        {
            source.Single = single;
            source.Centered = centered;
            source.Translation = translation;
            using (var frame = source.Render(size, 1))
            {
                var mask = (KaraokeMask)frame.Tag;
                // Include the entire antialiased fringe of the fully lit row.
                mask.Advance(frame, 8);
                var bands = ReadBands(frame, 1);
                var active = bands[single ? 0 : 1];
                Assert(mask.HighlightDelay(4.5, 1, true) == 150 &&
                    mask.HighlightDelay(6.05, 2, false) <= 26 && mask.HighlightDelay(3.2, 1, true) == 40,
                    "rest scheduling respects playback rate and active game cadence");
                double held = mask.Fraction(4.5);
                Assert(held > 0.55 && held < 0.91 && held == mask.Fraction(6) &&
                    mask.Fraction(3) == 0 && mask.Fraction(7.2) == 1,
                    "proportional glyph widths and a real pause between words");
                mask.Advance(frame, 3);
                using (var before = (Bitmap)frame.Clone())
                {
                    Assert(source.AdvanceHighlight(frame, now.AddSeconds(1.4)) &&
                        !source.AdvanceHighlight(frame, now.AddSeconds(2)), "skip redundant redraws during a held boundary");
                    int bright = 0, dim = 0, outside = 0;
                    for (int y = 0; y < frame.Height; y++)
                        for (int x = 0; x < frame.Width; x++)
                        {
                            int a = frame.GetPixel(x, y).A;
                            int original = before.GetPixel(x, y).A;
                            if (!active.Contains(x, y)) { if (a != original) outside++; continue; }
                            if (x < active.Left + active.Width / 2 && original < 160 && a > 220) bright++;
                            if (x >= active.Right - active.Width / 6 && a == original && a >= 110) dim++;
                        }
                    Assert(bright > 0 && dim > 0 && outside == 0, "only the sung part of the active row turns white" +
                        " bright=" + bright + " dim=" + dim + " outside=" + outside + " active=" + active +
                        " rows=" + bands.Count + " ratio=" + held);
                    Assert(mask.Advance(frame, 8) && mask.Complete && mask.Advance(frame, 3) &&
                        !mask.Complete && SamePixels(frame, before), "repeated backwards seeks restore the original dim pixels");
                }
            }
        }
        CheckSlowVerse();
        if (Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME") == "pull_request") SaveKaraokeFrames();
    }

    private static void CheckTranslatedSlides()
    {
        RunWindowsForms(async delegate
        {
            var rows = SyncedLyrics.Parse("[00:00]Above\n[00:05]A quiet afternoon\n[00:10]Clouds above the city\n[00:15]Below");
            rows[1].Chinese = "寧靜的午後";
            rows[2].Chinese = "城市上空的雲";
            var source = new SyncedLyrics { Translation = SyncedLyrics.ExistingTranslation };
            var now = DateTimeOffset.UtcNow;
            var sample = Sample("Slide", 6, now);
            source.Remember(sample.Key, rows, now.UtcDateTime);
            await source.ApplyTrack(sample);
            using (var window = new Overlay(new IntPtr(1), new string[0], source))
            {
                window.Show();
                await WaitForFrame(window, true, "present the initial translated cue");
                source.Tick(now.AddSeconds(5));
                Assert(window.SlideDirection == 1, "slide to a translated line");
                source.Tick(now);
                Assert(window.SlideDirection == -1, "reverse between translated lines");
                rows[2].Chinese = null;
                source.Tick(now.AddSeconds(5));
                Assert(window.SlideDirection == 1, "slide even if the next translation is missing");
                source.Tick(now.AddSeconds(10));
                source.Tick(now);
                Assert(window.SlideDirection == 0, "skip sliding across a non-adjacent seek");
                window.Close();
            }

            var size = new Size(480, 264);
            foreach (bool bilingual in new[] { true, false })
            {
                source.Karaoke = source.Centered = bilingual;
                rows[2].Chinese = bilingual ? "城市上空的雲" : null;
                source.Tick(now);
                using (var before = source.Render(size, 1))
                {
                    source.Tick(now.AddSeconds(5));
                    using (var after = source.Render(size, 1))
                    using (var sheet = new Bitmap(size.Width * 3, size.Height * 3))
                    using (var preview = Graphics.FromImage(sheet))
                    {
                        preview.Clear(Color.FromArgb(24, 24, 24));
                        var from = LyricsFrame.Fit(size, before, 1, true, source.Centered);
                        var to = LyricsFrame.Fit(size, after, 1, true, source.Centered);
                        for (int i = 0; i <= 8; i++)
                        using (var frame = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb))
                        using (var graphics = Graphics.FromImage(frame))
                        using (var attributes = new ImageAttributes())
                        {
                            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            graphics.PixelOffsetMode = PixelOffsetMode.Half;
                            attributes.SetWrapMode(WrapMode.TileFlipXY);
                            LyricsFrame.DrawTransition(graphics, size, before, after, from, to, i / 8f, 1, true, attributes);
                            if (i == 4)
                            {
                                using (var direct = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb))
                                {
                                    var bits = direct.LockBits(new Rectangle(Point.Empty, size),
                                        ImageLockMode.ReadWrite, PixelFormat.Format32bppPArgb);
                                    try
                                    {
                                        LyricsFrame.DrawTransition(null, size, before, after, from, to, 0.5f,
                                            1, true, null, bits.Scan0);
                                    }
                                    finally { direct.UnlockBits(bits); }
                                    var reference = ReadBands(frame, 32);
                                    var actual = ReadBands(direct, 32);
                                    Assert(actual.Count == reference.Count &&
                                        Math.Abs(actual[0].Top - reference[0].Top) <= 1 &&
                                        Math.Abs(actual[actual.Count-1].Bottom - reference[reference.Count-1].Bottom) <= 1,
                                        "direct slide keeps translated rows aligned with the GDI preview");
                                }
                            }
                            preview.DrawImageUnscaled(frame, i % 3 * size.Width, i / 3 * size.Height);
                            if (i == 0 || i == 8)
                            {
                                using (var expected = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb))
                                using (var g = Graphics.FromImage(expected))
                                {
                                    g.DrawImageUnscaled(i == 0 ? before : after, i == 0 ? from.Location : to.Location);
                                    Assert(SamePixels(frame, expected), "slide endpoint matches the full rendered frame");
                                }
                            }
                            if (i == 4)
                            {
                                var bands = ReadBands(frame, 32);
                                Assert(bands.Count == (bilingual ? 4 : 3) &&
                                    bands[0].Top > from.Top + ReadBands(before)[0].Top &&
                                    bands[0].Top < from.Top + ReadBands(before)[1].Top,
                                    "translated rows move between slots without clipping the translation");
                            }
                        }
                        if (bilingual) sheet.Save(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "slide-preview.png"), ImageFormat.Png);
                    }
                }
            }
        });
    }

    private static bool SamePixels(Bitmap a, Bitmap b)
    {
        for (int y = 0; y < a.Height; y++)
            for (int x = 0; x < a.Width; x++)
                if (a.GetPixel(x, y).ToArgb() != b.GetPixel(x, y).ToArgb()) return false;
        return true;
    }

    private static void CheckSlowVerse()
    {
        var rows = SyncedLyrics.Parse("[00:26.874]上の行\n[00:38.200]ゆっくりと海を見ている\n[00:50.308]次の行");
        rows[1].Chinese = "慢慢地望著海";
        var source = new SyncedLyrics { Single = true, Translation = 1 };
        var now = DateTimeOffset.UtcNow;
        var sample = Sample("Slow", 38.2, now, 259);
        source.Remember(sample.Key, rows, now.UtcDateTime);
        source.ApplyTrack(sample).GetAwaiter().GetResult();
        using (var frame = source.Render(new Size(480, 238), 1))
        {
            var mask = (KaraokeMask)frame.Tag;
            Assert(Math.Abs(mask.Fraction(44.254) - 0.5) < 0.001, "interpolate the whole available phrase for plain LRC");
            bool present = true;
            for (int i = 0; i <= 121; i++)
            {
                var tick = now.AddMilliseconds(i * 100);
                source.Tick(tick);
                source.AdvanceHighlight(frame, tick);
                present &= source.LineIndex == 1 && source.CurrentTranslation == rows[1].Chinese;
            }
            Assert(present && InkBands(frame) == 2, "maintain original and translation across all 122 slow-phrase samples");
            source.Tick(now.AddMilliseconds(12109));
            Assert(source.LineIndex == 2 && !source.AdvanceHighlight(frame, now.AddSeconds(13)),
                "switch at the next timestamp and retire the previous highlight");
        }
    }

    // Opt-in live check. Only counts and timing go to the log.
    private static int CheckLiveKaraoke()
    {
        bool valid = true;
        foreach (var track in new[] {
            new SyncedLyrics.Track { Title = "涙の河", Artist = "羊文学", Duration = 259 },
            new SyncedLyrics.Track { Title = "Hello", Artist = "Adele", Duration = 296 } })
        {
            try
            {
                var lines = SyncedLyrics.ProviderLyrics(SyncedLyrics.NetEase, track, CancellationToken.None);
                if (lines == null) { Console.WriteLine("TIMING unavailable " + track.Title); valid = false; continue; }
                Console.WriteLine("TIMING " + track.Title + " lines=" + lines.Count + " timed=" +
                    lines.Count(x => x.Words != null) + " translated=" + lines.Count(x => x.Chinese != null));
                if (track.Title == "涙の河")
                {
                    int cue = SyncedLyrics.FindLine(lines, 39);
                    if (cue < 0 || cue + 1 >= lines.Count) return 1;
                    int visible = Enumerable.Range(0, 120).Count(n =>
                        SyncedLyrics.DisplayIndex(lines, 38.3 + n * 0.1, 259) == cue);
                    valid &= visible == 120 && lines[cue].Text.Length > 0 && lines[cue].Chinese != null;
                    Console.WriteLine("TIMING " + lines[cue].Seconds + " to " + lines[cue + 1].Seconds +
                        " visible=" + visible + " translated=" + (lines[cue].Chinese != null));
                }
                else valid &= lines.Any(x => x.Words != null);
            }
            catch (Exception ex) { Console.WriteLine("TIMING unavailable " + ex.GetType().Name); valid = false; }
        }
        return valid ? 0 : 1;
    }

    private static void SaveKaraokeFrames()
    {
        const int width = 640, height = 184;
        var rows = SyncedLyrics.Parse("[00:00]<00:00.20>灯台<00:00.90>の<00:01.15>光<00:01.62>が<00:01.85>波<00:02.25>を<00:02.54>な<00:02.81>ぞ<00:03.15>る<00:03.65>\n[00:04]");
        rows[0].Chinese = "燈塔的光沿著波浪移動";
        var engine = new SyncedLyrics { Translation = 1, Single = true };
        var sample = Sample("Preview", 0, DateTimeOffset.UtcNow);
        engine.Remember(sample.Key, rows, DateTime.UtcNow);
        engine.ApplyTrack(sample).GetAwaiter().GetResult();
        using (var frame = engine.Render(new Size(width, 342), 1.25f))
        using (var sheet = new Bitmap(width * 8, height * 10))
        using (var g = Graphics.FromImage(sheet))
        using (var bg = new LinearGradientBrush(new Rectangle(0, 0, width, height),
            Color.FromArgb(15, 29, 45), Color.FromArgb(23, 64, 77), 24f))
        {
            var mask = (KaraokeMask)frame.Tag;
            for (int i = 0; i < 80; i++)
            {
                mask.Advance(frame, i * 0.05);
                g.ResetTransform();
                g.TranslateTransform(i % 8 * width, i / 8 * height);
                g.FillRectangle(bg, 0, 0, width, height);
                g.DrawImageUnscaled(frame, (width - frame.Width) / 2, (height - frame.Height) / 2);
            }
            sheet.Save(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "karaoke-frames.png"), ImageFormat.Png);
        }
    }
}
