using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using NyangTalk.Adapters.GameLink;
using NyangTalk.Adapters.Metadata;
using NyangTalk.Adapters.Storage;
using NyangTalk.Adapters.Update;
using NyangTalk.App.Controls;
using NyangTalk.Application;
using NyangTalk.Domain.Automation;
using NyangTalk.Domain.GameLink;
using NyangTalk.Domain.Preferences;
using NyangTalk.Shared;
using LinkState = NyangTalk.Domain.GameLink.LinkState;

namespace NyangTalk.App
{
    /// <summary>Game link, automation and about sections of the settings window, and the startup game check.</summary>
    public sealed partial class LinkServices
    {
        private readonly AppHost _host;
        internal readonly MainForm _form;
        public readonly GameLinkService Check;
        public readonly Installer Installer;
        public readonly ChestPolicy Chest = new ChestPolicy();
        public Func<ShortcutPlace, string> CreateShortcut;
        public readonly GameLocationService Location;
        public string Status = "";
        /// <summary>The game process for "다시 설치" (closing and restarting it); a fake in checks.</summary>
        public IGameControl Game { get { return _game; } set { _game = value; _gameRunningAt = DateTime.MinValue; } }
        private IGameControl _game;
        /// <summary>The start-up list and the watcher start (95-SPEC 2.1); fakes in checks.</summary>
        public IRunKey RunKey = new RealRunKey();
        public Action<string> StartWatcher = fixedExe =>
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(fixedExe, AutoStart.WatchArg) { UseShellExecute = false }); }
            catch (System.ComponentModel.Win32Exception) { }
        };
        /// <summary>"다른 모드 잠시 끄기 / 다시 켜기" (2026-11-20 user request).</summary>
        public ModParking Parking;
        /// <summary>The question before moving another program's files; replaced in checks.</summary>

        private readonly NoticeDeduper _notices = new NoticeDeduper();

        public LinkServices(AppHost host, MainForm form)
        {
            _host = host; _form = form;
            CreateShortcut = place => Shortcuts.Create(host.DataRoot, System.Windows.Forms.Application.ExecutablePath, Shortcuts.Folder(place));
            Check = new GameLinkService(host.Docs, ContractJson(), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            Installer = new Installer(host.Docs, Path.Combine(host.DataRoot, "install"));
            Installer.Precheck = g => GameCheck.Run(g, DoorstopOverride(g), ContractJson(), null);
            ConfirmRestart = owner => MessageBox.Show(owner, host.Prefs.L("install.restartConfirm"), "NyangTalk", MessageBoxButtons.OKCancel, MessageBoxIcon.Information, MessageBoxDefaultButton.Button1) == DialogResult.OK;
            Parking = new ModParking(host.Docs, Path.Combine(host.DataRoot, "parked-mods")) { GameRunning = () => Game.IsRunning };
            InstalledComponentVersion = () => { try { var rec = Installer.LoadRecord(); return rec == null ? null : rec.ComponentVersion; } catch (InvalidDataException) { return null; } };
            Parking.Owned = () => { try { var rec = Installer.LoadRecord(); return rec == null ? Enumerable.Empty<string>() : rec.Files.Select(f => f.RelativePath).ToList(); } catch (InvalidDataException) { return null; } };   // unknown: nothing moves
            Game = new RealGameControl { ExePath = System.Windows.Forms.Application.ExecutablePath, DataFolder = host.DataRoot };
            Location = new GameLocationService(new GameLocator(new RealLocatorEnv()), () => host.Prefs.Settings.Get("link.gameDir"), v => host.Prefs.Settings.Set("link.gameDir", v));
            Location.Found += p => form.ShowNotice("loc-found", string.Format(host.Prefs.L("link.locFound"), p));
            Location.Relocated += p => form.ShowNotice("loc-changed:" + p, string.Format(host.Prefs.L("link.locChanged"), p));
            Location.NotFound += () => form.ShowNotice("loc-missing", host.Prefs.L("link.locNotFound"));
            Location.ChooseAmong += list => form.BeginInvoke((Action)(() => ChooseAmong(list)));
            string broken;
            var seen = host.Docs.Load("notices", out broken);
            if (seen != null) _notices.Load(seen.Keys);
        }

        public static string ContractJson()
        {
            var asm = typeof(LinkServices).Assembly;
            using (var s = asm.GetManifestResourceStream("contract.json"))
            {
                if (s != null) using (var r = new StreamReader(s, Encoding.UTF8)) return r.ReadToEnd();
            }
            var file = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "contract.json");
            return File.Exists(file) ? File.ReadAllText(file) : "{\"contract_version\":0,\"entries\":[]}";
        }

        /// <summary>The full-profile folder the loader is configured to prefer, read from the loader's own config file.</summary>
        public static string DoorstopOverride(string gameDir)
        {
            var ini = Path.Combine(gameDir, "doorstop_config.ini");
            if (!File.Exists(ini)) return null;
            foreach (var line in File.ReadAllLines(ini))
            {
                var t = line.Trim();
                int eq = t.IndexOf('=');
                if (eq < 0 || t.StartsWith("#") || t.StartsWith(";")) continue;
                var key = t.Substring(0, eq).Trim().ToLowerInvariant();
                if (key != "dllsearchpathoverride" && key != "dll_search_path_override") continue;
                var v = t.Substring(eq + 1).Trim();
                if (v.Length == 0) return null;
                return Path.IsPathRooted(v) ? v : Path.Combine(gameDir, v);
            }
            return null;
        }

        /// <summary>The saved game folder (40-SPEC 5.2: used as-is, not checked at start-up).</summary>
        public string GameDir { get { return Location.Saved; } }

        private void ChooseAmong(List<string> list)
        {
            using (var f = new Form { Text = _host.Prefs.L("link.locChooseAmong"), ClientSize = new Size(520, 200), StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog })
            {
                var pal = Dialogs.Themed(f, _host.Prefs);
                var lb = new ThemedList { Dock = DockStyle.Fill };
                lb.Pal = pal;
                lb.Items.AddRange(list); lb.EndUpdate();
                Action pick = () => { if (lb.SelectedIndex >= 0 && Location.Choose(lb.Items[lb.SelectedIndex])) f.Close(); };
                lb.DoubleClick += (s, e) => pick();
                lb.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) pick(); };
                f.Controls.Add(lb);
                Placement.Over(f, _form);
                f.ShowDialog(_form);
            }
        }

        public void PickFolder(IWin32Window owner)
        {
            if (Busy || _host.Lobby.Busy) return;
            using (var dlg = new FolderBrowserDialog { Description = _host.Prefs.L("link.locNotFound") })
            {
                if (dlg.ShowDialog(owner) != DialogResult.OK) return;
                if (!Location.Choose(dlg.SelectedPath)) _form.ShowNotice("not-game-folder:" + DateTime.UtcNow.Ticks, _host.Prefs.L("link.notGameFolder"));
            }
        }

        public static void OpenInSteam()
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("steam://rungameid/" + GameLocator.AppId) { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception) { }
        }

        private DateTime _lastProcCheck = DateTime.MinValue;

        /// <summary>40-SPEC 5.2 conditions 1 and 2, checked every 10 s while the app runs.</summary>
        public void Monitor()
        {
            if (DateTime.UtcNow - _lastProcCheck < TimeSpan.FromSeconds(10)) return;
            _lastProcCheck = DateTime.UtcNow;
            var exe = new RealLocatorEnv().RunningGameExe();
            if (exe == null) { LoaderNotLoaded = false; return; }
            Location.OnGameProcess(exe);
            var st = _host.Chat.Status;
            var silent = st == null ? TimeSpan.MaxValue : DateTime.UtcNow - st.WrittenUtc;
            Location.OnNoStatus(true, silent);
            var gameDir = Path.GetDirectoryName(exe);
            LoaderNotLoaded = _host.Chat.Link != LinkState.Connected && Installer.IsInstalled(gameDir)
                && NyangTalk.Domain.GameLink.LoaderProbe.NotLoaded(GameStartUtc(exe), LoaderWrittenUtc(gameDir), DateTime.UtcNow);
            LoaderKeptByUser = LoaderNotLoaded && Installer.ForeignLoaderKept(gameDir);
        }

        /// <summary>The game runs but BepInEx did not load in it (see <see cref="LoaderProbe"/>); set by <see cref="Monitor"/>.</summary>
        public bool LoaderNotLoaded;
        /// <summary>The user's own BepInEx was kept at install, so our doorstop setting was not written: reinstalling cannot fix it.</summary>
        public bool LoaderKeptByUser;

        /// <summary>The newest start among running game processes (a relaunch can leave an older one closing).</summary>
        private static DateTime? GameStartUtc(string exe)
        {
            DateTime? newest = null;
            foreach (var p in System.Diagnostics.Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)))
                using (p)
                {
                    try { var t = p.StartTime.ToUniversalTime(); if (newest == null || t > newest.Value) newest = t; }
                    catch (System.ComponentModel.Win32Exception) { }
                    catch (InvalidOperationException) { }   // ended meanwhile
                }
            return newest;
        }

        /// <summary>
        /// The newest write BepInEx makes at start: its config and its cache files. None of them (first run that never
        /// loaded) counts as "long ago"; unreadable counts as unknown.
        /// </summary>
        private static DateTime? LoaderWrittenUtc(string gameDir)
        {
            try
            {
                var bep = Path.Combine(gameDir, "BepInEx");
                var files = new List<string> { Path.Combine(bep, "config", "BepInEx.cfg") };
                var cache = Path.Combine(bep, "cache");
                if (Directory.Exists(cache)) files.AddRange(Directory.GetFiles(cache));
                var times = files.Where(File.Exists).Select(File.GetLastWriteTimeUtc).ToList();
                return times.Count == 0 ? DateTime.MinValue : times.Max();
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        /// <summary>The action the notice line offers for the connection right now.</summary>
        private NoticeActionKind CurrentConnectionAction(LinkState state)
        {
            if (LoaderNotLoaded && state != LinkState.Connected && !(ForeignModsBlocked || KeptSetupProblem))
                return LoaderKeptByUser ? NoticeActionKind.None : NoticeActionKind.ReinstallRestart;   // reinstall does not touch a kept loader
            return ConnectionAction(state, GameRunningCached(), ForeignModsBlocked || KeptSetupProblem);
        }

        private string ConnectionText(NoticeActionKind kind, LinkState state)
        {
            if (kind == NoticeActionKind.Park) return L(ForeignModsBlocked ? "notice.foreignMods" : "notice.keptProblem");
            if (LoaderNotLoaded && state != LinkState.Connected) return L(LoaderKeptByUser ? "link.loaderNotLoadedKept" : "link.loaderNotLoaded");
            return _form.LinkText();
        }

        /// <summary>Updates <see cref="ChatService.Installed"/> and foreign-mod state from the current game folder.</summary>
        public void RefreshInstallState(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) { _host.Chat.Installed = false; return; }
            _host.Chat.Installed = Installer.IsInstalled(dir);
            if (!_host.Chat.Installed)
            {
                List<string> notMovable;
                if (ModParking.Candidates(dir, out notMovable).Count > 0 && notMovable.Count == 0) ForeignModsBlocked = true;
            }
        }

        /// <summary>Startup and folder-change check in the background; the UI never waits for it (10-SPEC 6장).</summary>
        public void StartCheck()
        {
            var dir = Location.OnStart();
            if (dir == null) { _host.Chat.Installed = false; Status = _host.Prefs.L("link.notInstalled"); return; }
            RefreshInstallState(dir);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                bool ran; CheckReport report = null; string err = null; bool? typeLoad = false; List<string> drift = null;
                try
                {
                    var recovery = Installer.RecoverPending(dir);
                    if (recovery.Outcome == InstallOutcome.Failed || recovery.Outcome == InstallOutcome.RecordUnreadable) throw new IOException(string.Join("; ", recovery.Reasons));
                    ran = Check.Refresh(dir, DoorstopOverride(dir), null);
                    report = Check.LastReport;
                    typeLoad = Installer.IsDisabled(dir) ? (bool?)false : GameLinkService.LogHasTypeLoadProblem(dir);
                    drift = Installer.Drift(dir);
                }
                catch (Exception ex) { ran = false; err = ex.GetType().Name + ": " + ex.Message; }
                if (_form.IsDisposed || !_form.IsHandleCreated) return;   // window closed meanwhile
                try { _form.BeginInvoke((Action)(() => ApplyCheck(report, ran, err, typeLoad, drift))); }
                catch (InvalidOperationException) { }
            });
        }

        private void ApplyCheck(CheckReport report, bool ran, string err, bool? typeLoad, List<string> drift)
        {
            var fp = Check.LastFingerprint == null ? "-" : Check.LastFingerprint.Id;
            if (err != null) { Status = err; _host.AddLog("check: " + err); return; }
            if (report != null)
            {
                foreach (var kv in report.Areas)
                {
                    FeatureArea a;
                    if (Enum.TryParse(kv.Key, out a)) _host.Chat.Areas.SetStatic(a, kv.Value);
                }
                var broken = report.Areas.Where(kv => !kv.Value).Select(kv => _host.Prefs.L("area." + kv.Key)).ToList();
                Status = (broken.Count == 0 ? "OK" : string.Join(", ", broken)) + " · " + report.ElapsedMs + " ms" + (report.Mix.Count > 0 ? " · mixing " + report.Mix.Count : "");
                if (ran)
                {
                    Notice(fp, "rechecked", _host.Prefs.L("link.gameUpdated"));
                    // 50-SPEC 2장 / 70-SPEC 2.2: emote and cat pictures are kept through a game change and replaced
                    // when the component makes new ones, so earlier and saved conversations keep showing pictures
                }
                bool keptLoader = Installer.ForeignLoaderKept(Location.Saved ?? "");
                if (keptLoader && report.Mix.Count > 0) { KeptSetupProblem = true; Notice(fp, "kept-mix", string.Format(_host.Prefs.L("install.keptSetupMix"), report.Mix.Count)); }
                else if (report.Mix.Any(m => m.Fixable)) Notice(fp, "fixable", _host.Prefs.L("link.fixable"));
                else if (report.Mix.Count > 0) Notice(fp, "unfixable", _host.Prefs.L("link.updateNeeded"));
            }
            if (typeLoad == true)
            {
                bool keptLoader = Installer.ForeignLoaderKept(Location.Saved ?? "");
                if (keptLoader) KeptSetupProblem = true;
                Notice(fp, "typeload", _host.Prefs.L(keptLoader ? "link.typeLoadKept" : "link.typeLoadWarning"));
            }
            if (typeLoad == null) Notice(fp, "logunreadable", _host.Prefs.L("link.logUnreadable"));
            if (drift != null && drift.Count > 0) Notice(fp, "drift", _host.Prefs.L("install.drift"));
        }

        private void Notice(string fp, string key, string text)
        {
            if (!_notices.ShouldShow(fp, key)) return;
            _host.Docs.Save("notices", _notices.Shown.ToDictionary(k => k, k => (object)true));
            _form.ShowNotice(fp + key, text);
        }

        /// <summary>
        /// The running game component stops chests on these game files, but the app's embedded contract accepts them and
        /// the embedded component is newer: installing it is the fix, not waiting for a support update (95-SPEC 2.6).
        /// </summary>
        public bool ChestNeedsComponentUpdate()
        {
            var st = _host.Chat.Status;
            if (st == null || _host.Chat.Areas.StaticOf(FeatureArea.Chest) != true) return false;
            if (_host.Chat.Areas.IsAvailable(FeatureArea.Chest) && st.ChestState != "unsupported" && st.ChestReason != "unverified-build") return false;
            NyangTalk.Domain.Update.SemVersion running, included;
            if (!NyangTalk.Domain.Update.SemVersion.TryParse(Exchange.ComponentVersion, out included)) return false;
            // a status without a readable version comes from a component older than any versioned one
            return !NyangTalk.Domain.Update.SemVersion.TryParse(st.ProducerVersion, out running) || running.CompareTo(included) < 0;
        }

        // ---------------------------------------------------------------- connector version notice (0.1.15)

        /// <summary>The connector version in this app; a field so tests can stand for a later app.</summary>
        public string IncludedComponentVersion = Exchange.ComponentVersion;
        /// <summary>The installed connector version from the install record (null: not installed or unreadable).</summary>
        public Func<string> InstalledComponentVersion;
        private string _installedVersionCache;
        private DateTime _installedVersionAt = DateTime.MinValue;
        private List<string> _connectorDismissed;   // oldest first
        public const string ConnectorNoticeDoc = "connector-notice";

        private string InstalledVersionCached()
        {
            var now = UtcNow();
            if (now - _installedVersionAt > TimeSpan.FromSeconds(5) || now < _installedVersionAt) { _installedVersionCache = InstalledComponentVersion(); _installedVersionAt = now; }
            return _installedVersionCache;
        }

        private static bool Older(string version, NyangTalk.Domain.Update.SemVersion than)
        {
            NyangTalk.Domain.Update.SemVersion v;
            return !NyangTalk.Domain.Update.SemVersion.TryParse(version, out v) || v.CompareTo(than) < 0;   // unreadable counts as oldest
        }

        /// <summary>
        /// 95-SPEC 2.6 one line: the running connector (status producer_version) is older than the one in this app. Only
        /// while connected and not installing, because otherwise the running version is unknown. When the newer files
        /// are already installed, only a game restart is missing.
        /// </summary>
        public NoticeEntry ConnectorUpdateNotice()
        {
            var st = _host.Chat.Status;
            if (Busy || _host.Chat.Link != LinkState.Connected || st == null) return null;
            NyangTalk.Domain.Update.SemVersion included;
            if (!NyangTalk.Domain.Update.SemVersion.TryParse(IncludedComponentVersion, out included) || !Older(st.ProducerVersion, included)) return null;
            // a status without a readable version is not Connected (ExchangeCompatibility), so this is a real version
            var running = st.ProducerVersion;
            var installed = InstalledVersionCached();
            if (installed != null && !Older(installed, included))
                return new NoticeEntry { Key = "link:connector-restart:" + running + ">" + IncludedComponentVersion, Kind = NoticeKind.Connection, Text = string.Format(L("link.connectorRestart"), running, IncludedComponentVersion) };
            var from = installed ?? running;
            return new NoticeEntry
            {
                Key = "link:connector-update:" + from + ">" + IncludedComponentVersion, Kind = NoticeKind.Connection,
                Text = string.Format(L("link.connectorUpdate"), from, IncludedComponentVersion), ActionText = L("flow.setup"), Action = OpenConnectionSetup
            };
        }

        /// <summary>A closed notice stays closed for the same (installed → included) pair, also after the app restarts.</summary>
        private void ShowConnectorUpdate(NoticeEntry e)
        {
            if (_connectorDismissed == null)
            {
                _connectorDismissed = new List<string>();
                string broken; var saved = _host.Docs.Load(ConnectorNoticeDoc, out broken);
                if (broken != null) _host.AddLog("connector notice: closed notices could not be read (" + broken + "); they may show again");
                object keys;
                if (saved != null && saved.TryGetValue("closed", out keys) && keys is IList<object>)
                    foreach (var k in (IList<object>)keys) if (k is string) _connectorDismissed.Add((string)k);
            }
            if (_connectorDismissed.Contains(e.Key)) _form.Notices.Dismiss(e.Key);
            _form.Notices.Set(e);
            if (_form.Notices.IsDismissed(e.Key) && !_connectorDismissed.Contains(e.Key))
            {
                _connectorDismissed.Add(e.Key);
                if (_connectorDismissed.Count > 20) _connectorDismissed.RemoveRange(0, _connectorDismissed.Count - 20);
                var keep = _connectorDismissed.Select(k => (object)k).ToList();
                if (!_host.Docs.Save(ConnectorNoticeDoc, new Dictionary<string, object> { { "closed", keep } })) _host.AddLog("connector notice: could not save the closed state");
            }
        }

        /// <summary>Settings → 연결: "설치됨 0.1.7 · 최신 0.1.9".</summary>
        public string ConnectorVersionsText()
        {
            var installed = InstalledComponentVersion();
            return string.Format(L("link.connectorVersions"), installed ?? L("link.versionNone"), IncludedComponentVersion);
        }

        /// <summary>Status line for the sidebar: what the game component reports, never "working" without a report.</summary>
        public string AutomationStatus()
        {
            if (!_host.Prefs.Settings.GetBool("auto.chest") && !_host.Prefs.Settings.GetBool("auto.gifts")) return null;
            var L = (Func<string, string>)_host.Prefs.L;
            var st = _host.Chat.Status;
            var paused = AutomationPauseReason();
            string text;
            if (ChestNeedsComponentUpdate()) text = L("auto.status.ComponentUpdate");
            else if (!_host.Chat.Areas.IsAvailable(FeatureArea.Chest) || (st != null && st.ChestState == "unsupported")) text = L("auto.status.Unsupported");
            else if (paused != null) text = string.Format(L("auto.status.Paused"), paused);
            else if (st.ChestState == null) text = string.Format(L("auto.status.Paused"), L("auto.reason.permit"));
            else switch (st.ChestState)
            {
                case "waiting": text = L("auto.status.Waiting"); break;
                case "opening": text = L("auto.status.Opening"); break;
                case "paused": text = string.Format(L("auto.status.Paused"), st.ChestReason == null ? "?" : L("auto.reason." + st.ChestReason)); break;
                default: text = string.Format(L("auto.status.Paused"), L("auto.reason.permit")); break;
            }
            return L("automation.activeTitle") + " · " + text;
        }

        private DateTime _lastPermit = DateTime.MinValue;
        private bool _permitOn;
        private string _lastPermitContent;

        private bool AutomationConnected()
        {
            var st = _host.Chat.Status;
            return _host.Chat.Link == LinkState.Connected && st != null && st.Ready && !string.IsNullOrEmpty(st.GameSession);
        }

        private bool AutomationConsented(string key)
        {
            return ChestPolicy.HasValidConsent(LoadConsent(key == "auto.gifts" ? "automation-consent-gifts" : "automation-consent"), DeviceIdIfAny());
        }

        private string AutomationPauseReason(string key = null)
        {
            if (!AutomationConnected()) return L("link.disconnected");
            if (key == null)
            {
                // Either enabled feature may be active; a blocked gift switch must not hide my own chest's report.
                var own = _host.Prefs.Settings.GetBool("auto.chest") ? AutomationPauseReason("auto.chest") : null;
                var gifts = _host.Prefs.Settings.GetBool("auto.gifts") ? AutomationPauseReason("auto.gifts") : null;
                if ((_host.Prefs.Settings.GetBool("auto.chest") && own == null) || (_host.Prefs.Settings.GetBool("auto.gifts") && gifts == null)) return null;
                return own ?? gifts;
            }
            if (!AutomationConsented(key)) return L("auto.reason.permit");
            if (key == "auto.gifts" && _host.Chat.Status.Lobby == null) return L("room.noLobby");
            return null;
        }

        /// <summary>
        /// Own chests need a fresh permit for this game run, including outside a lobby. Gifts additionally need a lobby.
        /// A null lobby keeps the existing component's session spelling (":" + game run). Any change revokes or rebinds immediately.
        /// </summary>
        public void PermitTick()
        {
            var now = _host.Clock.UtcNow;
            var st = _host.Chat.Status;
            bool connected = AutomationConnected() && _host.Chat.Areas.IsAvailable(FeatureArea.Chest) && st.ChestState != "unsupported";
            bool own = _host.Prefs.Settings.GetBool("auto.chest") && AutomationConsented("auto.chest") && connected;
            // 80-SPEC 2장: separate switch and separate consent ("my points are spent, they get it")
            bool gifts = _host.Prefs.Settings.GetBool("auto.gifts") && AutomationConsented("auto.gifts") && connected && st.Lobby != null;
            bool want = own || gifts;
            foreach (var row in _form.BackgroundIoEnabled ? _host.Chat.PreparedChestLog.ToList() : _host.Exchange.ReadChestLog())
                Chest.Record(row.Member == null ? row.Kind : string.Format(_host.Prefs.L("auto.giftLog"), NameOf(row.Member)) + " · " + row.Kind, row.Called, row.Reason, row.TimeUtc);
            if (_form.BackgroundIoEnabled) _host.Chat.PreparedChestLog.Clear();
            if (!want && !_permitOn) return;
            var kinds = new List<object>();
            var sel = _host.Prefs.Settings.Get("auto.chestTypes");
            if (sel != "emote") kinds.Add("Cosmetic");
            if (sel != "cosmetic") kinds.Add("Emote");
            var chest = new Dictionary<string, object>
            {
                { "enabled", own }, { "gifts", gifts }, { "kinds", kinds }, { "delay", (long)_host.Prefs.Settings.GetInt("auto.chestDelay") },
                { "max_per_hour", (long)_host.Prefs.Settings.GetInt("auto.chestMaxPerHour") }
            };
            var permit = new Dictionary<string, object> { { "chest", chest }, { "session", want ? (st.Lobby == null ? "" : st.Lobby.LobbyId) + ":" + st.GameSession : null } };
            var content = Json.Write(permit);
            if (want && content == _lastPermitContent && now - _lastPermit < TimeSpan.FromSeconds(2)) return;
            try
            {
                _host.Exchange.WritePermit(permit, now);
                _permitOn = want;
                _lastPermit = now;
                _lastPermitContent = content;
            }
            catch (IOException ex) { _host.AddLog("permit: " + ex.Message); }
        }

        private string DeviceIdIfAny()
        {
            string broken;
            var d = _host.Docs.Load("device", out broken);
            return d == null ? null : Json.Str(new Dictionary<string, object>(d), "id");
        }

        // ---------------------------------------------------------------- consent (80-SPEC 0장)

        private string DeviceId()
        {
            string broken;
            var d = _host.Docs.Load("device", out broken);
            var id = d == null ? null : Json.Str(new Dictionary<string, object>(d), "id");
            if (id != null) return id;
            id = Guid.NewGuid().ToString("N");
            _host.Docs.Save("device", new Dictionary<string, object> { { "id", id } });
            return id;
        }

        private string NameOf(string steamId)
        {
            var p = _host.Chat.PeopleList().FirstOrDefault(x => x.SteamId == steamId);
            return p == null ? steamId : NyangTalk.Domain.People.DisplayName.Format(p.Name, _host.Prefs.Aliases.Get(steamId), _host.Prefs.NameMode);
        }

        public ConsentRecord LoadConsent(string doc = "automation-consent")
        {
            string broken;
            var d = _host.Docs.Load(doc, out broken);
            if (d == null) return null;
            return new ConsentRecord { DeviceId = Json.Str(new Dictionary<string, object>(d), "device"), FeatureVersion = (int)Json.Long(new Dictionary<string, object>(d), "feature_version", 0) };
        }

        /// <summary>
        /// Turning an automation switch on is the consent (2026-11-20 user decision: no pop-up). The risk notice stays
        /// above the switches on the settings page; the record (device, feature version, time) is still kept, and the
        /// game component only acts while it exists (80-SPEC 0장 기록).
        /// </summary>
        public bool RecordConsent(string doc)
        {
            var dev = DeviceId();
            if (ChestPolicy.HasValidConsent(LoadConsent(doc), dev)) return true;
            bool saved = _host.Docs.Save(doc, new Dictionary<string, object> { { "device", dev }, { "feature_version", (long)ChestPolicy.FeatureVersion }, { "accepted_utc", Exchange.Iso(_host.Clock.UtcNow) }, { "how", "switch turned on with the notice shown" } });
            if (!saved) _form.ShowNotice("consent-save", L("auto.consentSaveFailed"));   // the switch stays off, and says why
            return saved;
        }

        // ---------------------------------------------------------------- settings pages (90-SPEC 1.4 분류별)

        /// <summary>Builds the connection, automation and update pages; false for the other categories.</summary>
        public bool BuildPage(string cat, SettingsPage page)
        {
            switch (cat)
            {
                case "link": LinkPage(page); return true;
                case "auto": AutoPage(page); return true;
                case "about": AboutPage(page); return true;
            }
            return false;
        }

        private void ShortcutOptions(SettingsPage page)
        {
            page.Heading(L("shortcut.title"));
            page.Note(L("shortcut.note"), false);
            var start = new ThemedCheck { Text = L("shortcut.startMenu"), Name = "shortcut-start", AccessibleName = L("shortcut.startMenu") };
            var desktop = new ThemedCheck { Text = L("shortcut.desktop"), Name = "shortcut-desktop", AccessibleName = L("shortcut.desktop") };
            page.Custom(start, w => start.HeightFor(w));
            page.Custom(desktop, w => desktop.HeightFor(w));
            Label result = null;
            var create = page.Button(L("shortcut.create"), () =>
            {
                var lines = new List<string>(); bool failed = false;
                foreach (var place in new[] { ShortcutPlace.StartMenu, ShortcutPlace.Desktop })
                {
                    if (!(place == ShortcutPlace.StartMenu ? start.Checked : desktop.Checked)) continue;
                    var name = L(place == ShortcutPlace.StartMenu ? "shortcut.startMenu" : "shortcut.desktop");
                    try { CreateShortcut(place); lines.Add(string.Format(L("shortcut.created"), name)); }
                    catch (Exception ex)
                    {
                        if (!(ex is IOException || ex is UnauthorizedAccessException || ex is System.Runtime.InteropServices.COMException
                            || ex is System.Security.SecurityException || ex is ArgumentException)) throw;
                        failed = true; lines.Add(string.Format(L("shortcut.failed"), name, ex.Message));
                    }
                }
                result.Text = string.Join("\n", lines); page.SetNoteWarn(result, failed); page.Relayout();
            }, "shortcut.note");
            create.Name = "shortcut-create";
            Action update = () => create.Enabled = (start.Checked || desktop.Checked) && _host.Demo == null;
            start.CheckedChanged += (s, e) => update(); desktop.CheckedChanged += (s, e) => update();
            update();
            page.Buttons(create);
            result = page.Note(_host.Demo == null ? "" : L("shortcut.demo"), false);
            result.Name = "shortcut-result";
        }

        internal string L(string k) { return _host.Prefs.L(k); }

        private static bool Failed(InstallResult r) { return r.Outcome != InstallOutcome.Done && r.Outcome != InstallOutcome.NothingToDo; }

        /// <summary>Game folder for "잠시 끄기/다시 켜기"; null when unknown.</summary>
        private bool? LinkDisabled()
        {
            var dir = GameDir;
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;
            try { return Installer.IsDisabled(dir); }
            catch (InvalidDataException) { return null; }
            catch (IOException) { return null; }
        }

        /// <summary>① status ② everyday actions ③ management, 완전 제거 last in the warning colour.</summary>
        private void LinkPage(SettingsPage page)
        {
            page.Heading(L("group.linkStatus"));
            var dot = new StatusDot { Text = _form.LinkText() + (Status.Length > 0 ? " · " + Status : ""), State = _host.Chat.Link == LinkState.Connected ? 2 : (_host.Chat.Link == LinkState.Waiting || _host.Chat.Link == LinkState.Disconnected ? 1 : 0) };
            page.Custom(dot, w => dot.HeightFor(w));
            page.Note(L("set.link.gameDir") + ": " + (GameDir ?? "—"), false);
            page.Note(ConnectorVersionsText(), false).Name = "connector-versions";

            page.Heading(L("group.linkDaily"));
            ConnectionSetupPage(page);
            var dailyResult = (Label)null;
            page.Buttons(
                page.Button(L("link.relocate"), () => { if (Busy || _host.Lobby.Busy) return; Location.Search(RecheckReason.UserAsked); dailyResult.Text = L("link.relocateStarted"); page.SetNoteWarn(dailyResult, false); page.Relayout(); }, "tip.link.relocate"),
                page.Button(L("link.chooseFolder"), () => PickFolder(_form), "tip.link.chooseFolder"),
                page.Button(L("link.openSteam"), OpenInSteam, "tip.link.openSteam"),
                page.Button(L("diag.copy"), () =>
                {
                    bool ok;
                    try { Clipboard.SetText(Diagnostics()); ok = true; } catch (System.Runtime.InteropServices.ExternalException) { ok = false; }
                    dailyResult.Text = L(ok ? "diag.copied" : "diag.copyFailed"); page.SetNoteWarn(dailyResult, !ok); page.Relayout();
                }, "tip.diag.copy"));
            dailyResult = page.Note("", false);

            page.Group("link", "group.autoStart");
            ShortcutOptions(page);

            page.Heading(L("group.linkManage"));
            var manageResult = (Label)null;
            Action<Label, Func<string, InstallResult>> op = (target, f) =>
            {
                if (Busy || _host.Lobby.Busy) return;
                var dir = Location.ForFileOperation();   // 40-SPEC 5.2 condition 3
                if (dir == null) { target.Text = L("link.locNotFound"); page.SetNoteWarn(target, true); page.Relayout(); return; }
                if (!StartWork("work.installing", true, null)) return;
                ThreadPool.QueueUserWorkItem(delegate
                {
                    InstallResult r;
                    try { r = f(dir); }
                    catch (Exception ex) { r = new InstallResult { Outcome = InstallOutcome.Failed, Reasons = { ex.GetType().Name + ": " + ex.Message } }; }
                    if (_form.IsDisposed || !_form.IsHandleCreated) return;
                    _form.BeginInvoke((Action)(() => {
                        string text = Failed(r) ? L("flow.installFailed") : Describe(r);
                        _form.FinishWork(text, string.Join(Environment.NewLine, r.Reasons));
                        if (!target.IsDisposed) { target.Text = text; page.SetNoteWarn(target, Failed(r)); page.Relayout(); }
                    }));
                });
            };
            var disabled = LinkDisabled();
            var toggle = page.Button(L(disabled == true ? "install.enable" : "install.disable"), null, disabled == true ? "tip.install.enable" : "tip.install.disable");
            toggle.Click += (s, e) =>
            {
                if (Busy || _host.Lobby.Busy) return;
                bool turnOn = LinkDisabled() == true;
                op(manageResult, d => Installer.SetEnabled(d, turnOn));
                var now = LinkDisabled();
                toggle.Text = L(now == true ? "install.enable" : "install.disable");   // only the one that fits the state
                page.Relayout();
            };
            toggle.Visible = disabled.HasValue;
            var reinstall = page.Button(L("install.reinstall"), () =>
            {
                OpenConnectionSetup();
            }, "tip.install.reinstall");
            reinstall.Visible = false;
            page.Buttons(reinstall, toggle);
            manageResult = page.Note("", false);

            // an earlier mod's BepInEx setup (40-SPEC 1.1·6장): move it out of the game folder and install fresh, or put it back
            var parkResult = (Label)null;
            var gameDir = GameDir;
            bool haveDir = !string.IsNullOrEmpty(gameDir) && Directory.Exists(gameDir);
            List<string> notMovable = new List<string>();
            var others = haveDir ? ModParking.Candidates(gameDir, out notMovable) : new List<string>();
            bool kept = haveDir && Installer.ForeignLoaderKept(gameDir);
            bool hasForeignFiles = false;
            if (haveDir) { try { hasForeignFiles = Parking.Foreign(gameDir).Count > 0; } catch (InvalidDataException) { } }
            // 95-SPEC 0장: no dialog — the first button says what will happen right below and shows the button that does it
            var parkGo = (Button)null; var restoreGo = (Button)null; var park = (Button)null; var restore = (Button)null;
            Action<string, bool> showDone = (text, failed) =>
            {
                if (parkResult.IsDisposed) return;
                var curDir = GameDir;
                bool curHave = !string.IsNullOrEmpty(curDir) && Directory.Exists(curDir);
                List<string> nm;
                var curOthers = curHave ? ModParking.Candidates(curDir, out nm) : new List<string>();
                bool curKept = curHave && Installer.ForeignLoaderKept(curDir);
                bool curForeign = false;
                if (curHave) { try { curForeign = Parking.Foreign(curDir).Count > 0; } catch (InvalidDataException) { } }
                park.Visible = false;
                restore.Visible = Parking.HasParked;
                var curDis = LinkDisabled();
                toggle.Visible = curDis.HasValue;
                if (curDis.HasValue) toggle.Text = L(curDis == true ? "install.enable" : "install.disable");
                parkResult.Text = text; page.SetNoteWarn(parkResult, failed); page.Reveal(parkResult);
            };
            park = page.Button(L("mods.park"), () =>
            {
                parkResult.Text = L("mods.parkConfirm") + (GameRunningCached() ? " " + L("mods.gameWillRestart") : ""); page.SetNoteWarn(parkResult, false);
                parkGo.Visible = true; restoreGo.Visible = false; page.Reveal(parkGo);
            }, "tip.mods.park");
            restore = page.Button(L("mods.restore"), () =>
            {
                parkResult.Text = L("mods.restoreConfirm") + (GameRunningCached() ? " " + L("mods.gameWillRestart") : ""); page.SetNoteWarn(parkResult, false);
                restoreGo.Visible = true; parkGo.Visible = false; page.Reveal(restoreGo);
            }, "tip.mods.restore");
            parkGo = page.Button(L("mods.parkGo"), () =>
            {
                parkGo.Visible = false; parkResult.Text = L("install.working"); page.Relayout();
                ParkAndInstallAsync(Form.ActiveForm ?? _form, showDone);
            }, "tip.mods.park");
            restoreGo = page.Button(L("mods.restoreGo"), () =>
            {
                restoreGo.Visible = false; parkResult.Text = L("install.working"); page.Relayout();
                RestoreAsync(Form.ActiveForm ?? _form, showDone);
            }, "tip.mods.restore");
            parkGo.Visible = false; restoreGo.Visible = false;
            park.Visible = false;
            restore.Visible = Parking.HasParked;
            if (park.Visible || restore.Visible)
            {
                page.Heading(L("group.otherMods"));
                if (kept) page.Note(KeptSetupProblem ? L("mods.keptProblem") : L("mods.kept"), KeptSetupProblem);
                if (others.Count > 0) page.Note(string.Format(L("mods.found"), string.Join(", ", others)), false);
                if (notMovable.Count > 0) page.Note(string.Format(L("mods.notMovable"), string.Join(", ", notMovable)), true);
                page.Buttons(park, restore);
                parkResult = page.Note("", false);
                page.Buttons(parkGo, restoreGo);
            }

            page.Heading(L("group.danger"));
            page.Note(L("install.uninstallNote"), false);
            var removeResult = (Label)null;
            var remove = page.Button(L("install.uninstall"), () =>
            {
                if (Busy || _host.Lobby.Busy) return;
                if (MessageBox.Show((IWin32Window)Form.ActiveForm ?? _form, L("install.uninstallConfirm"), L("install.uninstall"), MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.OK)
                    op(removeResult, d => { var res = Installer.Uninstall(d); RefreshInstallState(d); return res; });
            }, "tip.install.uninstall");
            remove.Tag = "warn";
            page.Buttons(remove);
            removeResult = page.Note("", false);
            page.Watch(toggle, () => { toggle.Enabled = remove.Enabled = restore.Enabled = restoreGo.Enabled = !Busy && !_host.Lobby.Busy; var off = LinkDisabled(); if (off.HasValue) toggle.Text = L(off == true ? "install.enable" : "install.disable"); });
        }

        // ---------------------------------------------------------------- 40-SPEC 6장: reinstall with game restart

        public ReinstallReport LastReinstall;
        /// <summary>The one question before closing the game; replaced in checks.</summary>
        public Func<IWin32Window, bool> ConfirmRestart;

        public static bool IsFailure(ReinstallReport r)
        {
            return r.Outcome == ReinstallOutcome.Failed || r.Outcome == ReinstallOutcome.GameDidNotClose || r.Outcome == ReinstallOutcome.RelaunchFailed;
        }

        /// <summary>
        /// "연결 다시 설치": the one question on the UI thread, then close the game, install and ask Steam to start it on a
        /// worker thread (closing can take up to 20 s, the administrator prompt longer). <paramref name="done"/> gets the
        /// sentence to show and whether it is a failure, back on the UI thread.
        /// </summary>
        public void ReinstallAsync(IWin32Window owner, Action<string, bool> done)
        {
            if (Busy) { done(L("work.busy"), true); return; }
            var dir = Location.ForFileOperation();   // 40-SPEC 5.2 condition 3
            if (dir == null) { LastReinstall = new ReinstallReport { Outcome = ReinstallOutcome.Failed, Why = "no-game-folder" }; done(L("link.locNotFound"), true); return; }
            bool running = Game.IsRunning;
            if (running && !ConfirmRestart(owner)) { LastReinstall = new ReinstallReport { Outcome = ReinstallOutcome.Cancelled }; done(L("install.cancelled"), false); return; }
            if (!StartWork("work.installing", true, done)) return;
            var flow = new ReinstallFlow { Game = Game, Install = d => Installer.Install(d, LoadPayload()), ConfirmRestart = () => true, Report = _form.Work.Report };
            ThreadPool.QueueUserWorkItem(_ =>
            {
                ReinstallReport r;
                try { r = flow.Run(dir); }
                catch (Exception ex) { r = new ReinstallReport { Outcome = ReinstallOutcome.Failed, Why = ex.GetType().Name + ": " + ex.Message }; }
                if (_form.IsDisposed || !_form.IsHandleCreated) return;
                try { _form.BeginInvoke((Action)(() => { LastReinstall = r; RefreshInstallState(dir); var text = ReinstallText(r); FinishFileWork(text, r); done(text, IsFailure(r)); })); }
                catch (InvalidOperationException) { }
            });
        }

        /// <summary>The sentence for a finished reinstall; every failure is also written to the log.</summary>
        public string ReinstallText(ReinstallReport r)
        {
            if (IsFailure(r) || r.Why != null)
            {
                var details = r.Install == null ? "" : " install " + r.Install.Outcome + " block=" + r.Install.Block
                    + " reasons=" + string.Join("; ", r.Install.Reasons.Take(8).Select(reason => (reason ?? "").Replace('\r', ' ').Replace('\n', ' ')).Select(reason => reason.Length > 512 ? reason.Substring(0, 512) : reason));
                _host.AddLog("reinstall: " + r.Outcome + " " + (r.Why ?? "") + details);
            }
            string text;
            switch (r.Outcome)
            {
                case ReinstallOutcome.Cancelled: return L("install.cancelled");
                case ReinstallOutcome.GameDidNotClose: return string.Format(L("install.gameDidNotClose"), WhyText(r.Why));
                case ReinstallOutcome.Relaunched:
                    return L(r.Install != null && r.Install.Outcome == InstallOutcome.NothingToDo ? "install.relaunchedNothing" : "install.relaunched");
                case ReinstallOutcome.RelaunchFailed: return string.Format(L("install.relaunchFailed"), r.Why ?? "?");
                case ReinstallOutcome.Failed:
                    if (r.Elevated && (r.Install == null || r.Install.Outcome == InstallOutcome.NeedsElevation)) text = string.Format(L("install.elevationFailed"), WhyText(r.Why));
                    else if (r.Install != null) text = Describe(r.Install);
                    else text = string.Format(L("install.failedWhy"), WhyText(r.Why));
                    return r.GameClosed ? text + " " + L("install.gameLeftClosed") : text;
                default: return Describe(r.Install);
            }
        }

        private string WhyText(string why)
        {
            if (why == null) return "?";
            if (why == "declined") return L("install.why.declined");
            if (why.StartsWith("timeout:")) return string.Format(L("install.why.timeout"), why.Substring(8));
            if (why == "no-window") return L("install.why.noWindow");
            if (why == "still-running") return L("install.why.stillRunning");
            if (why == "helper-timeout") return L("install.why.helperTimeout");
            if (why.StartsWith("not-verified:")) return L("install.why.notVerified");
            return why;
        }

        // ---------------------------------------------------------------- 95-SPEC 2.6: the one notice line

        public enum NoticeActionKind { None, Install, ReinstallRestart, Park, OpenSteam, Reconnect }

        /// <summary>The one action the notice line offers for the connection (null-like None when nothing is wrong).</summary>
        public static NoticeActionKind ConnectionAction(LinkState state, bool gameRunning, bool modsProblem)
        {
            if (modsProblem) return NoticeActionKind.Park;
            switch (state)
            {
                case LinkState.Connected: return NoticeActionKind.None;
                case LinkState.NotInstalled: return NoticeActionKind.Install;
                case LinkState.NeedsComponentUpdate: case LinkState.NeedsReinstall: return gameRunning ? NoticeActionKind.ReinstallRestart : NoticeActionKind.Install;
                default: return gameRunning ? NoticeActionKind.Reconnect : NoticeActionKind.OpenSteam;
            }
        }

        public static string ActionKey(NoticeActionKind k)
        {
            switch (k)
            {
                case NoticeActionKind.Install: return "notice.btn.install";
                case NoticeActionKind.ReinstallRestart: return "notice.btn.reinstallRestart";
                case NoticeActionKind.Park: return "notice.btn.park";
                case NoticeActionKind.OpenSteam: return "notice.btn.openSteam";
                case NoticeActionKind.Reconnect: return "notice.btn.reconnect";
                default: return null;
            }
        }

        /// <summary>The last install was refused because of other mods (the line then offers to move them).</summary>
        public bool ForeignModsBlocked;
        /// <summary>A flow (install, move, restore) is running; the update restart waits for it.</summary>
        private bool _legacyBusy;
        public bool Busy { get { return _legacyBusy || _form.Work.Active; } set { _legacyBusy = value; } }
        private DateTime _confirmUntil = DateTime.MinValue;
        private bool _gameRunningCache;
        private DateTime _gameRunningAt = DateTime.MinValue;
        public Func<DateTime> UtcNow = () => DateTime.UtcNow;

        private bool GameRunningCached()
        {
            var now = UtcNow();
            if (now - _gameRunningAt > TimeSpan.FromSeconds(5)) { _gameRunningCache = Game.IsRunning; _gameRunningAt = now; }
            return _gameRunningCache;
        }

        /// <summary>Called every tick: puts the connection and update states on the notice line.</summary>
        public void UpdateNotices()
        {
            if (_reconnectReading) return;
            var state = _host.Chat.Link;
            // a "다시 연결" result is a snapshot: once the link changes it would say the opposite, so it gives way at once —
            // but only while that result is what holds the line (a later Park question or install result keeps its time)
            bool resultHolds = _reconnectResultLink != null && _confirmUntil == _reconnectResultUntil;
            if (resultHolds && state != _reconnectResultLink.Value) _confirmUntil = DateTime.MinValue;
            if (!resultHolds || UtcNow() >= _confirmUntil) _reconnectResultLink = null;
            if (UtcNow() < _confirmUntil) { UpdateCheckTick(); UpdateUpdateNotice(); UpdateHealthNotice(); return; }   // the line is asking; leave it for a minute
            var kind = CurrentConnectionAction(state);
            bool loaderNote = LoaderNotLoaded && state != LinkState.Connected;   // said even when no button can help
            if (state == LinkState.Connected && _host.Chat.Status != null && _host.Chat.Status.NeedsSendUpdate)
                _form.Notices.Set(new NoticeEntry { Key = "link:send-component-update", Kind = NoticeKind.Connection, Text = L("send.componentUpdate"), ActionText = Busy ? null : L("flow.setup"), Action = Busy ? null : (Action)OpenConnectionSetup });
            else if (state == LinkState.Connected && ChestNeedsComponentUpdate()
                && (_host.Prefs.Settings.GetBool("auto.chest") || _host.Prefs.Settings.GetBool("auto.gifts")))
                _form.Notices.Set(new NoticeEntry { Key = "link:chest-component-update", Kind = NoticeKind.Connection, Text = L("auto.status.ComponentUpdate"), ActionText = Busy ? null : L("flow.setup"), Action = Busy ? null : (Action)OpenConnectionSetup });
            else if (kind == NoticeActionKind.None && !loaderNote)
            {
                var connector = ConnectorUpdateNotice();
                if (connector != null) ShowConnectorUpdate(connector); else _form.Notices.Clear(NoticeKind.Connection);
            }
            else
            {
                var text = ConnectionText(kind, state);
                bool button = kind != NoticeActionKind.None && !Busy;
                _form.Notices.Set(new NoticeEntry { Key = "link:" + kind + ":" + state + (LoaderKeptByUser ? ":kept" : ""), Kind = NoticeKind.Connection, Text = text, ActionText = button ? L(ActionKey(kind)) : null, Action = button ? (Action)(() => RunNoticeAction(kind)) : null });
            }
            UpdateCheckTick();
            UpdateUpdateNotice();
            UpdateHealthNotice();
        }

        /// <summary>95-SPEC 2.4: ⚠ and "다시 연결" when the game component got chat events the app never read.</summary>
        private void UpdateHealthNotice()
        {
            var state = _host.Chat.Status;
            if (state != null && state.RecordingRejected > 0)
            {
                if (_recordingLossRun != state.GameSession || _recordingLossLogged != state.RecordingRejected)
                {
                    _host.AddLog("recording: rejected=" + state.RecordingRejected + " pending=" + state.RecordingPending);
                    _recordingLossRun = state.GameSession; _recordingLossLogged = state.RecordingRejected;
                }
                _form.Notices.Set(new NoticeEntry { Key = "health:recording-loss", Kind = NoticeKind.Health,
                    Text = string.Format(L("health.recordingLost"), state.RecordingRejected),
                    ActionText = L("health.recordingDetails"), Action = () => _form.OpenSettings("about") });
                return;
            }
            var w = _host.Chat.Receive;
            if (!w.Warning) { _form.Notices.Clear(NoticeKind.Health); return; }
            if (!_healthLogged) { _healthLogged = true; _host.AddLog("health: component reported " + w.Missing + " chat events the app did not read in " + (int)ReceiveWatch.Window.TotalSeconds + " s"); }
            // "다시 연결" only reads the files again; when the warning comes back in the same game run, reading again
            // cannot help (the component did not write the lines), so the line asks for a game restart instead.
            if (_healthRetriedKey != null && _healthRetriedKey == HealthKey() && UtcNow() - _healthRetriedAt <= RetriedFor)
                _form.Notices.Set(new NoticeEntry { Key = "health:receive-again", Kind = NoticeKind.Health, Text = L("health.receiveStuckAgain") });
            else
                _form.Notices.Set(new NoticeEntry { Key = "health:receive", Kind = NoticeKind.Health, Text = L("health.receiveStuck"), ActionText = L("notice.btn.reconnect"), Action = Reconnect });
        }

        private bool _healthLogged;
        private string _recordingLossRun;
        private long _recordingLossLogged;
        private bool _reconnectReading;
        private string _healthRetriedKey;
        private DateTime _healthRetriedAt;
        private LinkState? _reconnectResultLink;
        private DateTime _reconnectResultUntil;
        /// <summary>A warning this soon after "다시 연결" in the same game run counts as the same stall (the warning needs 20 s).</summary>
        private static readonly TimeSpan RetriedFor = TimeSpan.FromMinutes(2);

        private string HealthKey()
        {
            var st = _host.Chat.Status;
            return st == null ? "" : (st.GameSession ?? "") + "|" + (st.Lobby == null ? "" : st.Lobby.LobbyId);
        }

        /// <summary>
        /// "다시 연결" (header button, menu and notice line): reads the game's files again now and keeps the result on the
        /// top notice line for 15 s, so the click always shows what came of it.
        /// </summary>
        public void Reconnect()
        {
            if (Busy) return;
            bool wasWarning = _host.Chat.Receive.Warning;
            if (_form.BackgroundIoEnabled)
            {
                _reconnectReading = true;
                _form.Notices.Set(new NoticeEntry { Key = "reconnect-reading", Kind = NoticeKind.Connection, Text = L("reconnect.reading") });
                _form.ReadGameAgainAsync(read => ReconnectCompleted(wasWarning, read)); return;
            }
            ReconnectCompleted(wasWarning, _form.ReadGameAgain());
        }

        private void ReconnectCompleted(bool wasWarning, bool read)
        {
            _reconnectReading = false;
            _healthLogged = false;
            if (wasWarning && read) { _healthRetriedKey = HealthKey(); _healthRetriedAt = UtcNow(); }
            if (!_host.Chat.Receive.Warning) _form.Notices.Clear(NoticeKind.Health);

            var state = _host.Chat.Link;
            _host.AddLog("reconnect: " + (read ? state.ToString() : "read failed") + (LoaderNotLoaded ? " (loader not loaded)" : ""));
            // an install or move is running: its own result comes on this line; do not cover it
            if (Busy) return;
            string text;
            bool demo = _host.Demo != null;
            if (!read) text = L("reconnect.readFailed");
            else if (state == LinkState.Connected) text = L("reconnect.connected");
            else if (demo) text = string.Format(L("reconnect.result"), _form.LinkText());   // the demo never points at the real game
            else if (LoaderNotLoaded) text = L(LoaderKeptByUser ? "link.loaderNotLoadedKept" : "link.loaderNotLoaded");
            else text = string.Format(L("reconnect.result"), _form.LinkText()) + (state == LinkState.Disconnected ? " " + L("reconnect.restartHint") : "");

            _confirmUntil = UtcNow() + TimeSpan.FromSeconds(15);
            _reconnectResultUntil = _confirmUntil;
            _reconnectResultLink = state;
            // the next step the line would offer anyway (install, open Steam, ...), but never "다시 연결" again right away
            var nextKind = read && !demo ? CurrentConnectionAction(state) : NoticeActionKind.None;
            bool offer = nextKind != NoticeActionKind.None && nextKind != NoticeActionKind.Reconnect;
            _form.Notices.Set(new NoticeEntry
            {
                Key = "reconnect-result:" + UtcNow().Ticks,
                Kind = NoticeKind.Connection,
                Text = text,
                ActionText = offer ? L(ActionKey(nextKind)) : null,
                Action = offer ? (Action)(() => { _confirmUntil = DateTime.MinValue; RunNoticeAction(nextKind); }) : null
            });
        }

        private void RunNoticeAction(NoticeActionKind kind)
        {
            var owner = Form.ActiveForm ?? _form;
            Action<string, bool> done = (text, failed) =>
            {
                Busy = false;
                _form.ShowNotice("result:" + UtcNow().Ticks, text);
                // Keep the result visible on the top notice line itself (otherwise the priority-0 Connection notice hides the Info result)
                _confirmUntil = UtcNow() + TimeSpan.FromSeconds(15);
                var nextKind = CurrentConnectionAction(_host.Chat.Link);
                _form.Notices.Set(new NoticeEntry
                {
                    Key = "link-result:" + UtcNow().Ticks,
                    Kind = NoticeKind.Connection,
                    Text = text,
                    ActionText = failed && nextKind != NoticeActionKind.None ? L(ActionKey(nextKind)) : null,
                    Action = failed && nextKind != NoticeActionKind.None ? (Action)(() => { _confirmUntil = DateTime.MinValue; RunNoticeAction(nextKind); }) : null
                });
            };
            switch (kind)
            {
                case NoticeActionKind.Install: case NoticeActionKind.ReinstallRestart: OpenConnectionSetup(); break;
                case NoticeActionKind.Park:
                    OpenConnectionSetup();
                    break;
                case NoticeActionKind.OpenSteam:
                    string why;
                    if (Game.LaunchViaSteam(out why)) _form.ShowNotice("launch:" + UtcNow().Ticks, L("install.askedSteam"));
                    else _form.ShowNotice("launch:" + UtcNow().Ticks, string.Format(L("install.relaunchFailed"), why));
                    break;
                case NoticeActionKind.Reconnect: Reconnect(); break;
            }
        }

        // ---------------------------------------------------------------- 95-SPEC 2.2: automatic update check

        public UpdateSchedule Schedule;
        private bool _checking;
        public string ReadyVersion;           // downloaded and staged, waiting for "지금 재시작"
        public string AvailableVersion;       // found, but the user chose "알림만"
        public Action<Action> RunInBackground = work => ThreadPool.QueueUserWorkItem(_ => work());
        public Action Restart;                // replaced in checks

        private void UpdateCheckTick()
        {
            if (Schedule == null) Schedule = new UpdateSchedule(UtcNow());
            if (Busy || _checking || !Schedule.Due(UtcNow())) return;
            if (!_form.Work.Begin("work.checkingUpdate", false, true)) return;
            _checking = true;
            _form.RefreshWorkStatus();
            RunInBackground(() =>
            {
                try
                {
                    RunUpdateCheck();
                }
                catch (Exception ex) { _host.AddLog("update: " + ex.GetType().Name + ": " + ex.Message); }
                Action apply = () => { _checking = false; _form.FinishWork(LastUpdateText ?? L("work.cancelled"), LastUpdateDetails); UpdateUpdateNotice(); };
                try { if (!_form.IsDisposed && _form.IsHandleCreated) _form.BeginInvoke(apply); else { _checking = false; _form.Work.End(); } }
                catch (InvalidOperationException) { _checking = false; _form.Work.End(); }
            });
        }

        /// <summary>Why "지금 재시작" waits (95-SPEC 2.2), or null.</summary>
        public string RestartBlock()
        {
            if (_form.Input.Text.Trim().Length > 0) return "update.defer.draft";
            if (_host.Chat.Outbox.Pending.Any(m => m.State == NyangTalk.Domain.Sending.OutgoingState.Sending)) return "update.defer.sending";
            if (Busy) return "update.defer.install";
            if (_host.Lobby.Busy) return "update.defer.lobby";
            return null;
        }

        private void UpdateUpdateNotice()
        {
            if (ReadyVersion != null)
            {
                var block = RestartBlock();
                var key = "update-ready:" + ReadyVersion;
                if (DismissedUpdate() == ReadyVersion) { _form.Notices.Clear(NoticeKind.Update); return; }
                _form.Notices.Set(new NoticeEntry
                {
                    Key = key, Kind = NoticeKind.Update,
                    Text = string.Format(L("update.readyLine"), ReadyVersion) + (block != null ? " · " + L(block) : ""),
                    ActionText = block == null ? L("update.restartNow") : null,
                    Action = () => { if (RestartBlock() == null) { var h = Restart; if (h != null) h(); else RestartNow(); } }
                });
            }
            else if (AvailableVersion != null && DismissedUpdate() != AvailableVersion)
                _form.Notices.Set(new NoticeEntry { Key = "update-available:" + AvailableVersion, Kind = NoticeKind.Update, Text = string.Format(L("update.availableLine"), AvailableVersion), ActionText = L("update.openSettings"), Action = () => _form.OpenSettings("about") });
            else _form.Notices.Clear(NoticeKind.Update);
        }

        /// <summary>The version whose notice the user closed; it is not shown again (the settings page still shows it).</summary>
        public string DismissedUpdate()
        {
            string broken;
            var d = _host.Docs.Load("update-dismissed", out broken);
            return d == null ? null : Json.Str(new Dictionary<string, object>(d), "version");
        }

        public void DismissUpdate(string version) { _host.Docs.Save("update-dismissed", new Dictionary<string, object> { { "version", version } }); }

        /// <summary>Starts this app again (it hands over to the staged version and waits for this one to end) and closes.</summary>
        public void RestartNow()
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(System.Windows.Forms.Application.ExecutablePath, "--wait-single") { UseShellExecute = false }); }
            catch (System.ComponentModel.Win32Exception ex) { _form.ShowNotice("restart:" + UtcNow().Ticks, string.Format(L("update.restartFailed"), ex.Message)); return; }
            _form.Close();
        }

        /// <summary>
        /// 95-SPEC 2.1: on → the fixed copy in the app data, one start-up entry, the watcher started now; off → the entry is
        /// removed (the watcher then ends by itself). A failure keeps the switch where it was and says why in the notice line.
        /// </summary>
        public bool SetStartWithGame(bool on)
        {
            var auto = new AutoStart(RunKey);
            string why;
            if (!on)
            {
                if (auto.TurnOff(out why)) return true;
                _form.ShowNotice("autostart", string.Format(L("autoStart.offFailed"), why));
                return false;
            }
            var fixedExe = FixedLaunchPath.Ensure(_host.DataRoot, System.Windows.Forms.Application.ExecutablePath, out why);
            if (fixedExe == null || !auto.TurnOn(fixedExe, out why)) { _form.ShowNotice("autostart", string.Format(L("autoStart.failed"), why ?? "?")); return false; }
            StartWatcher(fixedExe);
            return true;
        }

        /// <summary>Set by the start-up check when the kept (earlier) BepInEx setup shows mixing problems or type-load errors.</summary>
        public bool KeptSetupProblem;

        /// <summary>
        /// "이전 모드 옮기고 새로 설치": one plain question, then (closing the game if it runs) move the earlier BepInEx setup to
        /// the app data, install NyangTalk's own BepInEx bundle, and ask Steam to start the game again.
        /// </summary>
        public void ParkAndInstallAsync(IWin32Window owner, Action<string, bool> done)
        {
            var dir = Location.ForFileOperation();
            if (dir == null) { done(L("link.locNotFound"), true); return; }
            ParkResult parked = null;
            RunFlow(dir, d =>
            {
                parked = Parking.ParkAll(d);
                if (parked.Outcome == ParkOutcome.Failed || parked.Outcome == ParkOutcome.GameRunning)
                    return new InstallResult { Outcome = InstallOutcome.Failed, Reasons = { parked.Why ?? parked.Outcome.ToString() } };
                return Installer.Install(d, LoadPayload());
            }, r =>
            {
                if (parked != null) _host.AddLog("park: " + parked.Outcome + " moved=" + parked.Moved.Count + (parked.Why == null ? "" : " " + parked.Why));
                if (parked != null && parked.Outcome == ParkOutcome.Failed) return string.Format(L("mods.failed"), parked.Moved.Count, parked.Why ?? "?") + (parked.Folder != null ? " " + string.Format(L("mods.keptAt"), parked.Folder) : "");
                if (r.Install != null && r.Install.Block == PlanBlock.ForeignLoader && parked != null)
                    return string.Format(L("mods.remainingAfterMove"), string.Join(", ", r.Install.Reasons));
                if (IsFailure(r)) return ReinstallText(r) + (parked != null && parked.Moved.Count > 0 ? " " + L("mods.stillParked") : "");
                KeptSetupProblem = false; ForeignModsBlocked = false;
                return (parked != null && parked.Moved.Count > 0 ? string.Format(L("mods.parkedInstalled"), parked.Moved.Count) : L("mods.noFilesInstalled"))
                    + (r.Outcome == ReinstallOutcome.Relaunched ? " " + L("install.askedSteam") : "");
            }, done);
        }

        /// <summary>"이전 모드 되돌리기": remove NyangTalk's connector, then put the parked files back (hash-checked).</summary>
        public void RestoreAsync(IWin32Window owner, Action<string, bool> done)
        {
            var dir = Location.ForFileOperation();
            if (dir == null) { done(L("link.locNotFound"), true); return; }
            ParkResult back = null;
            RunFlow(dir, d =>
            {
                _form.Work.Report("work.restoring");
                var u = Installer.Uninstall(d);
                if (u.Outcome != InstallOutcome.Done && u.Outcome != InstallOutcome.NothingToDo) return u;
                back = Parking.RestoreAll(d);
                return back.Outcome == ParkOutcome.Done || back.Outcome == ParkOutcome.NothingToPark ? new InstallResult { Outcome = InstallOutcome.Done } : new InstallResult { Outcome = InstallOutcome.Failed, Reasons = { back.Why ?? string.Join(", ", back.Skipped) } };
            }, r =>
            {
                if (back != null) _host.AddLog("restore: " + back.Outcome + " moved=" + back.Moved.Count + " " + back.Why + " " + string.Join(", ", back.Skipped));
                if (IsFailure(r)) return r.Outcome == ReinstallOutcome.GameDidNotClose ? L("flow.closeGameFailed") : r.Outcome == ReinstallOutcome.RelaunchFailed ? L("flow.openGameFailed") : L("flow.restoreFailed");
                if (back == null) return ReinstallText(r);   // the connector could not be removed
                if (back.Outcome != ParkOutcome.Done && back.Outcome != ParkOutcome.NothingToPark)
                    return string.Format(L("mods.restoreFailed"), back.Moved.Count, back.Why ?? string.Join(", ", back.Skipped.Take(3)) + (back.Skipped.Count > 3 ? " …" : "")) + (back.Folder != null ? " " + string.Format(L("mods.keptAt"), back.Folder) : "");
                return string.Format(L("mods.restored"), back.Moved.Count) + (r.Outcome == ReinstallOutcome.Relaunched ? " " + L("install.askedSteam") : "");
            }, done);
        }

        /// <summary>Runs a close-game → work → relaunch flow on a worker thread (no second question) and reports back on the UI thread.</summary>
        private void RunFlow(string dir, Func<string, InstallResult> work, Func<ReinstallReport, string> text, Action<string, bool> done, Func<bool> consent = null)
        {
            if (!StartWork("work.installing", true, done)) return;
            var flow = new ReinstallFlow { Game = Game, Install = work, ConfirmRestart = consent ?? (() => true), Report = _form.Work.Report };
            ThreadPool.QueueUserWorkItem(_ =>
            {
                ReinstallReport r;
                try { r = flow.Run(dir); }
                catch (Exception ex) { r = new ReinstallReport { Outcome = ReinstallOutcome.Failed, Why = ex.GetType().Name + ": " + ex.Message }; }
                if (_form.IsDisposed || !_form.IsHandleCreated) return;
                try
                {
                    _form.BeginInvoke((Action)(() =>
                    {
                        LastReinstall = r;
                        RefreshInstallState(dir);
                        string t;
                        try { t = text(r); } catch (Exception ex) { t = ex.Message; }
                        FinishFileWork(t, r);
                        done(t, IsFailure(r) || t.StartsWith(L("mods.failedPrefix")));
                    }));
                }
                catch (InvalidOperationException) { }
            });
        }

        /// <summary>Status line under an automation switch (90-SPEC 1.4): what the game component reports, never guessed.</summary>
        public string FeatureStatus(string key)
        {
            if (key == "char.scope" && _host.Prefs.Settings.GetBool("char.show") && _host.Prefs.Settings.Get(key) == "face")
            {
                NyangTalk.Domain.Update.SemVersion producer;
                var current = _host.Chat.Status;
                if (current != null && NyangTalk.Domain.Update.SemVersion.TryParse(current.ProducerVersion, out producer)
                    && producer.CompareTo(NyangTalk.Domain.Update.SemVersion.Parse("0.1.1")) < 0) return L("char.faceNeedsComponent");
            }
            if (key != "auto.chest" && key != "auto.gifts") return null;
            if (!_host.Prefs.Settings.GetBool(key)) return L("auto.status.Off");
            var st = _host.Chat.Status;
            if (ChestNeedsComponentUpdate()) return L("auto.status.ComponentUpdate");
            if (!_host.Chat.Areas.IsAvailable(FeatureArea.Chest) || (st != null && st.ChestState == "unsupported")) return L("auto.status.Unsupported");
            var paused = AutomationPauseReason(key);
            if (paused != null) return string.Format(L("auto.status.Paused"), paused);
            if (st.ChestState == null) return string.Format(L("auto.status.Paused"), L("auto.reason.permit"));
            switch (st.ChestState)
            {
                case "waiting": return L("auto.status.Waiting");
                case "opening": return L("auto.status.Opening");
                case "paused": return string.Format(L("auto.status.Paused"), ReasonText(st.ChestReason));
                default: return string.Format(L("auto.status.Paused"), L("auto.reason.permit"));
            }
        }

        private string ReasonText(string reason)
        {
            return reason != null && Strings.Table.ContainsKey("auto.reason." + reason) ? L("auto.reason." + reason) : L("auto.reason.other");
        }

        /// <summary>A recent-log line in words ("열었어요", "포인트 부족으로 건너뜀"), never a raw code.</summary>
        public string LogLine(ChestLogEntry e)
        {
            var what = e.Success ? L("auto.log.opened") : string.Format(L("auto.log.skipped"), ReasonText(e.Reason));
            return e.TimeUtc.ToLocalTime().ToString("MM-dd HH:mm:ss") + " · " + KindText(e.ChestType) + " · " + what;
        }

        private string KindText(string kind)
        {
            if (kind == null) return "";
            // gift lines are "<name>'s chest · <kind>"
            int dot = kind.LastIndexOf(" · ", StringComparison.Ordinal);
            var raw = dot >= 0 ? kind.Substring(dot + 3) : kind;
            var name = raw == "Cosmetic" ? L("val.cosmetic") : raw == "Emote" ? L("val.emote") : raw;
            return dot >= 0 ? kind.Substring(0, dot) + " · " + name : name;
        }

        private void AutoPage(SettingsPage page)
        {
            page.Note(L("auto.risk"), true);            // fixed notice instead of a pop-up (2026-11-20 user decision)
            var state = _host.Chat.Status;
            bool unsupported = !_host.Chat.Areas.IsAvailable(FeatureArea.Chest) || (state != null && (state.ChestState == "unsupported" || state.ChestReason == "unverified-build"));
            if (ChestNeedsComponentUpdate())
            {
                page.Note(L("auto.componentUpdate"), true);
                if (!Busy) page.Buttons(page.Button(L("flow.setup"), OpenConnectionSetup, null));
            }
            else if (unsupported)
            {
                page.Note(L(LastCheckedStatus == UpdateStatus.NoUpdate ? "flow.supportWait" : "flow.supportNeeded"), true);
                if (LastCheckedStatus != UpdateStatus.NoUpdate) page.Buttons(page.Button(L("flow.checkUpdate"), () => _form.OpenSettings("about"), null));
            }
            page.Group("auto", "group.myChest");
            page.Note(L("auto.giftsNotice"), true);
            page.Group("auto", "group.gifts");
            page.Heading(L("auto.logTitle"));
            var entries = Chest.Log.Reverse().Take(10).ToList();
            if (entries.Count == 0) page.Note(L("auto.logEmpty"), false);
            foreach (var e in entries) page.Note(LogLine(e), false);
        }

        // ---------------------------------------------------------------- updates (20-SPEC 2장, 4장)

        public UpdateSource UpdateSource;
        public string LastUpdateText, LastUpdateBand, LastUpdateDetails;
        public UpdateStatus? LastCheckedStatus;
        /// <summary>Network and keys of the update check; replaced in checks so they never depend on the network or the app's key.</summary>
        public IHttp UpdateHttp = new RealHttp();
        public IList<byte[]> UpdateKeys = AppHost.UpdateKeys;

        /// <summary>One check now (button "지금 확인"). Runs synchronously; the button calls it on a worker thread.</summary>
        private UpdateService _lastService;
        private UpdateCheck _lastCheck;
        private readonly object _updateGate = new object();

        public UpdateCheck RunUpdateCheck()
        {
            try { lock (_updateGate) return RunUpdateCheckCore(); }
            catch (Exception ex)   // never an unhandled exception on the worker thread; never "최신" after a failure
            {
                _host.AddLog("update: " + ex.GetType().Name + ": " + ex.Message);
                LastUpdateBand = ReadyVersion == null ? null : string.Format(L("update.readyLine"), ReadyVersion);
                LastUpdateText = string.Format(L("update.failed"), _host.Clock.UtcNow.ToLocalTime().ToString("HH:mm"));
                return null;
            }
        }

        private UpdateCheck RunUpdateCheckCore()
        {
            var src = UpdateSource ?? (UpdateSource = UpdateSource.Resolve(_host.DataRoot));
            var svc = new UpdateService(UpdateHttp, _host.Docs, AppHost.Version, UpdateKeys, _host.DataRoot);
            ConfigureUpdateWork(svc);
            svc.Report = _host.AddLog;
            svc.UtcNow = () => _host.Clock.UtcNow;
            var channel = _host.Prefs.Settings.Get("update.channel");
            svc.InfoUrl = src.InfoUrl(channel);
            svc.Channel = channel;
            _lastService = svc;
            var now = _host.Clock.UtcNow;
            UpdateCheck r;
            try { r = svc.Check(now); }
            catch (Exception ex) { _host.AddLog("update: " + ex.GetType().Name + ": " + ex.Message); r = new UpdateCheck { Status = UpdateStatus.CheckFailed }; }
            var when = now.ToLocalTime().ToString("HH:mm");
            LastCheckedStatus = r.Status; LastUpdateDetails = r.Detail;
            LastUpdateBand = null;
            if (r.Status != UpdateStatus.NoUpdate && r.Status != UpdateStatus.UpdateAvailable)
                _host.AddLog("update: " + r.Status + (r.Detail != null ? " " + r.Detail : "") + " (" + svc.InfoUrl + ")");   // the reason goes into 진단 내용
            switch (r.Status)
            {
                case UpdateStatus.NotConfigured: LastUpdateText = string.Format(L("update.failed"), when) + " · " + L("update.noKey"); break;
                case UpdateStatus.NoUpdate: LastUpdateText = string.Format(L("update.upToDate"), when); break;
                case UpdateStatus.UpdateAvailable: case UpdateStatus.ManualOnly:
                    LastUpdateText = string.Format(L("update.checkedAt"), when);
                    LastUpdateBand = string.Format(L("update.available"), r.Info == null ? "?" : r.Info.Version.ToString()); break;
                case UpdateStatus.BadSignature: LastUpdateText = L("update.badSignature") + " · " + when; break;
                case UpdateStatus.Cancelled: LastUpdateText = L("work.cancelled"); break;
                case UpdateStatus.MetadataExpired: LastUpdateText = L("update.metadataExpired"); break;
                case UpdateStatus.ClockInvalid: LastUpdateText = L("update.clockInvalid"); break;
                case UpdateStatus.StateNotSaved: LastUpdateText = L("flow.updateStateFailed"); break;
                case UpdateStatus.Refused: case UpdateStatus.BadInfo:
                    LastUpdateText = L("flow.updateRefused") + " · " + when; LastUpdateDetails = r.Detail ?? r.Status.ToString(); break;
                default: LastUpdateText = string.Format(L("update.failed"), when); break;   // 첫 릴리스 전에도 여기: "최신"이라고 말하지 않음
            }
            if (ReadyVersion != null && r.Status != UpdateStatus.UpdateAvailable && r.Status != UpdateStatus.ManualOnly)
                LastUpdateBand = string.Format(L("update.readyLine"), ReadyVersion);
            _lastCheck = r;
            if (r.Status == UpdateStatus.UpdateAvailable && r.Info != null)
            {
                AvailableVersion = r.Info.Version.ToString();
                if (_host.Prefs.Settings.Get("update.mode") == "auto") return DownloadUpdateCore();
            }
            return r;
        }

        public bool CanDownloadUpdate { get { return _lastService != null && _lastCheck != null && _lastCheck.Status == UpdateStatus.UpdateAvailable && _lastCheck.Info != null && _lastCheck.Info.Channel == _host.Prefs.Settings.Get("update.channel") && ReadyVersion != _lastCheck.Info.Version.ToString(); } }

        public UpdateCheck DownloadAvailableUpdate()
        {
            lock (_updateGate) return DownloadUpdateCore();
        }

        private UpdateCheck DownloadUpdateCore()
        {
            if (_lastCheck != null && _lastCheck.Info != null && ReadyVersion == _lastCheck.Info.Version.ToString())
            {
                LastUpdateText = LastUpdateBand = string.Format(L("update.readyLine"), ReadyVersion);
                return new UpdateCheck { Status = UpdateStatus.Downloaded, Info = _lastCheck.Info };
            }
            if (!CanDownloadUpdate) return new UpdateCheck { Status = UpdateStatus.Refused, Detail = "no verified update available" };
            LastUpdateText = L("update.downloading");
            ConfigureUpdateWork(_lastService);
            UpdateCheck result;
            try { result = _lastService.Download(_lastCheck); }
            catch (Exception ex)
            {
                _host.AddLog("update download: " + ex.GetType().Name + ": " + ex.Message);
                result = new UpdateCheck { Status = UpdateStatus.CheckFailed, Info = _lastCheck.Info, Detail = ex.GetType().Name };
            }
            if (result.Status == UpdateStatus.Downloaded)
            {
                ReadyVersion = result.Info.Version.ToString(); AvailableVersion = null;
                LastUpdateText = string.Format(L("update.readyLine"), ReadyVersion);
                LastUpdateBand = LastUpdateText;
            }
            else
            {
                _host.AddLog("update download: " + result.Status + " " + (result.Detail ?? ""));
                LastUpdateText = L(result.Status == UpdateStatus.Cancelled ? "work.cancelled" : result.Status == UpdateStatus.StageFailed ? "flow.stageFailed" : "update.downloadFailed");
            }
            LastUpdateDetails = result.Detail;
            return result;
        }

        /// <summary>Version, check/download/restart, result, update preferences and source.</summary>
        private void AboutPage(SettingsPage page)
        {
            var src = UpdateSource ?? (UpdateSource = UpdateSource.Resolve(_host.DataRoot));
            page.Heading(L("group.version"));
            page.Note(string.Format(L("update.current"), AppVersion.Text), false);
            var band = page.Band(LastUpdateBand ?? "");
            var result = (Label)null;
            var check = page.Button(L("update.checkNow"), null, "tip.update.checkNow");
            var download = page.Button(L("update.downloadNow"), null, "tip.update.downloadNow");
            var restart = page.Button(L("update.restartNow"), () => { if (RestartBlock() == null) { if (Restart != null) Restart(); else RestartNow(); } }, null);
            Action sync = () =>
            {
                check.Enabled = !Busy; download.Enabled = !Busy && CanDownloadUpdate;
                restart.Enabled = ReadyVersion != null && RestartBlock() == null;
                result.Text = LastUpdateText ?? ""; band.Text = LastUpdateBand ?? "";
                if (ReadyVersion != null && RestartBlock() != null) result.Text += " · " + L(RestartBlock());
                page.Relayout(); UpdateUpdateNotice();
            };
            Action<Action, string> run = (work, progress) =>
            {
                if (Busy || !_form.Work.Begin("work.checkingUpdate", false, true)) return;
                _checking = true; _form.RefreshWorkStatus();
                check.Enabled = download.Enabled = restart.Enabled = false;
                result.Text = progress; page.Relayout();
                RunInBackground(() =>
                {
                    try { work(); }
                    catch (Exception ex) { _host.AddLog("update worker: " + ex); LastUpdateText = L("update.downloadFailed"); LastUpdateDetails = ex.GetType().Name + ": " + ex.Message; }
                    _checking = false;
                    Action finish = () => _form.FinishWork(LastUpdateText ?? L("work.cancelled"), LastUpdateDetails);
                    try { if (_form.IsHandleCreated && !_form.IsDisposed) _form.BeginInvoke(finish); else _form.Work.End(); }
                    catch (InvalidOperationException) { _form.Work.End(); }
                    if (check.IsDisposed) return;
                    if (!check.IsHandleCreated) return;
                    try
                    {
                        check.BeginInvoke((Action)(() => { if (!check.IsDisposed) sync(); }));
                    }
                    catch (InvalidOperationException) { }   // window closed meanwhile; the result stays in LastUpdateText
                });
            };
            check.Click += (s, e) => run(() => RunUpdateCheck(), L("update.checking"));
            download.Click += (s, e) => run(() => DownloadAvailableUpdate(), L("update.downloading"));
            page.Buttons(check, download, restart);
            result = page.Note(LastUpdateText ?? "", false);
            bool watchedBusy = false;
            page.Watch(check, () => { if (_form.Work.Active) { watchedBusy = true; if (result.Text != _form.WorkText) { result.Text = _form.WorkText; page.Relayout(); } check.Enabled = download.Enabled = restart.Enabled = false; } else if (watchedBusy) { watchedBusy = false; sync(); } });
            var updateDetails = page.Button(L("flow.details"), () => _form.ShowDetails(LastUpdateDetails), null);
            page.Watch(updateDetails, () => { updateDetails.Visible = !string.IsNullOrEmpty(LastUpdateDetails); });
            sync();
            page.Group("about", "group.updates");
            var link = new LinkLabel { Text = string.Format(L("update.source"), UpdateSource.DisplayName), AutoSize = false, UseMnemonic = false };
            link.LinkClicked += (s, e) => OpenReleases();
            page.Tips.Set(link, L("tip.update.source"));
            page.Custom(link, w => TextRenderer.MeasureText(link.Text, link.Font, new Size(w, int.MaxValue), TextFormatFlags.WordBreak).Height + 4);
            if (src.Overridden) page.Note(string.Format(L("update.overrideInUse"), src.OverrideUrl), true);
            else if (src.IgnoredOverride != null) page.Note(L("update.overrideIgnored"), true);
            page.Heading(L("group.aboutInfo"));
            page.Buttons(page.Button(L("about.license"), ShowLicenses, "tip.about.license"));
            page.Note(L("about.privacy"), false);
            page.Note(L("about.modRisk"), false);
        }

        public static void OpenReleases()
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(UpdateSource.ReleasesPage) { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception ex) { var f = Shell.Link; if (f != null) f._form.ShowNotice("releases:" + DateTime.UtcNow.Ticks, string.Format(f.L("update.releasesFailed"), UpdateSource.ReleasesPage, ex.Message)); }
        }

        private void ShowLicenses()
        {
            var asm = typeof(LinkServices).Assembly;
            var sb = new StringBuilder();
            foreach (var name in new[] { "LICENSE", "THIRD-PARTY-NOTICES.md" }.Concat(asm.GetManifestResourceNames().Where(n => n.StartsWith("licenses/")).OrderBy(n => n)))
                using (var s = asm.GetManifestResourceStream(name))
                    if (s != null) using (var r = new StreamReader(s, Encoding.UTF8)) sb.AppendLine("==== " + name + " ====").AppendLine(r.ReadToEnd());
            var text = sb.Length > 0 ? sb.ToString() : "LICENSE / THIRD-PARTY-NOTICES.md";
            using (var f = new Form { Text = L("about.license"), ClientSize = new Size(640, 520), StartPosition = FormStartPosition.CenterParent })
            {
                Dialogs.Themed(f, _host.Prefs);
                f.Controls.Add(new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, Text = text.Replace("\n", "\r\n").Replace("\r\r\n", "\r\n") });
                var owner = Form.ActiveForm ?? _form;
                Placement.Over(f, owner);
                f.ShowDialog(owner);
            }
        }

        public Func<Payload> PayloadSource;
        public Payload LoadPayload()
        {
            if (PayloadSource != null) return PayloadSource();
            return Payload.Load(typeof(LinkServices).Assembly, Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "payload"), GameLinkVersion);
        }

        public const string GameLinkVersion = Exchange.ComponentVersion;

        public string Describe(InstallResult r)
        {
            var L = (Func<string, string>)_host.Prefs.L;
            switch (r.Outcome)
            {
                case InstallOutcome.Done: return L("install.done");
                case InstallOutcome.NothingToDo: return L("install.nothing");
                case InstallOutcome.PrecheckFailed: return r.KeptForeignLoader ? string.Format(L("install.keptSetupMix"), r.Reasons.Count) : L("install.precheckFailed");
                case InstallOutcome.LoaderMissing: return L("install.payloadMissing");
                case InstallOutcome.RecordUnreadable: return L("install.recordUnreadable");
                case InstallOutcome.Blocked:
                    if (r.Block == PlanBlock.GameRunning) return L("install.gameRunning");
                    if (r.Block == PlanBlock.ForeignLoader) { ForeignModsBlocked = true; return string.Format(L("install.foreign"), string.Join(", ", r.Reasons)); }
                    return string.Format(L("install.modified"), string.Join(", ", r.Reasons));
                default: return r.ToString();
            }
        }

        /// <summary>No message bodies, names or full Steam IDs (90-SPEC 5장).</summary>
        public string Diagnostics()
        {
            var up = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var sb = new StringBuilder();
            sb.AppendLine("NyangTalk " + AppVersion.Text);
            var st = _host.Chat.Status;
            sb.AppendLine("component: " + (st == null ? "-" : st.ProducerVersion) + " schema: " + (st == null ? "-" : st.Schema));
            sb.AppendLine("link: " + _host.Chat.Link + " " + Status);
            sb.AppendLine("fingerprint: " + (Check.LastFingerprint == null ? "-" : Check.LastFingerprint.Id) + " unity: " + (Check.LastFingerprint == null ? "-" : Check.LastFingerprint.UnityPlayerVersion));
            sb.AppendLine("areas broken: " + string.Join(",", _host.Chat.Areas.Broken));
            sb.AppendLine("my id: " + (st == null ? "-" : DiagnosticsSanitizer.MaskSteamIds(st.MySteamId ?? "")));
            if (st != null && st.RecordingReported) sb.AppendLine("recording: pending=" + st.RecordingPending + " written=" + st.RecordingWritten
                + " rejected=" + st.RecordingRejected + " bytes=" + st.RecordingBytes + " error=" + DiagnosticsSanitizer.Line(st.RecordingError ?? "none", up));
            else sb.AppendLine("recording: not-reported");
            sb.AppendLine("recent log:");
            foreach (var l in _host.RecentLog(20)) sb.AppendLine("  " + DiagnosticsSanitizer.Line(l, up));
            return _host.SanitizeDiagnostic(sb.ToString());
        }

        /// <summary>Turning an automation switch on records the consent (no dialog); if the record cannot be saved the switch stays off.</summary>
        public bool BeforeChange(IWin32Window owner, string key, string value)
        {
            if (key == "link.startWithGame") return SetStartWithGame(value == "true");
            if (key == "auto.chest" && value == "true") return RecordConsent("automation-consent");
            if (key == "auto.gifts" && value == "true") return RecordConsent("automation-consent-gifts");
            return true;
        }
    }
}
