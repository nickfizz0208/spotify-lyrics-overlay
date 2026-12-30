using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Collections.Generic;

// Offline Viterbi search over the compiled IPADIC entries. One shared packed
// buffer, no per-entry strings or dictionaries. Loaded only by the reading worker.
internal sealed class JapaneseAnalyzer
{
    private const int States = 1316;
    private readonly byte[] data;
    private readonly int[] offsets;
    private static readonly Lazy<JapaneseAnalyzer> lexicon = new Lazy<JapaneseAnalyzer>(() => new JapaneseAnalyzer());

    private JapaneseAnalyzer()
    {
        using (var stream = typeof(JapaneseAnalyzer).Assembly.GetManifestResourceStream("Ipadic.gz"))
        {
            if (stream == null) throw new InvalidDataException();
            // Read the embedded gzip size to avoid a second full dictionary copy.
            stream.Seek(-4, SeekOrigin.End);
            int size = new BinaryReader(stream).ReadInt32();
            if (size < States * States * 2 + 4 || size > 32 * 1024 * 1024) throw new InvalidDataException();
            stream.Position = 0;
            using (var gzip = new GZipStream(stream, CompressionMode.Decompress))
            using (var reader = new BinaryReader(gzip))
                data = reader.ReadBytes(size);
            if (data.Length != size) throw new InvalidDataException();
        }
        int at = States * States * 2;
        offsets = new int[BitConverter.ToInt32(data, at)];
        at += 4;
        for (int i = 0; i < offsets.Length; i++)
        {
            offsets[i] = at;
            at += 9 + 2 * (data[at + 7] + data[at + 8]);
        }
        if (at != data.Length) throw new InvalidDataException();
    }

    private int Cost(int right, int left)
    {
        return BitConverter.ToInt16(data, (right * States + left) * 2);
    }

    private int Bound(int lo, int hi, int depth, int value)
    {
        while (lo < hi)
        {
            int mid = (lo + hi) / 2, at = offsets[mid];
            int c = data[at + 7] <= depth ? -1 : BitConverter.ToUInt16(data, at + 9 + depth * 2);
            if (c < value) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    private sealed class Path
    {
        internal int Score, Right, Entry;
        internal Path Previous;
    }

    private string Analyze(string text, Action<int,string> token)
    {
        var paths = new List<Path>[text.Length + 1];
        paths[0] = new List<Path> { new Path() };
        for (int i = 0; i < text.Length; i++)
        {
            if (paths[i] == null) continue;
            int lo = 0, hi = offsets.Length;
            for (int n = 0; n < 32 && i+n < text.Length && lo < hi; n++)
            {
                lo = Bound(lo, hi, n, text[i+n]);
                hi = Bound(lo, hi, n, text[i+n] + 1);
                int end = i+n+1;
                for (int k = lo; k < hi && data[offsets[k]+7] == n+1; k++)
                {
                    int at = offsets[k];
                    int left = BitConverter.ToUInt16(data, at), right = BitConverter.ToUInt16(data, at+2);
                    int word = BitConverter.ToInt16(data, at+4);
                    Path best = null;
                    int score = int.MaxValue;
                    foreach (var p in paths[i])
                    {
                        int candidate = p.Score + Cost(p.Right, left) + word;
                        if (candidate < score) { score = candidate; best = p; }
                    }
                    if (paths[end] == null) paths[end] = new List<Path>();
                    Path node = null;
                    foreach (var p in paths[end]) if (p.Right == right) { node = p; break; }
                    if (node == null) { node = new Path { Right = right, Score = int.MaxValue }; paths[end].Add(node); }
                    if (node.Score > score) { node.Score = score; node.Entry = at; node.Previous = best; }
                }
            }
        }
        if (paths[text.Length] == null) return null;
        Path tail = null;
        foreach (var p in paths[text.Length])
            if (tail == null || p.Score + Cost(p.Right, 0) < tail.Score + Cost(tail.Right, 0)) tail = p;
        var stack = new Stack<int>();
        for (; tail.Previous != null; tail = tail.Previous) stack.Push(tail.Entry);
        var result = new StringBuilder();
        int offset = 0;
        int counterEnd = -1;
        while (stack.Count > 0)
        {
            int at = stack.Pop();
            // Preserve the original UTF-16 span when IPADIC splits a native
            // person counter into numeral + suffix. Exclude larger numerals,
            // grammatical person, portions, and fixed compounds.
            if (offset < counterEnd)
            {
                offset += data[at+7];
                continue;
            }
            if (offset + 1 < text.Length && (text[offset] == '一' || text[offset] == '二') &&
                text[offset+1] == '人' && (offset == 0 || "一二三四五六七八九十百千万第".IndexOf(text[offset-1]) < 0) &&
                (offset + 2 == text.Length || "のがはにをとでへもからだじきずぼしかな".IndexOf(text[offset+2]) >= 0) &&
                (data[at+7] == 2 || (data[at+7] == 1 && stack.Count > 0 && data[stack.Peek()+7] == 1)))
            {
                counterEnd = offset + 2;
                string native = text[offset] == '一' ? "ヒトリ" : "フタリ";
                if (result.Length > 0) result.Append(' ');
                result.Append(native);
                if (token != null) token(counterEnd, native);
                offset += data[at+7];
                continue;
            }
            if (result.Length > 0 && data[at+6] == 0 && result[result.Length-1] != 'ッ') result.Append(' ');
            string kana = Encoding.Unicode.GetString(data, at+9+data[at+7]*2, data[at+8]*2);
            result.Append(kana);
            offset += data[at+7];
            if (token != null) token(offset, kana);
        }
        return Romanization.ReadKana(result.ToString());
    }

    internal static string Read(string text, Action<int,string> token = null)
    {
        if (text.Length == 0 || text.Length > 256) return null;
        return lexicon.Value.Analyze(text, token);
    }
}
