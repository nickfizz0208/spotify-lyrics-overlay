using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using System.Web.Script.Serialization;
using Microsoft.Win32;

internal sealed partial class SyncedLyrics
{
    internal static class SpotifyQueueApi
    {
        private const string Redirect = "http://127.0.0.1:43819/callback";
        private const string Key = UpdateWorker.SettingsKey + @"\SpotifyQueue";
        private static readonly object Gate = new object();
        private static string access;
        private static DateTime expires, retry;
        private static int generation;

        private static string Base64(byte[] data)
        {
            return Convert.ToBase64String(data).TrimEnd('=').Replace('+','-').Replace('/','_');
        }

        private static string RandomValue()
        {
            var bytes = new byte[32];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return Base64(bytes);
        }

        internal static bool Connected
        {
            get { using (var key = Registry.CurrentUser.OpenSubKey(Key)) return key != null && key.GetValue("Refresh") is byte[]; }
        }

        internal static void Disconnect()
        {
            lock (Gate)
            {
                generation++;
                access = null;
                retry = DateTime.MinValue;
                Registry.CurrentUser.DeleteSubKey(Key, false);
            }
        }

        private const string LibraryScopes = "user-read-currently-playing user-library-read user-library-modify";
        private static string libraryToken;
        private static DateTime libraryExpires;
        internal static bool CanSave { get { return libraryToken != null && DateTime.UtcNow < libraryExpires; } }
        private static volatile int libraryVersion;
        internal static int LibraryVersion { get { return libraryVersion; } }
        internal static void ForgetLibrary() { libraryToken = null; libraryVersion++; }

        internal static async Task Connect(string id, CancellationToken token, bool library = false)
        {
            if (!Regex.IsMatch(id, "^[a-fA-F0-9]{32}$")) throw new ArgumentException();
            int version;
            lock (Gate) version = library ? generation : ++generation;
            string state = RandomValue(), verifier = RandomValue(), challenge;
            using (var hash = SHA256.Create()) challenge = Base64(hash.ComputeHash(Encoding.ASCII.GetBytes(verifier)));
            var server = new TcpListener(IPAddress.Loopback, 43819);
            server.ExclusiveAddressUse = true;
            server.Start(4);
            try
            {
                using (token.Register(server.Stop))
                {
                    Process.Start(new ProcessStartInfo("https://accounts.spotify.com/authorize?response_type=code&client_id=" + id +
                        "&scope=" + (library ? Uri.EscapeDataString(LibraryScopes) + "&show_dialog=true" : "user-read-playback-state") + "&redirect_uri=" + Uri.EscapeDataString(Redirect) +
                        "&state=" + state + "&code_challenge_method=S256&code_challenge=" + challenge) { UseShellExecute = true });
                    while (!token.IsCancellationRequested)
                    {
                        using (var client = await server.AcceptTcpClientAsync().ConfigureAwait(false))
                        using (var stream = client.GetStream())
                        {
                            client.ReceiveTimeout = client.SendTimeout = 2500;
                            string line;
                            try
                            {
                                var bytes = new byte[8192];
                                int n = 0, b;
                                while (n < bytes.Length && (b = stream.ReadByte()) >= 0 && b != 10) bytes[n++] = (byte)b;
                                line = Encoding.ASCII.GetString(bytes, 0, n).TrimEnd();
                            }
                            catch (IOException) { continue; }
                            var parts = line.Split(' ');
                            if (parts.Length != 3 || parts[0] != "GET" || !parts[1].StartsWith("/callback?", StringComparison.Ordinal)) continue;
                            var query = HttpUtility.ParseQueryString(parts[1].Substring(10));
                            if (query["state"] != state) continue;
                            string code = query["code"];
                            string body = string.IsNullOrEmpty(code) ? "Authorization cancelled." : "Return to Lyrics Overlay to check connection.";
                            var reply = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nCache-Control: no-store\r\nConnection: close\r\nContent-Length: " + body.Length + "\r\n\r\n" + body);
                            try { stream.Write(reply, 0, reply.Length); } catch (IOException) { }
                            if (string.IsNullOrEmpty(code)) throw new OperationCanceledException();
                            token.ThrowIfCancellationRequested();
                            string form = "grant_type=authorization_code&code=" + Uri.EscapeDataString(code) +
                                "&redirect_uri=" + Uri.EscapeDataString(Redirect) + "&code_verifier=" + verifier;
                            if (library)
                            {
                                var replyToken = await Task.Run(() => RequestJson("https://accounts.spotify.com/api/token",
                                    form + "&client_id=" + id, null), token);
                                token.ThrowIfCancellationRequested();
                                AcceptLibraryToken(replyToken);
                            }
                            else await Task.Run(() => Exchange(id, form, version, true), token);
                            return;
                        }
                    }
                    token.ThrowIfCancellationRequested();
                }
            }
            finally { server.Stop(); }
        }

        internal static void AcceptLibraryToken(object result)
        {
            ForgetLibrary();
            var scopes = Str(result, "scope").Split(' ');
            int seconds;
            if (!LibraryScopes.Split(' ').All(scopes.Contains) || string.IsNullOrWhiteSpace(Str(result, "access_token")) ||
                !int.TryParse(Str(result, "expires_in"), out seconds) || seconds <= 30) throw new InvalidDataException();
            libraryExpires = DateTime.UtcNow.AddSeconds(Math.Min(seconds, 3600) - 30);
            libraryToken = Str(result, "access_token");
        }

        internal sealed class LibraryState
        {
            internal readonly string Id;
            internal readonly bool Saved;
            internal readonly int Version;

            internal LibraryState(string id, bool saved, int version)
            {
                Id = id;
                Saved = saved;
                Version = version;
            }
        }

        // Only an explicit click can supply a previously confirmed state. Re-read it
        // before writing so a change on another device never reverses the user's intent.
        internal static async Task<LibraryState> CheckLibrary(Track track, Func<bool> current,
            LibraryState clicked, Func<string, string, string, object> request = null)
        {
            int version = libraryVersion;
            string auth = libraryToken;
            Func<bool> valid = () => version == libraryVersion && CanSave && current();
            if (!valid() || track == null || track.Player != SpotifyPlayer || track.Length <= 0 ||
                (clicked != null && clicked.Version != version)) return null;
            if (request == null) request = (url, bearer, method) => RequestJson(url, null, bearer, method);
            const string api = "https://api.spotify.com/v1/me/";
            var response = await Task.Run(() => request(api + "player/currently-playing", auth, "GET"));
            var item = Field(response, "item");
            var song = ParseSong(item);
            string id = Str(item, "id");
            int position;
            if (song == null || !Regex.IsMatch(id, @"\A[A-Za-z0-9]{22}\z") || Str(item, "uri") != "spotify:track:" + id ||
                song.Title != track.Title || song.Artist != track.Artist || song.Album != track.Album ||
                Math.Abs(song.Length - track.Length) > 1 || !int.TryParse(Str(response, "progress_ms"), out position) ||
                Math.Abs(position / 1000.0 - track.PositionAt(DateTimeOffset.UtcNow)) > 4 ||
                (clicked != null && clicked.Id != id) || !valid()) return null;

            string query = "?uris=spotify%3Atrack%3A" + id;
            var answer = await Task.Run(() => request(api + "library/contains" + query, auth, "GET"));
            var items = answer as object[];
            if (items != null && items.Length == 1) answer = items[0];
            if (!(answer is bool) || !valid()) return null;
            bool saved = (bool)answer;
            if (clicked == null || clicked.Saved != saved) return new LibraryState(id, saved, version);

            // Pin the verified URI. No retries or optimistic state changes on a failed write.
            await Task.Run(() =>
            {
                if (!valid()) throw new OperationCanceledException();
                request(api + "library" + query, auth, saved ? "DELETE" : "PUT");
            });
            return valid() ? new LibraryState(id, !saved, version) : null;
        }

        private static object RequestJson(string url, string form, string bearer, string method = "GET")
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.AllowAutoRedirect = false;
            if (method == "PUT" || method == "DELETE") { req.Method = method; req.ContentLength = 0; }
            req.Headers[HttpRequestHeader.AcceptLanguage] = System.Globalization.CultureInfo.CurrentUICulture.Name;
            req.Timeout = req.ReadWriteTimeout = 5000;
            if (bearer != null) req.Headers[HttpRequestHeader.Authorization] = "Bearer " + bearer;
            if (form != null)
            {
                req.Method = "POST";
                req.ContentType = "application/x-www-form-urlencoded";
                var data = Encoding.UTF8.GetBytes(form);
                req.ContentLength = data.Length;
                using (var output = req.GetRequestStream()) output.Write(data, 0, data.Length);
            }
            using (var response = req.GetResponse())
            {
                if (method == "PUT" || method == "DELETE")
                {
                    int status = (int)((HttpWebResponse)response).StatusCode;
                    if (status != 200 && status != 204) throw new InvalidDataException();
                    return null;
                }
                using (var reader = new StreamReader(response.GetResponseStream()))
                {
                    var buffer = new char[4096];
                    var text = new StringBuilder();
                    int n;
                    while ((n = reader.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        if (text.Length + n > 1048576) throw new InvalidDataException();
                        text.Append(buffer, 0, n);
                    }
                    return new JavaScriptSerializer().DeserializeObject(text.ToString());
                }
            }
        }

        private static void Exchange(string id, string form, int version, bool connecting)
        {
            var result = RequestJson("https://accounts.spotify.com/api/token", form + "&client_id=" + id, null);
            string fresh = Str(result, "access_token"), refresh = Str(result, "refresh_token");
            int seconds;
            if (fresh.Length == 0 || (connecting && refresh.Length == 0) ||
                !int.TryParse(Str(result, "expires_in"), out seconds) || seconds <= 0) throw new InvalidDataException();
            lock (Gate)
            {
                if (version != generation) throw new OperationCanceledException();
                if (refresh.Length != 0)
                    using (var key = Registry.CurrentUser.CreateSubKey(Key))
                        key.SetValue("Refresh", ProtectedData.Protect(Encoding.UTF8.GetBytes(id + "\n" + refresh),
                            null, DataProtectionScope.CurrentUser));
                access = fresh;
                expires = DateTime.UtcNow.AddSeconds(Math.Min(seconds, 3600) - 30);
                retry = DateTime.MinValue;
            }
        }

        internal static Track ParseQueue(object response, Track current, Action<Track> second = null, Action<Track> third = null)
        {
            var playing = ParseSong(Field(response, "currently_playing"));
            if (!SameQueueSong(playing, current) || (current.Length > 0 && Math.Abs(playing.Duration - current.Length) > 3)) return null;
            var items = Items(response, "queue").Take(3).ToArray();
            var next = ParseSong(items.FirstOrDefault());
            if (next != null && items.Length >= 2 && second != null)
            {
                var item = ParseSong(items[1]);
                second(item);
                if (item != null && items.Length == 3 && third != null) third(ParseSong(items[2]));
            }
            return next;
        }

        private static Track ParseSong(object item)
        {
            int duration;
            if (item == null || Str(item, "type") != "track" || Str(item, "is_local") == "True" ||
                !int.TryParse(Str(item, "duration_ms"), out duration) || duration < 1) return null;
            string artist = Str(Items(item, "artists").FirstOrDefault(), "name");
            string title = Str(item, "name");
            if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(title)) return null;
            return new Track { Title = title, Artist = artist, Album = Str(item, "album", "name"),
                Duration = duration / 1000.0, Player = SpotifyPlayer };
        }

        internal static Track Read(Track current, Action<Track> second, Action<Track> third = null)
        {
            int version;
            string bearer;
            lock (Gate)
            {
                if (DateTime.UtcNow < retry) return null;
                version = generation;
                bearer = DateTime.UtcNow < expires ? access : null;
            }
            try
            {
                if (bearer == null)
                {
                    using (var key = Registry.CurrentUser.OpenSubKey(Key))
                    {
                        var saved = key == null ? null : key.GetValue("Refresh") as byte[];
                        if (saved == null) return null;
                        var pair = Encoding.UTF8.GetString(ProtectedData.Unprotect(saved, null, DataProtectionScope.CurrentUser)).Split('\n');
                        if (pair.Length != 2 || !Regex.IsMatch(pair[0], "^[a-fA-F0-9]{32}$")) return null;
                        Exchange(pair[0], "grant_type=refresh_token&refresh_token=" + Uri.EscapeDataString(pair[1]), version, false);
                    }
                    lock (Gate) bearer = access;
                }
                var result = RequestJson("https://api.spotify.com/v1/me/player/queue", null, bearer);
                lock (Gate) return generation == version ? ParseQueue(result, current, second, third) : null;
            }
            catch (Exception error)
            {
                int delay = 60;
                var web = error as WebException;
                using (var response = web == null ? null : web.Response as HttpWebResponse)
                {
                    if (response != null)
                    {
                        int wait;
                        if (int.TryParse(response.Headers["Retry-After"], out wait)) delay = Math.Max(delay, wait);
                        if (response.StatusCode == HttpStatusCode.Unauthorized) lock (Gate) access = null;
                    }
                }
                lock (Gate) if (generation == version) retry = DateTime.UtcNow.AddSeconds(delay);
                return null;
            }
        }
    }
}
