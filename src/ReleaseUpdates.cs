using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

internal sealed class OverlayRelease
{
    internal const string ArchiveName = "SpotifyLyricsOverlay-win-x64.zip";
    internal const string ChecksumName = "SHA256SUMS.txt";
    internal const string Repository = "nickfizz0208/spotify-lyrics-overlay";
    internal const string ReleasePage = "https://github.com/" + Repository + "/releases/latest";
    internal const string LatestApi = "https://api.github.com/repos/" + Repository + "/releases/latest";
    private const int ArchiveLimit = 16 * 1024 * 1024;
    private const int ExecutableLimit = 32 * 1024 * 1024;
    private const int ChecksumLimit = 4096;
    internal readonly Version Version;
    internal readonly string Tag, Notes;
    private readonly string archiveDigest, checksumDigest;
    private readonly int archiveSize, checksumSize;

    private OverlayRelease(Version version, string notes, string archiveDigest, string checksumDigest,
        int archiveSize, int checksumSize)
    {
        Version = version;
        Tag = "v" + version;
        Notes = notes;
        this.archiveDigest = archiveDigest;
        this.checksumDigest = checksumDigest;
        this.archiveSize = archiveSize;
        this.checksumSize = checksumSize;
    }

    internal static Version ParseVersion(string value)
    {
        Version version;
        if (value == null || !Regex.IsMatch(value, @"\A(?:0|[1-9][0-9]{0,4})(?:\.(?:0|[1-9][0-9]{0,4})){2}\z") ||
            !Version.TryParse(value, out version) || version.Major > 65534 || version.Minor > 65534 || version.Build > 65534)
            return null;
        return version;
    }

    private const string PreviewSuffix = "-preview";
    private static string BuildLabel
    {
        get
        {
            var info = (AssemblyInformationalVersionAttribute)Attribute.GetCustomAttribute(
                typeof(OverlayRelease).Assembly, typeof(AssemblyInformationalVersionAttribute));
            return info == null ? "" : info.InformationalVersion;
        }
    }

    internal static bool IsPreview { get { return BuildLabel.EndsWith(PreviewSuffix, StringComparison.Ordinal); } }
    internal static Version CurrentVersion
    {
        get
        {
            string label = BuildLabel;
            return ParseVersion(IsPreview ? label.Substring(0, label.Length - PreviewSuffix.Length) : label);
        }
    }

    internal static string DisplayVersion { get { return CurrentVersion + (IsPreview ? " 測試版" : ""); } }

    internal static bool CanUpgrade(Version latest, Version current, bool preview)
    {
        return latest != null && current != null && (latest > current || (preview && latest == current));
    }

    internal static OverlayRelease Check()
    {
        return Check(CheckApi, CheckReleasePage);
    }

    internal static OverlayRelease Check(Func<OverlayRelease> api, Func<OverlayRelease> releasePage)
    {
        try { return api(); }
        catch (WebException ex)
        {
            var response = ex as RequestStatusException;
            int status = response == null ? 0 : (int)response.StatusCode;
            bool usableFallback = status == 404 || status == 408 || status == 403 || status == 429 || status >= 500 ||
                ex.Status == WebExceptionStatus.NameResolutionFailure ||
                ex.Status == WebExceptionStatus.ConnectFailure || ex.Status == WebExceptionStatus.ConnectionClosed ||
                ex.Status == WebExceptionStatus.ReceiveFailure || ex.Status == WebExceptionStatus.SendFailure ||
                ex.Status == WebExceptionStatus.Timeout;
            if (!usableFallback) throw;
            try { return releasePage(); }
            catch (WebException fallback)
            {
                // Retry once after a transient outage, never bypass rate limits or TLS failures.
                var http = fallback as RequestStatusException;
                if (status == 403 || status == 429 || (response != null && !string.IsNullOrEmpty(response.RetryAfter)) ||
                    (http != null && !string.IsNullOrEmpty(http.RetryAfter))) throw;
                if (http != null ? (int)http.StatusCode < 500 :
                    fallback.Status != WebExceptionStatus.Timeout && fallback.Status != WebExceptionStatus.ConnectFailure &&
                    fallback.Status != WebExceptionStatus.ConnectionClosed && fallback.Status != WebExceptionStatus.NameResolutionFailure &&
                    fallback.Status != WebExceptionStatus.ReceiveFailure && fallback.Status != WebExceptionStatus.SendFailure) throw;
                System.Threading.Thread.Sleep(750);
                return api();
            }
        }
    }

    private static OverlayRelease CheckApi()
    {
        using (var data = new MemoryStream())
        {
            Download(new Uri(LatestApi), data, 512 * 1024, 0, null);
            return ParseRelease(Encoding.UTF8.GetString(data.ToArray()), CurrentVersion);
        }
    }

    internal static OverlayRelease CheckReleasePage()
    {
        using (var response = OpenResponse(new Uri(ReleasePage)))
        {
            if (!IsRedirect(response.StatusCode))
            {
                response.EnsureSuccess();
                throw new InvalidDataException("GitHub 發布頁未提供最新版的位置。");
            }
            return ParseReleaseRedirect(response.Location, CurrentVersion);
        }
    }

    internal static OverlayRelease ParseReleaseRedirect(string location, Version current)
    {
        var page = new Uri(ReleasePage);
        Uri target;
        const string prefix = "/" + Repository + "/releases/tag/v";
        if (!Uri.TryCreate(page, location, out target) || !TrustedUrl(target) || target.Host != page.Host ||
            target.Query.Length != 0 || target.Fragment.Length != 0 ||
            !target.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidDataException("GitHub 發布頁的轉址與預期不同。");

        Version latest = ParseVersion(target.AbsolutePath.Substring(prefix.Length));
        if (latest == null) throw new InvalidDataException("GitHub 發布頁的版本格式不符。");
        if (!CanUpgrade(latest, current, IsPreview)) return null;
        return new OverlayRelease(latest, "詳細更新內容請見 GitHub 發布頁。", null, null, 0, 0);
    }

    internal static OverlayRelease ParseRelease(string json, Version current)
    {
        var data = new JavaScriptSerializer { MaxJsonLength = 512 * 1024, RecursionLimit = 32 }
            .DeserializeObject(json) as Dictionary<string, object>;
        if (data == null || !Equals(Value(data, "draft"), false) || !Equals(Value(data, "prerelease"), false))
            return null;
        string tag = Value(data, "tag_name") as string;
        Version latest = tag != null && tag.StartsWith("v", StringComparison.Ordinal) ? ParseVersion(tag.Substring(1)) : null;
        if (!CanUpgrade(latest, current, IsPreview)) return null;

        var assets = Value(data, "assets") as object[];
        var zip = FindAsset(assets, tag, ArchiveName, ArchiveLimit);
        var sums = FindAsset(assets, tag, ChecksumName, ChecksumLimit);
        string notes = Value(data, "body") as string ?? "";
        return new OverlayRelease(latest, notes.Length <= 12000 ? notes : notes.Substring(0, 12000),
            AssetDigest(zip), AssetDigest(sums), (int)zip["size"], (int)sums["size"]);
    }

    private static object Value(Dictionary<string, object> data, string key)
    {
        object value;
        return data.TryGetValue(key, out value) ? value : null;
    }

    private static Uri AssetUrl(string tag, string name)
    {
        return new Uri("https://github.com/" + Repository + "/releases/download/" + tag + "/" + name);
    }

    private static Dictionary<string, object> FindAsset(object[] assets, string tag, string name, int limit)
    {
        Dictionary<string, object> result = null;
        foreach (object value in assets ?? new object[0])
        {
            var asset = value as Dictionary<string, object>;
            if (asset == null || !Equals(Value(asset, "name"), name)) continue;
            object size = Value(asset, "size");
            if (result != null || !Equals(Value(asset, "browser_download_url"), AssetUrl(tag, name).AbsoluteUri) ||
                !Equals(Value(asset, "state"), "uploaded") || !(size is int) || (int)size <= 0 || (int)size > limit)
                throw new InvalidDataException("GitHub 發布檔案資訊無效。");
            result = asset;
        }
        if (result == null) throw new InvalidDataException("GitHub 尚未提供完整的更新檔案。");
        return result;
    }

    private static string AssetDigest(Dictionary<string, object> asset)
    {
        object value = Value(asset, "digest");
        if (value == null) return null;
        string digest = value as string;
        if (digest == null || !Regex.IsMatch(digest, @"\Asha256:[a-fA-F0-9]{64}\z"))
            throw new InvalidDataException("GitHub 檔案的校驗資訊無效。");
        return digest.Substring(7);
    }

    internal string Prepare(string folder, Action<int> progress)
    {
        string archivePath = Path.Combine(folder, "release.zip");
        string newExe = Path.Combine(folder, UpdateWorker.NewName);
        byte[] checksum;
        using (var data = new MemoryStream())
        {
            Download(AssetUrl(Tag, ChecksumName), data, ChecksumLimit, checksumSize, null);
            checksum = data.ToArray();
        }
        if (checksumDigest != null)
            using (var hash = SHA256.Create()) VerifyDigest(Hex(hash.ComputeHash(checksum)), checksumDigest);
        string expected = ParseChecksum(Encoding.UTF8.GetString(checksum).TrimStart('\uFEFF'));
        if (archiveDigest != null) VerifyDigest(expected, archiveDigest);

        using (var file = new FileStream(archivePath, FileMode.CreateNew, FileAccess.Write))
            Download(AssetUrl(Tag, ArchiveName), file, ArchiveLimit, archiveSize, progress);
        VerifyDigest(HashFile(archivePath), expected);
        Extract(archivePath, newExe);
        File.Delete(archivePath);
        VerifyExecutable(newExe, Version);
        return HashFile(newExe);
    }

    internal static bool TrustedUrl(Uri uri)
    {
        return uri != null && uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps &&
            uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
            (uri.Host == "api.github.com" || uri.Host == "github.com" ||
                uri.Host == "release-assets.githubusercontent.com" || uri.Host == "objects.githubusercontent.com");
    }

    private static WindowsHttpResponse OpenResponse(Uri uri)
    {
        if (!TrustedUrl(uri)) throw new InvalidDataException("更新連結來源不符。");
        string accept = uri.Host == "api.github.com" ? "application/vnd.github+json" : "*/*";
        return new WindowsHttpResponse(uri, "SpotifyLyricsOverlay/" + CurrentVersion, accept, 10000);
    }

    private static bool IsRedirect(HttpStatusCode code)
    {
        int status = (int)code;
        return status == 301 || status == 302 || status == 303 || status == 307 || status == 308;
    }

    private static void Download(Uri uri, Stream target, int limit, int expected, Action<int> report)
    {
        for (int redirect = 0; redirect <= 5; redirect++)
        {
            var elapsed = Stopwatch.StartNew();
            using (var response = OpenResponse(uri))
            {
                if (IsRedirect(response.StatusCode))
                {
                    string location = response.Location;
                    if (string.IsNullOrEmpty(location) || !Uri.TryCreate(uri, location, out uri))
                        throw new InvalidDataException("更新連結轉址無效。");
                    continue;
                }
                response.EnsureSuccess();
                long contentLength = response.ContentLength;
                if (contentLength > limit || (expected > 0 && contentLength >= 0 && contentLength != expected))
                    throw new InvalidDataException("下載的檔案大小不符。");
                int length = expected > 0 ? expected : (int)Math.Max(0, contentLength);
                CopyLimited(response.Read, target, limit, length, report, elapsed);
                if (length == 0 && report != null) report(100);
                return;
            }
        }
        throw new InvalidDataException("更新連結轉址次數過多。");
    }

    internal static void CopyLimited(Stream input, Stream output, int limit, int expected, Action<int> report, Stopwatch elapsed)
    {
        CopyLimited(buffer => input.Read(buffer, 0, buffer.Length), output, limit, expected, report, elapsed);
    }

    internal static void CopyLimited(Func<byte[], int> read, Stream output, int limit, int expected, Action<int> report, Stopwatch elapsed)
    {
        var buffer = new byte[32 * 1024];
        int total = 0, lastPercent = -1, count;
        while ((count = read(buffer)) > 0)
        {
            if (elapsed != null && elapsed.Elapsed > TimeSpan.FromMinutes(2)) throw new TimeoutException("下載逾時。");
            total += count;
            if (total > limit || (expected > 0 && total > expected))
                throw new InvalidDataException("下載或解壓縮的檔案超過預期大小。");
            output.Write(buffer, 0, count);
            if (report == null || expected <= 0) continue;
            int percent = (int)(total * 100L / expected);
            if (lastPercent != percent) report(percent);
            lastPercent = percent;
        }
        if (expected > 0 && total != expected) throw new InvalidDataException("下載或解壓縮中斷，檔案不完整。");
    }

    internal static void Extract(string archivePath, string output)
    {
        using (var file = File.OpenRead(archivePath))
        using (var archive = new ZipArchive(file, ZipArchiveMode.Read))
        {
            if (archive.Entries.Count != 1) throw new InvalidDataException("更新套件必須包含單一程式檔。");
            var entry = archive.Entries[0];
            if (entry.FullName != UpdateWorker.ExeName || entry.Length <= 0 || entry.Length > ExecutableLimit)
                throw new InvalidDataException("更新套件包含無效的檔名或檔案大小。");
            using (var input = entry.Open())
            using (var destination = new FileStream(output, FileMode.CreateNew))
                CopyLimited(input, destination, ExecutableLimit, (int)entry.Length, null, null);
        }
    }

    internal static void VerifyExecutable(string path, Version version, bool installedPreview = false)
    {
        FileVersionInfo details = FileVersionInfo.GetVersionInfo(path);
        var wanted = new Version(version.Major, version.Minor, version.Build, 0);
        if (details.ProductVersion != version + (installedPreview ? PreviewSuffix : "") ||
            new Version(details.FileMajorPart, details.FileMinorPart, details.FileBuildPart, details.FilePrivatePart) != wanted ||
            AssemblyName.GetAssemblyName(path).Version != wanted)
            throw new InvalidDataException("下載檔案內的版本與 GitHub 發布版本不符。");
    }

    internal static string ParseChecksum(string value)
    {
        Match match = Regex.Match(value, @"\A([0-9a-fA-F]{64}) [ *]" + Regex.Escape(ArchiveName) + @"(?:\r?\n)?\z");
        if (!match.Success) throw new InvalidDataException("SHA-256 校驗檔格式不符。");
        return match.Groups[1].Value;
    }

    internal static string HashFile(string path)
    {
        using (var input = File.OpenRead(path))
        using (var hash = SHA256.Create()) return Hex(hash.ComputeHash(input));
    }

    private static string Hex(byte[] hash)
    {
        return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
    }

    internal static void VerifyDigest(string actual, string expected)
    {
        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("SHA-256 校驗失敗。");
    }
}
