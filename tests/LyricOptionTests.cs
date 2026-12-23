using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal static partial class OverlayUpdateTests
{
    private static object Payload(object value)
    {
        var json = new JavaScriptSerializer();
        return json.DeserializeObject(json.Serialize(value));
    }

    private static string Encoded(string value)
    {
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
    }

    private static void CheckSourceAdapters()
    {
        const string original = "[00:01]Hello\n[00:05]World";
        const string translated = "[00:01.12]你好\n[00:03]錯位\n[00:05]世界";
        var track = Sample("Demo", 0, DateTimeOffset.UtcNow);
        var people = new[] { new { name = "Artist" } };
        var token = CancellationToken.None;
        int calls = 0;
        var netease = SyncedLyrics.ProviderLyrics(SyncedLyrics.NetEase, track, token, (url, ct, referer, body) =>
        {
            if (++calls == 1)
                return Payload(new { result = new { songs = new[] {
                    new { id = 1, name = "Demo", ar = people, dt = 175000 },
                    new { id = 2, name = "Demo", ar = people, dt = 180000 }
                } } });
            Assert(url.EndsWith("id=2"), "NetEase uses milliseconds and rejects a different recording");
            return Payload(new { lrc = new { lyric = original }, tlyric = new { lyric = translated } });
        });
        Assert(netease.Count == 2 && netease[0].Chinese == "你好" && netease[1].Chinese == "世界",
            "attach NetEase translations by time instead of ordinal");
        calls = 0;
        var qq = SyncedLyrics.ProviderLyrics(SyncedLyrics.QQMusic, track, token, (url, ct, referer, body) =>
        {
            if (++calls == 1)
                return Payload(new { req = new { data = new { body = new { song = new { list = new[] {
                    new { mid = "x", name = "Demo", singer = people, interval = 180 }
                } } } } } });
            return Payload(new { req = new { data = new { lyric = Encoded(original), trans = Encoded("[00:05]音乐") } } });
        });
        Assert(qq[0].Chinese == null && qq[1].Chinese == "音樂",
            "QQ lyrics decode and convert unambiguous characters to Traditional Chinese (" + qq[1].Chinese + ")");
        calls = 0;
        var kugou = SyncedLyrics.ProviderLyrics(SyncedLyrics.Kugou, track, token, (url, ct, referer, body) =>
        {
            if (++calls == 1) return Payload(new { data = new { info = new[] {
                new { songname = "Demo", singername = "Artist", hash = "test", duration = 180 }
            } } });
            if (calls == 2) return Payload(new { candidates = new[] { new { id = "2", accesskey = "fixture" } } });
            return Payload(new { content = Encoded(original) });
        });
        Assert(kugou.Count == 2 && kugou[1].Text == "World" && kugou[1].Chinese == null, "Kugou returns timed originals");
        var log = new List<int>();
        var choice = SyncedLyrics.SelectLyrics(0, SyncedLyrics.OriginalOnly, id =>
        {
            log.Add(id);
            if (id == SyncedLyrics.Lrclib) throw new WebException();
            return id == SyncedLyrics.NetEase ? null : qq;
        });
        Assert(choice == qq && log.SequenceEqual(new[] { 1, 2, 3 }), "a miss and an offline service allow the next provider");
        log.Clear();
        Assert(SyncedLyrics.SelectLyrics(SyncedLyrics.Kugou, SyncedLyrics.OnlineTranslation,
            id => { log.Add(id); return null; }) == null && log.SequenceEqual(new[] { 4 }),
            "manual selection confines requests to one catalog");
        Assert(SyncedLyrics.SelectLyrics(0, SyncedLyrics.ExistingTranslation, id =>
            id == SyncedLyrics.NetEase ? kugou : qq) == qq, "prefer an existing translation in automatic mode");
    }

    private static void CheckPhraseBoundaries()
    {
        // The recording has a slow, evenly spaced first verse. Text is synthetic.
        var slow = SyncedLyrics.Parse("[00:13.94]A\n[00:26.87]B\n[00:38.20]C\n[00:50.31]D\n[01:02.43]\n[01:02.51]E");
        Assert(SyncedLyrics.DisplayIndex(slow, 44.21, 210) == 2 && SyncedLyrics.DisplayIndex(slow, 50.309, 210) == 2 &&
            SyncedLyrics.DisplayIndex(slow, 50.31, 210) == 3, "keep a 12.11-second vocal through the next cue");
        Assert(SyncedLyrics.DisplayIndex(slow, 62.45, 210) == SyncedLyrics.Hidden, "keep an explicit break in a slow song");
        var verySlow = SyncedLyrics.Parse("[00:00]A\n[00:14]B\n[00:32]C\n[00:46]D");
        Assert(SyncedLyrics.DisplayIndex(verySlow, 31.9, 180) == 1,
            "a slow surrounding tempo supports longer lines");
        var joined = SyncedLyrics.Parse("[01:26.75]First first second\n[01:55.54]Next");
        var split = SyncedLyrics.Parse("[01:27.08]First first\n[01:34.02]second\n[01:55.73]Next");
        var corrected = SyncedLyrics.Refine(joined, split);
        Assert(corrected.Count == 3 && SyncedLyrics.DisplayIndex(corrected, 94.01, 302) == 0 &&
            SyncedLyrics.DisplayIndex(corrected, 94.02, 302) == 1 &&
            SyncedLyrics.DisplayIndex(corrected, 105, 302) == SyncedLyrics.Hidden,
            "recover the second phrase and preserve the following instrumental");
        split[0].Seconds = 88;
        Assert(SyncedLyrics.Refine(joined, split) == joined, "ignore a different performance of the same words");
        split[0].Seconds = 87.08;
        split[1].Text = "different";
        Assert(SyncedLyrics.Refine(joined, split) == joined, "do not borrow unrelated timings");
    }

    private static async Task CheckLanguageBatches()
    {
        var rows = SyncedLyrics.Parse("[00:01]Hello\n[00:02]朝の空\n[00:03]안녕하세요\n[00:05]Hello\n[00:06]World");
        foreach (var row in rows) row.Source = SyncedLyrics.Lrclib;
        rows[4].Chinese = "世界";
        var engine = new SyncedLyrics { Translation = SyncedLyrics.OnlineTranslation };
        var languages = new List<string>();
        await engine.TranslateMissing(rows, CancellationToken.None, (batch, token, language) =>
        {
            languages.Add(language);
            Assert(batch.Length == 1, "deduplicate repeated lines and skip existing translations");
            return new[] { language == "en" ? "哈囉" : language == "ja" ? "早晨的天空" : "你好" };
        });
        Assert(languages.SequenceEqual(new[] { "en", "ja", "ko" }) && rows[0].Chinese == rows[3].Chinese &&
            rows[1].Chinese == "早晨的天空" && rows[2].Chinese == "你好" && rows[4].Chinese == "世界",
            "route mixed-language lyrics back to each original timestamp");
        var local = SyncedLyrics.Parse("[00:00]Private");
        await engine.TranslateMissing(local, CancellationToken.None, delegate { throw new Exception("local upload"); });
        Assert(local[0].Chinese == null, "never send imported lyrics to a translator");
        var test = SyncedLyrics.Parse("[00:00]Hello\n[00:01]Again");
        foreach (var row in test) row.Source = SyncedLyrics.Kugou;
        await engine.TranslateMissing(test, CancellationToken.None, delegate { return new[] { "只有一行" }; });
        Assert(test.All(x => x.Chinese == null), "a merged translation cannot shift the next cue");
        await engine.TranslateMissing(test, CancellationToken.None, delegate { throw new WebException(); });
        Assert(test[0].Text == "Hello" && test[0].Chinese == null, "translation failure leaves the original visible");
        using (var cancel = new CancellationTokenSource())
        {
            try
            {
                await engine.TranslateMissing(test, cancel.Token, delegate
                {
                    cancel.Cancel();
                    return new[] { "舊", "歌" };
                });
                Assert(false, "late translations must be cancelled");
            }
            catch (OperationCanceledException)
            {
                Assert(test.All(x => x.Chinese == null), "ignore a late translation after cancellation");
            }
        }
    }

    private static void CheckRowOptions()
    {
        RunWindowsForms(async delegate
        {
            var rows = SyncedLyrics.Parse("[00:00]街の灯りが揺れる\n[00:04]夜風が頬をなでる\n[00:10]遠くで電車が走る");
            rows[1].Chinese = "晚風輕拂臉頰";
            var engine = new SyncedLyrics((track, token) => rows, key => null);
            await engine.ApplyTrack(Sample("Preview", 5, DateTimeOffset.UtcNow));
            using (var window = new Overlay(new IntPtr(1), new string[0], engine))
            {
                window.Show();
                try
                {
                    var menu = window.MenuView;
                    menu.Show(new Point(30, 30));
                    await Task.Delay(30);
                    menu.ApplyScale(96);
                    menu.Settings.ShowDropDown();
                    var settings = menu.Settings.DropDownItems.OfType<ToolStripMenuItem>().ToArray();
                    var count = settings.Single(x => x.Text == "歌詞行數");
                    var align = settings.Single(x => x.Text == "歌詞對齊");
                    Assert(engine.Centered && ((ToolStripMenuItem)align.DropDownItems[1]).Checked,
                        "center by default");
                    align.DropDownItems[0].PerformClick();
                    Assert(!engine.Centered && engine.LineIndex == 1 && engine.Lines == rows,
                        "switch to left alignment without seeking or downloading again");
                    align.DropDownItems[1].PerformClick();
                    Assert(engine.Centered, "restore centered text via the tray");
                    var provider = settings.Single(x => x.Text == "歌詞來源");
                    var language = settings.Single(x => x.Text == "繁中翻譯");
                    Assert(provider.DropDownItems.Count == 5 && language.DropDownItems.Count == 3 &&
                        count.DropDownItems.Count == 2, "row count, translation and source have independent controls");
                    count.DropDownItems[0].PerformClick();
                    Assert(engine.Single && engine.CurrentTranslation == null && engine.LineIndex == 1,
                        "single-line mode does not move the playhead");
                    language.DropDownItems[1].PerformClick();
                    await engine.ApplyTrack(Sample("Preview", 5, DateTimeOffset.UtcNow));
                    Assert(engine.Single && engine.CurrentTranslation == "晚風輕拂臉頰", "show the current translation in single-line mode");
                    count.DropDownItems[1].PerformClick();
                    Assert(!engine.Single && engine.Translation == SyncedLyrics.ExistingTranslation,
                        "switch to three lines while keeping the translation");
                    menu.Close();
                    CheckPreview(engine);
                    provider.DropDownItems[SyncedLyrics.NetEase].PerformClick();
                    Assert(engine.Provider == SyncedLyrics.NetEase && !engine.HasLyrics,
                        "a new provider invalidates the cached version");
                }
                finally { window.Close(); }
            }
        });
    }

    private static int InkBands(Bitmap frame)
    {
        int bands = 0, last = -4;
        for (int y = 0; y < frame.Height; y++)
            for (int x = 0; x < frame.Width; x++)
                if (frame.GetPixel(x, y).A > 64)
                {
                    if (y - last > 4) bands++;
                    last = y;
                    break;
                }
        return bands;
    }

    private static void CheckPreview(SyncedLyrics engine)
    {
        // Use actual WinForms lyric masks on a test background, never real song content.
        const int width = 466, height = 290;
        using (var image = new Bitmap(width * 2 + 1, height * 2 + 1))
        using (var graphics = Graphics.FromImage(image))
        using (var label = new Font("Microsoft JhengHei UI", 16, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var ink = new SolidBrush(Color.FromArgb(136, 221, 209)))
        using (var rule = new Pen(Color.FromArgb(56, 79, 85)))
        {
            graphics.Clear(Color.FromArgb(15, 35, 43));
            graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            graphics.DrawLine(rule, width, 0, width, image.Height);
            graphics.DrawLine(rule, 0, height, image.Width, height);
            for (int i = 0; i < 4; i++)
            {
                int x = (i % 2) * (width + 1), y = (i / 2) * (height + 1);
                engine.Single = i < 2;
                engine.Translation = i % 2;
                string name = (i < 2 ? "單行" : "三行") + (i % 2 == 1 ? " ＋ 繁中翻譯" : "原文");
                graphics.DrawString(name, label, ink, x + 24, y + 16);
                using (var frame = engine.Render(new Size(width - 36, height - 42), 1))
                {
                    int bands = InkBands(frame);
                    Assert(bands == (engine.Single ? 1 : 3) + engine.Translation,
                        "paint distinct lyric and translation rows for " + name + " (" + bands + ")");
                    graphics.DrawImageUnscaled(frame, x + (width - frame.Width) / 2, y + 20 + (height - frame.Height) / 2);
                }
            }
            if (Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME") == "pull_request")
                image.Save(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "lyrics-preview.png"), ImageFormat.Png);
        }
    }
}

internal sealed partial class SyncedLyrics
{
    // Live comparison of public catalog timestamps. Never print the lyric content.
    internal static void CheckCueTimings()
    {
        var track = new Track { Title = "涙の河", Artist = "羊文学", Album = "涙の河" };
        var ct = CancellationToken.None;
        foreach (string title in new[] { track.Title + " " + track.Artist, "Hello Adele" })
        {
            try
            {
                var song = SearchCatalog(NetEase, title, ct, Json).FirstOrDefault();
                if (song == null) continue;
                Console.WriteLine("TIMING " + title + " " + Str(song, "id") + " duration " + Duration(NetEase, song));
                foreach (var uri in new[] { "?lv=1&tv=1&yv=1", "/v1?lv=-1&tv=-1&yv=-1" })
                {
                    var response = Json("https://music.163.com/api/song/lyric" + uri + "&id=" + Escape(Str(song, "id")), ct, "https://music.163.com/");
                    string words = Str(response, "yrc", "lyric");
                    Console.WriteLine("TIMING " + uri + " " + Str(response, "code") + " lrc " + Str(response, "lrc", "lyric").Length +
                        " yrc " + words.Length);
                    var rows = Parse(Str(response, "lrc","lyric"));
                    if (rows != null)
                    {
                        Console.WriteLine("TIMING first rows " + string.Join(" ", rows.Take(10).Select(x => x.Seconds.ToString("F3") + "/" + x.Text.Length)));
                        if (title.StartsWith(track.Title)) Console.WriteLine("TIMING visible from 38.5 to 50.2 " +
                            Enumerable.Range(0,118).All(n=>DisplayIndex(rows,38.5 + n / 10.0,0) == FindLine(rows,38.5)));
                    }
                    foreach (string line in words.Split('\n').Where(l=>l.StartsWith("[") && l.Contains("(")).Take(6))
                    {
                        var times = System.Text.RegularExpressions.Regex.Matches(line, @"\[\d+,\d+\]|\(\d+,\d+,\d+\)");
                        Console.WriteLine("TIMING marks " + string.Join(" ", times.Cast<System.Text.RegularExpressions.Match>().Take(16).Select(m=>m.Value)));
                    }
                }
            }
            catch (Exception e) { Console.WriteLine("TIMING " + title + " " + e.GetType().Name); }
        }
    }
}
