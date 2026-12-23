using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Globalization;

internal sealed partial class SyncedLyrics
{
    internal static readonly string[] Providers = { "自動", "LRCLIB", "網易雲音樂", "QQ 音樂", "酷狗音樂" };
    internal int Provider, Translation;
    internal bool Single;

    internal void ReloadLyrics()
    {
        cache.Clear();
        Resync();
        SetTrack(latestTrack, null);
    }

    private static object Field(object item, params string[] keys)
    {
        foreach (string k in keys)
        {
            var map = item as Dictionary<string, object>;
            if (map == null || !map.TryGetValue(k, out item)) return null;
        }
        return item;
    }

    private static string Str(object item, params string[] keys)
    {
        return Convert.ToString(Field(item, keys), CultureInfo.InvariantCulture);
    }

    private static object[] Items(object item, params string[] keys)
    {
        return Field(item, keys) as object[] ?? new object[0];
    }

    private static string Escape(string value) { return Uri.EscapeDataString(value); }

    private static object Json(string url, CancellationToken token, string referer = null, object post = null)
    {
        token.ThrowIfCancellationRequested();
        var serializer = new JavaScriptSerializer { MaxJsonLength = 2097152 };
        var req = (HttpWebRequest)WebRequest.Create(url);
        req.AllowAutoRedirect = false;
        req.UserAgent = "SpotifyLyricsOverlay/" + OverlayRelease.CurrentVersion;
        req.Timeout = req.ReadWriteTimeout = 4500;
        req.Referer = referer;
        req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
        using (token.Register(req.Abort))
        {
            if (post != null)
            {
                bool form = post is string;
                var data = Encoding.UTF8.GetBytes(form ? (string)post : serializer.Serialize(post));
                req.Method = "POST";
                req.ContentType = form ? "application/x-www-form-urlencoded" : "application/json";
                req.ContentLength = data.Length;
                using (var output = req.GetRequestStream()) output.Write(data,0,data.Length);
            }
            using (var response = req.GetResponse())
            using (var input = response.GetResponseStream())
            using (var buffer = new MemoryStream())
            {
                byte[] bytes = new byte[8192];
                int count;
                while ((count = input.Read(bytes,0,bytes.Length)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    if (buffer.Length + count > serializer.MaxJsonLength) throw new InvalidDataException();
                    buffer.Write(bytes,0,count);
                }
                return serializer.DeserializeObject(Encoding.UTF8.GetString(buffer.ToArray()));
            }
        }
    }

    private static object QQ(string module, string method, object args, CancellationToken token)
    {
        var data = Json("https://u.y.qq.com/cgi-bin/musicu.fcg", token, "https://y.qq.com/",
            new { comm = new {ct=19,cv=1845}, req = new { module, method, param = args } });
        Console.WriteLine("LOOKUP QQ reply "+method+" status "+Str(data,"code")+"/"+Str(data,"req","code")+" count "+Items(data,"req","data","body","song","list").Length+" text "+Str(data,"req","data","lyric").Length+" trans "+Str(data,"req","data","trans").Length);
        return Field(data,"req","data");
    }

    private static string Decode64(string value)
    {
        return value.StartsWith("[") ? value : Encoding.UTF8.GetString(Convert.FromBase64String(value));
    }

    internal static List<Line> ProviderLyrics(int source, Track track, CancellationToken token)
    {
        if (source == 1) return Download(track,token);
        string artist = ArtistSeparator.Split(track.Artist)[0].Trim();
        string query = Escape(track.Title + " " + (ArtistKey(artist) == "sakanaction" ? "サカナクション" : artist));
        object[] songs;
        if (source == 2)
            songs = Items(Json("https://music.163.com/api/cloudsearch/pc",token,"https://music.163.com/",
                "type=1&limit=12&offset=0&s="+query),"result","songs");
        else if (source == 3)
            songs = Items(QQ("music.search.SearchCgiService","DoSearchForQQMusicDesktop",
                new {num_per_page=12,page_num=1,query=Uri.UnescapeDataString(query),search_type=0},token),"body","song","list");
        else
            songs = Items(Json("https://mobiles.kugou.com/api/v3/search/song?format=json&page=1&pagesize=12&keyword="+query,token),"data","info");
        foreach (var song in songs)
        {
            if (NormalizeMetadata(Str(song,source==4?"songname":"name")) != NormalizeMetadata(track.Title)) continue;
            var artists = source==4 ? Str(song,"singername").Split('、','&') :
                Items(song,source==2?"ar":"singer").Select(a=>Str(a,"name"));
            if (!artists.Any(a=>ArtistKey(a)==ArtistKey(artist))) continue;
            double duration = Convert.ToDouble(Field(song,source==2?"dt":source==3?"interval":"duration"), CultureInfo.InvariantCulture);
            if (source==2) duration /= 1000;
            if (track.Length>0 && Math.Abs(track.Length-duration)>3) continue;
            string original, translation = "";
            if (source==2)
            {
                object obj = Json("https://music.163.com/api/song/lyric?lv=1&tv=1&id="+Escape(Str(song,"id")), token,"https://music.163.com/");
                original = Str(obj,"lrc","lyric");
                translation = Str(obj,"tlyric","lyric");
            }
            else if (source==3)
            {
                object obj = QQ("music.musichallSong.PlayLyricInfo","GetPlayLyricInfo",
                    new {songMID=Str(song,"mid"),songID=0, trans=1, qrc=0, roma=0},token);
                if (Str(obj,"lyric").Length==0)
                    obj = QQ("music.musichallSong.PlayLyricInfo","GetPlayLyricInfo",
                        new {songMID=Str(song,"mid"),songID=0},token);
                original = Decode64(Str(obj,"lyric"));
                translation = Decode64(Str(obj,"trans"));
            }
            else
            {
                object candidate = Items(Json("https://lyrics.kugou.com/search?ver=1&man=yes&client=pc&keyword="+query+
                    "&hash="+Escape(Str(song,"hash")),token),"candidates").FirstOrDefault();
                if (candidate==null) return null;
                original = Decode64(Str(Json("https://lyrics.kugou.com/download?ver=1&client=pc&fmt=lrc&charset=utf8&id="+
                    Escape(Str(candidate,"id"))+"&accesskey="+Escape(Str(candidate,"accesskey")),token),"content"));
            }
            var lines = Parse(original);
            if (lines == null) return null;
            // Credits with early timestamps should not displace the intro.
            lines.RemoveAll(x=>x.Seconds<12 && System.Text.RegularExpressions.Regex.IsMatch(x.Text,
                @"^(作词|作詞|作曲|编曲|編曲|翻译|翻譯|制作人|製作人|混音)\s*[:：]"));
            if (!lines.Any(x=>x.Text.Length>0)) return null;
            AttachTranslations(lines, Parse(translation));
            return lines;
        }
        return null;
    }

    internal static void AttachTranslations(List<Line> lines, List<Line> translated)
    {
        if (translated == null) return;
        foreach (var row in translated)
        {
            int i = FindLine(lines,row.Seconds);
            if (i+1<lines.Count && (i<0 || lines[i+1].Seconds-row.Seconds < row.Seconds-lines[i].Seconds)) i++;
            if (i>=0 && Math.Abs(row.Seconds-lines[i].Seconds)<=0.35 && row.Text!=lines[i].Text &&
                lines[i].Text.Length>0 && row.Text.Length>0)
                lines[i].Chinese = Traditional(row.Text);
        }
    }

    private static string Traditional(string text)
    {
        var result = new StringBuilder(text.Length*2+1);
        return LCMapString(0x404,0x04000000,text,-1,result,result.Capacity)>0 ? result.ToString() : text;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet=System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int LCMapString(int locale,int flags,string input,int length,StringBuilder buffer,int size);

    internal static string[] TranslateBatch(string[] phrases, CancellationToken token, string language="auto")
    {
        object obj = Json("https://translate.googleapis.com/translate_a/single?client=gtx&sl="+language+"&tl=zh-TW&dt=t&dj=1&q="+
            Escape(string.Join("\n",phrases)),token);
        var chunks = Items(obj,"sentences");
        var result = string.Concat(chunks.Select(x=>Str(x,"trans"))).Trim().Split('\n');
        return result.Length == phrases.Length ? result : null;
    }
    private static string Compact(string text)
    {
        return NormalizeMetadata(text).Replace(" ","");
    }

    internal static List<Line> Refine(List<Line> primary, List<Line> alternate)
    {
        if (alternate==null) return primary;
        var result=new List<Line>();
        for (int i=0;i<primary.Count;i++)
        {
            var row=primary[i];
            double end=i+1<primary.Count ? primary[i+1].Seconds : row.Seconds+18;
            int start=FindLine(alternate,row.Seconds+0.65);
            if (start>=0 && start+1<alternate.Count && Math.Abs(alternate[start].Seconds-row.Seconds)<=0.65)
            {
                Line first=alternate[start], second=alternate[start+1];
                if (second.Seconds<end-0.2 && second.Seconds-first.Seconds>=0.6 &&
                    Compact(first.Text).Length>0 && Compact(second.Text).Length>0 &&
                    Compact(first.Text+second.Text)==Compact(row.Text))
                {
                    result.Add(first);
                    result.Add(second);
                    continue;
                }
            }
            result.Add(row);
        }
        return result.Count==primary.Count ? primary : result;
    }

    private static List<Line> ImproveTiming(List<Line> rows, Track track, CancellationToken token)
    {
        if (rows[0].Source==4 || !rows.Any(x=>x.Text.Length>=10 && x.Text.Any(char.IsWhiteSpace))) return rows;
        try { return Refine(rows,FromSource(4,track,token)); }
        catch (Exception) { token.ThrowIfCancellationRequested(); return rows; }
    }

    private List<Line> Fetch(Track track, CancellationToken token)
    {
        int selected = Provider;
        if (selected != 0) return FromSource(selected,track,token);
        List<Line> original = null;
        Exception failure = null;
        foreach (int id in Translation == 0 ? new[]{1,2,3,4} : new[]{2,3,1,4})
        {
            try
            {
                var rows = FromSource(id,track,token);
                if (rows == null) continue;
                if (Translation == 0 || rows.Any(x=>x.Chinese!=null) || id==1) return rows;
                if (original == null) original = rows;
            }
            catch (Exception ex)
            {
                token.ThrowIfCancellationRequested();
                failure = ex;
            }
        }
        if (original == null && failure != null)
        {
            if (failure is WebException) throw failure;
            throw new IOException("查詢失敗",failure);
        }
        return original;
    }

    private static List<Line> FromSource(int id, Track track, CancellationToken token)
    {
        List<Line> rows;
        try { rows = ProviderLyrics(id, track, token); }
        catch (Exception ex)
        {
            token.ThrowIfCancellationRequested();
            if (id==1) throw;
            throw new IOException("歌詞服務回應異常",ex);
        }
        if (rows != null) foreach (var row in rows) row.Source = id;
        return rows;
    }

    private static List<Line> TranslateMissing(List<Line> original, CancellationToken token)
    {
        var copy = original.Select(x=>new Line { Seconds=x.Seconds, Text=x.Text, Chinese=x.Chinese, Source=x.Source }).ToList();
        var groups = copy.Where(x=>x.Chinese==null && x.Text.Length<=300 &&
            System.Text.RegularExpressions.Regex.IsMatch(x.Text,@"[A-Za-zぁ-ヿ가-힣]")).GroupBy(x=>x.Text).Take(200).ToArray();
        for (int i=0; i<groups.Length;)
        {
            int start=i;
            int length=0;
            while (i<groups.Length && length<260 && i-start<14) length+=groups[i++].Key.Length;
            token.ThrowIfCancellationRequested();
            try
            {
                var batch = groups.Skip(start).Take(i-start).Select(x=>x.Key).ToArray();
                string[] result = TranslateBatch(batch,token);
                if (result==null) continue;
                for (int j=0;j<result.Length;j++)
                    if (result[j].Trim()!=batch[j])
                        foreach (var line in groups[start+j]) line.Chinese=result[j].Trim();
            }
            catch (Exception) { token.ThrowIfCancellationRequested(); break; }
        }
        return copy;
    }
}
