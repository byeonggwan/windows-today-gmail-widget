// Google OAuth (loopback + PKCE, DPAPI-encrypted refresh tokens) and lightweight Gmail delta sync.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace TodayGmail
{
    sealed class OAuthClient
    {
        public string Id, Secret;

        public static OAuthClient Load(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
                var root = Json.Parse(File.ReadAllText(path, Encoding.UTF8));
                var o = Json.Obj(root, "installed") ?? root;
                var c = new OAuthClient
                {
                    Id = Json.Str(o, "client_id"),
                    Secret = Json.Str(o, "client_secret")
                };
                return string.IsNullOrEmpty(c.Id) ? null : c;
            }
            catch { return null; }
        }
    }

    sealed class GmailLabel
    {
        public string Id;
        public string Name;
        public bool IsSystem;
        public string BgHex;
        public string TextHex;
    }

    sealed class LabelBadge
    {
        public string Name;
        public string BgHex;
        public string TextHex;
    }

    sealed class GmailMessage
    {
        public string Id;
        public string ThreadId;
        public string AccountEmail;
        public int AccountIndex;
        public string FromName;
        public string Subject;
        public DateTime ReceivedLocal;
        public bool IsUnread;
        public HashSet<string> LabelIds = new HashSet<string>();
        public List<LabelBadge> DisplayLabels = new List<LabelBadge>();
        public int ThreadCount = 1;

        public string WebUrl
        {
            get
            {
                return "https://mail.google.com/mail/u/?authuser="
                    + Uri.EscapeDataString(AccountEmail ?? "")
                    + "#all/" + Uri.EscapeDataString(ThreadId ?? Id ?? "");
            }
        }
    }

    sealed class Account
    {
        public string Email;
        public string RefreshToken;
        public string AccessToken;
        public DateTime AccessExpiresUtc;
        public bool NeedsSignIn;
        public string LastError;

        // Selected Gmail label IDs (OR union). Defaults to INBOX.
        public List<string> SelectedLabels = new List<string>();

        // Cached labels from Gmail API.
        public List<GmailLabel> Labels = new List<GmailLabel>();
        public DateTime LabelsAtUtc;

        // Delta sync state for today.
        public string LastHistoryId;
        public DateTime CacheDate;
        public Dictionary<string, GmailMessage> TodayCache = new Dictionary<string, GmailMessage>();
        public bool ForceFullSync = true;
    }

    sealed class SignInRequiredException : Exception
    {
        public SignInRequiredException(string m) : base(m) { }
    }

    static class AccountStore
    {
        static readonly byte[] Entropy = Encoding.UTF8.GetBytes("TodayGmail.refresh-token.v1");

        public static List<Account> Load(string path)
        {
            var list = new List<Account>();
            try
            {
                if (!File.Exists(path)) return list;
                var arr = new JavaScriptSerializer().Deserialize<ArrayList>(File.ReadAllText(path, Encoding.UTF8));
                if (arr == null) return list;
                foreach (Dictionary<string, object> o in arr)
                {
                    var a = new Account { Email = Json.Str(o, "email") };
                    try
                    {
                        var enc = Convert.FromBase64String(Json.Str(o, "refresh") ?? "");
                        a.RefreshToken = Encoding.UTF8.GetString(ProtectedData.Unprotect(enc, Entropy, DataProtectionScope.CurrentUser));
                    }
                    catch { a.NeedsSignIn = true; }

                    var lbls = Json.Arr(o, "labels");
                    foreach (object item in lbls)
                    {
                        if (item != null && !string.IsNullOrEmpty(item.ToString()))
                            a.SelectedLabels.Add(item.ToString());
                    }
                    if (a.SelectedLabels.Count == 0) a.SelectedLabels.Add("INBOX");
                    if (!string.IsNullOrEmpty(a.Email)) list.Add(a);
                }
            }
            catch { }
            return list;
        }

        public static void Save(string path, List<Account> accounts)
        {
            var arr = new List<Dictionary<string, object>>();
            foreach (var a in accounts)
            {
                var d = new Dictionary<string, object>();
                d["email"] = a.Email;
                if (!string.IsNullOrEmpty(a.RefreshToken))
                    d["refresh"] = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(a.RefreshToken), Entropy, DataProtectionScope.CurrentUser));
                d["labels"] = a.SelectedLabels.Count > 0 ? a.SelectedLabels : new List<string> { "INBOX" };
                arr.Add(d);
            }
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, new JavaScriptSerializer().Serialize(arr), new UTF8Encoding(false));
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }
    }

    static class GoogleAuth
    {
        const string AuthUrl = "https://accounts.google.com/o/oauth2/v2/auth";
        const string TokenUrl = "https://oauth2.googleapis.com/token";
        const string RevokeUrl = "https://oauth2.googleapis.com/revoke";
        const string Scope = "openid email https://www.googleapis.com/auth/gmail.readonly";

        public static Account SignIn(OAuthClient client)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                string redirect = "http://127.0.0.1:" + port + "/";
                string verifier = RandomUrlSafe(48);
                string challenge = Base64Url(SHA256.Create().ComputeHash(Encoding.ASCII.GetBytes(verifier)));
                string state = RandomUrlSafe(16);

                string url = AuthUrl
                    + "?client_id=" + Uri.EscapeDataString(client.Id)
                    + "&redirect_uri=" + Uri.EscapeDataString(redirect)
                    + "&response_type=code"
                    + "&scope=" + Uri.EscapeDataString(Scope)
                    + "&code_challenge=" + challenge + "&code_challenge_method=S256"
                    + "&access_type=offline&prompt=" + Uri.EscapeDataString("consent select_account")
                    + "&state=" + state;
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

                var deadline = DateTime.UtcNow.AddMinutes(5);
                string code = null, error = null, gotState = null;
                while (code == null && error == null)
                {
                    var left = deadline - DateTime.UtcNow;
                    var accept = listener.AcceptTcpClientAsync();
                    if (left <= TimeSpan.Zero || !accept.Wait(left))
                        throw new TimeoutException(Bwui.Text.T("로그인 시간이 지났어요", "Sign-in timed out"));
                    using (var tcp = accept.Result)
                    using (var stream = tcp.GetStream())
                    {
                        Dictionary<string, string> query;
                        try { query = ReadRequestQuery(stream); } catch (IOException) { continue; }
                        code = Get(query, "code");
                        error = Get(query, "error");
                        gotState = Get(query, "state");
                        if (code == null && error == null) { WriteResponse(stream, 404, "Not found"); continue; }
                        WriteResponse(stream, 200, code != null
                            ? Bwui.Text.T("로그인이 완료되었습니다. 이 창을 닫고 위젯으로 돌아가세요.", "Signed in. You can close this tab and return to the widget.")
                            : Bwui.Text.T("로그인이 취소되었습니다: ", "Sign-in cancelled: ") + error);
                    }
                }
                if (error != null) throw new Exception(error);
                if (gotState != state) throw new Exception("OAuth state mismatch");

                var form = "code=" + Uri.EscapeDataString(code)
                    + "&client_id=" + Uri.EscapeDataString(client.Id)
                    + (string.IsNullOrEmpty(client.Secret) ? "" : "&client_secret=" + Uri.EscapeDataString(client.Secret))
                    + "&redirect_uri=" + Uri.EscapeDataString(redirect)
                    + "&code_verifier=" + Uri.EscapeDataString(verifier)
                    + "&grant_type=authorization_code";
                var tok = PostForm(TokenUrl, form);
                string access = Json.Str(tok, "access_token");
                string refresh = Json.Str(tok, "refresh_token");
                double exp = Json.Num(tok, "expires_in", 3500);
                if (string.IsNullOrEmpty(access)) throw new Exception("No access token returned");

                string email = FetchEmail(access);
                var acc = new Account
                {
                    Email = email,
                    RefreshToken = refresh,
                    AccessToken = access,
                    AccessExpiresUtc = DateTime.UtcNow.AddSeconds(exp - 60),
                    ForceFullSync = true
                };
                acc.SelectedLabels.Add("INBOX");
                return acc;
            }
            finally
            {
                try { listener.Stop(); } catch { }
            }
        }

        public static string EnsureAccessToken(OAuthClient client, Account acc)
        {
            if (!string.IsNullOrEmpty(acc.AccessToken) && DateTime.UtcNow < acc.AccessExpiresUtc)
                return acc.AccessToken;
            if (string.IsNullOrEmpty(acc.RefreshToken))
            {
                acc.NeedsSignIn = true;
                throw new SignInRequiredException("Missing refresh token");
            }
            var form = "client_id=" + Uri.EscapeDataString(client.Id)
                + (string.IsNullOrEmpty(client.Secret) ? "" : "&client_secret=" + Uri.EscapeDataString(client.Secret))
                + "&refresh_token=" + Uri.EscapeDataString(acc.RefreshToken)
                + "&grant_type=refresh_token";
            try
            {
                var tok = PostForm(TokenUrl, form);
                acc.AccessToken = Json.Str(tok, "access_token");
                acc.AccessExpiresUtc = DateTime.UtcNow.AddSeconds(Json.Num(tok, "expires_in", 3500) - 60);
                acc.NeedsSignIn = false;
                return acc.AccessToken;
            }
            catch (WebException ex)
            {
                var body = Http.ErrorBody(ex);
                if (body.IndexOf("invalid_grant", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    acc.NeedsSignIn = true;
                    throw new SignInRequiredException("invalid_grant");
                }
                throw;
            }
        }

        public static void Revoke(string token)
        {
            if (string.IsNullOrEmpty(token)) return;
            try { PostForm(RevokeUrl, "token=" + Uri.EscapeDataString(token)); } catch { }
        }

        static string FetchEmail(string accessToken)
        {
            var req = Http.Request("https://www.googleapis.com/gmail/v1/users/me/profile?fields=emailAddress", "GET", accessToken);
            var obj = Json.Parse(Http.Read(req));
            var email = Json.Str(obj, "emailAddress");
            if (string.IsNullOrEmpty(email)) throw new Exception("Could not read Gmail profile email");
            return email;
        }

        static Dictionary<string, object> PostForm(string url, string form)
        {
            var req = Http.Request(url, "POST", null);
            req.ContentType = "application/x-www-form-urlencoded";
            var bytes = Encoding.UTF8.GetBytes(form);
            req.ContentLength = bytes.Length;
            using (var s = req.GetRequestStream()) s.Write(bytes, 0, bytes.Length);
            return Json.Parse(Http.Read(req));
        }

        static Dictionary<string, string> ReadRequestQuery(NetworkStream stream)
        {
            var r = new StreamReader(stream, Encoding.ASCII, false, 1024, true);
            string line = r.ReadLine();
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(line)) return d;
            var parts = line.Split(' ');
            if (parts.Length < 2) return d;
            int q = parts[1].IndexOf('?');
            if (q < 0) return d;
            foreach (var kv in parts[1].Substring(q + 1).Split('&'))
            {
                int eq = kv.IndexOf('=');
                if (eq > 0) d[Uri.UnescapeDataString(kv.Substring(0, eq))] = Uri.UnescapeDataString(kv.Substring(eq + 1));
            }
            return d;
        }

        static void WriteResponse(NetworkStream stream, int code, string msg)
        {
            string html = "<!doctype html><html><head><meta charset='utf-8'><title>Today Gmail</title>"
                + "<style>body{font-family:'Segoe UI',sans-serif;padding:40px;color:#222;background:#f7f7f7;text-align:center;}</style>"
                + "</head><body><h3>" + WebUtility.HtmlEncode(msg) + "</h3></body></html>";
            var body = Encoding.UTF8.GetBytes(html);
            var hdr = Encoding.ASCII.GetBytes("HTTP/1.1 " + code + " OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: " + body.Length + "\r\nConnection: close\r\n\r\n");
            stream.Write(hdr, 0, hdr.Length);
            stream.Write(body, 0, body.Length);
            stream.Flush();
        }

        static string Get(Dictionary<string, string> d, string k)
        {
            string v; return d.TryGetValue(k, out v) ? v : null;
        }

        static string RandomUrlSafe(int bytes)
        {
            var b = new byte[bytes];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
            return Base64Url(b);
        }

        static string Base64Url(byte[] b)
        {
            return Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }
    }

    static class GmailApi
    {
        const string Api = "https://www.googleapis.com/gmail/v1/users/me";
        static readonly DateTime UnixEpochUtc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        static readonly Dictionary<string, string> SystemLabelOrder = new Dictionary<string, string>
        {
            { "INBOX", "1" },
            { "IMPORTANT", "2" },
            { "STARRED", "3" },
            { "CATEGORY_PERSONAL", "4" },
            { "CATEGORY_UPDATES", "5" }
        };

        public static string SystemLabelDisplay(string id)
        {
            if (id == "INBOX") return Bwui.Text.T("받은편지함 (INBOX)", "Inbox (INBOX)");
            if (id == "IMPORTANT") return Bwui.Text.T("중요 (IMPORTANT)", "Important");
            if (id == "STARRED") return Bwui.Text.T("별표 (STARRED)", "Starred");
            if (id == "CATEGORY_PERSONAL") return Bwui.Text.T("기본 카테고리", "Primary");
            if (id == "CATEGORY_UPDATES") return Bwui.Text.T("업데이트 카테고리", "Updates");
            return id;
        }

        public static List<GmailLabel> FetchLabels(string token)
        {
            var json = Get(token, "/labels?fields=labels(id,name,type,color)");
            var root = Json.Parse(json);
            var sys = new List<GmailLabel>();
            var usr = new List<GmailLabel>();
            foreach (Dictionary<string, object> o in Json.Arr(root, "labels"))
            {
                string id = Json.Str(o, "id");
                string name = Json.Str(o, "name");
                string type = Json.Str(o, "type");
                if (string.IsNullOrEmpty(id)) continue;
                if (type == "system")
                {
                    if (SystemLabelOrder.ContainsKey(id))
                        sys.Add(new GmailLabel { Id = id, Name = SystemLabelDisplay(id), IsSystem = true });
                }
                else
                {
                    var col = Json.Obj(o, "color");
                    usr.Add(new GmailLabel
                    {
                        Id = id,
                        Name = name ?? id,
                        IsSystem = false,
                        BgHex = col != null ? Json.Str(col, "backgroundColor") : null,
                        TextHex = col != null ? Json.Str(col, "textColor") : null
                    });
                }
            }
            sys.Sort((a, b) => string.Compare(SystemLabelOrder[a.Id], SystemLabelOrder[b.Id], StringComparison.Ordinal));
            usr.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));
            var all = new List<GmailLabel>();
            all.AddRange(sys);
            all.AddRange(usr);
            return all;
        }

        /// <summary>
        /// Syncs today's messages for one account. Uses Gmail history.list for minimal bandwidth
        /// when a previous historyId for today exists; falls back to full per-label query on day change or 404.
        /// Returns true if the visible cache changed.
        /// </summary>
        public static bool SyncToday(OAuthClient client, Account acc, int accountIndex, DateTime localDay)
        {
            string token = GoogleAuth.EnsureAccessToken(client, acc);

            // Refresh label list periodically (every 6 hours or if empty).
            if (acc.Labels.Count == 0 || (DateTime.UtcNow - acc.LabelsAtUtc).TotalHours >= 6)
            {
                try
                {
                    acc.Labels = FetchLabels(token);
                    acc.LabelsAtUtc = DateTime.UtcNow;
                }
                catch (Exception ex) { Diag.Log("labels " + acc.Email + ": " + ex.Message); }
            }

            if (acc.SelectedLabels.Count == 0) acc.SelectedLabels.Add("INBOX");
            var selectedSet = new HashSet<string>(acc.SelectedLabels);
            var labelMap = BuildLabelMap(acc.Labels);

            bool dayChanged = acc.CacheDate != localDay;
            if (dayChanged || acc.ForceFullSync || string.IsNullOrEmpty(acc.LastHistoryId))
            {
                return FullSyncToday(token, acc, accountIndex, localDay, selectedSet, labelMap);
            }

            // Lightweight delta check via history.list (~500 bytes when unchanged).
            try
            {
                string histJson = Get(token, "/history?startHistoryId=" + Uri.EscapeDataString(acc.LastHistoryId)
                    + "&historyTypes=messageAdded&historyTypes=labelAdded&historyTypes=labelRemoved"
                    + "&fields=historyId,history(messagesAdded(message(id,threadId,labelIds)),labelsAdded(message(id,labelIds)),labelsRemoved(message(id,labelIds)))");
                var root = Json.Parse(histJson);
                string newHist = Json.Str(root, "historyId");
                if (!string.IsNullOrEmpty(newHist)) acc.LastHistoryId = newHist;

                var histArr = Json.Arr(root, "history");
                if (histArr.Count == 0)
                {
                    acc.LastError = null;
                    return false;
                }

                var toFetch = new HashSet<string>();
                bool changed = false;

                foreach (Dictionary<string, object> h in histArr)
                {
                    foreach (Dictionary<string, object> added in Json.Arr(h, "messagesAdded"))
                    {
                        var m = Json.Obj(added, "message");
                        if (m == null) continue;
                        string mid = Json.Str(m, "id");
                        var lbls = ReadLabelSet(m);
                        if (!string.IsNullOrEmpty(mid) && Intersects(lbls, selectedSet))
                        {
                            if (!acc.TodayCache.ContainsKey(mid)) toFetch.Add(mid);
                        }
                    }
                    foreach (Dictionary<string, object> la in Json.Arr(h, "labelsAdded"))
                    {
                        var m = Json.Obj(la, "message");
                        if (m == null) continue;
                        string mid = Json.Str(m, "id");
                        var lbls = ReadLabelSet(m);
                        if (string.IsNullOrEmpty(mid)) continue;
                        GmailMessage cached;
                        if (acc.TodayCache.TryGetValue(mid, out cached))
                        {
                            cached.LabelIds = lbls;
                            cached.IsUnread = lbls.Contains("UNREAD");
                            cached.DisplayLabels = PickDisplayLabels(lbls, labelMap);
                            changed = true;
                        }
                        else if (Intersects(lbls, selectedSet))
                        {
                            toFetch.Add(mid);
                        }
                    }
                    foreach (Dictionary<string, object> lr in Json.Arr(h, "labelsRemoved"))
                    {
                        var m = Json.Obj(lr, "message");
                        if (m == null) continue;
                        string mid = Json.Str(m, "id");
                        var lbls = ReadLabelSet(m);
                        if (string.IsNullOrEmpty(mid)) continue;
                        GmailMessage cached;
                        if (acc.TodayCache.TryGetValue(mid, out cached))
                        {
                            cached.LabelIds = lbls;
                            cached.IsUnread = lbls.Contains("UNREAD");
                            cached.DisplayLabels = PickDisplayLabels(lbls, labelMap);
                            changed = true;
                        }
                    }
                }

                foreach (var mid in toFetch)
                {
                    try
                    {
                        var msg = FetchMetadata(token, mid, acc.Email, accountIndex, labelMap);
                        if (msg != null && msg.ReceivedLocal >= localDay && msg.ReceivedLocal < localDay.AddDays(1)
                            && Intersects(msg.LabelIds, selectedSet))
                        {
                            acc.TodayCache[mid] = msg;
                            changed = true;
                        }
                    }
                    catch { }
                }

                // Prune messages that no longer match selected labels or belong to another day.
                var toRemove = new List<string>();
                foreach (var kv in acc.TodayCache)
                {
                    var m = kv.Value;
                    if (m.ReceivedLocal < localDay || m.ReceivedLocal >= localDay.AddDays(1)
                        || !Intersects(m.LabelIds, selectedSet) || m.LabelIds.Contains("TRASH") || m.LabelIds.Contains("SPAM"))
                        toRemove.Add(kv.Key);
                }
                foreach (var k in toRemove) { acc.TodayCache.Remove(k); changed = true; }

                acc.LastError = null;
                return changed;
            }
            catch (WebException ex)
            {
                var resp = ex.Response as HttpWebResponse;
                if (resp != null && (int)resp.StatusCode == 404)
                {
                    // historyId too old — rebuild today's cache cleanly.
                    return FullSyncToday(token, acc, accountIndex, localDay, selectedSet, labelMap);
                }
                throw;
            }
        }

        static bool FullSyncToday(string token, Account acc, int accountIndex, DateTime localDay,
            HashSet<string> selectedSet, Dictionary<string, GmailLabel> labelMap)
        {
            long midnightUnix = (long)(localDay.ToUniversalTime() - UnixEpochUtc).TotalSeconds;
            long nextDayUnix = (long)(localDay.AddDays(1).ToUniversalTime() - UnixEpochUtc).TotalSeconds;

            var prof = Json.Parse(Get(token, "/profile?fields=historyId"));
            acc.LastHistoryId = Json.Str(prof, "historyId");

            // Union message IDs across all selected labels (OR semantics).
            var ids = new HashSet<string>();
            string q = "after:" + midnightUnix + " before:" + nextDayUnix;
            foreach (var labelId in acc.SelectedLabels)
            {
                string path = "/messages?labelIds=" + Uri.EscapeDataString(labelId)
                    + "&q=" + Uri.EscapeDataString(q)
                    + "&maxResults=35&fields=messages(id)";
                var listObj = Json.Parse(Get(token, path));
                foreach (Dictionary<string, object> item in Json.Arr(listObj, "messages"))
                {
                    string mid = Json.Str(item, "id");
                    if (!string.IsNullOrEmpty(mid)) ids.Add(mid);
                }
            }

            var nextCache = new Dictionary<string, GmailMessage>();
            foreach (var mid in ids)
            {
                GmailMessage existing;
                if (acc.CacheDate == localDay && acc.TodayCache.TryGetValue(mid, out existing))
                {
                    try
                    {
                        var minObj = Json.Parse(Get(token, "/messages/" + Uri.EscapeDataString(mid) + "?format=minimal&fields=labelIds"));
                        var freshLbls = ReadLabelSet(minObj);
                        if (!freshLbls.Contains("TRASH") && !freshLbls.Contains("SPAM"))
                        {
                            existing.LabelIds = freshLbls;
                            existing.IsUnread = freshLbls.Contains("UNREAD");
                            existing.AccountIndex = accountIndex;
                            existing.DisplayLabels = PickDisplayLabels(freshLbls, labelMap);
                            nextCache[mid] = existing;
                        }
                    }
                    catch
                    {
                        existing.AccountIndex = accountIndex;
                        existing.DisplayLabels = PickDisplayLabels(existing.LabelIds, labelMap);
                        nextCache[mid] = existing;
                    }
                    continue;
                }
                try
                {
                    var msg = FetchMetadata(token, mid, acc.Email, accountIndex, labelMap);
                    if (msg != null && msg.ReceivedLocal >= localDay && msg.ReceivedLocal < localDay.AddDays(1)
                        && !msg.LabelIds.Contains("TRASH") && !msg.LabelIds.Contains("SPAM"))
                        nextCache[mid] = msg;
                }
                catch { }
            }

            acc.TodayCache = nextCache;
            acc.CacheDate = localDay;
            acc.ForceFullSync = false;
            acc.LastError = null;
            return true;
        }

        static GmailMessage FetchMetadata(string token, string messageId, string accountEmail, int accountIndex, Dictionary<string, GmailLabel> labelMap)
        {
            string path = "/messages/" + Uri.EscapeDataString(messageId)
                + "?format=metadata&metadataHeaders=From&metadataHeaders=Subject&metadataHeaders=Date"
                + "&fields=id,threadId,labelIds,internalDate,payload/headers";
            var obj = Json.Parse(Get(token, path));
            if (obj == null) return null;

            var lbls = ReadLabelSet(obj);
            string fromRaw = "", subject = "";
            var payload = Json.Obj(obj, "payload");
            if (payload != null)
            {
                foreach (Dictionary<string, object> h in Json.Arr(payload, "headers"))
                {
                    string n = Json.Str(h, "name");
                    string v = Json.Str(h, "value") ?? "";
                    if (string.Equals(n, "From", StringComparison.OrdinalIgnoreCase)) fromRaw = v;
                    else if (string.Equals(n, "Subject", StringComparison.OrdinalIgnoreCase)) subject = v;
                }
            }

            long ms = (long)Json.Num(obj, "internalDate", 0);
            DateTime received = ms > 0
                ? UnixEpochUtc.AddMilliseconds(ms).ToLocalTime()
                : DateTime.Now;

            return new GmailMessage
            {
                Id = Json.Str(obj, "id"),
                ThreadId = Json.Str(obj, "threadId"),
                AccountEmail = accountEmail,
                AccountIndex = accountIndex,
                FromName = CleanSender(fromRaw),
                Subject = string.IsNullOrWhiteSpace(subject) ? Bwui.Text.T("(제목 없음)", "(No subject)") : subject.Trim(),
                ReceivedLocal = received,
                IsUnread = lbls.Contains("UNREAD"),
                LabelIds = lbls,
                DisplayLabels = PickDisplayLabels(lbls, labelMap)
            };
        }

        /// <summary>Merges all accounts' cached messages for today, deduplicating by thread (latest message per thread).</summary>
        public static List<GmailMessage> CollectToday(List<Account> accounts, bool unreadOnly)
        {
            var byThread = new Dictionary<string, GmailMessage>();
            var counts = new Dictionary<string, int>();

            for (int i = 0; i < accounts.Count; i++)
            {
                var acc = accounts[i];
                foreach (var m in acc.TodayCache.Values)
                {
                    if (unreadOnly && !m.IsUnread) continue;
                    string key = acc.Email + "|" + (m.ThreadId ?? m.Id);
                    int c;
                    counts.TryGetValue(key, out c);
                    counts[key] = c + 1;

                    GmailMessage prev;
                    if (!byThread.TryGetValue(key, out prev) || m.ReceivedLocal > prev.ReceivedLocal)
                    {
                        m.AccountIndex = i;
                        byThread[key] = m;
                    }
                }
            }

            var list = new List<GmailMessage>();
            foreach (var kv in byThread)
            {
                var m = kv.Value;
                m.ThreadCount = counts[kv.Key];
                list.Add(m);
            }
            list.Sort((a, b) => b.ReceivedLocal.CompareTo(a.ReceivedLocal));
            return list;
        }

        static Dictionary<string, GmailLabel> BuildLabelMap(List<GmailLabel> labels)
        {
            var map = new Dictionary<string, GmailLabel>();
            foreach (var l in labels)
            {
                if (!l.IsSystem) map[l.Id] = l;
            }
            return map;
        }

        static List<LabelBadge> PickDisplayLabels(HashSet<string> ids, Dictionary<string, GmailLabel> userMap)
        {
            var res = new List<LabelBadge>();
            foreach (var id in ids)
            {
                GmailLabel lbl;
                if (userMap.TryGetValue(id, out lbl))
                {
                    string name = lbl.Name ?? id;
                    int slash = name.LastIndexOf('/');
                    string shortName = slash >= 0 && slash + 1 < name.Length ? name.Substring(slash + 1) : name;
                    res.Add(new LabelBadge { Name = shortName, BgHex = lbl.BgHex, TextHex = lbl.TextHex });
                }
            }
            res.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));
            return res;
        }

        static HashSet<string> ReadLabelSet(Dictionary<string, object> msg)
        {
            var set = new HashSet<string>();
            foreach (object o in Json.Arr(msg, "labelIds"))
                if (o != null) set.Add(o.ToString());
            return set;
        }

        static bool Intersects(HashSet<string> a, HashSet<string> b)
        {
            foreach (var x in a) if (b.Contains(x)) return true;
            return false;
        }

        static string CleanSender(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return Bwui.Text.T("알 수 없음", "Unknown");
            string s = raw.Trim();
            int lt = s.IndexOf('<');
            if (lt > 0) s = s.Substring(0, lt).Trim();
            s = s.Trim('"', '\'', ' ');
            // Remove " via group" suffix often added by Google Groups.
            int via = s.IndexOf(" via ", StringComparison.OrdinalIgnoreCase);
            if (via > 0) s = s.Substring(0, via).Trim('"', '\'', ' ');
            return string.IsNullOrEmpty(s) ? raw.Trim() : s;
        }

        static string Get(string token, string path)
        {
            var req = Http.Request(Api + path, "GET", token);
            return Http.Read(req);
        }
    }

    static class Diag
    {
        static readonly object gate = new object();

        public static void Log(string line)
        {
            try
            {
                lock (gate)
                {
                    var path = Path.Combine(Bwui.App.DataDir("TodayGmail"), "error.log");
                    if (File.Exists(path) && new FileInfo(path).Length > 128 * 1024) File.Delete(path);
                    File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " v" + Bwui.AppInfo.Version + "  " + line + "\r\n");
                }
            }
            catch { }
        }
    }

    static class Http
    {
        public static HttpWebRequest Request(string url, string method, string bearer)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            if (ServicePointManager.DefaultConnectionLimit < 16) ServicePointManager.DefaultConnectionLimit = 16;
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = method;
            req.UserAgent = "TodayGmailWidget";
            req.Timeout = 20000;
            req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            if (bearer != null) req.Headers[HttpRequestHeader.Authorization] = "Bearer " + bearer;
            return req;
        }

        public static string Read(HttpWebRequest req)
        {
            using (var resp = req.GetResponse())
            using (var r = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                return r.ReadToEnd();
        }

        public static string ErrorBody(WebException ex)
        {
            try
            {
                if (ex.Response == null) return "";
                using (var r = new StreamReader(ex.Response.GetResponseStream(), Encoding.UTF8))
                    return r.ReadToEnd();
            }
            catch { return ""; }
        }
    }

    static class Json
    {
        public static Dictionary<string, object> Parse(string s)
        {
            return new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, object>>(s);
        }

        public static Dictionary<string, object> Obj(Dictionary<string, object> d, string k)
        {
            object v; return d != null && d.TryGetValue(k, out v) ? v as Dictionary<string, object> : null;
        }

        public static ArrayList Arr(Dictionary<string, object> d, string k)
        {
            object v; return d != null && d.TryGetValue(k, out v) && v is ArrayList ? (ArrayList)v : new ArrayList();
        }

        public static string Str(Dictionary<string, object> d, string k)
        {
            object v; return d != null && d.TryGetValue(k, out v) && v != null ? v.ToString() : null;
        }

        public static double Num(Dictionary<string, object> d, string k, double def)
        {
            object v;
            if (d == null || !d.TryGetValue(k, out v) || v == null) return def;
            try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); } catch { return def; }
        }
    }
}
