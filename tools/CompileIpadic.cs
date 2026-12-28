// Build with the Framework64 csc.exe and run from the repository root.
// Input: mecab-ipadic directory at taku910/mecab 61b90ba6e669dc2d7d533d4a80d206f3b31d52b1.
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Collections.Generic;

class CompileIpadic
{
    static void Main(string[] args)
    {
        string source = args[0];
        var encoding = Encoding.GetEncoding(51932);
        var words = new List<string[]>();
        foreach (string path in Directory.GetFiles(source, "*.csv").OrderBy(x => x, StringComparer.Ordinal))
        {
            foreach (string line in File.ReadLines(path, encoding))
            {
                string[] f = line.Split(',');
                if (f.Length != 13 || f[0].Length == 0 || f[0].Length > 32 ||
                    f[11] == "*" || f[11].Length > 255 || f[0].Contains("�")) continue;
                words.Add(f);
            }
        }
        using (var file = File.Create("src/Ipadic.gz"))
        using (var gzip = new GZipStream(file, CompressionMode.Compress))
        using (var writer = new BinaryWriter(gzip, Encoding.Unicode))
        {
            var matrix = new short[1316 * 1316];
            foreach (string line in File.ReadLines(Path.Combine(source, "matrix.def")).Skip(1))
            {
                var costs = line.Split(' ');
                matrix[int.Parse(costs[0]) * 1316 + int.Parse(costs[1])] = short.Parse(costs[2]);
            }
            foreach (short cost in matrix) writer.Write(cost);
            writer.Write(words.Count);
            foreach (var f in words.OrderBy(x => x[0], StringComparer.Ordinal))
            {
                string reading = f[4] == "助詞" ? f[12] : f[11];
                writer.Write(short.Parse(f[1]));
                writer.Write(short.Parse(f[2]));
                writer.Write(short.Parse(f[3]));
                writer.Write((byte)(f[4] == "助動詞" || f[5] == "接尾" ||
                    (f[4] == "助詞" && f[5] == "接続助詞") ? 1 : 0));
                writer.Write((byte)f[0].Length);
                writer.Write((byte)reading.Length);
                writer.Write(Encoding.Unicode.GetBytes(f[0] + reading));
            }
            Console.WriteLine(words.Count);
        }
        File.WriteAllText("src/Ipadic.NOTICE.txt", File.ReadAllText(Path.Combine(source, "COPYING"), encoding));
    }
}
