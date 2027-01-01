using System;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;

internal static partial class OverlayUpdateTests
{
    private static void CheckLineWrap()
    {
        using (var before = new Bitmap(24, 12))
        using (var after = new Bitmap(24, 12))
        using (var blended = new Bitmap(24, 12))
        using (var g = Graphics.FromImage(blended))
        using (var attr = new System.Drawing.Imaging.ImageAttributes())
        {
            using (var a = Graphics.FromImage(before)) a.FillRectangle(Brushes.White, 0, 0, 10, 12);
            using (var b = Graphics.FromImage(after)) b.FillRectangle(Brushes.White, 14, 0, 10, 12);
            Rectangle area = new Rectangle(Point.Empty, blended.Size);
            LyricsFrame.DrawTransition(g, blended.Size, before, after, area, area, 0.5f, 0, true, attr);
            Assert(Math.Abs(blended.GetPixel(4, 6).A - 128) < 3 && Math.Abs(blended.GetPixel(18, 6).A - 128) < 3,
                "both songs visible halfway through crossfade");
        }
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
                // Exercise both directions between the endpoints, with fractional row offsets.
                foreach (int step in new[] { 1, 4, 7, 11, 15 })
                {
                    g.ResetClip();
                    g.Clear(Color.Transparent);
                    LyricsFrame.DrawTransition(g, size, after, before, to, from, step / 16f, -1, true, attributes);
                    Assert(InkRows(surface).Count >= 3, "reverse slide retains shared rows at step " + step);
                }
                g.ResetClip();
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

    private static byte[] EncodeKrc(string text)
    {
        using (var packed = new MemoryStream())
        {
            packed.WriteByte(0x78);
            packed.WriteByte(0x9c);
            using (var deflate = new System.IO.Compression.DeflateStream(packed, System.IO.Compression.CompressionMode.Compress, true))
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                deflate.Write(bytes, 0, bytes.Length);
            }
            var body = packed.ToArray();
            var result = new byte[body.Length + 4];
            result[0] = (byte)'k'; result[1] = (byte)'r'; result[2] = (byte)'c'; result[3] = (byte)'1';
            for (int i = 0; i < body.Length; i++) result[i + 4] = (byte)(body[i] ^ SyncedLyrics.KrcKey[i % SyncedLyrics.KrcKey.Length]);
            return result;
        }
    }

    private static void CheckPublishingBlocks()
    {
        var song = new SyncedLyrics.Track { Title = "Paper Observatory", Artist = "Test Unit", Duration = 121 };
        const string block = "[00:01]Publishing (BMI)\n[00:02]Crew (ASCAP)/BMG\n" +
            "[00:03]North Arcade Music Publishing\n[00:04]Gold Songs (ASCAP)\n" +
            "[00:05]Produced by\n[00:06]Sample Person\n[00:07]© 2026 Sample Person\n";
        foreach (string cue in new[] { "Our crew counts paper stars", "青い紙に描く", "종이별 하나", "星光 and paper",
            "Publishing our dreams", "My songs (again)", "I check my BMI", "All My Records", "The Copyright Dance" })
        {
            var middle = SyncedLyrics.Parse("[00:00]" + cue + "\n" + block + "[00:10.25]" + cue);
            var last = middle.Last();
            last.Words = new[] { new SyncedLyrics.Word { Start = 10.25, End = 11, Until = cue.Length } };
            last.Chinese = "紙星";
            var kept = SyncedLyrics.StripCredits(middle, song);
            Assert(kept.Count == 2 && kept[0].Text == cue && kept[1] == last && last.Text == cue &&
                last.Seconds == 10.25 && last.Words.Single().Until == cue.Length && last.Chinese == "紙星",
                "publishing block preserves timed vocals " + cue.Length);
        }
        var rows = SyncedLyrics.Parse("[00:00]Test Unit - Paper Observatory\n" + block + "[00:09]青い紙\n[00:12]종이별");
        rows.Last().Reading = "Publishing (BMI)";
        rows.Last().Chinese = "Gold Songs (ASCAP)";
        var engine = new SyncedLyrics((t, ct) => null, key => null) { UseDisk = true };
        foreach (int provider in new[] { SyncedLyrics.Kugou, SyncedLyrics.NetEase })
        {
            engine.Provider = provider;
            List<SyncedLyrics.Line> preview = null;
            var batch = new SyncedLyrics.CatalogBatch((id, token, publish, skip) => { if (publish != null) publish(rows); return rows; });
            var result = engine.Fetch(song, System.Threading.CancellationToken.None, list => preview = list, batch);
            Assert((provider != SyncedLyrics.Kugou || (preview.Count == 2 && preview[0].Seconds == 9)) &&
                result.Count == 2 && result[1].Seconds == 12 &&
                result[1].Chinese == null && result[1].Reading == null, "rights preview and adoption " + provider);
        }
        engine.Provider = SyncedLyrics.Automatic;
        foreach (var row in rows) row.Source = SyncedLyrics.NetEase;
        foreach (int choice in new[]{0, 1})
        {
            engine.WriteStored(song, rows, choice);
            int variant;
            var stored = engine.ReadStored(song, out variant);
            Assert(stored != null && stored.Count == 2 && variant == choice && stored[0].Seconds == 9 &&
                stored[1].Text == "종이별", "rights cache " + choice);
        }
        Assert(SyncedLyrics.StripCredits(SyncedLyrics.Parse(block), song).All(x => x.Text == ""), "no metadata fallback");
        foreach (var phrase in new[] { "I checked the label (BMI)", "I collect songs (ASCAP)", "Blue Moon", "We Still Dance", "Sample Person" })
        {
            var speech = SyncedLyrics.Parse("[00:00]One\n[00:01]Produced by\n[00:02]" + phrase + "\n[00:03]© 2026 Example\n[00:04]Two");
            speech[2].Chinese = phrase;
            var safe = SyncedLyrics.StripCredits(speech, song);
            Assert(safe.Count == 3 && safe[1].Text == phrase && safe[1].Chinese == phrase && safe[1].Seconds == 2,
                "ambiguous line between credits retained " + phrase);
        }
        foreach (var phrase in new[] { "Gold Songs (ASCAP)", "Produced by Test", "I checked the label (BMI)" })
        {
            var timed = SyncedLyrics.Parse("[00:01]" + phrase + "\n[00:03]Next");
            var words = timed[0].Words = new[] { new SyncedLyrics.Word { Start = 1, End = 2, Until = phrase.Length } };
            var safe = SyncedLyrics.StripCredits(timed, song);
            Assert(safe.Count == 2 && safe[0].Text == phrase && safe[0].Words == words,
                "word timing protects credit-like speech " + phrase);
        }
        var split = SyncedLyrics.Parse("[00:00]One\n[00:01]Produced by\n[00:19]Blue Moon\n[00:20]Copyright 2026\n[00:21]Two");
        Assert(SyncedLyrics.StripCredits(split, song).Select(x => x.Text).SequenceEqual(new[]{"One","Blue Moon","Two"}),
            "a long gap ends a byline");
    }

    private static void CheckTitleHeaders()
    {
        var song = new SyncedLyrics.Track { Title = "ただ声一つ", Artist = "Rokudenashi", Duration = 90 };
        const string header = "ロクデナシ - ただ声一つ (只想说一声)";
        var rows = SyncedLyrics.Parse("[00:00]" + header + "\n[00:07.25]テスト");
        rows[0].Reading = "old reading";
        rows[0].Chinese = "舊標頭";
        rows[1].Chinese = "測試";
        rows[1].Reading = "tesuto";
        var result = SyncedLyrics.StripCredits(rows, song);
        Assert(result.Count == 1 && result[0] == rows[1] && result[0].Seconds == 7.25 &&
            result[0].Chinese == "測試" && result[0].Reading == "tesuto", "kana artist and translated title leave timed cue intact");
        var engine = new SyncedLyrics((t, ct) => null, key => null) { UseDisk = true };
        engine.Provider = SyncedLyrics.Kugou;
        List<SyncedLyrics.Line> preview = null;
        var batch = new SyncedLyrics.CatalogBatch((id, token, publish, skip) =>
        {
            publish(rows);
            return rows;
        });
        var fetched = engine.Fetch(song, System.Threading.CancellationToken.None, lines => preview = lines, batch);
        Assert(preview.Single().Text == "テスト" && fetched.Single().Text == "テスト",
            "source preview and final selection exclude header before translation");
        engine.Provider = SyncedLyrics.Automatic;
        foreach (var row in rows) row.Source = SyncedLyrics.NetEase;
        int variant;
        engine.WriteStored(song, rows, 0);
        var cached = engine.ReadStored(song, out variant);
        Assert(cached != null && cached.Count == 1 && cached[0].Text == "テスト" && cached[0].Chinese == "測試",
            "automatic cache retains real translation only");
        engine.WriteStored(song, rows, 1);
        cached = engine.ReadStored(song, out variant);
        Assert(cached != null && variant == 1 && cached.Count == 1 && cached[0].Seconds == 7.25,
            "old cache drops header without changing manual variant");
        Assert(SyncedLyrics.StripCredits(SyncedLyrics.Parse("[00:00]" + header), song).Single().Text == "",
            "a header alone cannot become a caption");
        var demo = new SyncedLyrics.Track { Title = "Blue Window", Artist = "Mika" };
        foreach (var text in new[] { "Blue Window（藍窗） — ミカ", "ミカ - Blue Window", "Blue Window - Mika (ミカ)" })
            Assert(SyncedLyrics.StripCredits(SyncedLyrics.Parse("[00:00]" + text + "\n[00:03]Cue"), demo).Single().Text == "Cue",
                "bounded header " + text);
        foreach (var text in new[] { "Blue Window", "Blue Window Mika says hello", "Mika - Blue Window opens",
            "Mika: Blue Window", "Wait - Blue Window (藍窗)", "Blue Window - Mikado", "Blue Window - Hello (Mika)", "Blue Window - Mika - wait" })
            Assert(SyncedLyrics.StripCredits(SyncedLyrics.Parse("[00:00]" + text + "\n[00:03]Cue"), demo).Count == 2,
                "preserve sung title or dialogue " + text);
        Assert(SyncedLyrics.StripCredits(SyncedLyrics.Parse("[00:01]Cue\n[00:05]ミカ - Blue Window\n[00:07]Next"), demo).Count == 3,
            "never infer headers mid-song");
    }

    private static void CheckCaptionCredits()
    {
        var track = new SyncedLyrics.Track { Title = "Fixture", Artist = "Test", Duration = 60 };
        var row = new SyncedLyrics.Line { Source = SyncedLyrics.NetEase, Seconds = 4,
            Text = "[作詞：甲]Blue sky (Produced by Z)", Chinese = "藍天（翻译：測試者）", Reading = "【번역: 가】blue sky [サビ]" };
        int prefix = row.Text.IndexOf("Blue", StringComparison.Ordinal);
        row.Words = new[] {
            new SyncedLyrics.Word { Start = 4, End = 5, Until = prefix + 4 },
            new SyncedLyrics.Word { Start = 5, End = 6, Until = prefix + 8 },
            new SyncedLyrics.Word { Start = 6, End = 7, Until = row.Text.Length } };
        var cleaned = SyncedLyrics.StripCredits(new List<SyncedLyrics.Line> { row }, track);
        Assert(cleaned.Single().Chinese == "藍天", "keep translation before a full-width translator credit");
        Assert(row.Text == "Blue sky" && row.Reading == "blue sky", "clean original and reading independently");
        Assert(row.Seconds == 4 && row.Words.Length == 2 && row.Words[0].Until == 4 &&
            row.Words[1].Until == 8 && row.Words[1].Start == 5, "credit removal preserves timed glyph boundaries");
        var cues = SyncedLyrics.Parse("[00:01]Wait: (stay)\n[00:02]【歌詞提供：測試】\n[00:03][후렴]\n[00:04](oh) stay\n[00:06]【間奏】");
        cues[0].Chinese = "（等等）我說：留下";
        cues[0].Reading = "(oh) stay";
        cues[3].Chinese = "(Translated by Test)";
        cues[3].Reading = "번역: Test";
        var kept = SyncedLyrics.StripCredits(cues, track);
        Assert(kept.Count == 2 && kept[0].Chinese == "（等等）我說：留下" && kept[0].Text == "Wait: (stay)" &&
            kept[0].Reading == "(oh) stay" && kept[1].Text == "(oh) stay", "keep sung asides and colons");
        Assert(kept[1].Chinese == null && kept[1].Reading == null &&
            SyncedLyrics.DisplayIndex(kept, 3.5, 60) == 0, "metadata never replaces the sung cue");
        var tagged = SyncedLyrics.Parse("[00:01]First\n[00:02]作曲：甲\n[00:04]作曲 : this is sung\n[00:06]Last");
        Assert(SyncedLyrics.StripCredits(tagged, track).Select(x => x.Text).SequenceEqual(
            new[] { "First", "作曲 : this is sung", "Last" }), "isolated credit does not swallow adjacent lyric");
        var late = SyncedLyrics.Parse("[00:01]あお");
        SyncedLyrics.AttachReadings(late, SyncedLyrics.Parse("[00:01]ao（翻訳：乙）"));
        SyncedLyrics.AttachTranslations(late, SyncedLyrics.Parse("[00:01]藍（翻譯：甲）"));
        Assert(late[0].Reading == "ao" && late[0].Chinese == "藍", "late layers cleaned before script checks");
        var engine = new SyncedLyrics { Translation = SyncedLyrics.ExistingTranslation };
        const string reported = "（註釋：這裡指有名的酒桌遊戲Apartment Game）";
        foreach (string label in new[] { "註釋", "注釋", "注释", "備註", "备注", "譯註", "译注", "註解", "注解",
            "注釈", "訳注", "주석", "Translator's note", "translator\u2019s note" })
        {
            var original = SyncedLyrics.Parse("[00:01]First\n[00:03]" + label + ": example\n[00:05]Last");
            original[0].Chinese = "甲（" + label + "：說明 (A)【B】）乙（唱）";
            original[2].Reading = "[" + label + ": demo] test";
            var result = SyncedLyrics.StripCredits(original, track);
            Assert(result.Count == 2 && result[0].Chinese == "甲乙（唱）" && result[1].Reading == "test" &&
                result[1].Seconds == 5 && SyncedLyrics.DisplayIndex(result, 3.1, 60) == 0, "labelled note " + label);
        }
        var timed = new SyncedLyrics.Line { Seconds = 12, Text = "甲" + reported + "乙",
            Chinese = "甲（註釋：第一行\n第二行）乙\r\n備註：刪除此行\r\n（唱）", Words = new[] {
                new SyncedLyrics.Word { Start = 12, End = 13, Until = 1 },
                new SyncedLyrics.Word { Start = 13, End = 14, Until = reported.Length + 1 },
                new SyncedLyrics.Word { Start = 14, End = 15, Until = reported.Length + 2 } } };
        SyncedLyrics.StripCredits(new List<SyncedLyrics.Line> { timed }, track);
        Assert(timed.Text == "甲乙" && timed.Seconds == 12 && timed.Words.Length == 2 && timed.Words[0].Until == 1 &&
            timed.Words[1].Until == 2 && timed.Words[1].Start == 14 && timed.Words[1].End == 15 &&
            timed.Chinese == "甲乙\r\n（唱）", "nested multiline note and timed inline removal");
        var plain = SyncedLyrics.Parse("[00:01]I say: (wait) 11:59\n[00:05]（註釋也是歌詞）");
        plain[0].Chinese = "你說：再見（唱）";
        plain[1].Chinese = reported;
        SyncedLyrics.StripCredits(plain, track);
        Assert(plain[0].Text == "I say: (wait) 11:59" && plain[0].Chinese == "你說：再見（唱）" &&
            plain[1].Text == "（註釋也是歌詞）" && plain[1].Chinese == null, "only explicit notes are removed");
        var extra = SyncedLyrics.Parse("[00:01]あお");
        SyncedLyrics.AttachTranslations(extra, SyncedLyrics.Parse("[00:01]藍" + reported));
        Assert(extra[0].Chinese == "藍", "late provider translation excludes annotation");
        row.Chinese = "【翻譯者：乙】藍天" + reported + " (Lyrics provided by Test)";
        engine.WriteStored(track, cleaned, 2);
        int variant;
        var cached = engine.ReadStored(track, out variant);
        Assert(variant == 2 && cached.Single().Chinese == "藍天" && row.Chinese.Contains("乙"),
            "clean single-row cache on read without changing choice or input");
        var now = DateTimeOffset.UtcNow;
        track.Playing = true;
        track.Rate = 1;
        track.Position = 4.2;
        track.Updated = now;
        engine.Remember(track.Key, cached, now.UtcDateTime);
        engine.ApplyTrack(track).GetAwaiter().GetResult();
        Assert(engine.LineIndex == 0 && engine.CurrentTranslation == "藍天" &&
            engine.Lines[0].Display == "Blue sky", "clean cached caption reaches display at its original cue");
        Assert(SyncedLyrics.StripCredits(SyncedLyrics.Parse("[00:00]【翻譯：甲】"), track)[0].Text == "",
            "metadata alone has no visible caption");
#if ISOLATED_TESTS
        string path = Path.Combine(SyncedLyrics.StoreRoot, "manual-note.lrc");
        string manual = "[00:04]手動（註釋：保留）";
        File.WriteAllText(path, manual, Encoding.UTF8);
        Assert(engine.Import(track.Key, path) && engine.Lines.Single().Text == "手動（註釋：保留）" &&
            File.ReadAllText(path) == manual, "manual LRC import and input file remain intact");
#endif
    }

    private static void CheckWordSources()
    {
        CheckPublishingBlocks();
        CheckTitleHeaders();
        CheckCaptionCredits();
        string krc = "[id:1]NL[1000,2400]<0,500,0>Hel<500,500,0>lo <1000,1400,0>worldNL[4000,900]<0,400,0>Next<400,500,0> one";
        krc = krc.Replace("NL", "\n");
        Assert(SyncedLyrics.DecodeKrc(EncodeKrc(krc)) == krc, "decode a Kugou KRC payload");
        Assert(SyncedLyrics.DecodeKrc(Encoding.UTF8.GetBytes("[00:01]plain")) == null &&
            SyncedLyrics.DecodeKrc(new byte[] { (byte)'k', (byte)'r', (byte)'c', (byte)'1', 1, 2, 3 }) == null,
            "reject anything that is not KRC");
        var rows = SyncedLyrics.Parse("[00:01.00]Hello world\n[00:04.00]Next one");
        SyncedLyrics.AttachKrc(rows, krc);
        Assert(rows[0].Words != null && rows[0].Words.Length == 3 && Math.Abs(rows[0].Words[1].Start - 1.5) < 0.001 &&
            Math.Abs(rows[0].Words[2].End - 3.4) < 0.001 && rows[1].Words != null,
            "KRC offsets are relative to each line");
        string language = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            "{\"content\":[{\"lyricContent\":[[\"你好世界\"],[\"下一句\"]],\"type\":1,\"language\":0}],\"version\":1}"));
        string withLanguage = "[language:" + language + "]\n" + krc;
        var translatedRows = SyncedLyrics.KrcTranslation(withLanguage);
        Assert(translatedRows != null && translatedRows.Count == 2 && translatedRows[0].Seconds == 1 && translatedRows[1].Text == "下一句",
            "read the translation stored inside a KRC file");
        string extra = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            "{\"content\":[{\"lyricContent\":[[\"只有一句\"]],\"type\":1}]}"));
        Assert(SyncedLyrics.KrcTranslation("[language:" + extra + "]\n" + krc) == null,
            "drop a KRC translation whose line count differs instead of shifting it");
        // Players in Taiwan show Traditional names; mainland catalogs list Simplified ones.
        var balloon = new SyncedLyrics.Track { Title = "告白氣球", Artist = "周杰倫" };
        string searched = null;
        int step = 0;
        var found = SyncedLyrics.ProviderLyrics(SyncedLyrics.Kugou, balloon, System.Threading.CancellationToken.None, (url, ct, referer, body) =>
        {
            if (++step == 1)
            {
                searched = Uri.UnescapeDataString(url);
                return Payload(new { data = new { info = new[] { new { songname = "告白气球", singername = "周杰伦", hash = "h", duration = 215 } } } });
            }
            if (step == 2) return Payload(new { candidates = new[] { new { id = "1", accesskey = "k" } } });
            return Payload(new { content = Encoded("[00:01]塞纳河畔 左岸的咖啡\n[00:05]我手一杯 品尝你的美") });
        });
        Assert(searched != null && searched.Contains("告白气球 周杰伦") && found != null && found.Count == 2,
            "find Chinese songs whose catalog names are Simplified while the player shows Traditional");
        var other = SyncedLyrics.Parse("[00:01.00]Something else\n[00:04.00]Next one");
        SyncedLyrics.AttachKrc(other, krc);
        Assert(other[0].Words == null && other[1].Words != null, "KRC words attach only where the text matches");

        var split = SyncedLyrics.Parse("[00:19.39]Baby\n[00:20.60]Got me looking so crazy");
        var joined = SyncedLyrics.Parse("[00:19.68]Baby got me looking so crazy");
        joined[0].Words = new[] {
            new SyncedLyrics.Word { Start = 19.68, End = 20.0, Until = 4 },
            new SyncedLyrics.Word { Start = 20.6, End = 20.9, Until = 8 },
            new SyncedLyrics.Word { Start = 20.9, End = 21.2, Until = 11 },
            new SyncedLyrics.Word { Start = 21.2, End = 21.8, Until = 19 },
            new SyncedLyrics.Word { Start = 21.8, End = 22.6, Until = 28 } };
        SyncedLyrics.MatchTiming(split, joined);
        Assert(split[0].Words != null && split[0].Words.Length == 1 && split[0].Words[0].Until == 4 &&
            split[1].Words != null && split[1].Words.Length == 4 && Math.Abs(split[1].Words[0].Start - 20.6) < 0.001 &&
            split[1].Words.Last().Until == split[1].Text.Length,
            "split one timed phrase across two rows when the joined text matches");
        var whole = SyncedLyrics.Parse("[00:30]Hello world");
        var parts = SyncedLyrics.Parse("[00:30.20]Hello\n[00:31.00]world");
        parts[0].Words = new[] { new SyncedLyrics.Word { Start = 30.2, End = 30.5, Until = 3 }, new SyncedLyrics.Word { Start = 30.5, End = 30.9, Until = 5 } };
        parts[1].Words = new[] { new SyncedLyrics.Word { Start = 31.0, End = 31.4, Until = 3 }, new SyncedLyrics.Word { Start = 31.4, End = 32.0, Until = 5 } };
        SyncedLyrics.MatchTiming(whole, parts);
        Assert(whole[0].Words != null && whole[0].Words.Length == 4 && Math.Abs(whole[0].Words[2].Start - 31.0) < 0.001 &&
            whole[0].Words.Last().Until == whole[0].Text.Length, "join two timed phrases into one row");
        var different = SyncedLyrics.Parse("[00:19.39]Baby\n[00:20.60]Something else");
        SyncedLyrics.MatchTiming(different, joined);
        Assert(different[0].Words == null && different[1].Words == null, "never split when the text differs");

        var track = new SyncedLyrics.Track { Title = "Perfect Night", Artist = "LE SSERAFIM" };
        var credits = SyncedLyrics.Parse("[00:00]Perfect Night - LE SSERAFIM\n[00:01]Lyrics by : A/B\n" +
            "[00:02]Composed by : C/\"hitman\" bang\n[00:03]Produced by : 13\n[00:04](SCORE(13)/Megatone(13))\n" +
            "[00:10](Hey, hey) here we go\n[00:20]作曲 : this is sung\n[01:00]Last line\n[01:05]Mixed by : X\n" +
            "[01:06](Y/Z)\n[01:07]作词：某人\n[01:10]");
        var taiwan = new SyncedLyrics.Track { Title = "太陽與地球", Artist = "盧廣仲" };
        var bilingual = SyncedLyrics.Parse("[00:00]太阳与地球 (Sun & Earth) - 卢广仲\n[00:06.18]词 Lyrics：A\n[00:12.37]曲 Compose：B\n[00:18.55]这里的头发\n[00:24.98]以后");
        var taiwanRows = SyncedLyrics.StripCredits(bilingual, taiwan);
        Assert(taiwanRows.Count == 2 && taiwanRows[0].Seconds == 18.55, "bilingual title and credit block keeps original first timestamp");
        taiwanRows[0].PrepareDisplay(true);
        Assert(taiwanRows[0].Display == "這裡的頭髮" && taiwanRows[0].Text == "这里的头发" &&
            SyncedLyrics.Traditional("什么 以后 皇后 公里") == "什麼 以後 皇后 公里", "Taiwan text preserves original and timed offsets");
        var localizedHeader = SyncedLyrics.Parse("[00:00]르세라핌 - Perfect Night\n[00:04]First cue");
        Assert(SyncedLyrics.StripCredits(localizedHeader, track).Single().Text == "First cue",
            "localized artist with exact title is a header");
        var cleaned = SyncedLyrics.StripCredits(credits, track);
        Assert(cleaned[0].Text == "(Hey, hey) here we go" && cleaned.Any(x => x.Text == "作曲 : this is sung") &&
            cleaned[cleaned.Count - 2].Text == "Last line" && cleaned.Last().Text == "",
            "strip credits and the title header from both ends only (" + string.Join(" | ", cleaned.Select(x => x.Text)) + ")");
        var hotMess = SyncedLyrics.Parse("[00:00]Hot Mess - aespa (에스파)\n[00:02]词：h.toyosaki\n" +
            "[00:04]曲：KENZIE/Moonshine/Moa \"Cazzi Opeia\" Carlebecker/Ellen Berg\n[00:08]A hot mess hot mess\n[00:10]A hot mess hot mess");
        var hotTrack = new SyncedLyrics.Track { Title = "Hot Mess", Artist = "aespa" };
        var hotClean = SyncedLyrics.StripCredits(hotMess, hotTrack);
        Assert(hotClean.Count == 2 && hotClean[0].Text == "A hot mess hot mess",
            "a header with an alias stops nothing; credits after it are removed (" + string.Join(" | ", hotClean.Select(x => x.Text)) + ")");
        var renamed = SyncedLyrics.Parse("[00:00]ホットメス - エスパ\n[00:02]作词 : someone\n[00:08]First sung line");
        Assert(SyncedLyrics.StripCredits(renamed, hotTrack).Single().Text == "First sung line",
            "a differently spelled header directly before credits is removed too");
        var tail = SyncedLyrics.Parse("[03:50]I'm in love with your body\n[03:52.2]Engineering : Dann Pursey / Chris Laws\n" +
            "[03:52.5]Keyboards : Steve Mac\n[03:52.7]Guitars : Johnny McDaid\n[03:53.3]Mixing Assistant : Geoff Swan");
        Assert(SyncedLyrics.StripCredits(tail, hotTrack).Single().Text == "I'm in love with your body",
            "unknown role labels at the end are credits when several appear together");
        var head = SyncedLyrics.Parse("[00:00]Keyboard：SCORE(13)\n[00:01]Guitar：Megatone(13)\n[00:02]Bass：Megatone(13)\n[00:10]Me and my girlies");
        Assert(SyncedLyrics.StripCredits(head, hotTrack).Single().Text == "Me and my girlies", "instrument credits at the start are removed");
        var lone = SyncedLyrics.Parse("[00:00]Baby: come closer\n[00:05]Second line\n[00:09]Last: goodbye");
        Assert(SyncedLyrics.StripCredits(lone, hotTrack).Count == 3, "a single sung line with a colon at either end is kept");
        var clock = SyncedLyrics.Parse("[00:00]Start\n[02:26]Don't start blowing up my line, I'd care at 11:59\n[02:30]End");
        Assert(SyncedLyrics.StripCredits(clock, hotTrack).Count == 3, "times like 11:59 are not role labels");
        var shape = SyncedLyrics.Parse("[03:40]Every day discovering something brand new\n[03:44]I'm in love with the shape of you\n" +
            "[03:51.77]\n[03:51.91]Recorded at Rokstone Studios (London), 2016\n[03:52.05]\n[03:52.18]Engineering : Dann Pursey\n" +
            "[03:52.46]Keyboards : Steve Mac\n[03:53.29]Mixing Assistant : Geoff Swan\n[03:53.43]\n[03:53.56]Mastered at Metropolis Mastering (London)");
        var shapeClean = SyncedLyrics.StripCredits(shape, hotTrack);
        Assert(shapeClean.Count(x => x.Text.Length > 0) == 2 && shapeClean.Last(x => x.Text.Length > 0).Text == "I'm in love with the shape of you",
            "production notes such as Recorded at / Mastered at end the song's credits");
        var notices = SyncedLyrics.Parse("[00:00]♫\n[00:03]First line\n[00:06]* * *\n[00:09]Second line\n[00:12]QQ音乐享有本翻译作品的著作权");
        notices[1].Chinese = "第一句";
        notices[3].Chinese = "QQ音乐享有本翻译作品的著作权";
        var noticeClean = SyncedLyrics.StripCredits(notices, hotTrack);
        Assert(noticeClean.Count(x => x.Text.Length > 0) == 2 && noticeClean.Any(x => x.Text.Length == 0 && x.Seconds == 6) &&
            noticeClean.Single(x => x.Text == "Second line").Chinese == null && noticeClean.Single(x => x.Text == "First line").Chinese == "第一句",
            "symbol-only rows become gaps and copyright notices never show as lyrics or translations");

        var roman = SyncedLyrics.Parse("[00:10]Ppajyeobeorineun daydream\n[00:14]Nuga naege mweoradeun\n[00:18]Nal mideobwa\n[00:22]Oh baby");
        roman[1].Chinese = "不管誰對我說什麼";
        var hangul = SyncedLyrics.Parse("[00:10.2]빠져버리는 daydream\n[00:14.1]누가 내게 뭐라든\n[00:18.0]날 믿어봐\n[00:22.3]Oh baby");
        foreach (var row in hangul)
            row.Words = new[] { new SyncedLyrics.Word { Start = row.Seconds, End = row.Seconds + 1, Until = 1 },
                new SyncedLyrics.Word { Start = row.Seconds + 1, End = row.Seconds + 2, Until = row.Text.Length } };
        var chosenTimed = SyncedLyrics.PreferTimed(roman, hangul);
        Assert(chosenTimed == hangul && hangul[1].Chinese == "不管誰對我說什麼",
            "use the fully word-timed version of the same recording and keep translations by time");
        var mostlyTimed = SyncedLyrics.Parse("[00:10]Aa\n[00:14]Bb\n[00:18]Cc\n[00:22]Dd");
        foreach (var row in mostlyTimed)
            row.Words = new[] { new SyncedLyrics.Word { Start = row.Seconds, End = row.Seconds + 1, Until = 1 },
                new SyncedLyrics.Word { Start = row.Seconds + 1, End = row.Seconds + 2, Until = 2 } };
        Assert(SyncedLyrics.PreferTimed(mostlyTimed, hangul) == mostlyTimed, "keep lyrics that are already timed");
        var shifted = SyncedLyrics.Parse("[01:10]빠져버리는 daydream\n[01:14]누가 내게 뭐라든\n[01:18]날 믿어봐\n[01:22]Oh baby");
        foreach (var row in shifted)
            row.Words = new[] { new SyncedLyrics.Word { Start = row.Seconds, End = row.Seconds + 1, Until = 1 },
                new SyncedLyrics.Word { Start = row.Seconds + 1, End = row.Seconds + 2, Until = row.Text.Length } };
        Assert(SyncedLyrics.PreferTimed(SyncedLyrics.Parse("[00:10]Aa\n[00:14]Bb\n[00:18]Cc\n[00:22]Dd"), shifted) != shifted,
            "never switch to a version that covers a different part of the song");
        Assert(SyncedLyrics.PreferTimed(roman, SyncedLyrics.Parse("[00:10]x")) == roman, "never switch to a partial lyric");

        var typo = SyncedLyrics.Parse("[00:00]LE SSERAFIM -PERFECTNiGNT\n[00:00.5]Lyrics by：SCORE(13)/Megatone(13)\n" +
            "[00:03.3]Composed by：SCORE(13)\n[00:14.2]Me and my girlies");
        Assert(SyncedLyrics.StripCredits(typo, hotTrack).Single().Text == "Me and my girlies",
            "a misspelled first line directly before the credits is a header");
        var single = SyncedLyrics.Parse("[00:21.7]LEMONADE\n[00:23]Next");
        SyncedLyrics.AttachKrc(single, "[21700,800]<0,800,0>LEMONADE");
        Assert(single[0].Words != null && single[0].Words.Length == 1 && single[0].Words[0].Until == 8,
            "a one-word line keeps its word timing");
        var tags = SyncedLyrics.Parse("[00:00][Intro]\n[00:05]First line\n[00:10][Chorus: Roy Blair]\n[00:11]Do you ever wanna call me up?\n" +
            "[00:15](Verse 2)\n[00:16](Hey, hey) here we go\n[00:20]【副歌1】\n[00:21](Oh)\n[00:24][Bridge]\n[00:25]Chorus line in the lyrics\n[00:30]Last line");
        var tagClean = SyncedLyrics.StripCredits(tags, hotTrack);
        Assert(string.Join(" | ", tagClean.Select(x => x.Text)) ==
            "First line | Do you ever wanna call me up? | (Hey, hey) here we go | (Oh) | Chorus line in the lyrics | Last line",
            "section tags such as [Chorus: Roy Blair] are removed anywhere, sung brackets stay (" +
            string.Join(" | ", tagClean.Select(x => x.Text)) + ")");
        Assert(SyncedLyrics.DisplayIndex(tagClean, 10.5, 60) == 0, "the line before a removed tag stays on screen");
        var feat = new SyncedLyrics.Track { Title = "Call Me", Artist = "Daniel Caesar, Roy Blair" };
        Func<string, string> trimmed = text =>
        {
            var row = SyncedLyrics.Parse("[00:01]" + text)[0];
            SyncedLyrics.TrimAnnotations(row, feat);
            return row.Text;
        };
        Assert(trimmed("[Chorus] Do you ever wanna call me up?") == "Do you ever wanna call me up?" &&
            trimmed("Do you ever wanna call me up? [Hook]") == "Do you ever wanna call me up?" &&
            trimmed("[Verse 2: Roy Blair] Do you") == "Do you",
            "section tags at either edge of a sung line are removed");
        Assert(trimmed("Baby (x2)") == "Baby" && trimmed("Tonight ×3") == "Tonight" && trimmed("Come on (Repeat)") == "Come on" &&
            trimmed("I know (2x)") == "I know" && trimmed("Say it x2") == "Say it" && trimmed("[Chorus] Baby (x2)") == "Baby",
            "repeat markers are removed");
        Assert(trimmed("[Roy Blair] Do you ever") == "Do you ever" && trimmed("Roy Blair: Do you ever") == "Do you ever" &&
            trimmed("(Daniel Caesar) Call me") == "Call me",
            "a credited singer's name in front of the line is removed");
        Assert(trimmed("RM: we are bulletproof") == "RM: we are bulletproof" && trimmed("(break it down) now") == "(break it down) now" &&
            trimmed("I want you (part of me)") == "I want you (part of me)" && trimmed("Hold on tight (for your life)") == "Hold on tight (for your life)" &&
            trimmed("(Hey, hey) here we go") == "(Hey, hey) here we go" && trimmed("Hook me up") == "Hook me up",
            "sung asides, uncredited names and lyric words are never cut");
        var timedTag = SyncedLyrics.Parse("[00:01][Chorus] Hello world")[0];
        timedTag.Words = new[] { new SyncedLyrics.Word { Start = 1, End = 2, Until = 14 }, new SyncedLyrics.Word { Start = 2, End = 3, Until = 20 } };
        SyncedLyrics.TrimAnnotations(timedTag, feat);
        Assert(timedTag.Text == "Hello world" && timedTag.Words.Length == 2 && timedTag.Words[0].Until == 5 &&
            timedTag.Words[1].Until == 11 && timedTag.Words[1].Start == 2, "word timing follows the remaining text");
        var kazeCredits = SyncedLyrics.Parse("[00:00.2]真っ白 - 藤井风 (ふじい かぜ)\n[00:02.1]词：藤井風\n[00:03]曲：藤井風\n" +
            "[00:03.8]Synthesizer：藤井風\n[00:04.7]Electric Bass/Synth Bass：KOBY SHY\n[00:05.9]Drums：Shigeru Komatsu\n" +
            "[00:06.6]Electric Guitar/Acoustic Guitar：TAIKING\n[00:07.6]Recording & Mixing Engineer：Masahito Komori\n" +
            "[00:08.5]Recorded & Mixed at：ABS RECORDING STUDIO\n[00:10.6]Mastering Engineer：Tsubasa Yamazaki\n" +
            "[00:11.6]Mastered at：Flugel Mastering\n[00:15.5]真っ白な心に惹かれ\n[00:23]真実をさまよえば");
        var kazeClean = SyncedLyrics.StripCredits(kazeCredits, new SyncedLyrics.Track { Title = "真っ白", Artist = "Fujii Kaze" });
        Assert(kazeClean.Count == 2 && kazeClean[0].Text == "真っ白な心に惹かれ",
            "long role labels such as Electric Guitar/Acoustic Guitar are part of the credits (" + string.Join(" | ", kazeClean.Select(x => x.Text)) + ")");
        var titleSung = SyncedLyrics.Parse("[00:00]Hot mess\n[00:03]A hot mess hot mess");
        Assert(SyncedLyrics.StripCredits(titleSung, hotTrack).Count == 2, "a first line that sings the title is kept");
        var dashLyric = SyncedLyrics.Parse("[00:00]Go - go - go\n[00:05]Second line");
        Assert(SyncedLyrics.StripCredits(dashLyric, hotTrack).Count == 2, "a sung line with dashes is kept when no credits follow");
        var korean = SyncedLyrics.Parse("[00:00]작사 : 누군가\n[00:01]작곡：누군가\n[00:05]노래 시작");
        Assert(SyncedLyrics.StripCredits(korean, track).Single().Text == "노래 시작", "strip Korean credit labels");
        var onlyCredits = SyncedLyrics.Parse("[00:00]Lyrics by : A");
        Assert(SyncedLyrics.StripCredits(onlyCredits, track) == onlyCredits, "never empty a lyric list");

        var plain = SyncedLyrics.Parse("[00:00]First\n[00:04]Second line here\n[00:09]Third");
        var engine = new SyncedLyrics();
        Overlay.ApplyDefaults(engine);
        var now = DateTimeOffset.UtcNow;
        var sample = Sample("Timed", 5, now, 60);
        engine.Remember(sample.Key, plain, now.UtcDateTime);
        engine.ApplyTrack(sample).GetAwaiter().GetResult();
        using (var frame = engine.Render(new Size(600, 330), 1))
            Assert(engine.Karaoke && engine.EstimateKaraoke && frame.Tag is KaraokeMask,
                "by default a line without word timing is still swept by estimate");
        engine.EstimateKaraoke = false;
        engine.Tick(now);
        using (var frame = engine.Render(new Size(600, 330), 1))
            Assert(frame.Tag == null, "timed-only mode leaves a line without word timing white");
        plain[1].Words = new[] { new SyncedLyrics.Word { Start = 4, End = 5, Until = 6 },
            new SyncedLyrics.Word { Start = 6, End = 8, Until = plain[1].Text.Length } };
        engine.Tick(now.AddMilliseconds(1));
        using (var frame = engine.Render(new Size(600, 330), 1))
            Assert(frame.Tag is KaraokeMask, "real word timing still sweeps by default");
    }

    private static async Task MeasureSlide(Overlay overlay, SyncedLyrics source)
    {
        var meter = new Overlay.PlaybackMetrics();
        meter.Record(1, 100, true, false);
        meter.Record(1 + System.Diagnostics.Stopwatch.Frequency / 100, 100, true, false);
        Assert(meter.Report().Contains("100") && meter.FirstLine < 0, "measure adjacent frames only");
        AppDomain.MonitoringIsEnabled = true;
        var intervals = new System.Collections.Generic.List<double>(256);
        var draws = new System.Collections.Generic.List<double>(256);
        long last = 0, bytes = 0;
        double ms = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        overlay.FrameSample = (start, duration, allocation) =>
        {
            if (last != 0) intervals.Add((start - last) * ms);
            last = start;
            draws.Add(duration * ms);
            bytes += allocation;
        };
        for (int i = 0; i < 6; i++)
        {
            last = 0;
            await source.ApplyTrack(Sample("Video", i % 2 == 0 ? 31 : 1, DateTimeOffset.UtcNow, 60));
            await Task.Delay(420);
        }
        overlay.FrameSample = null;
        intervals.Sort();
        draws.Sort();
        Assert(intervals.Count > 0, "measured adjacent line transitions");
        Console.WriteLine("Slide n={0} interval p50/p95={1:F2}/{2:F2} ms draw p50/p95={3:F2}/{4:F2} ms domain bytes/frame={5}",
            draws.Count, intervals[intervals.Count/2], intervals[intervals.Count*95/100],
            draws[draws.Count/2], draws[draws.Count*95/100], bytes/draws.Count);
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
                    await MeasureSlide(overlay, source);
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

    private static void CheckHelp()
    {
        RunWindowsForms(async delegate
        {
            var source = new SyncedLyrics((track, token) => null, key => null);
            using (var overlay = new Overlay(new IntPtr(1), new string[0], source))
            using (var help = new HelpDialog(overlay.Shortcuts))
            {
                var names = overlay.MenuView.SettingsModel.DropDownItems.Cast<System.Windows.Forms.ToolStripItem>()
                    .Select(i => i is System.Windows.Forms.ToolStripSeparator ? "-" : i.Text).ToArray();
                Assert(string.Join(",", names) == "外觀,字級,陰影,字幕顏色,字幕描邊,背景底色,底色形狀,底色透明度,歌詞透明度,歌詞行數,歌詞對齊,KTV 逐字高亮,-,歌詞,歌詞來源,繁中翻譯,日韓羅馬拼音,智慧多語顯示,依品質選版,-," +
                    "播放器,讀取瀏覽器播放,跟隨播放器,影片播放時自動隱藏,-,一般,自動檢查更新,開機自動啟動,-,使用說明,關於",
                    "settings stay one level deep with captions and separators (" + string.Join(",", names) + ")");
                Assert(overlay.MenuView.Appearance.Items.Count == 11 && overlay.MenuView.Lyrics.Items.Count == 5 &&
                    overlay.MenuView.Players.Items.Count == 3 && overlay.MenuView.General.Items.Count == 2,
                    "every setting sits in its section");
                Assert(overlay.MenuView.SettingItems.Single(x => x.Text == "歌詞來源").DropDownItems.Cast<System.Windows.Forms.ToolStripItem>()
                    .All(x => !((System.Windows.Forms.ToolStripMenuItem)x).HasDropDownItems), "choice lists are the deepest level");
                help.Show();
                await System.Threading.Tasks.Task.Delay(50);
                var texts = new List<string>();
                var pending = new Stack<System.Windows.Forms.Control>(new[] { (System.Windows.Forms.Control)help });
                while (pending.Count > 0)
                {
                    var control = pending.Pop();
                    texts.Add(control.Text);
                    foreach (System.Windows.Forms.Control child in control.Controls) pending.Push(child);
                }
                Assert(texts.Contains("Ctrl + Alt + L") && texts.Contains("在歌詞上按中鍵") && texts.Contains("線上完整說明") &&
                    HelpDialog.GuidePage.StartsWith("https://github.com/" + OverlayRelease.Repository),
                    "the help window lists the shortcuts and links to the full guide");
                foreach (System.Windows.Forms.Control control in help.Controls[0].Controls)
                    Assert(control.Bottom <= help.ClientSize.Height, "help content fits inside the window");
                help.Close();
                overlay.Close();
            }
        });
    }

    private static void CheckStartupRepair()
    {
        Assert(UpdateWorker.StartupTarget("\"C:\\a\\b.exe\" --startup") == "C:\\a\\b.exe" && UpdateWorker.StartupTarget(null) == null &&
            UpdateWorker.StartupTarget("plain") == null, "read the executable from a startup command");
        // Uses the real current-user startup entry, restored afterwards.
        using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(UpdateWorker.RunKey))
        {
            object original = key.GetValue(UpdateWorker.RunValue);
            try
            {
                string moved = Path.Combine(Path.GetTempPath(), "deleted-folder", "SpotifyLyricsOverlay.exe");
                string current = Path.Combine(Path.GetTempPath(), "new-folder", "SpotifyLyricsOverlay.exe");
                key.SetValue(UpdateWorker.RunValue, UpdateWorker.StartupCommand(moved));
                Assert(UpdateWorker.RepairStartup(current, path => false) &&
                    (string)key.GetValue(UpdateWorker.RunValue) == UpdateWorker.StartupCommand(current),
                    "startup follows the running copy after the registered one was deleted");
                key.SetValue(UpdateWorker.RunValue, UpdateWorker.StartupCommand(moved));
                Assert(!UpdateWorker.RepairStartup(current, path => true) &&
                    (string)key.GetValue(UpdateWorker.RunValue) == UpdateWorker.StartupCommand(moved),
                    "another copy that still exists keeps its startup entry");
                key.DeleteValue(UpdateWorker.RunValue, false);
                Assert(!UpdateWorker.RepairStartup(current, path => false) && key.GetValue(UpdateWorker.RunValue) == null,
                    "a user who turned startup off stays off");
            }
            finally
            {
                if (original == null) key.DeleteValue(UpdateWorker.RunValue, false);
                else key.SetValue(UpdateWorker.RunValue, original);
            }
        }
    }

    private static void CheckLyricStore()
    {
        var now = DateTimeOffset.UtcNow;
        // Timing offsets: positive shows lyrics earlier, remembered per song.
        var rows = SyncedLyrics.Parse("[00:00]A\n[00:05]B\n[00:10]C");
        var engine = new SyncedLyrics();
        var song = Sample("Offset song", 4.8, now, 60);
        engine.Remember(song.Key, rows, now.UtcDateTime);
        engine.ApplyTrack(song).GetAwaiter().GetResult();
        Assert(engine.LineIndex == 0 && engine.Offset == 0, "no offset by default");
        Assert(engine.AdjustOffset(SyncedLyrics.OffsetStep) == 0.5 && engine.LineIndex == 1,
            "shifting lyrics earlier moves to the line about to be sung");
        Assert(song.PositionAt(now) == 4.8, "the playback clock itself is not shifted");
        var reopened = new SyncedLyrics();
        reopened.Remember(song.Key, rows, now.UtcDateTime);
        reopened.ApplyTrack(Sample("Offset song", 4.8, now, 60)).GetAwaiter().GetResult();
        Assert(reopened.Offset == 0.5 && reopened.LineIndex == 1, "the offset is remembered for this song after a restart");
        var other = new SyncedLyrics();
        var otherSong = Sample("Different song", 4.8, now, 60);
        other.Remember(otherSong.Key, rows, now.UtcDateTime);
        other.ApplyTrack(otherSong).GetAwaiter().GetResult();
        Assert(other.Offset == 0, "other songs keep their own timing");
        Assert(engine.AdjustOffset(0.05) == 0.55 && Overlay.DescribeOffset(0.55).Contains("0.55"), "50ms step");
        Assert(engine.ResetOffset() == 0 && engine.LineIndex == 0, "reset returns to the original timing");
        engine.AdjustOffset(-SyncedLyrics.OffsetStep);
        Assert(engine.Offset == -0.5 && Overlay.DescribeOffset(-0.5) == "這首歌的歌詞延後 0.5 秒" &&
            Overlay.DescribeOffset(1) == "這首歌的歌詞提早 1.0 秒" && Overlay.DescribeOffset(0) == "已回到原本的時間",
            "offsets are described in plain words");
        for (int i = 0; i < 100; i++) engine.AdjustOffset(SyncedLyrics.OffsetStep);
        Assert(engine.Offset == SyncedLyrics.OffsetLimit, "offsets stop at the limit");
        engine.ResetOffset();

        // Lyrics on disk.
        var store = new SyncedLyrics((t, c) => null, k => null) { UseDisk = true };
        var track = Sample("Stored song", 1, now, 120);
        var lines = SyncedLyrics.Parse("[00:01]Hello world\n[00:05]Next");
        foreach (var line in lines) line.Source = SyncedLyrics.Kugou;
        lines[0].Chinese = "你好世界";
        lines[0].Words = new[] { new SyncedLyrics.Word { Start = 1, End = 1.5, Until = 5 }, new SyncedLyrics.Word { Start = 1.5, End = 2, Until = 11 } };
        store.WriteStored(track, lines, 2);
        int chosen;
        var back = store.ReadStored(track, out chosen);
        Assert(back != null && back.Count == 2 && back[0].Text == "Hello world" && back[0].Chinese == "你好世界" &&
            back[0].Source == SyncedLyrics.Kugou && back[0].Words.Length == 2 && back[0].Words[1].Until == 11 &&
            back[0].Words[1].Start == 1.5 && chosen == 2, "saved lyrics keep text, translation, word timing and the chosen version");
        var segmentTrack = Sample("Two segment timing", 1, now, 120);
        var adjusted = SyncedLyrics.Parse("[00:03]one\n[01:30]two");
        foreach (var line in adjusted) { line.Source = SyncedLyrics.NetEase; line.RatePivot = 60; line.RateChange = .008; }
        store.WriteStored(segmentTrack, adjusted, 0);
        var reread = store.ReadStored(segmentTrack, out chosen);
        Assert(reread != null && Math.Abs(store.Calibrated(90, reread)-90.24) < .001, "disk restores second segment clock");
        var duplicateTrack = Sample("Duplicate", 1, now, 120);
        store.WriteStored(duplicateTrack, new List<SyncedLyrics.Line> { lines[0], lines[0], lines[1] }, 0);
        Assert(store.ReadStored(duplicateTrack, out chosen).Count == 2, "collapse exact cache duplicates without removing a refrain");
        var moved = SyncedLyrics.Revise(lines[0], 1.25, "Hello world", "你好", "custom");
        Assert(moved.Words[1].Start == 1.75 && lines[0].Words[1].Start == 1.5 && moved.ManualReading,
            "time edits shift word positions without mutating original");
        Assert(SyncedLyrics.Revise(moved, 2, "replacement", "", "custom").Words == null,
            "changing the text detaches obsolete timing");
        var localLines = SyncedLyrics.Parse("[00:01]private");
        localLines[0].LocalIdentity = "original";
        var localEdit = new SyncedLyrics((t,c) => { throw new Exception("unexpected lookup"); }, k => localLines)
            { UseDisk = true, Translation = SyncedLyrics.ExistingTranslation };
        localEdit.Remember(track.Key, localLines, now.UtcDateTime);
        localEdit.ApplyTrack(track).GetAwaiter().GetResult();
        var revised = new List<SyncedLyrics.Line> { SyncedLyrics.Revise(localLines[0], 2, "edited", "修改", "manual") };
        Assert(localEdit.ApplySelection(track, localLines, revised, true) &&
            !localEdit.ApplySelection(track, localLines, revised, true), "reject stale edit");
        var restoredEdit = localEdit.LocalRevision(track, localLines);
        Assert(restoredEdit[0].ManualReading && restoredEdit[0].Reading == "manual" && restoredEdit[0].Chinese == "修改" &&
            restoredEdit[0].Source == 0 && restoredEdit[0].Seconds == 2, "offline revision restores all edited fields");
        localLines[0].LocalIdentity = "new import";
        Assert(localEdit.LocalRevision(track, localLines) == localLines, "a different LRC takes priority over old edits");
        var pinnedTrack = Sample("Single edit", 46, now, 339.44);
        var pin = new SyncedLyrics((t,c) => null, k => null) { UseDisk = true, Translation = SyncedLyrics.OnlineTranslation };
        var fixedRows = SyncedLyrics.Parse("[00:45.95]First\n[01:15.36]Repeat");
        foreach (var row in fixedRows) row.Source = SyncedLyrics.Lrclib;
        fixedRows[0].Chinese = "第一句";
        pin.Remember(pinnedTrack.Key, fixedRows, now.UtcDateTime);
        pin.ApplyTrack(pinnedTrack).GetAwaiter().GetResult();
        Assert(!pin.KeepCorrection("stale", fixedRows) && !pin.KeepCorrection(pinnedTrack.Key, lines) &&
            pin.KeepCorrection(pinnedTrack.Key, fixedRows), "pin only the displayed track and version");
        var backupFolder = System.IO.Path.Combine(SyncedLyrics.StoreRoot, "Backup");
        Assert(pin.CopyPins(backupFolder, false) == 1 && pin.CopyPins(backupFolder, false) == 0, "backup corrections without overwriting");
        System.IO.File.Delete(SyncedLyrics.CorrectionPath(pinnedTrack));
        System.IO.File.WriteAllText(System.IO.Path.Combine(backupFolder, new string('A',64) + ".lyrics.gz"), "broken");
        Assert(pin.CopyPins(backupFolder, true) == 1 && pin.CopyPins(backupFolder, true) == 0, "restore only valid corrections");
        var clean = new SyncedLyrics((t,c) => { throw new Exception("pinned lyrics must remain offline"); }, k => null)
            { UseDisk = true, Translation = SyncedLyrics.OnlineTranslation };
        Task.Run(() => clean.ApplyTrack(Sample("Single edit", 46, now, 339.44))).GetAwaiter().GetResult();
        Assert(clean.ReadStored(pinnedTrack, out chosen) == null && clean.LineIndex == 0 &&
            clean.Lines.Count == 2 && clean.Lines[0].Seconds == 45.95 && clean.Lines[0].Chinese == "第一句",
            "restart with empty cache uses the local correction and has no phantom intro");
        Assert(clean.ReadCorrection(Sample("Single edit", 46, now, 547.73)) == null,
            "long album recording does not reuse a pinned single");
        clean.Translation = SyncedLyrics.ExistingTranslation;
        Assert(clean.ReadCorrection(pinnedTrack)[0].Chinese == null, "changing translation preference hides saved online translations");
        clean.Provider = SyncedLyrics.NetEase;
        Assert(clean.ReadCorrection(pinnedTrack) == null, "manual source change bypasses another source's pin");
        store.Provider = SyncedLyrics.NetEase;
        Assert(store.ReadStored(track, out chosen) == null, "a different source setting has its own copy");
        store.Provider = SyncedLyrics.Automatic;
        store.WriteStored(track, lines, 1, DateTime.UtcNow.AddDays(-31));
        Assert(store.ReadStored(track, out chosen) == null && chosen == 1, "copies older than 30 days are fetched again with the same version");
        var imported = SyncedLyrics.Parse("[00:01]Mine");
        var importedTrack = Sample("Imported song", 1, now, 60);
        store.WriteStored(importedTrack, imported, 0);
        Assert(store.ReadStored(importedTrack, out chosen) == null, "imported LRCs are never copied into the online store");
        int limit = SyncedLyrics.CacheLimit;
        SyncedLyrics.CacheLimit = 3;
        try
        {
            for (int i = 0; i < 6; i++) store.WriteStored(Sample("Limit " + i, 1, now, 60), lines, 0);
            Assert(Directory.GetFiles(Path.Combine(SyncedLyrics.StoreRoot, "Cache"), "*.lyrics.gz").Length == 3,
                "the oldest copies are removed beyond the limit");
        }
        finally { SyncedLyrics.CacheLimit = limit; }
        var cacheFolder = Path.Combine(SyncedLyrics.StoreRoot, "Cache");
        var staleCopy = Directory.GetFiles(cacheFolder, "*.lyrics.gz")[0];
        File.SetLastWriteTimeUtc(staleCopy, DateTime.UtcNow.AddDays(-32));
        store.WriteStored(Sample("Fresh", 1, now), lines, 0);
        Assert(!File.Exists(staleCopy), "evict inactive cache copies even below the count cap");
        long oldBudget = SyncedLyrics.CacheBytes;
        try
        {
            SyncedLyrics.CacheBytes = 1;
            string unrelated = Path.Combine(cacheFolder, "unrelated.lyrics.gz");
            File.WriteAllText(unrelated, "preserve");
            store.WriteStored(Sample("Over budget", 1, now), lines, 0);
            Assert(Directory.GetFiles(cacheFolder, "*.lyrics.gz").Length == 1 && File.Exists(unrelated),
                "enforce disk cache byte cap without deleting unrelated files");
            File.Delete(unrelated);
        }
        finally { SyncedLyrics.CacheBytes = oldBudget; }

        int downloads = 0;
        Func<SyncedLyrics.Track, System.Threading.CancellationToken, List<SyncedLyrics.Line>> online = (t, c) =>
        {
            downloads++;
            var result = SyncedLyrics.Parse("[00:01]From the service\n[00:06]Second");
            foreach (var line in result) line.Source = SyncedLyrics.Kugou;
            return result;
        };
        var first = new SyncedLyrics(online, k => null) { UseDisk = true, Provider = SyncedLyrics.Kugou };
        first.ApplyTrack(Sample("Disk song", 1, now, 90)).GetAwaiter().GetResult();
        var second = new SyncedLyrics(online, k => null) { UseDisk = true, Provider = SyncedLyrics.Kugou };
        second.ApplyTrack(Sample("Disk song", 1, now, 90)).GetAwaiter().GetResult();
        Assert(downloads == 1 && second.Lines != null && second.Lines[0].Text == "From the service",
            "a restarted overlay reuses saved lyrics without asking the service again");
        var local = new SyncedLyrics(online, k => SyncedLyrics.Parse("[00:01]Imported line")) { UseDisk = true, Provider = SyncedLyrics.Kugou };
        local.ApplyTrack(Sample("Disk song", 1, now, 90)).GetAwaiter().GetResult();
        Assert(local.Lines[0].Text == "Imported line" && !local.NextVersion(), "an imported LRC still wins over saved lyrics and has no other versions");

        // Versions.
        SyncedLyrics picker = null;
        picker = new SyncedLyrics((t, c) =>
        {
            var result = SyncedLyrics.Parse("[00:01]Version " + picker.VariantFor(t.Key));
            result[0].Source = SyncedLyrics.Kugou;
            return result;
        }, k => null) { Provider = SyncedLyrics.Kugou };
        var picked = Sample("Version song", 1, now, 90);
        picker.ApplyTrack(picked).GetAwaiter().GetResult();
        Assert(picker.Lines[0].Text == "Version 0" && picker.NextVersion(), "switch to another lyric version");
        picker.ApplyTrack(Sample("Version song", 1.2, now.AddMilliseconds(200), 90)).GetAwaiter().GetResult();
        Assert(picker.Lines != null && picker.Lines[0].Text == "Version 1", "the next lookup asks for the next version");

        var asked = new List<int>();
        Func<int, List<SyncedLyrics.Line>> catalogs = id => { asked.Add(id); return SyncedLyrics.Parse("[00:01]From " + id); };
        Func<int, string> version = v => { var r = SyncedLyrics.SelectVariant(0, SyncedLyrics.OriginalOnly, catalogs, v); return r == null ? null : r[0].Text; };
        Assert(version(0) == "From 4" && version(1) == "From 2" && version(2) == "From 3" && version(3) == "From 1" && version(4) == null,
            "automatic versions follow Kugou, NetEase, QQ, LRCLIB and end after the last");
        asked.Clear();
        version(2);
        Assert(asked.Distinct().Count() == asked.Count, "each catalog is asked once per version change");

        var pair = new SyncedLyrics.Track { Title = "Demo", Artist = "Artist", Duration = 180 };
        int step = 0;
        var later = SyncedLyrics.ProviderLyrics(SyncedLyrics.Kugou, pair, System.Threading.CancellationToken.None, (url, ct, referer, body) =>
        {
            if (++step == 1) return Payload(new { data = new { info = new[] {
                new { songname = "Demo", singername = "Artist", hash = "first", duration = 180 },
                new { songname = "Demo", singername = "Artist", hash = "second", duration = 181 } } } });
            if (url.Contains("/search?")) return Payload(new { candidates = new[] { new { id = url.Contains("hash=second") ? "2" : "1", accesskey = "k" } } });
            return Payload(new { content = Encoded(url.Contains("id=2") ? "[00:01]Second result" : "[00:01]First result") });
        }, 1);
        Assert(later != null && later[0].Text == "Second result", "a manual source offers its next search result as the next version");
    }

    private static void CheckCrossScriptArtist()
    {
        // Spotify romanises 藤井風 as "Fujii Kaze"; Kugou lists the Japanese name.
        var kaze = new SyncedLyrics.Track { Title = "真っ白", Artist = "Fujii Kaze", Duration = 296 };
        Func<object, string, int, object> song = (artist, title, seconds) => new { songname = title, singername = artist, hash = title + seconds, duration = seconds };
        Func<object[], List<object>> pick = items =>
            SyncedLyrics.CrossScriptMatches(SyncedLyrics.Kugou, items.Select(x => Payload(x)).ToList(), kaze, "Fujii Kaze");
        var found = pick(new object[] { song("藤井風", "真っ白", 294), song("yama", "真っ白", 287), song("藤井風", "真っ白", 297),
            song("藤井風", "真っ白 (Acapella)", 271), song("SAI", "真っ白", 166) });
        Assert(found.Count == 2 && Convert.ToInt32(((Dictionary<string, object>)found[0])["duration"]) == 297,
            "a romanised artist matches the same title, length and a single artist in another script, closest length first");
        Assert(pick(new object[] { song("藤井風", "真っ白", 297), song("諸星みた", "真っ白", 296) }).Count == 0,
            "two artists in another script with the same title and length are ambiguous");
        Assert(pick(new object[] { song("yama", "真っ白", 296) }).Count == 0, "a same-script artist must match by name, not by length");
        Assert(pick(new object[] { song("藤井風", "真っ白", 290) }).Count == 0, "a different length is a different recording");
        var unknownLength = new SyncedLyrics.Track { Title = "真っ白", Artist = "Fujii Kaze" };
        Assert(SyncedLyrics.CrossScriptMatches(SyncedLyrics.Kugou, new List<object> { Payload(song("藤井風", "真っ白", 297)) },
            unknownLength, "Fujii Kaze").Count == 0, "without a known length the title alone is not enough");
    }

    private static void CheckColorsAndSearch()
    {
        Assert(LyricsFrame.Tint(0xFFFFFFFF, 0xFFEC96) == 0xFFFFEC96 && LyricsFrame.Tint(0x80808080, 0xFF0000) == 0x80800000 &&
            LyricsFrame.Tint(0, 0xAAD7FF) == 0, "recolour premultiplied white text and keep its brightness and alpha");
        RunWindowsForms(async delegate
        {
            var source = new SyncedLyrics((track, token) => null, key => null);
            using (var overlay = new Overlay(new IntPtr(1), new string[0], source))
            {
                var color = overlay.MenuView.SettingItems.Single(x => x.Text == "字幕顏色");
                var opacity = overlay.MenuView.SettingItems.Single(x => x.Text == "歌詞透明度");
                Assert(color.DropDownItems.Count == 11 && opacity.DropDownItems.Count == 4 &&
                    ((System.Windows.Forms.ToolStripMenuItem)color.DropDownItems[0]).Checked &&
                    ((System.Windows.Forms.ToolStripMenuItem)opacity.DropDownItems[0]).Checked,
                    "white text at full opacity by default");
                color.DropDownItems[2].PerformClick();
                opacity.DropDownItems[1].PerformClick();
                Assert(overlay.TextColorIndex == 2 && Overlay.TextColors[2] == 0xFFEC96 && Overlay.TextOpacities[overlay.TextOpacityIndex] == 80,
                    "choosing a colour and an opacity takes effect");
                var quick = overlay.MenuView.OpacityMenu.DropDownItems;
                Assert(string.Join(",", quick.OfType<TrayMenu.SectionCaption>().Select(c => c.Text)) == "底色透明度,歌詞透明度",
                    "one opacity flyout groups the two layers");
                var choices = quick.OfType<System.Windows.Forms.ToolStripMenuItem>().ToArray();
                Assert(choices.Length == 8 && choices[5].Checked && choices[0].Checked,
                    "tray reflects lyric selection and independent default background");
                choices[3].PerformClick();
                Assert(choices[3].Checked && choices[5].Checked && choices.Count(c => c.Checked) == 2,
                    "each layer keeps one check");
                var back = overlay.MenuView.SettingItems.Single(c => c.Text == "底色透明度");
                Assert(overlay.TextOpacityIndex == 1 && overlay.BackOpacityIndex == 3 &&
                    ((System.Windows.Forms.ToolStripMenuItem)back.DropDownItems[3]).Checked,
                    "tray changes only the selected layer and updates settings");
                await System.Threading.Tasks.Task.Delay(1);
                overlay.Close();
            }
        });

        var now = DateTimeOffset.UtcNow;
        var asked = new List<string>();
        var engine = new SyncedLyrics((track, token) =>
        {
            asked.Add(track.Title + "|" + track.Artist + "|" + (track.Identity ?? ""));
            var rows = SyncedLyrics.Parse("[00:01]Found for " + track.Title);
            rows[0].Source = SyncedLyrics.Kugou;
            return rows;
        }, key => null) { Provider = SyncedLyrics.Kugou };
        var played = Sample("Mashiro romaji", 1, now, 296);
        engine.ApplyTrack(played).GetAwaiter().GetResult();
        Assert(asked.Last() == "Mashiro romaji|Artist|", "the player's title and artist are used by default");
        Assert(engine.SetSearch("真っ白", "藤井風"), "a manual search can be set while a song plays");
        engine.ApplyTrack(Sample("Mashiro romaji", 1.2, now.AddMilliseconds(200), 296)).GetAwaiter().GetResult();
        Assert(asked.Last() == "真っ白|藤井風|" + played.Key && engine.Lines[0].Text == "Found for 真っ白",
            "the lookup uses the corrected title and artist but keeps the song's identity");
        var reopened = new SyncedLyrics((track, token) => null, key => null);
        reopened.Remember(played.Key, SyncedLyrics.Parse("[00:01]x"), now.UtcDateTime);
        reopened.ApplyTrack(Sample("Mashiro romaji", 1, now, 296)).GetAwaiter().GetResult();
        Assert(reopened.SearchTerms()[0] == "真っ白" && reopened.SearchTerms()[1] == "藤井風", "the correction is remembered for this song");
        engine.SetSearch("", "");
        engine.ApplyTrack(Sample("Mashiro romaji", 1.4, now.AddMilliseconds(400), 296)).GetAwaiter().GetResult();
        Assert(asked.Last() == "Mashiro romaji|Artist|" && engine.SearchTerms()[0] == "Mashiro romaji",
            "restoring goes back to the player's title and artist");
        var other = new SyncedLyrics();
        var otherSong = Sample("Another song", 1, now, 100);
        other.Remember(otherSong.Key, SyncedLyrics.Parse("[00:01]y"), now.UtcDateTime);
        other.ApplyTrack(otherSong).GetAwaiter().GetResult();
        Assert(other.SearchTerms()[0] == "Another song", "a correction never applies to other songs");
    }

    private static IEnumerable<System.Windows.Forms.Control> Descendants(System.Windows.Forms.Control root)
    {
        foreach (System.Windows.Forms.Control child in root.Controls)
        {
            yield return child;
            foreach (var inner in Descendants(child)) yield return inner;
        }
    }

    private static int PreviewExtent(Overlay overlay, bool mini = false)
    {
        using (var image = overlay.PreviewImage(new Size(600, mini ? 102 : 176), Color.Black, mini))
        {
            int top = image.Height, bottom = 0;
            for (int y = 0; y < image.Height; y++)
                for (int x = 0; x < image.Width; x++)
                    if (image.GetPixel(x, y).R > 40) { top = Math.Min(top, y); bottom = Math.Max(bottom, y); break; }
            return bottom - top + 1;
        }
    }

    private static void CheckCaptionStyle()
    {
        int rgb;
        Assert(CaptionInk.Parse("#252525", out rgb) && rgb == 0x252525 &&
            CaptionInk.Parse("d9D9D9", out rgb) && rgb == 0xd9d9d9 &&
            !CaptionInk.Parse("#xyzxyz", out rgb) && !CaptionInk.Parse("123", out rgb),
            "parse six-digit custom colours and reject invalid input");
        var mix = new CaptionInk(0xff0000, 0x0000ff);
        Assert(mix.At(1, new Rectangle(0, 0, 3, 1)) == 0x800080, "interpolate both ends of a gradient");
        var style = new CaptionStyle { Background = true, NoShadow = true };
        Assert(!style.Rounded && style.Outline.Left == 0xd9d9d9, "square plate default and light grey outline");
        using (var frame = new Bitmap(80, 112))
        {
            LyricsFrame.SetRows(frame, 20, 14, 10, true, 5, new Rectangle(14, 42, 52, 16));
            using (var g = Graphics.FromImage(frame)) g.FillRectangle(Brushes.White, 30, 46, 10, 8);
            Func<Bitmap> compose = () => LyricsFrame.Compose(frame, frame.Size, 1, false, 0xffffff, 100, Color.Lime, true, style);
            using (var square = compose())
                Assert(square.GetPixel(14, 42).G == 0 && square.GetPixel(34, 50).R == 255 &&
                    new[] { 10, 30, 64, 82, 102 }.All(y => square.GetPixel(20, y).G == 255),
                    "white on black only behind current original, excluding neighbours and translation");
            Assert(Overlay.OpacityIndex(60) == 2 && Overlay.OpacityIndex(null) == 0 && Overlay.OpacityIndex(33) == 0,
                "legacy opacity remains readable and absent background defaults to full");
            foreach (int fg in Overlay.TextOpacities)
                foreach (int bg in Overlay.TextOpacities)
                {
                    style.BackOpacity = bg;
                    using (var pair = LyricsFrame.Compose(frame, frame.Size, 1, false, 0xffffff, fg, Color.Lime, true, style))
                        Assert(Math.Abs(pair.GetPixel(34, 50).R - 255 * fg / 100) <= 1 &&
                            Math.Abs(pair.GetPixel(20, 50).G - (255 - 255 * bg / 100)) <= 1 &&
                            pair.GetPixel(20, 30).G == 255, "independent opacity " + fg + "/" + bg);
                }
            style.BackOpacity = 100;
            style.Rounded = true;
            var wave = new Rectangle(0, 0, 128, 40);
            Assert(LyricsFrame.WaveCoverage(wave, 16, 1, 0) != LyricsFrame.WaveCoverage(wave, 16, 1, 128) &&
                LyricsFrame.WaveCoverage(wave, 16, 1, 0) == LyricsFrame.WaveCoverage(wave, 16, 1, 256) &&
                LyricsFrame.WaveCoverage(wave, 16, 6, 0) == 255, "wave loops at the transition boundary and preserves the interior");
            using (var rounded = compose())
                Assert(rounded.GetPixel(14, 42).G > 200 && rounded.GetPixel(20, 50).G == 0, "rounded corner is optional");
            style.Background = false;
            style.Stroke = true;
            style.Text = new CaptionInk(0x252525);
            using (var outline = compose())
                Assert(outline.GetPixel(29, 50).R > 200 && outline.GetPixel(34, 50).R == 37 &&
                    outline.GetPixel(20, 50).G == 255, "dark text with a light outline and transparent surroundings");
            style.Text = new CaptionInk(0);
            style.NoShadow = false;
            Assert(style.HideShadow && frame.GetPixel(34, 50).R == 255, "black suppresses shadow without altering the source mask");
        }
    }

    private static void CheckShortcuts()
    {
        var registered = new Dictionary<int, int>();
        bool hooked = false, hookAllowed = true;
        var map = new ShortcutMap((id, value) =>
        {
            if (value == 0x371 || registered.ContainsValue(value)) return false;
            registered.Add(id, value);
            return true;
        }, id => registered.Remove(id), enable =>
        {
            if (enable && !hookAllowed) return false;
            hooked = enable;
            return true;
        });
        var area = new Rectangle(-20, 10, 60, 44);
        var point = new Point(0, 20);
        Assert(map.Start() == "" && registered.Count == 6 && hooked && map.MouseKey == 4 &&
            map[ShortcutMap.Lock] == 0 && map[1] == 0x34c, "legacy defaults and no implicit lock shortcut");
        Assert(ShortcutMap.Matches(4, 0x207, 0, false) && ShortcutMap.Matches(4, 0x208, 0, true) &&
            map.CanPress(point, area, () => false) && !map.CanPress(point, area, () => true) &&
            !map.CanPress(Point.Empty, area, () => false), "pass fullscreen and outside clicks; accept only lyrics hit");
        Assert(!map.GameMode && map[ShortcutMap.Game] == 0 && map.Change(ShortcutMap.Game, 0x377) == null &&
            map.ActionFor(9) == ShortcutMap.Game && map.SetGameMode(true) && !hooked && !map.CanPress(point, area, () => false),
            "windowed game mode releases mouse input and keeps its toggle shortcut");
        Assert(map.Change(ShortcutMap.Edit, 5) == null && !hooked && map.Change(ShortcutMap.Edit, 0x378) == null &&
            registered.ContainsValue(0x378) && map.Change(ShortcutMap.Edit, 4) == null && !registered.ContainsValue(0x378) &&
            !hooked, "game mode suspends side and middle buttons but permits keyboard placement");
        Assert(map.SetGameMode(false) && hooked && map.CanPress(point, area, () => false) &&
            !map.CanPress(point, area, () => true) && map.Change(ShortcutMap.Game, 0) == null,
            "turning game mode off preserves full-screen protection");
        Assert(map.Change(1, 0x371) != null && map.ActionFor(1) == 1 && registered[1] == 0x34c &&
            map.Change(1, map[2]) != null, "conflicting and duplicate shortcuts leave old key registered");
        Assert(map.Change(1, 0x372) == null && map.ActionFor(1) == 0 && map.ActionFor(ShortcutMap.Game + 1) == 1 &&
            !registered.ContainsValue(0x34c), "new registration replaces old and ignores stale messages");
        Assert(map.Change(ShortcutMap.Edit, 0) == null && !hooked && !map.CanPress(point, area, () => false),
            "disabled mouse binding removes global hook");
        Assert(map.Change(ShortcutMap.Edit, 0x374) == null && !hooked &&
            registered.ContainsValue(0x374), "edit action can use keyboard alone");
        hookAllowed = false;
        Assert(map.Change(ShortcutMap.Edit, 4) != null && registered.ContainsValue(0x374),
            "failed mouse hook preserves keyboard binding");
        hookAllowed = true;
        Assert(map.Change(ShortcutMap.Edit, 5) == null && hooked && !registered.ContainsValue(0x374) &&
            ShortcutMap.Matches(5, 0x20b, 1, false) && !ShortcutMap.Matches(5, 0x20b, 2, false) &&
            ShortcutMap.Matches(6, 0x20c, 2, true), "side buttons match their own down and up events");
        Assert(map.Change(ShortcutMap.Lock, 0x375) == null && map.SetLocked(true) && !hooked &&
            !map.CanPress(point, area, () => false) && map.ActionFor(3) == 3 && map.ActionFor(8) == 8,
            "edit lock releases mouse without blocking playback or unlock");
        Assert(map.Change(ShortcutMap.Edit, 4) == null && !hooked && map.Change(6, 0) == null,
            "rebinding while locked keeps the hook off");
        string path = @"Software\SpotifyLyricsOverlay-Tests-" + Guid.NewGuid().ToString("N");
        try
        {
            map.SetGameMode(true);
            using (var root = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(path))
            {
                map.Save(root);
                UiTheme.Load(root);
                Assert(UiTheme.Blur == 1, "missing blur defaults to standard");
                root.SetValue("GlassBlur", 40);
                UiTheme.Load(root);
                Assert(UiTheme.Blur == 1, "invalid blur defaults to standard");
                UiTheme.Blur = 3;
                UiTheme.Rgb = 0x7c797a;
                UiTheme.Opacity = 40;
                UiTheme.Save(root);
                UiTheme.Rgb = 0;
                UiTheme.Opacity = 100;
                UiTheme.Blur = 0;
                UiTheme.Load(root);
                Assert(UiTheme.Blur == 3, "restore glass blur separately");
                UiTheme.Blur = 1;
                Assert(UiTheme.Rgb == 0x7c797a && UiTheme.Opacity == 40, "restore custom accent and acrylic tint");
                UiTheme.Rgb = UiTheme.Colors[0];
                UiTheme.Opacity = 75;
            }
            var restored = new ShortcutMap((id, value) => true, id => { }, on => { hooked = on; return true; });
            using (var root = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(path)) restored.Load(root);
            Assert(restored.Start() == "" && restored.Locked && !hooked && restored[1] == 0x372 && restored[6] == 0 &&
                restored[8] == 0x375, "restore remapped keys, disabled action and edit lock from registry");
            Assert(restored.GameMode && restored.SetLocked(false) && !hooked && restored.SetLocked(true) &&
                restored.SetGameMode(false) && !hooked, "restart preserves game mode independently of edit lock");
            Assert(restored.SetLocked(false) && hooked && restored.CanPress(point, area, () => false),
                "unlock restores mouse editing after restart");
            restored.Stop();
        }
        finally { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(path, false); }
        map.Stop();
        Assert(!hooked && registered.Count == 0, "release all shortcut registrations");
    }

#if ISOLATED_TESTS
    private static void CheckGameHotkeyWindow()
    {
        var source = new SyncedLyrics((song, token) => null, key => null);
        source.StopReading();
        using (var overlay = new Overlay(new IntPtr(1), new string[0], source))
        using (var peer = new System.Windows.Forms.Form())
        {
            var map = overlay.Shortcuts;
            for (int i = 1; i <= ShortcutMap.Game; i++) map.Change(i, 0);
            int calls = 0, last = -1;
            var pending = new TaskCompletionSource<bool>();
            overlay.TestMediaCommand = command =>
            {
                calls++;
                last = command;
                return calls == 1 ? pending.Task : Task.FromResult(command != SyncedLyrics.PreviousTrack);
            };
            Func<bool> free = () =>
            {
                bool ok = Native.RegisterHotKey(peer.Handle, 81, 0x4007, 0x86);
                if (ok) Native.UnregisterHotKey(peer.Handle, 81);
                return ok;
            };
            IntPtr old = overlay.Handle;
            Assert(free() && map.Change(4, 0x786) == null && map.Change(2, 0x785) == null &&
                map.Start() == "" && !free(), "custom media shortcuts registered");
            try
            {
                map.SetDetection(false, true);
                map.UpdateForeground("FixtureGame", true);
                Assert(map.GameMode && !free(), "game mode keeps next track registered");
                typeof(System.Windows.Forms.Control).GetMethod("RecreateHandle",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Invoke(overlay, null);
                Assert(old != overlay.Handle && !free() && map.ActionFor(4) == 4, "replacement HWND owns the custom shortcut");
                Action<int, int> press = (id, vk) => SendMessage(overlay.Handle, 0x0312, new IntPtr(id), new IntPtr((vk << 16) | 7));
                press(4, 0x86);
                Assert(calls == 1 && last == SyncedLyrics.NextTrack && overlay.LastMediaHotkey.Contains("等待"), "game WM_HOTKEY next");
                press(2, 0x85);
                Assert(calls == 2 && last == SyncedLyrics.PreviousTrack && overlay.LastMediaHotkey.Contains("未確認"), "report unconfirmed skip");
                pending.SetResult(true);
                System.Windows.Forms.Application.DoEvents();
                Assert(overlay.LastMediaHotkey.Contains("未確認"), "late response cannot mask a later error");
                map.UpdateForeground("other", false);
                press(4, 0x86);
                Assert(!map.GameMode && calls == 3 && overlay.LastMediaHotkey.Contains("已接受"), "desktop WM_HOTKEY next");
                map.Change(4, 0);
                press(4, 0x86);
                Assert(free() && calls == 3, "disabled shortcut stays inactive");
            }
            finally { map.Stop(); }
        }
    }
#endif

    private static void CheckNativeShortcut()
    {
        // Reserve F23 on a different window, then attempt to replace F24 with it.
        using (var owner = new System.Windows.Forms.Form())
        using (var peer = new System.Windows.Forms.Form())
        {
            var map = new ShortcutMap((id, value) =>
                Native.RegisterHotKey(owner.Handle, id, 0x4000u | (uint)(value >> 8), (uint)(value & 255)),
                id => Native.UnregisterHotKey(owner.Handle, id), enable => false);
            for (int i = 1; i <= ShortcutMap.Game; i++) map.Change(i, 0);
            map.Start();
            const uint mods = 0x4003;
            try
            {
                Assert(Native.RegisterHotKey(peer.Handle, 101, mods, 0x86), "Windows test owns Ctrl Alt F23");
                Assert(map.Change(1, 0x387) == null && map.Change(1, 0x386) != null &&
                    !Native.RegisterHotKey(peer.Handle, 102, mods, 0x87), "Windows rejects occupied key and retains previous registration");
                Assert(map.Change(1, 0x385) == null && Native.RegisterHotKey(peer.Handle, 102, mods, 0x87),
                    "Windows releases old key on successful replacement");
            }
            finally
            {
                map.Stop();
                Native.UnregisterHotKey(peer.Handle, 101);
                Native.UnregisterHotKey(peer.Handle, 102);
            }
        }
    }

    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr target, int x, int y, int width, int height, IntPtr source, int sourceX, int sourceY, int operation);

    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    private static extern bool GdiFlush();

    // Reads the window's own pixels: a screenshot can look right while alpha is zero.
    private static void CheckOpaque(System.Windows.Forms.Control control, string label)
    {
        int width = control.ClientSize.Width, height = control.ClientSize.Height, clear = 0, bright = 0;
        using (var g = Graphics.FromHwnd(control.Handle))
        {
            IntPtr source = g.GetHdc(), pixels, memory = Native.CreateCompatibleDC(source);
            var header = new Native.BitmapHeader { Size = 40, Width = width, Height = -height, Planes = 1, BitsPerPixel = 32 };
            IntPtr dib = Native.CreateDIBSection(source, ref header, 0, out pixels, IntPtr.Zero, 0);
            IntPtr previous = Native.SelectObject(memory, dib);
            try
            {
                Assert(BitBlt(memory, 0, 0, width, height, source, 0, 0, 0x00CC0020), "read " + label);
                GdiFlush(); // Complete the GDI copy before reading DIB memory.
                for (int i = 0; i < width * height; i++)
                {
                    var color = Color.FromArgb(System.Runtime.InteropServices.Marshal.ReadInt32(pixels, i * 4));
                    if (color.A != 255) clear++;
                    if (color.G > 120) bright++;
                }
            }
            finally
            {
                Native.SelectObject(memory, previous);
                Native.DeleteObject(dib);
                Native.DeleteDC(memory);
                g.ReleaseHdc(source);
            }
        }
        Assert(clear == 0 && bright > 0, label + " must be opaque on glass; non-opaque=" + clear + " bright=" + bright + " visible=" + control.Visible + " size=" + control.ClientSize);
    }

    private static void CheckSettingsWindow()
    {
        CheckShortcuts();
        CheckCaptionStyle();
        Assert(SettingsGlass.Supported(17134, false, false, true) && SettingsGlass.Supported(22621, false, false, true) &&
            !SettingsGlass.Supported(17133, false, false, true) && !SettingsGlass.Supported(22621, true, false, true) &&
            !SettingsGlass.Supported(22621, false, true, true) && !SettingsGlass.Supported(22621, false, false, false),
            "acrylic eligibility excludes older Windows, remote sessions, high contrast and disabled composition");
        Assert(SettingsGlass.Material(SettingsWindow.Surface).A == 0 && SettingsGlass.Material(SettingsWindow.Ink).A == 255 &&
            SettingsGlass.Material(SettingsWindow.Accent).A == 255 &&
            SettingsGlass.Material(SettingsWindow.Side).A > SettingsGlass.Material(SettingsWindow.CardColor).A,
            "glass separates the sidebar and cards while leaving text and accents opaque");
        foreach (int dpi in new[] { 96, 120, 144, 192 })
        {
            using (var sample = new Bitmap(150, 54, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
            using (var font = new Font(SettingsWindow.FontName, 10.5f, FontStyle.Bold))
            {
                sample.SetResolution(dpi, dpi);
                using (var g = Graphics.FromImage(sample))
                    SettingsGlass.DrawInk(g, "關閉", font, new Rectangle(0, 0, 150, 54), Color.White,
                        System.Windows.Forms.TextFormatFlags.HorizontalCenter | System.Windows.Forms.TextFormatFlags.VerticalCenter);
                int edges = 0, solid = 0, fringe = 0;
                for (int y = 0; y < sample.Height; y++)
                    for (int x = 0; x < sample.Width; x++)
                    {
                        Color pixel = sample.GetPixel(x, y);
                        if (pixel.A > 245) solid++;
                        if (pixel.A > 8 && pixel.A < 245) edges++;
                        if (pixel.R != pixel.G || pixel.G != pixel.B) fringe++;
                    }
                Assert(edges > 0 && solid > 0 && fringe == 0, "grayscale glyph edges at DPI " + dpi);
            }
        }
        using (var mask = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
        {
            using (var g = Graphics.FromImage(mask)) g.FillRectangle(Brushes.White, 8, 8, 16, 16);
            using (var shade = SettingsGlass.SoftShade(mask))
                Assert(shade.GetPixel(16, 16).A == 64 && shade.GetPixel(7, 16).A > shade.GetPixel(6, 16).A &&
                    shade.GetPixel(6, 16).A > 0 && shade.GetPixel(4, 16).A == 0, "soft low-alpha text shadow fades out");
        }
        RunWindowsForms(async delegate
        {
            var source = new SyncedLyrics((track, token) => null, key => null);
            using (var overlay = new Overlay(new IntPtr(1), new string[0], source))
            {
                CheckNativeShortcut();
#if ISOLATED_TESTS
                CheckGameHotkeyWindow();
#endif
                var window = overlay.OpenSettings();
                await System.Threading.Tasks.Task.Delay(30);
                Assert(window.Visible && window.BackColor == SettingsWindow.Surface && overlay.OpenSettings() == window,
                    "one dark settings window, brought back instead of opened twice");
                for (int i = 0; i < SettingsWindow.Categories.Length; i++)
                {
                    window.ShowCategory(i);
                    Assert(window.CurrentCategory == i && Descendants(window.Content).OfType<SettingsWindow.Row>().Any(),
                        "the " + SettingsWindow.Categories[i] + " page has rows");
                }
                window.ShowCategory(0);
                var scrollbar = window.Content.Controls.OfType<SettingsWindow.ThinScrollBar>().Single();
                window.ScrollTo(100000);
                int bottom = window.ScrollOffset;
                Assert(scrollbar.Visible && bottom > 0 && window.Content.Controls.OfType<SettingsWindow.Card>().Last().Bottom <= window.Content.ClientSize.Height,
                    "a long page scrolls with the thin dark scrollbar down to its last card");
                window.ScrollTo(-5);
                Assert(window.ScrollOffset == 0, "scrolling stops at the top");
                window.ScrollTo(200);
                window.ShowCategory(5);
                Assert(window.ScrollOffset == 0, "a new page starts at the top");
                window.ShowCategory(0);
                Assert(!Descendants(window.Content).OfType<System.Windows.Forms.TextBox>().Any() &&
                    Descendants(window).OfType<System.Windows.Forms.TextBox>().Single().BorderStyle == System.Windows.Forms.BorderStyle.None,
                    "the search box has no light border");
                var sizes = Descendants(window.Content).OfType<SettingsWindow.Segmented>().Single(s => s.Options.Contains("小"));
                foreach (int rows in new[] { 1, 3, 5 })
                {
                    source.RowCount = rows;
                    sizes.Choose(0);
                    int small = PreviewExtent(overlay);
                    sizes.Choose(1);
                    int medium = PreviewExtent(overlay);
                    sizes.Choose(2);
                    int large = PreviewExtent(overlay);
                    Assert(small > 0 && small < medium && medium < large, "preview grows across all font sizes for " + rows + " rows");
                }
                sizes.Choose(0);
                int miniSmall = PreviewExtent(overlay, true);
                sizes.Choose(1);
                int miniMedium = PreviewExtent(overlay, true);
                sizes.Choose(2);
                Assert(miniSmall > 0 && miniSmall < miniMedium && miniMedium < PreviewExtent(overlay, true) && source.RowCount == 5,
                    "miniature preview responds to all three sizes without changing the playback layout");
                var cards = window.Content.Controls.OfType<SettingsWindow.Card>().OrderBy(c => c.Top).ToArray();
                Assert(cards.Length == 1 && cards[0].Top - window.Content.Controls.OfType<SettingsWindow.PreviewBox>().Single().Bottom == 12 &&
                    cards.All(c => c.Padding.All == 16 && c.Radius == 12 && c.Rows.All(r => r.Control.Right == r.ClientSize.Width)),
                    "appearance cards share 16px padding, 12px gap and aligned controls");
                var picker = Descendants(window.Content).OfType<SettingsWindow.ThemePicker>().Single();
                foreach (int rgb in UiTheme.Colors)
                {
                    picker.Choose(rgb);
                    Assert((SettingsWindow.Accent.ToArgb() & 0xffffff) == rgb, "accent preset " + rgb);
                }
                picker.Choose(UiTheme.Colors[0]);
                var glass = (SettingsWindow.Segmented)cards[0].Rows.Single(r => r.Title == "毛玻璃透明度").Control;
                for (int level = 0; level < UiTheme.Levels.Length; level++)
                {
                    glass.Choose(level);
                    Assert(SettingsGlass.Gradient >> 24 == new[] { 255, 204, 191, 153, 102 }[level],
                        "acrylic tint alpha " + UiTheme.Levels[level]);
                }
                glass.Choose(2);
                var blurSelector = (SettingsWindow.Segmented)cards[0].Rows.Single(r => r.Title == "毛玻璃模糊度").Control;
                Assert(blurSelector.Enabled == window.BlurActive && blurSelector.Options.Length == 4, "four settings blur choices");
                for (int b = 0; b < 4; b++)
                {
                    blurSelector.Choose(b);
                    Assert(UiTheme.Blur == (window.BlurActive ? b : 1) && UiTheme.Opacity == 75, "independent blur " + b);
                }
                blurSelector.Choose(1);
                var caption = Descendants(window).OfType<SettingsWindow.GlassTitle>().Single();
                Assert(window.ControlBox && window.MaximizeBox && window.MinimizeBox &&
                    window.HasSystemCaption != caption.Visible && caption.Visible == window.GlassActive &&
                    window.Content.Top == (caption.Visible ? caption.Height : 0), "exactly one settings caption");
                int inset = window.PointToScreen(Point.Empty).Y - window.Top;
                Assert(!caption.Visible || (inset == 0 && caption.PointToScreen(Point.Empty).Y == window.Top),
                    "acrylic caption reaches the window top, inset " + inset);
                Func<int, int, int> captionHit = (x, y) =>
                {
                    var screen = caption.PointToScreen(new Point(x, y));
                    return SendMessage(window.Handle, 0x84, IntPtr.Zero,
                        new IntPtr((screen.X & 65535) | (screen.Y << 16))).ToInt32();
                };
                if (caption.Visible)
                {
                    Assert(captionHit(1, 1) == 13 && captionHit(caption.Width / 2, 1) == 12 &&
                        captionHit(caption.Width - 2, 1) == 14, "acrylic top edge and corners resize");
                    Assert(captionHit(caption.Width - 12, caption.Height / 2) == 1, "close button stays clickable");
                    if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true")
                    {
                        window.Refresh();
                        await System.Threading.Tasks.Task.Delay(350);
                        using (var captionSample = new Bitmap(32, 16))
                        {
                            using (var graphics = Graphics.FromImage(captionSample))
                                graphics.CopyFromScreen(window.Left + window.Width / 2, window.Top, 0, 0, captionSample.Size);
                            int darkest = 255;
                            for (int y = 2; y < 7; y++)
                                darkest = Math.Min(darkest, (int)Enumerable.Range(0, captionSample.Width).Average(x => captionSample.GetPixel(x, y).G));
                            Console.WriteLine("Caption top rows 2-6 min green {0}, row 15 green {1}", darkest, captionSample.GetPixel(16, 15).G);
                            Assert(darkest > 0, "no solid black strip above the caption");
                        }
                    }
                }
                Assert(cards[0].Rows.Select(r => r.Title).SkipWhile(t => t != "背景底色").Take(4)
                    .SequenceEqual(new[] { "背景底色", "底色形狀", "底色透明度", "歌詞透明度" }), "group background settings");
                foreach (string option in new[] { "字幕描邊", "背景底色" })
                {
                    var pair = (SettingsWindow.ButtonPair)cards[0].Rows.Single(r => r.Title == option).Control;
                    var capsule = (SettingsWindow.ToggleSwitch)pair.First;
                    bool before = capsule.On;
                    capsule.Flip();
                    Assert(capsule.On != before && capsule.On == (option == "字幕描邊" ? overlay.Caption.Stroke : overlay.Caption.Background)
                        && pair.Second.Enabled && capsule.Size == new Size(52, 28), "capsule plus custom colour " + option);
                    capsule.Flip();
                }
                var swatches = Descendants(window.Content).OfType<SettingsWindow.SwatchPicker>().Single();
                swatches.Choose(3);
                var opacity = (SettingsWindow.Segmented)cards[0].Rows.Single(r => r.Title == "歌詞透明度").Control;
                var plate = (SettingsWindow.Segmented)cards[0].Rows.Single(r => r.Title == "底色透明度").Control;
                plate.Choose(2);
                opacity.Choose(3);
                Assert(overlay.TextColorIndex == 3 && Overlay.TextOpacities[overlay.TextOpacityIndex] == 40 &&
                    swatches.Selected == 3 && opacity.Selected == 3 && plate.Selected == 2 && overlay.BackOpacityIndex == 2, "choices in the window change the overlay at once");
                Assert(Descendants(window.Content).OfType<SettingsWindow.PreviewBox>().Count() == 1, "the appearance page shows a preview");
                Assert(window.RestoreAppearance(false) && overlay.TextOpacityIndex != 3 &&
                    window.RestoreAppearance(true) && overlay.TextOpacityIndex == 3, "undo/redo appearance");
                window.ShowCategory(2);
                var browsers = Descendants(window.Content).OfType<SettingsWindow.Row>().Single(r => r.Title == "讀取瀏覽器播放");
                ((SettingsWindow.ToggleSwitch)browsers.Control).Flip();
                Assert(source.IncludeBrowsers && ((SettingsWindow.ToggleSwitch)browsers.Control).On, "switches change the setting");
                window.ShowCategory(1);
                var catalogs = Descendants(window.Content).OfType<SettingsWindow.Segmented>().First();
                Assert(catalogs.Options.SequenceEqual(new[] { "自動", "LRCLIB", "網易雲", "QQ", "酷狗" }), "catalog names stay short in the window");
                window.ShowCategory(5);
                Assert(Descendants(window.Content).OfType<SettingsWindow.Row>().Count(r => r.Control is SettingsWindow.FlatButton) == 9,
                    "shortcut page provides nine editable actions");
                foreach (int menuDpi in new[] { 96, 120, 144, 192, 96 })
                {
                    var fullMenu = overlay.MenuView;
                    fullMenu.ApplyScale(menuDpi);
                    fullMenu.PerformLayout();
                    int previousBottom = 0;
                    foreach (System.Windows.Forms.ToolStripItem item in fullMenu.Items)
                    {
                        Assert(item.Bounds.Top >= previousBottom && item.Bounds.Bottom <= fullMenu.Height,
                            "populated tray at " + menuDpi + " DPI fits " + item.Text + " " + item.Bounds + " in " + fullMenu.Size);
                        previousBottom = item.Bounds.Bottom;
                    }
                }
                for (int action = 1; action <= ShortcutMap.Game; action++)
                    using (var sheet = new ShortcutDialog(overlay, action))
                    {
                        sheet.Show();
                        Assert(sheet.Visible && sheet.Text.EndsWith(ShortcutMap.Titles[action]) &&
                            (SettingsGlass.Available() || !sheet.GlassEnabled), "shortcut dialog fallback " + action);
                        sheet.Close();
                    }
                using (var editor = new ShortcutDialog(overlay, ShortcutMap.Edit))
                {
                    editor.Show();
                    var keys = Descendants(editor).OfType<System.Windows.Forms.ComboBox>().Single();
                    Assert(keys.SelectedItem.ToString() == "在歌詞上按中鍵" && keys.Items.Contains("F8") &&
                        keys.Items.Contains("在歌詞上按側鍵 1"), "editor offers mouse and keyboard options");
                    editor.Close();
                }
                overlay.ChangeShortcut(1, 0x375);
                Assert(HelpDialog.Sections(overlay.Shortcuts).First().Contains("Ctrl + Alt + F6"),
                    "help reads current shortcuts");
                overlay.MenuView.LockEdit.PerformClick();
                Assert(overlay.Shortcuts.Locked && overlay.MenuView.LockEdit.Checked && !overlay.MenuView.MoveLyrics.Enabled &&
                    overlay.Shortcuts[3] == 0x320, "tray locks only editing and keeps playback shortcut");
                window.ShowCategory(3);
                Assert(!Descendants(window.Content).OfType<SettingsWindow.Row>().Single(r => r.Title == "移動／調整大小").Control.Enabled,
                    "settings also disable placement when locked");
                overlay.MenuView.LockEdit.PerformClick();
                Assert(overlay.MenuView.MoveLyrics.Enabled && !overlay.Shortcuts.Locked, "tray unlock restores placement");
                overlay.MenuView.GameMode.PerformClick();
                Assert(overlay.Shortcuts.GameMode && overlay.MenuView.GameMode.Checked && overlay.MenuView.MoveLyrics.Enabled,
                    "tray game mode preserves manual placement");
                window.ShowCategory(3);
                ((SettingsWindow.ToggleSwitch)Descendants(window.Content).OfType<SettingsWindow.Row>().Single(r => r.Title == "遊戲模式").Control).Flip();
                Assert(!overlay.MenuView.GameMode.Checked, "settings game toggle refreshes the tray");
                window.ShowSearch("毛玻璃");
                Assert(Descendants(window.Content).OfType<SettingsWindow.Row>().Select(r => r.Title)
                    .SequenceEqual(new[] { "毛玻璃透明度", "毛玻璃模糊度" }), "opacity and blur without manual glass switch");
                var field = Descendants(window).OfType<SettingsWindow.SearchField>().Single();
                var strip = (SettingsWindow.RoundPanel)field.Parent;
                Assert(strip.Fill == SettingsWindow.Field && strip.BackColor == SettingsWindow.Field &&
                    strip.Border == Color.Empty && strip.Controls.Cast<System.Windows.Forms.Control>().All(c => c.BackColor == SettingsWindow.Field) &&
                    SettingsGlass.Material(SettingsWindow.Field).A == 255 &&
                    field.BorderStyle == System.Windows.Forms.BorderStyle.None, "search field and lens share a borderless opaque background");
                Assert(SettingsWindow.Muted.GetBrightness() >= 0.72f &&
                    SettingsWindow.Muted.GetBrightness() < SettingsWindow.Ink.GetBrightness(),
                    "secondary text stays legible and distinct from headings");
                Assert(SettingsWindow.SearchField.Cue == Color.FromArgb(220, 222, 228) &&
                    SettingsWindow.SearchField.Cue.GetBrightness() > SettingsWindow.Muted.GetBrightness() &&
                    field.TextLength == 0, "brighter hint is separate from search input");
                field.Text = "透明度";
                var opacityRows = Descendants(window.Content).OfType<SettingsWindow.Row>().ToArray();
                Assert(opacityRows.Select(r => r.Title).SequenceEqual(new[] { "底色透明度", "歌詞透明度", "毛玻璃透明度",
                    "拼音不透明度", "譯文不透明度", "小卡背景透明度" }), "opacity search follows settings order");
                Assert(opacityRows.All(r => r.Visible && r.Control.Visible) && opacityRows.Last().Control is SettingsWindow.CardScaleSlider,
                    "opacity results expose all six controls including card slider");
                if (window.GlassActive)
                {
                    // Let the parent finish layout after the shortcut dialog closes.
                    // Read both the unfocused field and the active native edit surface.
                    await Task.Delay(80);
                    window.Refresh();
                    field.Update();
                    CheckOpaque(field, "painted search text");
                    field.Focus();
                    SendMessage(field.Handle, 0x0102, new IntPtr('A'), IntPtr.Zero); // drawn without WM_PAINT
                    CheckOpaque(field, "typed search text");
                }
                field.Clear();
                using (var toggle = new SettingsWindow.ToggleSwitch(false, on => on))
                using (var pixels = new Bitmap(52, 28))
                {
                    toggle.Size = toggle.PreferredSize;
                    toggle.DrawToBitmap(pixels, toggle.ClientRectangle);
                    Assert(toggle.Size == pixels.Size && pixels.GetPixel(14, 14).R == 0 && pixels.GetPixel(38, 14).R == 199,
                        "off toggle has black left knob on light gray track");
                    toggle.Flip();
                    toggle.DrawToBitmap(pixels, toggle.ClientRectangle);
                    Assert(pixels.GetPixel(14, 14).G == 215 && pixels.GetPixel(38, 14).R == 0,
                        "on toggle has black right knob on green track");
                }
                foreach (string title in new[] { "自訂字幕顏色", "描邊色", "背景底色" })
                    using (var dialog = new InkDialog(title, new CaptionInk(0xffffff)))
                    {
                        dialog.Show();
                        Assert(dialog.GetType().BaseType == typeof(System.Windows.Forms.Form) && dialog.BackColor.A == 255,
                            "opaque editor for native text");
                        var controls = Descendants(dialog).ToList();
                        var boxes = controls.OfType<System.Windows.Forms.TextBox>().ToArray();
                        boxes[0].Text = "#7C797A";
                        Assert(dialog.Value.Left == 0x7c797a && dialog.Value.Right == 0x7c797a &&
                            controls.Count(c => c.Text == "選色…") == 2 && controls.All(c => !c.Text.Contains("取色")),
                            "HEX and two palette buttons without screen sampling for " + title);
                        var gradient = controls.OfType<SettingsWindow.ToggleSwitch>().Single();
                        Assert(!boxes[1].Enabled && !gradient.On, "single colour disables the endpoint");
                        gradient.Flip();
                        Assert(boxes[1].Enabled && gradient.On, "gradient switch enables the endpoint");
                        boxes[1].Text = "#252525";
                        Assert(dialog.Value.Left == 0x7c797a && dialog.Value.Right == 0x252525, "independent gradient endpoints " + title);
                        dialog.Close();
                    }
                window.ShowSearch("顏色");
                Assert(Descendants(window.Content).OfType<SettingsWindow.Row>().Select(r => r.Title).SequenceEqual(new[] { "字幕顏色", "拼音顏色", "譯文顏色" }),
                    "searching finds settings by name");
                window.ShowSearch("翻譯");
                Assert(Descendants(window.Content).OfType<SettingsWindow.Row>().Any(r => r.Title == "繁中翻譯"), "searching also matches choices and hints");
                var drag = new Point(window.Left + window.Width / 2, window.PointToScreen(Point.Empty).Y +
                    (caption.Visible ? caption.Height / 2 : -System.Windows.Forms.SystemInformation.CaptionHeight / 2));
                Assert(SendMessage(window.Handle, 0x84, IntPtr.Zero, new IntPtr((drag.X & 65535) | (drag.Y << 16))).ToInt32() == 2,
                    "settings caption accepts dragging");
                Action<int> command = code => SendMessage(window.Handle, 0x112, new IntPtr(code), IntPtr.Zero);
                Action<int, int> click = (button, system) =>
                {
                    if (caption.Visible) caption.InvokeAt(new Point(caption.Width - (2 * button + 1) *
                        (caption.Height * 4 / 3) / 2, caption.Height / 2));
                    else command(system);
                };
                var surface = System.Windows.Forms.Application.OpenForms.OfType<SettingsBlur>().SingleOrDefault();
                Func<bool> aligned = () => surface == null || (surface.Visible && !surface.IsDisposed &&
                    surface.Bounds == window.RectangleToScreen(window.ClientRectangle));
                Assert(window.BlurActive == (surface != null) && aligned(), "settings blur surface follows the client area");
                if (surface != null)
                {
                    var original = window.Bounds;
                    window.Bounds = new Rectangle(original.Left + 12, original.Top + 8, original.Width - 42, original.Height - 32);
                    Assert(aligned(), "settings blur follows moving and resizing");
                    window.Bounds = original;
                }
                click(1, 0xf030);
                Assert(aligned(), "settings blur follows maximize");
                Assert(window.WindowState == System.Windows.Forms.FormWindowState.Maximized, "caption maximize");
                Assert(window.HasSystemCaption != caption.Visible, "maximize preserves exactly one caption");
                Assert(!caption.Visible || captionHit(caption.Width / 2, 1) == 2, "maximized caption has no resize zone");
                click(1, 0xf120);
                Assert(window.WindowState == System.Windows.Forms.FormWindowState.Normal, "caption restore");
                Assert(!caption.Visible || (caption.PointToScreen(Point.Empty).Y == window.Top &&
                    captionHit(caption.Width / 2, 1) == 12), "restored caption is flush and resizable");
                click(2, 0xf020);
                Assert(window.WindowState == System.Windows.Forms.FormWindowState.Minimized, "caption minimize");
                Assert(surface == null || !surface.Visible, "minimize hides settings blur");
                command(0xf120);
                Assert(aligned(), "settings blur restored with window");
                click(0, 0xf060);
                Assert(window.IsDisposed, "caption close");
                Assert(surface == null || surface.IsDisposed, "closing settings releases the blur surface");
                await System.Threading.Tasks.Task.Delay(10);
                overlay.MenuView.Settings.PerformClick();
                Assert(overlay.OpenSettings() != window, "the tray opens a fresh window after the old one closed");
                var reopenedSettings = overlay.OpenSettings();
                Assert(surface == null || reopenedSettings.BlurActive, "settings blur can reopen on the same UI thread");
                if (reopenedSettings.BlurActive)
                {
                    var lost = System.Windows.Forms.Application.OpenForms.OfType<SettingsBlur>().Single();
                    lost.Dispose();
                    reopenedSettings.Left += 4;
                    reopenedSettings.ShowSearch("模糊度");
                    var choice = Descendants(reopenedSettings.Content).OfType<SettingsWindow.Segmented>().Single();
                    Assert(!reopenedSettings.BlurActive && !choice.Enabled && reopenedSettings.Visible,
                        "lost blur surface falls back without a dead selector");
                }
                reopenedSettings.Close();
                overlay.Close();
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

        Assert(SyncedLyrics.AllowedPlayer(1, null, 0, "spotify") &&
            !SyncedLyrics.AllowedPlayer(1, null, 1, "youtube-music") &&
            SyncedLyrics.AllowedPlayer(2, null, 1, "youtube-music") &&
            !SyncedLyrics.AllowedPlayer(3, "a", 0, "b") && SyncedLyrics.AllowedPlayer(3, "a", 0, "a"),
            "explicit player filters also constrain commands");
        Assert(SyncedLyrics.ParseOrder("1234").SequenceEqual(new[] { 1, 2, 3, 4 }) &&
            SyncedLyrics.ParseOrder("1123").SequenceEqual(SyncedLyrics.AutomaticOrder), "validate source permutations");
        int requested = 0;
        SyncedLyrics.SelectLyrics(0, 0, id =>
        {
            if (requested == 0) requested = id;
            return null;
        }, SyncedLyrics.ParseOrder("3241"));
        Assert(requested == 3, "custom priority applies to automatic lookup");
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
