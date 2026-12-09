// Today Gmail widget — today's emails from selected labels across all signed-in Google accounts.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Bwui;
using Microsoft.Win32;

namespace TodayGmail
{
    static class Ticker
    {
        const double PixelsPerSecond = 42;

        public static void Start(TextBlock t, FrameworkElement box)
        {
            if (!SystemParameters.ClientAreaAnimation) return;
            t.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double full = t.DesiredSize.Width, room = box.ActualWidth;
            double overflow = full - room;
            if (room <= 0 || overflow <= 1) return;

            t.TextTrimming = TextTrimming.None;
            t.Width = full;
            t.Margin = new Thickness(0, 0, -overflow, 0);
            var shift = new TranslateTransform();
            t.RenderTransform = shift;

            var scroll = TimeSpan.FromSeconds(overflow / PixelsPerSecond);
            var holdStart = TimeSpan.FromSeconds(0.55);
            var holdEnd = TimeSpan.FromSeconds(1.1);
            var anim = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
            anim.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            anim.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(holdStart)));
            anim.KeyFrames.Add(new LinearDoubleKeyFrame(-overflow, KeyTime.FromTimeSpan(holdStart + scroll)));
            anim.KeyFrames.Add(new LinearDoubleKeyFrame(-overflow, KeyTime.FromTimeSpan(holdStart + scroll + holdEnd)));
            shift.BeginAnimation(TranslateTransform.XProperty, anim);
        }

        public static void Stop(TextBlock t)
        {
            var shift = t.RenderTransform as TranslateTransform;
            if (shift != null) shift.BeginAnimation(TranslateTransform.XProperty, null);
            t.RenderTransform = Transform.Identity;
            t.Width = double.NaN;
            t.Margin = new Thickness(0);
            t.TextTrimming = TextTrimming.CharacterEllipsis;
        }
    }

    static class SubjectCleaner
    {
        static readonly Regex LeadingReplyFwd = new Regex(@"^(\s*(re|fw|fwd)\s*[:：]\s*|\s*\[(re|fw|fwd)\]\s*)+", RegexOptions.IgnoreCase);
        static readonly Regex DecorSymbols = new Regex(@"[★☆※■□▶▷◆◇●○!]{2,}");
        static readonly Regex MultiSpace = new Regex(@"\s{2,}");

        /// <summary>
        /// Strips universal repetitive prefixes (Re:/Fwd:/[FW]/decorative symbols) plus any
        /// user-configured prefixes from settings.txt ("strip_prefixes", comma-separated)
        /// so the core topic stays readable in a narrow desktop widget.
        /// Full original subject remains available in the row tooltip.
        /// </summary>
        public static string Clean(string raw, string[] customPrefixes)
        {
            if (string.IsNullOrWhiteSpace(raw)) return raw ?? "";
            string s = raw.Trim();

            for (int pass = 0; pass < 4; pass++)
            {
                string before = s;
                s = LeadingReplyFwd.Replace(s, "").TrimStart();
                if (customPrefixes != null)
                {
                    foreach (var p in customPrefixes)
                    {
                        if (!string.IsNullOrEmpty(p) && s.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                            s = s.Substring(p.Length).TrimStart();
                    }
                }
                if (s == before) break;
            }

            s = DecorSymbols.Replace(s, " ").Trim();
            s = MultiSpace.Replace(s, " ").Trim();
            return string.IsNullOrEmpty(s) ? raw.Trim() : s;
        }
    }

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            Bwui.App.Run("TodayGmail", args, () => new GmailWidget());
        }
    }

    sealed class GmailWidget : BwuiWindow
    {
        const string Id = "TodayGmail";
        const string MailGlyph = "\uE715";
        const string RefreshGlyph = "\uE72C";
        const string OpenGlyph = "\uE8A7";

        static readonly Color AccentL = Palette.Hex("#C5221F"), AccentD = Palette.Hex("#F28B82");
        static readonly Color[] AccountL = { Palette.Hex("#1A73E8"), Palette.Hex("#188038"), Palette.Hex("#C5221F"), Palette.Hex("#8430CE"), Palette.Hex("#B06000") };
        static readonly Color[] AccountD = { Palette.Hex("#8AB4F8"), Palette.Hex("#81C995"), Palette.Hex("#F28B82"), Palette.Hex("#C58AF9"), Palette.Hex("#FDD663") };

        readonly string accountsPath;
        readonly string clientPath;
        OAuthClient oauthClient;
        List<Account> accounts = new List<Account>();
        List<GmailMessage> visibleMessages = new List<GmailMessage>();

        DateTime currentDay = DateTime.Today;
        DateTime? lastSyncUtc;
        bool isLoading;
        bool isSyncing;
        bool isSigningIn;
        string globalError;
        bool unreadOnly;
        bool cleanSubjects = true;
        string[] customPrefixes = new string[0];
        int intervalSeconds = 60;
        int pageIndex;

        DispatcherTimer pollTimer;
        DispatcherTimer midnightTimer;
        DispatcherTimer pageResetTimer;
        DispatcherTimer clickConfirmTimer;

        public GmailWidget() : base(Id, Text.T("오늘 메일", "Today Gmail"))
        {
            AnchorBottom = false;
            AnchorRight = true;

            accountsPath = System.IO.Path.Combine(Settings.Dir, "accounts.json");
            clientPath = System.IO.Path.Combine(Settings.Dir, "oauth-client.json");
            unreadOnly = Settings.Get("unread_only", "true") == "true";
            cleanSubjects = Settings.Get("clean_subjects", "true") != "false";
            customPrefixes = ParsePrefixes(Settings.Get("strip_prefixes", ""));
            int parsed;
            if (int.TryParse(Settings.Get("interval_sec", "60"), out parsed) && parsed >= 30 && parsed <= 600)
                intervalSeconds = parsed;

            if (App.IsSnapshot)
            {
                SetupSnapshotState();
                Render();
                return;
            }

            oauthClient = LoadOAuthClient();
            accounts = AccountStore.Load(accountsPath);
            if (accounts.Count > 0) isLoading = true;

            pollTimer = new DispatcherTimer();
            pollTimer.Tick += (s, e) => TriggerSync(false);
            ApplyPollInterval();

            midnightTimer = new DispatcherTimer();
            midnightTimer.Tick += (s, e) => OnMidnightReset();
            ScheduleMidnight();

            pageResetTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
            pageResetTimer.Tick += (s, e) =>
            {
                pageResetTimer.Stop();
                if (pageIndex != 0) { pageIndex = 0; Render(); }
            };

            clickConfirmTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
            clickConfirmTimer.Tick += (s, e) =>
            {
                clickConfirmTimer.Stop();
                TriggerSync(false);
            };

            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            Closed += (s, e) =>
            {
                SystemEvents.PowerModeChanged -= OnPowerModeChanged;
                if (pollTimer != null) pollTimer.Stop();
                if (midnightTimer != null) midnightTimer.Stop();
                if (pageResetTimer != null) pageResetTimer.Stop();
                if (clickConfirmTimer != null) clickConfirmTimer.Stop();
            };

            Render();
            if (oauthClient != null && accounts.Count > 0) TriggerSync(true);
        }

        protected override WidgetSize[] SupportedSizes
        {
            get { return new[] { WidgetSize.Regular, WidgetSize.Compact, WidgetSize.Wide }; }
        }

        protected override bool CanRefresh { get { return true; } }

        protected override void RefreshNow()
        {
            TriggerSync(true);
        }

        protected override UpdateSource Updates
        {
            get { return new UpdateSource("byeonggwan", "windows-today-gmail-widget", "TodayGmail.exe"); }
        }

        int PageSize
        {
            get
            {
                if (CurrentSize == WidgetSize.Compact) return 6;
                if (CurrentSize == WidgetSize.Wide) return 8;
                return 5;
            }
        }

        // ---------- OAuth client resolution ----------

        OAuthClient LoadOAuthClient()
        {
            if (!string.IsNullOrEmpty(OAuthConfig.ClientId))
                return new OAuthClient { Id = OAuthConfig.ClientId, Secret = OAuthConfig.ClientSecret };
            var c = OAuthClient.Load(clientPath);
            if (c != null) return c;
            var beside = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "oauth-client.json");
            return OAuthClient.Load(beside);
        }

        void ChooseOAuthClientFile()
        {
            var dlg = new OpenFileDialog
            {
                Title = Text.T("Google OAuth 클라이언트 JSON 선택", "Choose Google OAuth client JSON"),
                Filter = "JSON files (*.json)|*.json|All files (*.*)|*.*"
            };
            if (dlg.ShowDialog() != true) return;
            var loaded = OAuthClient.Load(dlg.FileName);
            if (loaded == null)
            {
                globalError = Text.T("유효한 OAuth 클라이언트 JSON 파일이 아닙니다.", "Not a valid Google OAuth client JSON file.");
                Render();
                return;
            }
            try
            {
                Directory.CreateDirectory(Settings.Dir);
                File.Copy(dlg.FileName, clientPath, true);
            }
            catch { }
            oauthClient = loaded;
            globalError = null;
            Render();
            if (accounts.Count == 0) BeginAddAccount();
            else TriggerSync(true);
        }

        // ---------- Timers & day rollover (AC 3, AC 4) ----------

        void ApplyPollInterval()
        {
            if (pollTimer == null) return;
            pollTimer.Stop();
            int sec = intervalSeconds;
            if (IsOnBattery()) sec = sec * 2;
            pollTimer.Interval = TimeSpan.FromSeconds(sec);
            pollTimer.Start();
        }

        void ScheduleMidnight()
        {
            if (midnightTimer == null) return;
            midnightTimer.Stop();
            var next = DateTime.Today.AddDays(1).AddSeconds(2);
            var delay = next - DateTime.Now;
            if (delay < TimeSpan.FromSeconds(5)) delay = TimeSpan.FromSeconds(5);
            midnightTimer.Interval = delay;
            midnightTimer.Start();
        }

        void OnMidnightReset()
        {
            currentDay = DateTime.Today;
            pageIndex = 0;
            foreach (var a in accounts)
            {
                a.TodayCache.Clear();
                a.CacheDate = DateTime.MinValue;
                a.ForceFullSync = true;
            }
            visibleMessages = new List<GmailMessage>();
            Render();
            ScheduleMidnight();
            TriggerSync(true);
        }

        void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (e.Mode == PowerModes.StatusChange)
                {
                    ApplyPollInterval();
                }
                else if (e.Mode == PowerModes.Resume)
                {
                    if (DateTime.Today != currentDay) OnMidnightReset();
                    else TriggerSync(false);
                }
            }));
        }

        void GoToPage(int next)
        {
            int totalPages = Math.Max(1, (visibleMessages.Count + PageSize - 1) / PageSize);
            if (next < 0) next = 0;
            if (next >= totalPages) next = totalPages - 1;
            if (next == pageIndex) return;
            pageIndex = next;
            if (pageResetTimer != null)
            {
                pageResetTimer.Stop();
                if (pageIndex > 0) pageResetTimer.Start();
            }
            Render();
        }

        static bool IsOnBattery()
        {
            try
            {
                SYSTEM_POWER_STATUS st;
                if (GetSystemPowerStatus(out st)) return st.ACLineStatus == 0;
            }
            catch { }
            return false;
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct SYSTEM_POWER_STATUS { public byte ACLineStatus, BatteryFlag, BatteryLifePercent, Reserved1; public int BatteryLifeTime, BatteryFullLifeTime; }
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS s);

        // ---------- Background sync & account management ----------

        void TriggerSync(bool forceFull)
        {
            if (App.IsSnapshot || oauthClient == null || accounts.Count == 0 || isSyncing) return;

            if (DateTime.Today != currentDay)
            {
                currentDay = DateTime.Today;
                pageIndex = 0;
                foreach (var a in accounts) { a.TodayCache.Clear(); a.ForceFullSync = true; }
            }
            if (forceFull)
            {
                foreach (var a in accounts) a.ForceFullSync = true;
            }

            isSyncing = true;
            var snapshotAccounts = new List<Account>(accounts);
            var day = currentDay;
            var client = oauthClient;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                bool anyChanged = false;
                bool anySuccess = false;
                string firstErr = null;

                for (int i = 0; i < snapshotAccounts.Count; i++)
                {
                    var acc = snapshotAccounts[i];
                    if (acc.NeedsSignIn) continue;
                    try
                    {
                        bool ch = GmailApi.SyncToday(client, acc, i, day);
                        if (ch) anyChanged = true;
                        anySuccess = true;
                    }
                    catch (SignInRequiredException ex)
                    {
                        acc.NeedsSignIn = true;
                        acc.LastError = ex.Message;
                        Diag.Log("auth " + acc.Email + ": " + ex.Message);
                    }
                    catch (Exception ex)
                    {
                        acc.LastError = ex.Message;
                        if (firstErr == null) firstErr = ex.Message;
                        Diag.Log("sync " + acc.Email + ": " + ex.Message);
                    }
                }

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    isSyncing = false;
                    isLoading = false;
                    if (anySuccess)
                    {
                        lastSyncUtc = DateTime.UtcNow;
                        globalError = null;
                    }
                    else if (firstErr != null)
                    {
                        globalError = Text.T("동기화 실패: 네트워크 상태를 확인하세요.", "Sync failed. Check your connection.");
                    }

                    if (anyChanged || forceFull || visibleMessages.Count == 0 || !anySuccess)
                    {
                        visibleMessages = GmailApi.CollectToday(accounts, unreadOnly);
                        int totalPages = Math.Max(1, (visibleMessages.Count + PageSize - 1) / PageSize);
                        if (pageIndex >= totalPages) pageIndex = totalPages - 1;
                        Render();
                    }
                }));
            });
        }

        void BeginAddAccount()
        {
            if (isSigningIn) return;
            if (oauthClient == null) { ChooseOAuthClientFile(); return; }
            isSigningIn = true;
            globalError = null;
            Render();

            var client = oauthClient;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var acc = GoogleAuth.SignIn(client);
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        isSigningIn = false;
                        int idx = accounts.FindIndex(a => string.Equals(a.Email, acc.Email, StringComparison.OrdinalIgnoreCase));
                        if (idx >= 0)
                        {
                            acc.SelectedLabels = accounts[idx].SelectedLabels;
                            accounts[idx] = acc;
                        }
                        else
                        {
                            accounts.Add(acc);
                        }
                        AccountStore.Save(accountsPath, accounts);
                        isLoading = true;
                        Render();
                        TriggerSync(true);
                    }));
                }
                catch (Exception ex)
                {
                    Diag.Log("signin: " + ex.Message);
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        isSigningIn = false;
                        globalError = Text.T("로그인에 실패했습니다: ", "Sign-in failed: ") + ex.Message;
                        Render();
                    }));
                }
            });
        }

        void RemoveAccount(Account acc)
        {
            var token = acc.RefreshToken;
            accounts.Remove(acc);
            AccountStore.Save(accountsPath, accounts);
            ThreadPool.QueueUserWorkItem(_ => GoogleAuth.Revoke(token));
            pageIndex = 0;
            visibleMessages = GmailApi.CollectToday(accounts, unreadOnly);
            Render();
        }

        void ToggleAccountLabel(Account acc, string labelId, bool selected)
        {
            if (selected)
            {
                if (!acc.SelectedLabels.Contains(labelId)) acc.SelectedLabels.Add(labelId);
            }
            else
            {
                if (acc.SelectedLabels.Count > 1) acc.SelectedLabels.Remove(labelId);
            }
            acc.ForceFullSync = true;
            pageIndex = 0;
            AccountStore.Save(accountsPath, accounts);
            TriggerSync(true);
        }

        // ---------- UI rendering ----------

        protected override UIElement Build()
        {
            var p = Theme.Current;
            var accent = p.Accent(AccentL, AccentD);
            var root = new StackPanel();

            // 1. Header
            var actions = new StackPanel { Orientation = Orientation.Horizontal };
            if (CurrentSize != WidgetSize.Compact)
            {
                var refreshBtn = Ui.IconButton(RefreshGlyph, Text.T("지금 새로고침", "Refresh now"), () => TriggerSync(true));
                refreshBtn.Margin = new Thickness(0, 0, Tokens.Space1, 0);
                actions.Children.Add(refreshBtn);
            }
            actions.Children.Add(Ui.IconButton(OpenGlyph, Text.T("Gmail에서 오늘 메일 열기", "Open today's mail in Gmail"), OpenTodayInGmail));

            root.Children.Add(Ui.Header(Ui.Icon(null, accent, MailGlyph), Text.T("오늘 메일", "Today Gmail"), actions));

            // 2. Date & count subheader
            string dateStr = FormatDateHeader(currentDay);
            string countStr = accounts.Count > 0 && !isLoading
                ? " · " + Text.T(visibleMessages.Count + "건", visibleMessages.Count + (visibleMessages.Count == 1 ? " mail" : " mails"))
                : "";
            var sub = Ui.Text(dateStr + countStr, TextStyle.Caption, p.TextSecondary);
            sub.Margin = new Thickness(Tokens.IconSize + Tokens.Space2, 0, 0, Tokens.Space2);
            root.Children.Add(sub);

            // 3. Body by state (C6, C7)
            if (oauthClient == null && !App.IsSnapshot)
            {
                root.Children.Add(Ui.Message(
                    Text.T("Google OAuth 클라이언트 JSON 파일을 선택해 주세요.", "Choose a Google OAuth client JSON file to get started."),
                    Text.T("OAuth 파일 선택…", "Choose OAuth file…"),
                    ChooseOAuthClientFile));
                return root;
            }

            if (accounts.Count == 0)
            {
                root.Children.Add(Ui.Message(
                    isSigningIn
                        ? Text.T("브라우저에서 Google 로그인을 완료해 주세요…", "Finish signing in with Google in your browser…")
                        : Text.T("Google 계정을 연결하면 오늘 수신한 메일을 한눈에 볼 수 있어요.", "Connect a Google account to see today's emails at a glance."),
                    isSigningIn ? null : Text.T("Google 계정 추가", "Add Google account"),
                    isSigningIn ? null : (Action)BeginAddAccount));
                return root;
            }

            if (isLoading && visibleMessages.Count == 0)
            {
                root.Children.Add(Ui.Skeleton(ContentWidth, 3));
                return root;
            }

            foreach (var acc in accounts)
            {
                if (acc.NeedsSignIn)
                {
                    var warn = Ui.Message(
                        Text.T(acc.Email + " 계정의 로그인이 만료되었습니다.", "Sign-in expired for " + acc.Email + "."),
                        Text.T("다시 로그인", "Sign in again"),
                        BeginAddAccount);
                    warn.Margin = new Thickness(0, 0, 0, Tokens.Space2);
                    root.Children.Add(warn);
                }
            }

            if (visibleMessages.Count == 0)
            {
                if (!string.IsNullOrEmpty(globalError))
                {
                    root.Children.Add(Ui.Message(globalError, Text.T("다시 시도", "Retry"), () => TriggerSync(true)));
                }
                else
                {
                    string filterNote = BuildActiveFilterSummary();
                    string emptyMsg = unreadOnly
                        ? Text.T("오늘 안 읽은 메일이 없습니다.", "No unread emails today.")
                        : Text.T("오늘 수신한 메일이 없습니다.", "No emails received today.");
                    if (!string.IsNullOrEmpty(filterNote)) emptyMsg += "\n" + filterNote;
                    root.Children.Add(Ui.Message(emptyMsg));
                }
                return root;
            }

            // 4. Paginated mail list rows
            int pageSize = PageSize;
            int totalPages = Math.Max(1, (visibleMessages.Count + pageSize - 1) / pageSize);
            if (pageIndex >= totalPages) pageIndex = totalPages - 1;
            int start = pageIndex * pageSize;
            int end = Math.Min(visibleMessages.Count, start + pageSize);
            bool multiAccount = accounts.Count > 1;

            var listPanel = new StackPanel();
            for (int i = start; i < end; i++)
            {
                var row = BuildMailRow(visibleMessages[i], multiAccount, accent);
                if (i > start) row.Margin = new Thickness(0, 2, 0, 0);
                listPanel.Children.Add(row);
            }

            var freshness = Freshness.Of(lastSyncUtc, TimeSpan.FromMinutes(10), TimeSpan.FromHours(1));
            listPanel.Opacity = freshness.BodyOpacity;
            root.Children.Add(listPanel);

            // 5. Conditional pagination + stale/offline footer
            if (totalPages > 1 || freshness.IsStale || !string.IsNullOrEmpty(globalError))
            {
                var foot = new DockPanel { LastChildFill = true, Margin = new Thickness(0, Tokens.Space2, 0, 0) };

                if (totalPages > 1)
                {
                    var pager = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                    var prev = BuildPagerButton(Glyphs.ChevronLeft, Text.T("이전 페이지", "Previous page"), pageIndex > 0, () => GoToPage(pageIndex - 1));
                    var label = Ui.Text((pageIndex + 1) + " / " + totalPages, TextStyle.Caption, p.TextSecondary);
                    label.VerticalAlignment = VerticalAlignment.Center;
                    label.Margin = new Thickness(Tokens.Space2, 0, Tokens.Space2, 0);
                    var next = BuildPagerButton(Glyphs.ChevronRight, Text.T("다음 페이지", "Next page"), pageIndex + 1 < totalPages, () => GoToPage(pageIndex + 1));
                    pager.Children.Add(prev);
                    pager.Children.Add(label);
                    pager.Children.Add(next);
                    DockPanel.SetDock(pager, Dock.Left);
                    foot.Children.Add(pager);
                }

                if (freshness.IsStale || !string.IsNullOrEmpty(globalError))
                {
                    string statusText = !string.IsNullOrEmpty(globalError)
                        ? Text.T("오프라인", "Offline") + (freshness.Caption != null ? " · " + freshness.Caption : "")
                        : freshness.Caption;
                    var st = Ui.StatusValue(statusText, Status.Caution, TextStyle.Caption);
                    st.VerticalAlignment = VerticalAlignment.Center;
                    st.HorizontalAlignment = HorizontalAlignment.Right;
                    DockPanel.SetDock(st, Dock.Right);
                    foot.Children.Add(st);
                }
                else if (totalPages > 1 && CurrentSize != WidgetSize.Compact)
                {
                    var openAll = Ui.Text(Text.T("Gmail에서 전체 보기", "View all in Gmail"), TextStyle.Caption, accent);
                    openAll.Cursor = Cursors.Hand;
                    openAll.VerticalAlignment = VerticalAlignment.Center;
                    openAll.HorizontalAlignment = HorizontalAlignment.Right;
                    openAll.MouseLeftButtonDown += (s, e) => { e.Handled = true; };
                    openAll.MouseLeftButtonUp += (s, e) => { e.Handled = true; OpenTodayInGmail(); };
                    DockPanel.SetDock(openAll, Dock.Right);
                    foot.Children.Add(openAll);
                }

                root.Children.Add(foot);
            }

            return root;
        }

        static Border BuildPagerButton(string glyph, string tooltip, bool enabled, Action onClick)
        {
            var b = Ui.IconButton(glyph, tooltip, enabled ? onClick : null);
            if (!enabled)
            {
                b.IsEnabled = false;
                b.Opacity = 0.35;
                b.Cursor = null;
            }
            return b;
        }

        Border BuildMailRow(GmailMessage m, bool multiAccount, Color defaultAccent)
        {
            var p = Theme.Current;
            Color dotColor = multiAccount ? AccountColor(m.AccountIndex, p) : defaultAccent;
            string timeText = m.ReceivedLocal.ToString("HH:mm");
            string threadSuffix = m.ThreadCount > 1 ? " (" + m.ThreadCount + ")" : "";
            string displaySubj = (cleanSubjects ? SubjectCleaner.Clean(m.Subject, customPrefixes) : m.Subject) + threadSuffix;
            string accName = m.FromName + ", " + displaySubj + ", " + timeText;
            string tooltip = m.FromName + " (" + timeText + ")\n" + m.Subject + "\n" + m.AccountEmail;

            var dot = new Ellipse
            {
                Width = 6, Height = 6,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, Tokens.Space2, 0),
                Fill = m.IsUnread ? Ui.Br(dotColor) : Brushes.Transparent,
                Stroke = m.IsUnread ? null : Ui.Br(multiAccount ? dotColor : p.TextTertiary),
                StrokeThickness = m.IsUnread ? 0 : 1.2
            };

            if (CurrentSize == WidgetSize.Compact)
            {
                var line = new DockPanel { LastChildFill = true, VerticalAlignment = VerticalAlignment.Center };
                DockPanel.SetDock(dot, Dock.Left);
                line.Children.Add(dot);

                var tm = Ui.Text(timeText, TextStyle.Caption, p.TextTertiary);
                tm.VerticalAlignment = VerticalAlignment.Center;
                tm.Margin = new Thickness(Tokens.Space1, 0, 0, 0);
                DockPanel.SetDock(tm, Dock.Right);
                line.Children.Add(tm);

                var subj = Ui.Text(displaySubj, TextStyle.Label, m.IsUnread ? p.TextPrimary : p.TextSecondary);
                subj.FontWeight = m.IsUnread ? FontWeights.SemiBold : FontWeights.Normal;
                subj.VerticalAlignment = VerticalAlignment.Center;
                var clipBox = new Grid { ClipToBounds = true, VerticalAlignment = VerticalAlignment.Center };
                clipBox.Children.Add(subj);
                line.Children.Add(clipBox);

                var row = Ui.ListRow(line, 28, accName, () => OpenMessage(m));
                row.ToolTip = tooltip;
                row.MouseEnter += (s, e) => Ticker.Start(subj, clipBox);
                row.MouseLeave += (s, e) => Ticker.Stop(subj);
                return row;
            }

            // Regular / Wide: 2-line layout
            var box = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

            var top = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(dot, Dock.Left);
            top.Children.Add(dot);

            var timeEl = Ui.Text(timeText, TextStyle.Caption, p.TextTertiary);
            timeEl.VerticalAlignment = VerticalAlignment.Center;
            timeEl.Margin = new Thickness(Tokens.Space2, 0, 0, 0);
            DockPanel.SetDock(timeEl, Dock.Right);
            top.Children.Add(timeEl);

            var topLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var senderEl = Ui.Text(m.FromName, TextStyle.Caption, m.IsUnread ? p.TextSecondary : p.TextTertiary);
            senderEl.FontWeight = m.IsUnread ? FontWeights.SemiBold : FontWeights.Normal;
            senderEl.MaxWidth = CurrentSize == WidgetSize.Wide ? 140 : 180;
            senderEl.VerticalAlignment = VerticalAlignment.Center;
            topLeft.Children.Add(senderEl);

            if (CurrentSize == WidgetSize.Wide)
            {
                for (int i = 0; i < m.DisplayLabels.Count && i < 2; i++)
                {
                    topLeft.Children.Add(BuildLabelPill(m.DisplayLabels[i], p));
                }
            }
            top.Children.Add(topLeft);
            box.Children.Add(top);

            var subjEl = Ui.Text(displaySubj, TextStyle.Label, m.IsUnread ? p.TextPrimary : p.TextSecondary);
            subjEl.FontWeight = m.IsUnread ? FontWeights.SemiBold : FontWeights.Normal;
            var subjClip = new Grid { ClipToBounds = true, Margin = new Thickness(14, 2, 0, 0) };
            subjClip.Children.Add(subjEl);
            box.Children.Add(subjClip);

            var row2 = Ui.ListRow(box, 44, accName, () => OpenMessage(m));
            row2.ToolTip = tooltip;
            row2.MouseEnter += (s, e) => Ticker.Start(subjEl, subjClip);
            row2.MouseLeave += (s, e) => Ticker.Stop(subjEl);
            return row2;
        }

        static Border BuildLabelPill(LabelBadge badge, Palette p)
        {
            Color bg = p.SurfaceSubtle;
            Color fg = p.TextSecondary;

            if (!p.IsHighContrast && !string.IsNullOrEmpty(badge.BgHex))
            {
                try
                {
                    Color raw = Palette.Hex(badge.BgHex);
                    // Soft tinted pill background blended onto the card surface.
                    bg = Blend(p.Surface, raw, p.IsDark ? 0.24 : 0.14);
                    // Derive a hue-matched foreground guaranteed to meet WCAG AA (4.5:1) against bg.
                    fg = EnsureContrast(raw, bg, p.IsDark);
                }
                catch { }
            }

            var t = Ui.Text(badge.Name, TextStyle.Caption, fg);
            t.FontSize = 11;
            t.FontWeight = FontWeights.SemiBold;
            t.MaxWidth = 104;
            t.VerticalAlignment = VerticalAlignment.Center;
            return new Border
            {
                Background = Ui.Br(bg),
                BorderBrush = p.IsHighContrast ? Ui.Br(p.Border) : null,
                BorderThickness = new Thickness(p.IsHighContrast ? 1 : 0),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1, 5, 1),
                Margin = new Thickness(Tokens.Space1, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = t
            };
        }

        static Color Blend(Color back, Color fore, double alpha)
        {
            byte r = (byte)Math.Round(back.R * (1 - alpha) + fore.R * alpha);
            byte g = (byte)Math.Round(back.G * (1 - alpha) + fore.G * alpha);
            byte b = (byte)Math.Round(back.B * (1 - alpha) + fore.B * alpha);
            return Color.FromRgb(r, g, b);
        }

        static Color EnsureContrast(Color hue, Color bg, bool isDark)
        {
            Color target = isDark ? Colors.White : Colors.Black;
            Color c = hue;
            if (Palette.Contrast(c, bg) >= 4.5) return c;
            for (int step = 1; step <= 20; step++)
            {
                c = Blend(hue, target, step / 20.0);
                if (Palette.Contrast(c, bg) >= 4.5) return c;
            }
            return target;
        }

        // ---------- Context menu (flat only — BWUI DESIGN.md §6.3 forbids submenus) ----------

        protected override void AddMenuItems(ContextMenu menu)
        {
            menu.Items.Add(Item(Text.T("Gmail에서 오늘 메일 열기", "Open today's mail in Gmail"), OpenTodayInGmail));

            if (accounts.Count > 0)
            {
                menu.Items.Add(new Separator());
                foreach (var acc in accounts)
                {
                    var capturedAcc = acc;
                    int cnt = capturedAcc.SelectedLabels.Count;
                    string labelText = Text.T(
                        "라벨 필터: " + capturedAcc.Email + " (" + cnt + "개)…",
                        "Label filter: " + capturedAcc.Email + " (" + cnt + ")…");
                    menu.Items.Add(Item(labelText, () => OpenLabelFilterDialog(capturedAcc)));
                }
            }

            menu.Items.Add(Item(Text.T("Google 계정 추가…", "Add Google account…"), BeginAddAccount));
            foreach (var acc in accounts)
            {
                var capturedAcc = acc;
                menu.Items.Add(Item(Text.T("계정 제거: ", "Remove account: ") + capturedAcc.Email, () => RemoveAccount(capturedAcc)));
            }
            if (string.IsNullOrEmpty(OAuthConfig.ClientId))
                menu.Items.Add(Item(Text.T("OAuth 클라이언트 파일 선택…", "Choose OAuth client file…"), ChooseOAuthClientFile));

            menu.Items.Add(new Separator());
            menu.Items.Add(Check(Text.T("안 읽은 메일만 표시", "Show unread only"), unreadOnly, on =>
            {
                unreadOnly = on;
                pageIndex = 0;
                Settings.Set("unread_only", on ? "true" : "false");
                visibleMessages = GmailApi.CollectToday(accounts, unreadOnly);
                Render();
            }));
            menu.Items.Add(Check(Text.T("제목 접두어 정리 (Re/Fwd)", "Clean subject prefixes (Re/Fwd)"), cleanSubjects, on =>
            {
                cleanSubjects = on;
                Settings.Set("clean_subjects", on ? "true" : "false");
                Render();
            }));

            string intervalLabel = intervalSeconds < 60
                ? Text.T("동기화 간격: " + intervalSeconds + "초", "Sync interval: " + intervalSeconds + "s")
                : Text.T("동기화 간격: " + (intervalSeconds / 60) + "분", "Sync interval: " + (intervalSeconds / 60) + " min");
            menu.Items.Add(Item(intervalLabel, CycleSyncInterval));
        }

        void CycleSyncInterval()
        {
            int[] choices = { 30, 60, 180, 300 };
            int idx = Array.IndexOf(choices, intervalSeconds);
            intervalSeconds = choices[(idx + 1) % choices.Length];
            Settings.Set("interval_sec", intervalSeconds.ToString());
            ApplyPollInterval();
        }

        void OpenLabelFilterDialog(Account acc)
        {
            var p = Theme.Current;
            var accent = p.Accent(AccentL, AccentD);
            var dlg = new Window
            {
                Title = Text.T("라벨 필터 — ", "Label filter — ") + acc.Email,
                Width = 340,
                Height = 440,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                ResizeMode = ResizeMode.NoResize,
                Background = Ui.Br(p.Surface),
                Foreground = Ui.Br(p.TextPrimary),
                FontFamily = new FontFamily(Tokens.FontFamily),
                Topmost = true
            };

            var root = new DockPanel { Margin = new Thickness(16), LastChildFill = true };

            // Header
            var hdr = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            hdr.Children.Add(Ui.Text(Text.T("표시할 라벨 선택", "Select labels to show"), TextStyle.Title, p.TextPrimary));
            var sub = Ui.Text(acc.Email, TextStyle.Caption, p.TextSecondary);
            sub.Margin = new Thickness(0, 2, 0, 0);
            hdr.Children.Add(sub);
            DockPanel.SetDock(hdr, Dock.Top);
            root.Children.Add(hdr);

            // Footer buttons
            var foot = new DockPanel { Margin = new Thickness(0, 12, 0, 0), LastChildFill = false };
            var checkBoxes = new List<KeyValuePair<string, CheckBox>>();

            var refreshBtn = Ui.TextButton(Text.T("라벨 새로고침", "Refresh labels"), () =>
            {
                acc.LabelsAtUtc = DateTime.MinValue;
                if (oauthClient != null)
                {
                    try
                    {
                        string tok = GoogleAuth.EnsureAccessToken(oauthClient, acc);
                        acc.Labels = GmailApi.FetchLabels(tok);
                        acc.LabelsAtUtc = DateTime.UtcNow;
                    }
                    catch { }
                }
                dlg.Close();
                OpenLabelFilterDialog(acc);
            });
            DockPanel.SetDock(refreshBtn, Dock.Left);
            foot.Children.Add(refreshBtn);

            var saveBtn = Ui.TextButton(Text.T("적용", "Apply"), () =>
            {
                var next = new List<string>();
                foreach (var kv in checkBoxes)
                {
                    if (kv.Value.IsChecked == true) next.Add(kv.Key);
                }
                if (next.Count == 0) next.Add("INBOX");
                acc.SelectedLabels = next;
                acc.ForceFullSync = true;
                pageIndex = 0;
                AccountStore.Save(accountsPath, accounts);
                dlg.Close();
                TriggerSync(true);
            });
            saveBtn.Background = Ui.Br(accent);
            var saveText = saveBtn.Child as TextBlock;
            if (saveText != null) saveText.Foreground = Ui.Br(p.IsDark ? p.Surface : Colors.White);
            DockPanel.SetDock(saveBtn, Dock.Right);
            foot.Children.Add(saveBtn);

            DockPanel.SetDock(foot, Dock.Bottom);
            root.Children.Add(foot);

            // Scrollable label checklist
            var listPanel = new StackPanel();
            var labels = acc.Labels.Count > 0 ? acc.Labels : DefaultFallbackLabels();
            bool addedSep = false;
            foreach (var lbl in labels)
            {
                if (!lbl.IsSystem && !addedSep)
                {
                    listPanel.Children.Add(Ui.Divider());
                    addedSep = true;
                }
                var cb = new CheckBox
                {
                    IsChecked = acc.SelectedLabels.Contains(lbl.Id),
                    Foreground = Ui.Br(p.TextPrimary),
                    FontSize = 13,
                    Margin = new Thickness(0, 4, 0, 4),
                    VerticalContentAlignment = VerticalAlignment.Center
                };
                if (!lbl.IsSystem && !string.IsNullOrEmpty(lbl.BgHex))
                {
                    cb.Content = BuildLabelPill(new LabelBadge { Name = lbl.Name, BgHex = lbl.BgHex, TextHex = lbl.TextHex }, p);
                }
                else
                {
                    cb.Content = lbl.Name;
                }
                checkBoxes.Add(new KeyValuePair<string, CheckBox>(lbl.Id, cb));
                listPanel.Children.Add(cb);
            }

            var scroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = listPanel
            };
            root.Children.Add(scroll);

            dlg.Content = root;
            dlg.ShowDialog();
        }

        static List<GmailLabel> DefaultFallbackLabels()
        {
            return new List<GmailLabel>
            {
                new GmailLabel { Id = "INBOX", Name = GmailApi.SystemLabelDisplay("INBOX"), IsSystem = true },
                new GmailLabel { Id = "IMPORTANT", Name = GmailApi.SystemLabelDisplay("IMPORTANT"), IsSystem = true },
                new GmailLabel { Id = "STARRED", Name = GmailApi.SystemLabelDisplay("STARRED"), IsSystem = true }
            };
        }

        // ---------- Helpers ----------

        Color AccountColor(int index, Palette p)
        {
            var arr = p.IsDark ? AccountD : AccountL;
            return arr[Math.Abs(index) % arr.Length];
        }

        string FormatDateHeader(DateTime day)
        {
            if (CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ko")
                return day.ToString("M월 d일 (ddd)", CultureInfo.GetCultureInfo("ko-KR"));
            return day.ToString("ddd, MMM d", CultureInfo.InvariantCulture);
        }

        string BuildActiveFilterSummary()
        {
            var names = new List<string>();
            foreach (var acc in accounts)
            {
                foreach (var lid in acc.SelectedLabels)
                {
                    string display = lid;
                    foreach (var l in acc.Labels) if (l.Id == lid) { display = l.Name; break; }
                    if (!names.Contains(display)) names.Add(display);
                }
            }
            if (names.Count == 0) return null;
            string summary = names.Count <= 2
                ? string.Join(", ", names.ToArray())
                : names[0] + ", " + names[1] + " " + Text.T("외 " + (names.Count - 2) + "개", "+" + (names.Count - 2));
            return Text.T("감시 라벨: ", "Watching: ") + summary;
        }

        void OpenTodayInGmail()
        {
            string url = accounts.Count > 0
                ? "https://mail.google.com/mail/u/?authuser=" + Uri.EscapeDataString(accounts[0].Email) + "#search/newer_than%3A1d"
                : "https://mail.google.com/";
            OpenUrl(url);
        }

        void OpenMessage(GmailMessage m)
        {
            OpenUrl(m.WebUrl);
            if (App.IsSnapshot) return;

            // Optimistically mark the clicked thread as read so the widget reacts immediately,
            // then confirm against Gmail's server state 8 seconds later via delta sync.
            bool changed = false;
            foreach (var acc in accounts)
            {
                if (!string.Equals(acc.Email, m.AccountEmail, StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var cached in acc.TodayCache.Values)
                {
                    if ((cached.ThreadId == m.ThreadId || cached.Id == m.Id) && cached.IsUnread)
                    {
                        cached.IsUnread = false;
                        cached.LabelIds.Remove("UNREAD");
                        changed = true;
                    }
                }
            }
            if (changed)
            {
                visibleMessages = GmailApi.CollectToday(accounts, unreadOnly);
                int totalPages = Math.Max(1, (visibleMessages.Count + PageSize - 1) / PageSize);
                if (pageIndex >= totalPages) pageIndex = totalPages - 1;
                Render();
            }
            if (clickConfirmTimer != null)
            {
                clickConfirmTimer.Stop();
                clickConfirmTimer.Start();
            }
        }

        static void OpenUrl(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
        }

        static string[] ParsePrefixes(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return new string[0];
            var list = new List<string>();
            foreach (var part in raw.Split(','))
            {
                string t = part.Trim();
                if (!string.IsNullOrEmpty(t)) list.Add(t);
            }
            return list.ToArray();
        }

        // ---------- Deterministic snapshot fixtures ----------

        void SetupSnapshotState()
        {
            currentDay = new DateTime(2026, 12, 8);
            lastSyncUtc = DateTime.UtcNow;
            var args = App.SnapshotArgs ?? new string[0];
            bool isSetup = Array.IndexOf(args, "setup") >= 0;
            bool isEmpty = Array.IndexOf(args, "empty") >= 0;

            if (Array.IndexOf(args, "compact") >= 0) SetSnapshotSize(WidgetSize.Compact);
            else if (Array.IndexOf(args, "wide") >= 0) SetSnapshotSize(WidgetSize.Wide);

            if (isSetup)
            {
                oauthClient = new OAuthClient { Id = "demo" };
                accounts = new List<Account>();
                return;
            }

            oauthClient = new OAuthClient { Id = "demo" };
            var workAcc = new Account
            {
                Email = "work@example.com",
                SelectedLabels = new List<string> { "Label_1", "Label_2", "Label_3" },
                Labels = new List<GmailLabel>
                {
                    new GmailLabel { Id = "Label_1", Name = Text.T("긴급", "Urgent"), IsSystem = false },
                    new GmailLabel { Id = "Label_2", Name = Text.T("보안·인증", "Security"), IsSystem = false },
                    new GmailLabel { Id = "Label_3", Name = Text.T("프로젝트", "Project"), IsSystem = false }
                }
            };
            var personalAcc = new Account
            {
                Email = "personal@example.com",
                SelectedLabels = new List<string> { "INBOX" }
            };
            accounts = new List<Account> { workAcc, personalAcc };

            if (isEmpty)
            {
                visibleMessages = new List<GmailMessage>();
                return;
            }

            var bUrgent = new LabelBadge { Name = Text.T("긴급", "Urgent"), BgHex = "#CC3A21", TextHex = "#FFFFFF" };
            var bSec = new LabelBadge { Name = Text.T("보안·인증", "Security"), BgHex = "#E67C00", TextHex = "#FFFFFF" };
            var bProj = new LabelBadge { Name = Text.T("프로젝트", "Project"), BgHex = "#1A73E8", TextHex = "#FFFFFF" };

            // 9 generic sample messages so Compact/Regular/Wide all demonstrate pagination cleanly.
            visibleMessages = new List<GmailMessage>
            {
                new GmailMessage
                {
                    Id = "m1", ThreadId = "t1", AccountEmail = workAcc.Email, AccountIndex = 0,
                    FromName = Text.T("김민수", "Alex Kim"),
                    Subject = Text.T("Fwd: Re: [확인 요청] 4분기 배포 체크리스트 최종 검토", "Fwd: Re: [Review] Q4 deployment checklist sign-off"),
                    ReceivedLocal = new DateTime(2026, 12, 8, 10, 49, 0),
                    IsUnread = true,
                    DisplayLabels = new List<LabelBadge> { bProj }
                },
                new GmailMessage
                {
                    Id = "m2", ThreadId = "t2", AccountEmail = workAcc.Email, AccountIndex = 0,
                    FromName = Text.T("박지연", "Jiyeon Park"),
                    Subject = Text.T("[FW] 웹 서버 보안 점검 결과 제출 요청 (~12/9)", "[FW] Web server security audit report due Dec 9"),
                    ReceivedLocal = new DateTime(2026, 12, 8, 9, 55, 0),
                    IsUnread = true,
                    DisplayLabels = new List<LabelBadge> { bUrgent },
                    ThreadCount = 2
                },
                new GmailMessage
                {
                    Id = "m3", ThreadId = "t3", AccountEmail = workAcc.Email, AccountIndex = 0,
                    FromName = Text.T("이서준", "Seojun Lee"),
                    Subject = Text.T("주간 디자인 리뷰 회의록 및 다음 스프린트 일정 공유", "Weekly design review notes and next sprint schedule"),
                    ReceivedLocal = new DateTime(2026, 12, 8, 9, 3, 0),
                    IsUnread = true,
                    DisplayLabels = new List<LabelBadge> { bProj }
                },
                new GmailMessage
                {
                    Id = "m4", ThreadId = "t4", AccountEmail = workAcc.Email, AccountIndex = 0,
                    FromName = "Cloud Ops",
                    Subject = Text.T("Re: 운영 도메인 SSL 인증서 만료 예정 및 갱신 일정 안내", "Re: Production SSL certificate renewal schedule"),
                    ReceivedLocal = new DateTime(2026, 12, 8, 9, 2, 0),
                    IsUnread = true,
                    DisplayLabels = new List<LabelBadge> { bSec }
                },
                new GmailMessage
                {
                    Id = "m5", ThreadId = "t5", AccountEmail = workAcc.Email, AccountIndex = 0,
                    FromName = Text.T("최유진", "Yujin Choi"),
                    Subject = Text.T("Fwd: 신규 API 게이트웨이 타임아웃 이슈 원인 분석", "Fwd: Root cause analysis for API gateway timeout"),
                    ReceivedLocal = new DateTime(2026, 12, 8, 8, 40, 0),
                    IsUnread = true,
                    DisplayLabels = new List<LabelBadge> { bUrgent }
                },
                new GmailMessage
                {
                    Id = "m6", ThreadId = "t6", AccountEmail = workAcc.Email, AccountIndex = 0,
                    FromName = Text.T("정현우", "Hyunwoo Jung"),
                    Subject = Text.T("★★★긴급 회신 요청★★★ 연말 인프라 점검 일정 확인", "Urgent reply requested: Year-end infra maintenance window"),
                    ReceivedLocal = new DateTime(2026, 12, 8, 8, 25, 0),
                    IsUnread = true,
                    DisplayLabels = new List<LabelBadge> { bUrgent }
                },
                new GmailMessage
                {
                    Id = "m7", ThreadId = "t7", AccountEmail = personalAcc.Email, AccountIndex = 1,
                    FromName = "GitHub",
                    Subject = "[bwui] Release v0.3.0 published",
                    ReceivedLocal = new DateTime(2026, 12, 8, 8, 15, 0),
                    IsUnread = false,
                    DisplayLabels = new List<LabelBadge>()
                },
                new GmailMessage
                {
                    Id = "m8", ThreadId = "t8", AccountEmail = workAcc.Email, AccountIndex = 0,
                    FromName = "Security Team",
                    Subject = Text.T("사내 VPN 인증서 교체 완료 안내", "VPN certificate rotation completed"),
                    ReceivedLocal = new DateTime(2026, 12, 8, 7, 50, 0),
                    IsUnread = false,
                    DisplayLabels = new List<LabelBadge> { bSec }
                },
                new GmailMessage
                {
                    Id = "m9", ThreadId = "t9", AccountEmail = personalAcc.Email, AccountIndex = 1,
                    FromName = "Google Cloud",
                    Subject = Text.T("월간 청구서 요약 (2026년 11월)", "Monthly billing summary (November 2026)"),
                    ReceivedLocal = new DateTime(2026, 12, 8, 7, 30, 0),
                    IsUnread = false,
                    DisplayLabels = new List<LabelBadge>()
                }
            };
        }

        void SetSnapshotSize(WidgetSize s)
        {
            // BwuiWindow reads Settings("size") in base ctor; use reflection only in snapshot mode to preview all sizes cleanly.
            var f = typeof(BwuiWindow).GetField("size", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            if (f != null) f.SetValue(this, s);
        }
    }
}
