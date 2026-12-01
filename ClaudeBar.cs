// ClaudeBar — віджет на панелі задач: стан усіх активних сесій Claude Code
// (VS Code, Claude Desktop, термінал) та використані ліміти.
//
// Джерела даних — локальні файли, які веде сам Claude Code (віджет не читає токен і не ходить у мережу):
//   %USERPROFILE%\.claude\sessions\<pid>.json  — реєстр живих сесій (status: busy / idle / waiting)
//   %USERPROFILE%\.claude.json                 — cachedUsageUtilization (ліміти у % та час скидання)
// Щоб ліміти були свіжі, віджет раз на кілька хвилин активності запускає claude із SDK-запитом
// get_usage (див. Data.MaybeRefreshUsage) — модель не викликається, ліміт не витрачається.
//
// Формати цих файлів не задокументовані й можуть змінитись між версіями Claude Code, тому все
// читання терпиме до помилок: проблема показується у віджеті та в меню «Діагностика», а не падінням.
//
// Збірка: build.cmd (csc із .NET Framework 4, C# 5 — тому без новішого синтаксису).

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Media;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ClaudeBar
{
    enum St { Attention = 0, Busy = 1, Done = 2 }

    static class Loc
    {
        public static bool En;
        public static string T(string uk, string en) { return En ? en : uk; }
        public static void Apply(string lang)
        {
            if (lang == "en") En = true;
            else if (lang == "uk") En = false;
            else En = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName != "uk"; // авто: мова Windows
        }
    }

    class Session
    {
        public string Provider = "claude"; // claude | dsh | agy
        public int Pid;
        public string Id = "";
        public string Name = "";
        public string Cwd = "";
        public string Entry = "";
        public string WaitingFor;
        public string Needs;
        public string RawStatus; // заповнено, якщо статус невідомий цій версії віджета
        public long StatusAt;
        public St State;
        public bool Fresh;
    }

    class LimitRow
    {
        public string Kind;  // session | weekly | scoped | other
        public string Name;  // назва моделі/поверхні для scoped/other
        public double Pct;
        public DateTime? ResetsUtc;
    }

    class Snapshot
    {
        public List<Session> Sessions = new List<Session>();
        public List<LimitRow> Limits = new List<LimitRow>();
        public long LimitsAt;
        public string SessionsProblem; // noregistry | format (стосується Claude Code)
        public string LimitsProblem;   // unsupported | noplan | failed
        public bool ClaudeFound, AnyFound;
    }

    // Розібраний стан однієї сесії DeepSeek Harness / розмови Antigravity (кешується за міткою файлу).
    class AgentEntry
    {
        public long Stamp;
        public bool Ok;
        public St State;
        public string Title, Cwd, OpenKey = "";
        public long At, StartAt;
        public bool Question;
    }

    static class J
    {
        public static JavaScriptSerializer NewSer()
        {
            JavaScriptSerializer s = new JavaScriptSerializer();
            s.MaxJsonLength = int.MaxValue;
            s.RecursionLimit = 256;
            return s;
        }
        public static Dictionary<string, object> Obj(object o) { return o as Dictionary<string, object>; }
        public static object Get(Dictionary<string, object> d, string k)
        {
            object v;
            if (d != null && d.TryGetValue(k, out v)) return v;
            return null;
        }
        public static string Str(Dictionary<string, object> d, string k) { return Get(d, k) as string; }
        public static double Num(Dictionary<string, object> d, string k, double def)
        {
            object v = Get(d, k);
            if (v == null || v is bool) return def;
            try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); } catch { return def; }
        }
        public static bool Bool(Dictionary<string, object> d, string k)
        {
            object v = Get(d, k);
            return v is bool && (bool)v;
        }
    }

    static class Data
    {
        public const string AppVersion = "1.2";
        public static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        public static readonly string AppDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClaudeBar");
        // Claude Code дозволяє перенести свою теку змінною CLAUDE_CONFIG_DIR — тоді й .claude.json лежить у ній
        static readonly string ConfigDirEnv = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        public static readonly string ClaudeDir = string.IsNullOrEmpty(ConfigDirEnv) ? Path.Combine(Home, ".claude") : ConfigDirEnv;
        public static readonly string ConfigFile = Path.Combine(string.IsNullOrEmpty(ConfigDirEnv) ? Home : ConfigDirEnv, ".claude.json");
        const string ProbeDir = "usage-probe";

        // ── діагностика (читає UI для меню «Діагностика») ──
        public static volatile string SessionsProblem;
        public static volatile string Versions = "";
        public static volatile int SessionFiles, ParseErrors, UnknownStatus;
        public static volatile string LastError = "";
        public static volatile string ProbeState = "none"; // none | ok | unsupported | noplan | failed
        public static volatile string ProbeDetail = "";
        public static long ProbeAt;
        public static volatile string ClaudeExe;
        public static volatile string LimitsSource = "";

        static readonly object limLock = new object();
        static List<LimitRow> cacheRows = new List<LimitRow>(), probeRows = new List<LimitRow>();
        static long cacheAt, probeAt;
        static DateTime cfgWrite = DateTime.MinValue;
        static long cfgLen = -1;
        static volatile bool refreshing;
        static long lastAttempt, lastPathSearch;
        static int failures;
        static readonly HashSet<string> logged = new HashSet<string>();

        public static long NowMs()
        {
            return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
        }

        // Пише в журнал один раз на ключ за запуск, щоб повторювана помилка не забивала диск.
        public static void Log(string key, string msg)
        {
            lock (logged) { if (!logged.Add(key)) return; }
            try
            {
                Directory.CreateDirectory(AppDir);
                string f = Path.Combine(AppDir, "claudebar.log");
                FileInfo fi = new FileInfo(f);
                if (fi.Exists && fi.Length > 256 * 1024) File.Delete(f);
                File.AppendAllText(f, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + msg + Environment.NewLine, Encoding.UTF8);
            }
            catch { }
        }

        public static string ReadShared(string path)
        {
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (StreamReader sr = new StreamReader(fs, Encoding.UTF8))
                return sr.ReadToEnd();
        }

        public static string Leaf(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            string p = path.TrimEnd('\\', '/');
            int i = p.LastIndexOfAny(new char[] { '\\', '/' });
            return i >= 0 ? p.Substring(i + 1) : p;
        }

        static bool Alive(int pid, string procStart)
        {
            try
            {
                using (Process p = Process.GetProcessById(pid))
                {
                    if (p.HasExited) return false;
                    long ps;
                    if (procStart != null && long.TryParse(procStart, out ps))
                    {
                        // procStart — FILETIME старту процесу; захист від повторного використання PID
                        try { if (Math.Abs(p.StartTime.ToFileTimeUtc() - ps) > 50000000L) return false; } catch { }
                    }
                    return true;
                }
            }
            catch { return false; }
        }

        // ───────────────────────── інші агенти ─────────────────────────
        // Усе шукаємо за теками даних у профілі користувача та за іменами процесів, а не за шляхом
        // встановлення — тому байдуже, на якому диску стоять самі програми. Теки перевіряються
        // щосекунди, тож агент, встановлений пізніше, з'явиться сам, без перезапуску віджета.

        public static volatile bool ClaudeFound, DshFound, DshRunning, AgyFound, AgyRunning;
        public static volatile int DshErrors, AgyErrors;
        public static volatile string AgyProcess = "Antigravity";
        public static string DshDirOverride, AgyDirOverride; // необов'язкові dshDir / antigravityDir у settings.json
        public const string DshProcess = "DeepSeek Harness";
        const long DoneWindowMs = 60 * 60000L;       // завершену сесію DeepSeek показуємо ще годину
        const long BusySilenceMs = 10 * 60000L;      // «працює» без жодного запису довше — вважаємо зупиненим

        static readonly Dictionary<string, AgentEntry> agentCache = new Dictionary<string, AgentEntry>();
        static readonly Dictionary<string, long> busySince = new Dictionary<string, long>();
        static readonly Dictionary<string, long> staleLocks = new Dictionary<string, long>();
        static List<Session> otherCache = new List<Session>();
        static int otherTick;

        public static string DshRoot { get { return string.IsNullOrEmpty(DshDirOverride) ? Path.Combine(Home, ".dsh") : DshDirOverride; } }
        public static string[] AgyRoots
        {
            get
            {
                if (!string.IsNullOrEmpty(AgyDirOverride)) return new string[] { AgyDirOverride };
                string g = Path.Combine(Home, ".gemini");
                return new string[] { Path.Combine(g, "antigravity"), Path.Combine(g, "antigravity-ide") };
            }
        }

        public static List<Session> ScanAll()
        {
            List<Session> all = ScanSessions();
            // інших агентів опитуємо через раз — їхній стан не потребує секундної точності
            if (otherTick++ % 2 == 1) { all.AddRange(otherCache); return all; }
            List<Session> list = new List<Session>();
            HashSet<string> procs = null;
            string dshDir = Path.Combine(Path.Combine(Path.Combine(DshRoot, "storages"), "session_projcache"), "sessions");
            bool dsh = Directory.Exists(dshDir);
            List<string> agy = new List<string>();
            foreach (string r in AgyRoots) if (Directory.Exists(Path.Combine(r, "brain"))) agy.Add(r);
            DshFound = dsh;
            AgyFound = agy.Count > 0;
            if (dsh || agy.Count > 0) procs = Native.ProcessNames();

            if (dsh)
            {
                DshRunning = procs.Contains(DshProcess + ".exe");
                try { if (DshRunning) ScanDsh(dshDir, list); }
                catch (Exception ex) { DshErrors++; Log("dsh:" + ex.GetType().Name, "DeepSeek Harness scan failed: " + ex.Message); }
            }
            if (agy.Count > 0)
            {
                string pn = null;
                foreach (string n in procs) if (n.StartsWith("antigravity", StringComparison.OrdinalIgnoreCase) && n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) { pn = n.Substring(0, n.Length - 4); break; }
                AgyRunning = pn != null;
                if (pn != null) AgyProcess = pn;
                foreach (string r in agy)
                {
                    try { if (AgyRunning) ScanAgy(r, list); }
                    catch (Exception ex) { AgyErrors++; Log("agy:" + ex.GetType().Name, "Antigravity scan failed: " + ex.Message); }
                }
            }
            otherCache = list;
            all.AddRange(list);
            return all;
        }

        static Dictionary<string, object> RowVal(Dictionary<string, object> rows, string key)
        {
            return J.Obj(J.Get(J.Obj(J.Get(rows, key)), "val"));
        }

        static long BusyStart(string key, long fallback)
        {
            long t;
            lock (busySince)
            {
                if (busySince.TryGetValue(key, out t)) return t;
                if (busySince.Count > 500) busySince.Clear();
                busySince[key] = fallback;
            }
            return fallback;
        }

        // DeepSeek Harness: ~/.dsh/storages/session_projcache/sessions/<id>.json — знімок стану сесії,
        // який застосунок переписує на кожному кроці (turnBoundary.openTurnStartSeq, approvalState.turnOpen,
        // userQuestions.questions.active). Реєстру «відкритих» сесій немає, тому показуємо ті, що
        // працюють, чекають відповіді або завершились протягом останньої години.
        static void ScanDsh(string dir, List<Session> list)
        {
            long now = NowMs();
            int bad = 0;
            foreach (FileInfo fi in new DirectoryInfo(dir).GetFiles("*.json"))
            {
                long mt = (long)(fi.LastWriteTimeUtc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
                if (now - mt > 6 * 3600000L) continue;
                long stamp = fi.LastWriteTimeUtc.Ticks ^ fi.Length;
                AgentEntry e;
                lock (agentCache) agentCache.TryGetValue(fi.FullName, out e);
                if (e == null || e.Stamp != stamp)
                {
                    AgentEntry fresh = null;
                    try { fresh = ParseDsh(fi.FullName); }
                    catch (IOException) { } // файл саме переписується — лишаємо попередній стан
                    catch (Exception ex) { fresh = new AgentEntry(); LastError = "DeepSeek " + fi.Name + ": " + ex.Message; }
                    if (fresh != null) { fresh.Stamp = stamp; e = fresh; lock (agentCache) agentCache[fi.FullName] = e; }
                }
                if (e == null) continue;
                if (!e.Ok) { bad++; continue; }

                St state = e.Question ? St.Attention : e.State;
                if (state == St.Done && now - mt > DoneWindowMs) continue;
                if (state == St.Busy && now - mt > 2 * 3600000L) continue; // застосунок упав посеред ходу

                string id = Path.GetFileNameWithoutExtension(fi.Name);
                Session s = new Session();
                s.Provider = "dsh";
                s.Id = "dsh:" + id;
                s.Entry = "deepseek";
                s.Cwd = e.Cwd ?? "";
                s.Name = !string.IsNullOrEmpty(e.Title) ? e.Title : Leaf(s.Cwd);
                if (string.IsNullOrEmpty(s.Name)) s.Name = "DeepSeek";
                s.State = state;
                if (state == St.Attention) s.WaitingFor = "input needed";
                s.StatusAt = state == St.Busy ? BusyStart(s.Id + "|" + e.OpenKey, e.StartAt > 0 ? e.StartAt : mt) : mt;
                list.Add(s);
            }
            DshErrors = bad;
            if (bad > 0) Log("dsh-format", "DeepSeek Harness: " + bad + " session file(s) in an unknown format: " + LastError);
        }

        static AgentEntry ParseDsh(string path)
        {
            AgentEntry e = new AgentEntry();
            Dictionary<string, object> root = J.Obj(J.NewSer().DeserializeObject(ReadShared(path)));
            Dictionary<string, object> rec = J.Obj(J.Get(root, "record"));
            Dictionary<string, object> rows = J.Obj(J.Get(rec, "rows"));
            Dictionary<string, object> tb = RowVal(rows, "turnBoundary"), ap = RowVal(rows, "approvalState");
            if (tb == null && ap == null) { LastError = "DeepSeek " + Path.GetFileName(path) + ": no turnBoundary/approvalState (format v" + J.Get(root, "version") + ")"; return e; }
            e.Ok = true;
            object open = J.Get(tb, "openTurnStartSeq");
            e.State = (open != null || J.Bool(ap, "turnOpen")) ? St.Busy : St.Done;
            e.OpenKey = open == null ? "" : open.ToString();
            e.StartAt = (long)J.Num(J.Obj(J.Get(RowVal(rows, "sessionStats"), "openStep")), "startTime", 0);
            object active = J.Get(J.Obj(J.Get(RowVal(rows, "userQuestions"), "questions")), "active");
            ICollection ac = active as ICollection;
            e.Question = ac != null && ac.Count > 0;
            e.Title = J.Get(J.Obj(J.Get(rows, "title")), "val") as string;
            e.Cwd = (J.Get(J.Obj(J.Get(rows, "workingDirectory")), "val") as string) ?? J.Str(J.Obj(J.Get(rec, "identity")), "cwd");
            return e;
        }

        // Antigravity: відкрита розмова тримає файл presence/<id>.lock (після аварії він лишається,
        // але вже нічий). Стан читаємо з хвоста brain/<id>/.system_generated/logs/transcript.jsonl:
        // остання відповідь планувальника без викликів інструментів — хід завершено.
        static void ScanAgy(string root, List<Session> list)
        {
            string pres = Path.Combine(root, "presence");
            if (!Directory.Exists(pres)) return;
            long now = NowMs();
            int bad = 0;
            foreach (FileInfo lk in new DirectoryInfo(pres).GetFiles("*.lock"))
            {
                if (!IsHeld(lk.FullName, now)) continue;
                string id = Path.GetFileNameWithoutExtension(lk.Name);
                string tr = Path.Combine(Path.Combine(Path.Combine(Path.Combine(Path.Combine(root, "brain"), id), ".system_generated"), "logs"), "transcript.jsonl");
                FileInfo fi = new FileInfo(tr);
                if (!fi.Exists) continue; // розмову відкрито, але ще нічого не надіслано
                long stamp = fi.LastWriteTimeUtc.Ticks ^ fi.Length;
                AgentEntry e;
                lock (agentCache) agentCache.TryGetValue(tr, out e);
                if (e == null || e.Stamp != stamp)
                {
                    AgentEntry fresh = null;
                    try { fresh = ParseAgyTail(tr); }
                    catch (IOException) { }
                    catch (Exception ex) { fresh = new AgentEntry(); LastError = "Antigravity " + id.Substring(0, Math.Min(8, id.Length)) + ": " + ex.Message; }
                    if (fresh != null)
                    {
                        fresh.Stamp = stamp;
                        fresh.Title = AgyTitle(Path.Combine(Path.Combine(root, "annotations"), id + ".pbtxt"));
                        e = fresh;
                        lock (agentCache) agentCache[tr] = e;
                    }
                }
                if (e == null) continue;
                if (!e.Ok) { bad++; LastError = "Antigravity " + id.Substring(0, Math.Min(8, id.Length)) + ": transcript has no recognisable steps"; continue; }

                long mt = (long)(fi.LastWriteTimeUtc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
                long lastWrite = mt;
                try
                {
                    FileInfo wal = new FileInfo(Path.Combine(Path.Combine(root, "conversations"), id + ".db-wal"));
                    if (wal.Exists) lastWrite = Math.Max(lastWrite, (long)(wal.LastWriteTimeUtc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds);
                }
                catch { }
                St state = e.State;
                // зупинений вручну хід лишає «крок виконується» назавжди — не показуємо це як роботу
                if (state == St.Busy && now - lastWrite > BusySilenceMs) state = St.Done;

                Session s = new Session();
                s.Provider = "agy";
                s.Id = "agy:" + id;
                s.Entry = "antigravity";
                s.Name = !string.IsNullOrEmpty(e.Title) ? e.Title : "Antigravity";
                s.State = state;
                if (state == St.Attention) s.WaitingFor = e.Question ? "input needed" : "dialog open";
                if (state == St.Busy) s.StatusAt = BusyStart(s.Id + "|" + e.StartAt, e.StartAt > 0 ? e.StartAt : mt);
                else s.StatusAt = e.State == St.Busy ? lastWrite : (e.At > 0 ? e.At : mt);
                list.Add(s);
            }
            AgyErrors = bad;
            if (bad > 0) Log("agy-format", "Antigravity: " + bad + " transcript(s) in an unknown format: " + LastError);
        }

        // Живий застосунок тримає lock-файл відкритим, тож ексклюзивно відкрити його не вдасться.
        // Нічийні (застарілі) файли перевіряємо рідко, щоб самим їх зайвий раз не займати.
        static bool IsHeld(string path, long now)
        {
            long t;
            lock (staleLocks) { if (staleLocks.TryGetValue(path, out t) && now - t < 15000) return false; }
            try
            {
                using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None)) { }
                lock (staleLocks) staleLocks[path] = now;
                return false;
            }
            catch (IOException) { lock (staleLocks) staleLocks.Remove(path); return true; }
            catch { return false; }
        }

        static AgentEntry ParseAgyTail(string path)
        {
            AgentEntry e = new AgentEntry();
            string text;
            bool partialFirst;
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                int take = (int)Math.Min(fs.Length, 512 * 1024);
                partialFirst = take < fs.Length;
                fs.Seek(-take, SeekOrigin.End);
                byte[] buf = new byte[take];
                int read = 0, n;
                while (read < take && (n = fs.Read(buf, read, take - read)) > 0) read += n;
                text = Encoding.UTF8.GetString(buf, 0, read);
            }
            string[] lines = text.Split('\n');
            JavaScriptSerializer ser = J.NewSer();
            bool decided = false;
            int scanned = 0;
            for (int i = lines.Length - 1; i >= (partialFirst ? 1 : 0) && scanned < 400; i--)
            {
                string line = lines[i].Trim();
                if (line.Length == 0) continue;
                Dictionary<string, object> d;
                try { d = J.Obj(ser.DeserializeObject(line)); } catch { continue; } // рядок ще дописується
                if (d == null) continue;
                scanned++;
                string type = J.Str(d, "type") ?? "", status = (J.Str(d, "status") ?? "").ToUpperInvariant();
                long at = TimeMs(J.Str(d, "created_at"));
                if (decided)
                {
                    // шукаємо лише початок ходу, щоб показати, скільки він триває
                    if (type == "USER_INPUT") { e.StartAt = at; break; }
                    continue;
                }
                if (type == "SYSTEM_MESSAGE" || type == "EPHEMERAL_MESSAGE") continue;
                if (type.Length == 0) return e; // рядок без type — формат не той, що ми знаємо
                decided = true;
                e.Ok = true;
                e.At = at;
                if (status.Contains("WAIT") || status.Contains("PEND") || status.Contains("APPROV") || status.Contains("CONFIRM")) e.State = St.Attention;
                else if (type == "PLANNER_RESPONSE")
                {
                    bool any = false, ask = false;
                    IEnumerable calls = J.Get(d, "tool_calls") as IEnumerable;
                    if (calls != null && !(J.Get(d, "tool_calls") is string))
                        foreach (object c in calls)
                        {
                            any = true;
                            string name = J.Str(J.Obj(c), "name") ?? "";
                            if (name.StartsWith("ask_", StringComparison.OrdinalIgnoreCase) || name == "notify_user" || name == "request_user_input") ask = true;
                        }
                    e.State = !any ? St.Done : ask ? St.Attention : St.Busy;
                    e.Question = ask;
                }
                else if (type == "ERROR_MESSAGE") e.State = St.Done;
                else e.State = St.Busy; // USER_INPUT або крок інструмента
                if (e.State != St.Busy) break;
                if (type == "USER_INPUT") { e.StartAt = at; break; }
            }
            return e;
        }

        static long TimeMs(string iso)
        {
            DateTime? t = ParseTime(iso);
            return t.HasValue ? (long)(t.Value - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds : 0;
        }

        // annotations/<id>.pbtxt: title:"..." у текстовому форматі protobuf (не-ASCII — вісімковими \NNN).
        static string AgyTitle(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                string t = ReadShared(path);
                int i = t.IndexOf("title:", StringComparison.Ordinal);
                if (i < 0) return null;
                i = t.IndexOf('"', i);
                if (i < 0) return null;
                List<byte> bytes = new List<byte>();
                for (int p = i + 1; p < t.Length; p++)
                {
                    char c = t[p];
                    if (c == '"') break;
                    if (c != '\\' || p + 1 >= t.Length) { bytes.AddRange(Encoding.UTF8.GetBytes(c.ToString())); continue; }
                    char n = t[++p];
                    if (n >= '0' && n <= '7')
                    {
                        int v = 0, k = 0;
                        while (k < 3 && p < t.Length && t[p] >= '0' && t[p] <= '7') { v = v * 8 + (t[p] - '0'); p++; k++; }
                        p--;
                        bytes.Add((byte)v);
                    }
                    else if (n == 'n') bytes.Add((byte)' ');
                    else if (n == 't') bytes.Add((byte)' ');
                    else bytes.AddRange(Encoding.UTF8.GetBytes(n.ToString()));
                }
                string s = Encoding.UTF8.GetString(bytes.ToArray()).Trim();
                return s.Length > 0 ? s : null;
            }
            catch { return null; }
        }

        // ───────────────────────── сесії Claude Code ─────────────────────────

        public static List<Session> ScanSessions()
        {
            List<Session> list = new List<Session>();
            string claudeDir = ClaudeDir;
            ClaudeFound = Directory.Exists(claudeDir);
            if (!ClaudeFound) { SessionsProblem = null; return list; }
            string dir = Path.Combine(claudeDir, "sessions");
            if (!Directory.Exists(dir))
            {
                // старі версії Claude Code не ведуть реєстр сесій
                SessionsProblem = "noregistry";
                Log("noregistry", "No sessions registry at " + dir + " (Claude Code too old?)");
                return list;
            }

            string[] files;
            try { files = Directory.GetFiles(dir, "*.json"); }
            catch (Exception ex) { LastError = ex.Message; return list; }

            JavaScriptSerializer ser = J.NewSer();
            int parsed = 0, bad = 0, unknown = 0;
            SortedDictionary<string, bool> versions = new SortedDictionary<string, bool>();
            foreach (string f in files)
            {
                try
                {
                    Dictionary<string, object> d = J.Obj(ser.DeserializeObject(ReadShared(f)));
                    int pid = d == null ? 0 : (int)J.Num(d, "pid", 0);
                    if (pid <= 0) { bad++; LastError = Path.GetFileName(f) + ": no pid field"; continue; }
                    parsed++;
                    if (J.Bool(d, "spare")) continue;
                    if (!Alive(pid, J.Str(d, "procStart"))) continue;

                    Session s = new Session();
                    s.Pid = pid;
                    s.Id = J.Str(d, "sessionId") ?? pid.ToString();
                    s.Cwd = J.Str(d, "cwd") ?? "";
                    // наш власний короткий запит лімітів — не показуємо як чат
                    if (s.Cwd.IndexOf("ClaudeBar\\" + ProbeDir, StringComparison.OrdinalIgnoreCase) >= 0) continue;

                    string ver = J.Str(d, "version");
                    if (!string.IsNullOrEmpty(ver)) versions[ver] = true;
                    if (ClaudeExe == null || !File.Exists(ClaudeExe))
                    {
                        try
                        {
                            using (Process p = Process.GetProcessById(pid))
                            {
                                string fn = p.MainModule.FileName;
                                // при встановленні через npm процес — це node.exe; тоді шукаємо claude у PATH
                                if (Path.GetFileName(fn).StartsWith("claude", StringComparison.OrdinalIgnoreCase)) ClaudeExe = fn;
                            }
                        }
                        catch { }
                    }

                    s.Entry = J.Str(d, "entrypoint") ?? "";
                    s.WaitingFor = J.Str(d, "waitingFor");
                    s.Needs = J.Str(d, "needs");
                    string name = J.Str(d, "name");
                    string src = J.Str(d, "nameSource");
                    s.Name = (!string.IsNullOrEmpty(name) && src != "derived") ? name : Leaf(s.Cwd);
                    if (string.IsNullOrEmpty(s.Name)) s.Name = string.IsNullOrEmpty(name) ? "Claude" : name;

                    long started = (long)J.Num(d, "startedAt", 0);
                    long statusAt = (long)J.Num(d, "statusUpdatedAt", 0);
                    if (statusAt == 0) statusAt = (long)J.Num(d, "updatedAt", 0);
                    s.Fresh = statusAt == 0;
                    s.StatusAt = statusAt != 0 ? statusAt : started;

                    string status = J.Str(d, "status");
                    string tempo = J.Str(d, "tempo");
                    if (status == "waiting" || tempo == "blocked") s.State = St.Attention;
                    else if (status == "busy" || (status == null && tempo == "active")) s.State = St.Busy;
                    else
                    {
                        s.State = St.Done;
                        if (status == null && tempo == null) { s.RawStatus = "?"; unknown++; }
                        else if (status != null && status != "idle") { s.RawStatus = status; unknown++; Log("status:" + status, "Unknown session status '" + status + "' (Claude Code " + ver + ")"); }
                    }
                    list.Add(s);
                }
                catch (Exception ex)
                {
                    // файл могли саме переписувати — це не обов'язково зміна формату
                    bad++;
                    LastError = Path.GetFileName(f) + ": " + ex.Message;
                }
            }

            SessionFiles = files.Length;
            ParseErrors = bad;
            UnknownStatus = unknown;
            Versions = string.Join(", ", new List<string>(versions.Keys).ToArray());
            if (files.Length > 0 && parsed == 0 && bad > 0)
            {
                SessionsProblem = "format";
                Log("format", "Cannot parse any session file: " + LastError);
            }
            else SessionsProblem = null;
            return list;
        }

        // ───────────────────────── ліміти ─────────────────────────

        public static void GetLimits(out List<LimitRow> rows, out long at)
        {
            lock (limLock)
            {
                if (probeAt > cacheAt) { rows = probeRows; at = probeAt; LimitsSource = "get_usage"; }
                else { rows = cacheRows; at = cacheAt; LimitsSource = cacheAt > 0 ? "cache" : ""; }
            }
        }

        public static string LimitsProblem()
        {
            string st = ProbeState;
            return (st == "unsupported" || st == "noplan" || st == "failed") ? st : null;
        }

        // Перечитує кеш лімітів із ~/.claude.json, якщо файл змінився.
        public static void ReadCache()
        {
            string path = ConfigFile;
            FileInfo fi = new FileInfo(path);
            if (!fi.Exists) return;
            if (fi.LastWriteTimeUtc == cfgWrite && fi.Length == cfgLen) return;

            Dictionary<string, object> root = J.Obj(J.NewSer().DeserializeObject(ReadShared(path)));
            cfgWrite = fi.LastWriteTimeUtc;
            cfgLen = fi.Length;
            Dictionary<string, object> cache = J.Obj(J.Get(root, "cachedUsageUtilization"));
            List<LimitRow> rows = ParseUtilization(J.Obj(J.Get(cache, "utilization")));
            long at = (long)J.Num(cache, "fetchedAtMs", 0);
            lock (limLock) { cacheRows = rows; cacheAt = rows.Count > 0 ? at : 0; }
        }

        // Розбирає об'єкт лімітів (однаковий у кеші та у відповіді get_usage).
        static List<LimitRow> ParseUtilization(Dictionary<string, object> u)
        {
            List<LimitRow> rows = new List<LimitRow>();
            if (u == null) return rows;
            object la = J.Get(u, "limits");
            IEnumerable arr = la as IEnumerable;
            if (arr != null && !(la is string))
            {
                foreach (object o in arr)
                {
                    Dictionary<string, object> l = J.Obj(o);
                    if (l == null || J.Get(l, "percent") == null) continue;
                    string kind = J.Str(l, "kind") ?? "";
                    LimitRow r = new LimitRow();
                    r.Pct = J.Num(l, "percent", 0);
                    r.ResetsUtc = ParseTime(J.Str(l, "resets_at"));
                    if (kind == "session") r.Kind = "session";
                    else if (kind == "weekly_all") r.Kind = "weekly";
                    else
                    {
                        Dictionary<string, object> scope = J.Obj(J.Get(l, "scope"));
                        string dn = J.Str(J.Obj(J.Get(scope, "model")), "display_name")
                                 ?? J.Str(J.Obj(J.Get(scope, "surface")), "display_name");
                        if (kind == "weekly_scoped") { r.Kind = "scoped"; r.Name = dn; }
                        else { r.Kind = "other"; r.Name = !string.IsNullOrEmpty(dn) ? dn : kind; }
                    }
                    rows.Add(r);
                }
            }
            if (rows.Count == 0)
            {
                // старіший формат: окремі вікна без масиву limits
                AddWindow(rows, u, "five_hour", "session", null);
                AddWindow(rows, u, "seven_day", "weekly", null);
                AddWindow(rows, u, "seven_day_opus", "scoped", "Opus");
                AddWindow(rows, u, "seven_day_sonnet", "scoped", "Sonnet");
            }
            return rows;
        }

        static void AddWindow(List<LimitRow> rows, Dictionary<string, object> u, string key, string kind, string name)
        {
            Dictionary<string, object> w = J.Obj(J.Get(u, key));
            if (w == null || J.Get(w, "utilization") == null) return;
            LimitRow r = new LimitRow();
            r.Kind = kind;
            r.Name = name;
            r.Pct = J.Num(w, "utilization", 0);
            r.ResetsUtc = ParseTime(J.Str(w, "resets_at"));
            rows.Add(r);
        }

        static DateTime? ParseTime(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            DateTimeOffset dto;
            if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out dto))
                return dto.UtcDateTime;
            return null;
        }

        static string FindClaudeOnPath()
        {
            long now = NowMs();
            if (now - lastPathSearch < 5 * 60000L) return null;
            lastPathSearch = now;
            List<string> dirs = new List<string>();
            dirs.Add(Path.Combine(Path.Combine(Home, ".local"), "bin"));
            foreach (string d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';')) if (d.Trim().Length > 0) dirs.Add(d.Trim());
            foreach (string d in dirs)
                foreach (string n in new string[] { "claude.exe", "claude.cmd" })
                {
                    try { string p = Path.Combine(d, n); if (File.Exists(p)) return p; } catch { }
                }
            return null;
        }

        // Claude Code оновлює кеш лімітів лише на старті сесії. Щоб відсотки були свіжі, просимо
        // сам Claude Code перечитати їх (SDK-запит get_usage): він ходить на сервер зі своїм
        // логіном. Модель не викликається, ліміт не витрачається.
        public static void MaybeRefreshUsage(List<Session> sessions)
        {
            if (refreshing || sessions.Count == 0) return;
            long now = NowMs();
            long wait = Math.Min(120000L << Math.Min(failures, 4), 30 * 60000L);
            if (now - lastAttempt < wait) return;

            List<LimitRow> rows; long at;
            GetLimits(out rows, out at);
            long age = now - at;
            bool activity = false, resetPassed = false;
            foreach (Session s in sessions) if (s.State != St.Done || s.StatusAt > at) activity = true;
            foreach (LimitRow r in rows) if (r.ResetsUtc.HasValue && r.ResetsUtc.Value <= DateTime.UtcNow) resetPassed = true;
            bool want = at == 0 || (activity && age > 3 * 60000L) || (resetPassed && age > 60000L);
            if (!want) return;

            string exe = ClaudeExe;
            if (exe == null || !File.Exists(exe)) exe = ClaudeExe = FindClaudeOnPath();
            if (exe == null) return;

            lastAttempt = now;
            refreshing = true;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { RunProbe(exe); }
                catch (Exception ex) { ProbeState = "failed"; ProbeDetail = ex.Message; }
                finally
                {
                    ProbeAt = NowMs();
                    string st = ProbeState;
                    if (st == "ok") failures = 0;
                    else
                    {
                        // «не підтримується» і «немає плану» самі не минуть — питаємо рідко
                        failures = (st == "unsupported" || st == "noplan") ? 4 : Math.Min(failures + 1, 4);
                        Log("probe:" + st, "Usage request " + st + ": " + ProbeDetail);
                    }
                    refreshing = false;
                }
            });
        }

        static void RunProbe(string exe)
        {
            string dir = Path.Combine(AppDir, ProbeDir);
            Directory.CreateDirectory(dir);
            string args = "-p --input-format stream-json --output-format stream-json --verbose --no-session-persistence --strict-mcp-config --setting-sources local";
            ProcessStartInfo psi = exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                ? new ProcessStartInfo("cmd.exe", "/d /s /c \"\"" + exe + "\" " + args + "\"")
                : new ProcessStartInfo(exe, args);
            psi.WorkingDirectory = dir;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardInput = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            // не тягнемо у запит змінні чужої сесії, якщо віджет запущено з її консолі
            List<string> drop = new List<string>();
            foreach (string k in psi.EnvironmentVariables.Keys)
                if (k.StartsWith("CLAUDE_CODE_", StringComparison.OrdinalIgnoreCase) || string.Equals(k, "CLAUDECODE", StringComparison.OrdinalIgnoreCase)) drop.Add(k);
            foreach (string k in drop) psi.EnvironmentVariables.Remove(k);

            List<string> lines = new List<string>();
            StringBuilder err = new StringBuilder();
            int exit = -1;
            bool timedOut = false;
            using (Process p = Process.Start(psi))
            {
                p.OutputDataReceived += delegate(object o, DataReceivedEventArgs e) { if (e.Data != null) lock (lines) { if (lines.Count < 2000) lines.Add(e.Data); } };
                p.ErrorDataReceived += delegate(object o, DataReceivedEventArgs e) { if (e.Data != null) lock (err) { if (err.Length < 600) err.Append(e.Data).Append(' '); } };
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                p.StandardInput.WriteLine("{\"type\":\"control_request\",\"request_id\":\"claudebar\",\"request\":{\"subtype\":\"get_usage\",\"skip_behaviors\":true}}");
                p.StandardInput.Close();
                if (!p.WaitForExit(45000)) { timedOut = true; try { p.Kill(); } catch { } }
                else { p.WaitForExit(); exit = p.ExitCode; }
            }

            JavaScriptSerializer ser = J.NewSer();
            string[] snapshot;
            lock (lines) snapshot = lines.ToArray();
            foreach (string line in snapshot)
            {
                if (line.IndexOf("control_response", StringComparison.Ordinal) < 0) continue;
                Dictionary<string, object> msg;
                try { msg = J.Obj(ser.DeserializeObject(line)); } catch { continue; }
                Dictionary<string, object> resp = J.Obj(J.Get(msg, "response"));
                if (resp == null) continue;
                if (J.Str(resp, "subtype") != "success")
                {
                    ProbeState = "unsupported";
                    ProbeDetail = J.Str(resp, "error") ?? "control request rejected";
                    return;
                }
                Dictionary<string, object> inner = J.Obj(J.Get(resp, "response"));
                List<LimitRow> rows = ParseUtilization(J.Obj(J.Get(inner, "rate_limits")));
                if (rows.Count > 0)
                {
                    lock (limLock) { probeRows = rows; probeAt = NowMs(); }
                    ProbeState = "ok";
                    ProbeDetail = "";
                }
                else
                {
                    // API-ключ, сторонній провайдер або не виконано вхід — лімітів плану немає
                    ProbeState = "noplan";
                    ProbeDetail = "rate_limits_available=" + (J.Get(inner, "rate_limits_available") ?? "?") + ", subscription=" + (J.Str(inner, "subscription_type") ?? "none");
                }
                return;
            }
            ProbeState = "failed";
            ProbeDetail = (timedOut ? "timeout" : "exit " + exit) + (err.Length > 0 ? ": " + err.ToString().Trim() : ", no control_response");
        }
    }

    class Settings
    {
        public bool Custom;
        public int X, Bottom, W;
        public bool Compact = true; // повний вигляд зависокий для панелі з багатьма кнопками — вмикається в меню
        public bool Sound;
        public bool Hidden;
        public bool AutoInit;       // автозапуск уже ввімкнено за замовчуванням при першому старті
        public bool Welcomed;       // сповіщення «що знайдено» при першому запуску вже показано
        public string Lang = "auto";
        public string DshDir, AgyDir; // ручне перевизначення тек даних (зазвичай не потрібне)

        static string FilePath { get { return Path.Combine(Data.AppDir, "settings.json"); } }

        public static Settings Load()
        {
            Settings s = new Settings();
            try
            {
                if (File.Exists(FilePath))
                {
                    Dictionary<string, object> d = J.Obj(J.NewSer().DeserializeObject(File.ReadAllText(FilePath, Encoding.UTF8)));
                    s.Custom = J.Bool(d, "custom");
                    s.X = (int)J.Num(d, "x", 0);
                    s.Bottom = (int)J.Num(d, "bottom", 0);
                    s.W = (int)J.Num(d, "w", 0);
                    if (J.Get(d, "compact") != null) s.Compact = J.Bool(d, "compact");
                    s.Sound = J.Bool(d, "sound");
                    s.Hidden = J.Bool(d, "hidden");
                    s.AutoInit = J.Bool(d, "autoInit");
                    s.Welcomed = J.Bool(d, "welcomed");
                    s.Lang = J.Str(d, "lang") ?? "auto";
                    s.DshDir = J.Str(d, "dshDir");
                    s.AgyDir = J.Str(d, "antigravityDir");
                }
            }
            catch (Exception ex) { Data.Log("settings", "Settings unreadable, using defaults: " + ex.Message); }
            return s;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Data.AppDir);
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["custom"] = Custom; d["x"] = X; d["bottom"] = Bottom; d["w"] = W;
                d["compact"] = Compact; d["sound"] = Sound; d["hidden"] = Hidden;
                d["autoInit"] = AutoInit; d["welcomed"] = Welcomed; d["lang"] = Lang;
                if (!string.IsNullOrEmpty(DshDir)) d["dshDir"] = DshDir;
                if (!string.IsNullOrEmpty(AgyDir)) d["antigravityDir"] = AgyDir;
                File.WriteAllText(FilePath, J.NewSer().Serialize(d), Encoding.UTF8);
            }
            catch { }
        }
    }

    static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int L, T, R, B; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct PROCESSENTRY32
        {
            public uint dwSize, cntUsage, th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID, cntThreads, th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExeFile;
        }

        public delegate bool EnumProc(IntPtr h, IntPtr l);

        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string cls, string name);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string name);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc p, IntPtr l);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h);
        [DllImport("kernel32.dll")] public static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern bool Process32FirstW(IntPtr snap, ref PROCESSENTRY32 e);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern bool Process32NextW(IntPtr snap, ref PROCESSENTRY32 e);
        [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);

        // Імена exe всіх запущених процесів (швидкий знімок без створення об'єктів Process).
        public static HashSet<string> ProcessNames()
        {
            HashSet<string> set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            IntPtr snap = CreateToolhelp32Snapshot(2, 0);
            if (snap == new IntPtr(-1)) return set;
            try
            {
                PROCESSENTRY32 pe = new PROCESSENTRY32();
                pe.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32));
                if (Process32FirstW(snap, ref pe))
                    do { set.Add(pe.szExeFile); } while (Process32NextW(snap, ref pe));
            }
            finally { CloseHandle(snap); }
            return set;
        }

        public static string ClassOf(IntPtr h)
        {
            StringBuilder sb = new StringBuilder(256);
            GetClassName(h, sb, 256);
            return sb.ToString();
        }
    }

    class BarForm : Form
    {
        Color cBg, cBorder, cText, cDim, cTrack, cBlue, cGreen, cAmber, cRed;
        Font fMain, fSmall, fBold;
        float S = 1f;

        Settings cfg = Settings.Load();
        List<Session> sessions = new List<Session>();
        List<LimitRow> limits = new List<LimitRow>();
        long limitsFetchedAt;
        string sessionsProblem, limitsProblem;
        bool claudeFound = true, anyFound = true;
        bool firstSnapshot = true;
        Dictionary<string, St> prev = new Dictionary<string, St>();
        HashSet<string> unseen = new HashSet<string>();
        Rectangle[] rowRects = new Rectangle[0];
        Rectangle[] limRects = new Rectangle[0];
        int hover = -1, hoverLimit = -1;
        bool hoverOther;

        bool mouseDown, dragging, menuOpen, fsHidden;
        Point downScreen, downLocation;

        System.Windows.Forms.Timer uiTimer = new System.Windows.Forms.Timer();
        System.Threading.Timer scanTimer;
        object scanLock = new object();
        int scanCount, tick;

        NotifyIcon tray = new NotifyIcon();
        ContextMenuStrip menu = new ContextMenuStrip();
        ToolStripMenuItem miCompact, miSound, miAuto, miDock, miShow, miLangAuto, miLangUk, miLangEn;
        ToolTip tip = new ToolTip();
        string trayKey = "";
        IntPtr trayIconHandle = IntPtr.Zero;

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        static string T(string uk, string en) { return Loc.T(uk, en); }

        public BarForm()
        {
            Loc.Apply(cfg.Lang);
            Data.DshDirOverride = cfg.DshDir;
            Data.AgyDirOverride = cfg.AgyDir;
            Text = "ClaudeBar";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

            using (Graphics g = CreateGraphics()) S = g.DpiX / 96f;
            fMain = new Font("Segoe UI", 9f);
            fBold = new Font("Segoe UI", 9f, FontStyle.Bold);
            fSmall = new Font("Segoe UI", 7.5f);
            LoadPalette();

            tip.ShowAlways = true;
            tip.InitialDelay = 500;
            tip.AutoPopDelay = 15000;

            InitAutostart();
            BuildMenu();
            menu.Opening += delegate
            {
                menuOpen = true;
                miCompact.Checked = cfg.Compact;
                miSound.Checked = cfg.Sound;
                miAuto.Checked = IsAutostart();
                miDock.Enabled = cfg.Custom;
                miShow.Text = cfg.Hidden ? T("Показати віджет", "Show widget") : T("Сховати віджет", "Hide widget");
                miLangAuto.Checked = cfg.Lang != "uk" && cfg.Lang != "en";
                miLangUk.Checked = cfg.Lang == "uk";
                miLangEn.Checked = cfg.Lang == "en";
            };
            menu.Closed += delegate { menuOpen = false; };
            tray.Text = "Claude";
            tray.ContextMenuStrip = menu;
            tray.MouseClick += delegate(object o, MouseEventArgs e) { if (e.Button == MouseButtons.Left) ToggleHidden(); };
            UpdateTray();
            tray.Visible = true;

            Reposition();
            IntPtr force = Handle; // хендл потрібен для BeginInvoke ще до першого показу
            uiTimer.Interval = 80;
            uiTimer.Tick += delegate { OnTick(); };
            uiTimer.Start();
            scanTimer = new System.Threading.Timer(delegate { Scan(); }, null, 0, 1000);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x80 | 0x08000000 | 0x8; // TOOLWINDOW | NOACTIVATE | TOPMOST
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override void SetVisibleCore(bool value)
        {
            base.SetVisibleCore(value && !cfg.Hidden && !fsHidden);
        }

        void LoadPalette()
        {
            bool light = false;
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                    if (k != null) light = Convert.ToInt32(k.GetValue("SystemUsesLightTheme", 0)) == 1;
            }
            catch { }
            if (light)
            {
                cBg = Color.FromArgb(246, 246, 248); cBorder = Color.FromArgb(208, 208, 216);
                cText = Color.FromArgb(28, 28, 32); cDim = Color.FromArgb(108, 108, 120); cTrack = Color.FromArgb(218, 218, 226);
                cBlue = Color.FromArgb(37, 99, 235); cGreen = Color.FromArgb(22, 163, 74);
                cAmber = Color.FromArgb(217, 119, 6); cRed = Color.FromArgb(220, 38, 38);
            }
            else
            {
                cBg = Color.FromArgb(30, 30, 34); cBorder = Color.FromArgb(62, 62, 70);
                cText = Color.FromArgb(236, 236, 240); cDim = Color.FromArgb(150, 150, 162); cTrack = Color.FromArgb(62, 62, 70);
                cBlue = Color.FromArgb(96, 165, 250); cGreen = Color.FromArgb(74, 222, 128);
                cAmber = Color.FromArgb(251, 191, 36); cRed = Color.FromArgb(248, 113, 113);
            }
            BackColor = cBg;
        }

        int P(float v) { return (int)Math.Round(v * S); }

        // ───────────────────────── дані ─────────────────────────

        void Scan()
        {
            if (!Monitor.TryEnter(scanLock)) return;
            try
            {
                Snapshot snap = new Snapshot();
                try { snap.Sessions = Data.ScanAll(); }
                catch (Exception ex) { Data.LastError = ex.Message; Data.Log("scan:" + ex.GetType().Name, "Session scan failed: " + ex); }
                snap.ClaudeFound = Data.ClaudeFound;
                snap.AnyFound = Data.ClaudeFound || Data.DshFound || Data.AgyFound;
                if (scanCount++ % 3 == 0)
                {
                    try { Data.ReadCache(); }
                    catch (IOException) { } // файл саме переписується — спробуємо наступного разу
                    catch (Exception ex) { Data.Log("cache:" + ex.GetType().Name, "Limits cache unreadable: " + ex.Message); }
                }
                try { Data.MaybeRefreshUsage(snap.Sessions); }
                catch (Exception ex) { Data.Log("refresh:" + ex.GetType().Name, "Usage refresh failed: " + ex.Message); }
                Data.GetLimits(out snap.Limits, out snap.LimitsAt);
                snap.SessionsProblem = Data.SessionsProblem;
                snap.LimitsProblem = Data.LimitsProblem();
                if (IsHandleCreated && !IsDisposed)
                    BeginInvoke((MethodInvoker)delegate { Apply(snap); });
            }
            catch { }
            finally { Monitor.Exit(scanLock); }
        }

        void Apply(Snapshot snap)
        {
            HashSet<string> ids = new HashSet<string>();
            foreach (Session s in snap.Sessions)
            {
                ids.Add(s.Id);
                St old;
                if (!firstSnapshot && prev.TryGetValue(s.Id, out old) && old != s.State)
                {
                    if (s.State == St.Done && old == St.Busy)
                    {
                        unseen.Add(s.Id);
                        if (cfg.Sound) SystemSounds.Asterisk.Play();
                    }
                    else if (s.State == St.Attention)
                    {
                        if (cfg.Sound) SystemSounds.Exclamation.Play();
                    }
                }
                if (s.State != St.Done) unseen.Remove(s.Id);
            }
            prev.Clear();
            foreach (Session s in snap.Sessions) prev[s.Id] = s.State;
            unseen.IntersectWith(ids);
            firstSnapshot = false;

            snap.Sessions.Sort(delegate(Session a, Session b)
            {
                // спершу за програмою (групи стоять на місці), у групі — за станом
                int c = ProvOrder(a.Provider).CompareTo(ProvOrder(b.Provider));
                if (c != 0) return c;
                c = ((int)a.State).CompareTo((int)b.State);
                if (c != 0) return c;
                c = b.StatusAt.CompareTo(a.StatusAt);
                return c != 0 ? c : string.CompareOrdinal(a.Id, b.Id);
            });
            sessions = snap.Sessions;
            limits = snap.Limits ?? new List<LimitRow>();
            limitsFetchedAt = snap.LimitsAt;
            sessionsProblem = snap.SessionsProblem;
            limitsProblem = snap.LimitsProblem;
            claudeFound = snap.ClaudeFound;
            anyFound = snap.AnyFound;
            if (!cfg.Welcomed) Welcome();

            if (!dragging) Reposition();
            UpdateHover(PointToClient(Cursor.Position), false);
            UpdateTray();
            Invalidate();
        }

        static string FoundAgents()
        {
            List<string> a = new List<string>();
            if (Data.ClaudeFound) a.Add("Claude Code");
            if (Data.DshFound) a.Add("DeepSeek Harness");
            if (Data.AgyFound) a.Add("Antigravity");
            return string.Join(", ", a.ToArray());
        }

        // Перший запуск: одразу кажемо, що знайшлося само, без жодного налаштування.
        void Welcome()
        {
            cfg.Welcomed = true;
            cfg.Save();
            string found = FoundAgents();
            string text = found.Length > 0
                ? T("Знайдено: ", "Found: ") + found + T(". Налаштовувати нічого не треба. Автозапуск увімкнено — змінити можна правим кліком по віджету.", ". Nothing to set up. Autostart is on — right-click the widget to change it.")
                : T("Поки не знайдено жодного агента (Claude Code, DeepSeek Harness, Antigravity). Щойно якийсь з'явиться — віджет підхопить його сам.", "No agent found yet (Claude Code, DeepSeek Harness, Antigravity). The widget will pick one up as soon as it appears.");
            try { tray.ShowBalloonTip(10000, "ClaudeBar", text, ToolTipIcon.Info); } catch { }
        }

        double EffPct(LimitRow l)
        {
            if (l.ResetsUtc.HasValue && l.ResetsUtc.Value <= DateTime.UtcNow) return 0; // вікно вже скинулось
            return Math.Max(0, Math.Min(100, l.Pct));
        }

        // ───────────────────────── тексти ─────────────────────────

        static string LimLabel(LimitRow l)
        {
            if (l.Kind == "session") return T("5 годин", "5 hours");
            if (l.Kind == "weekly") return T("Тиждень", "Week");
            if (l.Kind == "scoped") return (string.IsNullOrEmpty(l.Name) ? T("Модель", "Model") : l.Name) + T(" · тиждень", " · week");
            return l.Name ?? "";
        }

        static string LimShort(LimitRow l)
        {
            if (l.Kind == "session") return T("5 год", "5h");
            if (l.Kind == "weekly") return T("Тиждень", "Week");
            if (l.Kind == "scoped") return string.IsNullOrEmpty(l.Name) ? T("Модель", "Model") : l.Name;
            return l.Name ?? "";
        }

        static string Dur(long ms)
        {
            long s = Math.Max(0, ms / 1000);
            if (s < 3600) return (s / 60) + ":" + (s % 60).ToString("00");
            return (s / 3600) + T(" год ", "h ") + ((s % 3600) / 60) + T(" хв", "m");
        }

        static string AgoShort(long ms)
        {
            long m = Math.Max(0, ms / 60000);
            if (m < 1) return T("щойно", "now");
            if (m < 60) return m + T(" хв", " min");
            long h = m / 60;
            if (h < 24) return h + T(" год", "h");
            return (h / 24) + T(" д", "d");
        }

        static string Ago(long ms)
        {
            if (ms < 60000) return T("щойно", "just now");
            return AgoShort(ms) + T(" тому", " ago");
        }

        static string In(TimeSpan t)
        {
            if (t.TotalMinutes < 1) return T("менше хв", "<1 min");
            if (t.TotalHours < 1) return (int)t.TotalMinutes + T(" хв", " min");
            if (t.TotalHours < 24) return (int)t.TotalHours + T(" год ", "h ") + t.Minutes + T(" хв", "m");
            return (int)t.TotalDays + T(" д ", "d ") + t.Hours + T(" год", "h");
        }

        static readonly string[] DaysUk = { "нд", "пн", "вт", "ср", "чт", "пт", "сб" };
        static readonly string[] DaysEn = { "Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat" };

        static string When(DateTime utc)
        {
            DateTime l = utc.ToLocalTime().AddSeconds(30);
            string hm = l.ToString("HH:mm", CultureInfo.InvariantCulture);
            return l.Date == DateTime.Now.Date ? hm : (Loc.En ? DaysEn : DaysUk)[(int)l.DayOfWeek] + " " + hm;
        }

        static string EntryLabel(string e)
        {
            if (e == "claude-vscode") return "VS Code";
            if (e == "claude-desktop" || e == "claude-desktop-3p" || e == "local-agent") return "Desktop";
            if (e == "cli") return T("Термінал", "Terminal");
            if (e == "deepseek") return "DeepSeek";
            if (e == "antigravity") return "Antigravity";
            if (e != null && e.StartsWith("sdk")) return "SDK";
            return "";
        }

        static int ProvOrder(string p) { return p == "claude" ? 0 : p == "agy" ? 1 : 2; }
        static string ProvName(string p) { return p == "claude" ? "Claude" : p == "agy" ? "Antigravity" : "DeepSeek"; }

        // Заголовки груп потрібні лише тоді, коли в списку є не тільки Claude.
        bool Grouped
        {
            get
            {
                foreach (Session s in sessions) if (s.Provider != "claude") return true;
                return false;
            }
        }

        int GroupCount()
        {
            int n = 0;
            for (int i = 0; i < sessions.Count; i++) if (i == 0 || sessions[i].Provider != sessions[i - 1].Provider) n++;
            return n;
        }

        static string WaitLabel(Session s)
        {
            string w = s.WaitingFor ?? "";
            if (w == "input needed" || w == "question") return T("Потрібна відповідь", "Needs your answer");
            if (w == "dialog open" || w == "sandbox request" || w == "permission") return T("Потрібен дозвіл", "Needs permission");
            if (w == "plan" || w == "goal proposal") return T("Затвердіть план", "Approve the plan");
            return T("Чекає на вас", "Waiting for you");
        }

        static string UnknownLabel(Session s)
        {
            return s.RawStatus == "?" ? T("стан невідомий", "status unknown") : s.RawStatus;
        }

        string StatusText(Session s, long now)
        {
            if (s.State == St.Busy) return T("Працює · ", "Working · ") + Dur(now - s.StatusAt);
            if (s.State == St.Attention) return WaitLabel(s);
            if (s.RawStatus != null) return UnknownLabel(s);
            if (s.Fresh) return T("Вільний", "Idle");
            return T("Готово · ", "Done · ") + AgoShort(now - s.StatusAt);
        }

        string ShortStatus(Session s, long now)
        {
            if (s.State == St.Busy) return Dur(now - s.StatusAt);
            if (s.State == St.Attention) return T("чекає", "waiting");
            if (s.RawStatus != null) return s.RawStatus == "?" ? "?" : s.RawStatus;
            if (s.Fresh) return T("вільний", "idle");
            return "✓ " + AgoShort(now - s.StatusAt);
        }

        Color StateColor(Session s, long now)
        {
            if (s.State == St.Busy) return cBlue;
            if (s.State == St.Attention) return cAmber;
            if (s.RawStatus != null) return cDim;
            if (unseen.Contains(s.Id)) return cGreen;
            if (s.Fresh || now - s.StatusAt > 10 * 60000L) return cDim; // давно завершені не кричать
            return cGreen;
        }

        string LimitTip(LimitRow l)
        {
            string t = LimLabel(l) + T(": використано ", ": used ") + Math.Round(EffPct(l)) + "%";
            if (l.ResetsUtc.HasValue)
            {
                if (l.ResetsUtc.Value <= DateTime.UtcNow) t += "\n" + T("Ліміт уже скинуто — чекаю свіжих даних", "Limit has reset — waiting for fresh data");
                else t += "\n" + T("Скидання: ", "Resets: ") + When(l.ResetsUtc.Value) + T(" (через ", " (in ") + In(l.ResetsUtc.Value - DateTime.UtcNow) + ")";
            }
            if (limitsFetchedAt > 0) t += "\n" + T("Дані оновлено ", "Updated ") + Ago(Data.NowMs() - limitsFetchedAt);
            return t;
        }

        string SessionsProblemText()
        {
            if (!anyFound) return T("Агентів не знайдено", "No agents found");
            if (sessionsProblem == "noregistry") return T("Оновіть Claude Code", "Update Claude Code");
            if (sessionsProblem == "format") return T("Невідомий формат сесій", "Unknown session format");
            return null;
        }

        string LimitsProblemText()
        {
            if (limitsProblem == "unsupported") return T("Ліміти: оновіть Claude Code", "Limits: update Claude Code");
            if (limitsProblem == "noplan") return T("Ліміти плану недоступні", "Plan limits unavailable");
            if (limitsProblem == "failed") return T("Ліміти: помилка оновлення", "Limits: refresh failed");
            return null;
        }

        // Рядок під лімітами: проблема з оновленням або «дані застаріли».
        string FooterText(out bool warn)
        {
            warn = false;
            if (limits.Count == 0 || limitsFetchedAt <= 0) return null;
            long age = Data.NowMs() - limitsFetchedAt;
            string prob = LimitsProblemText();
            if (prob != null && age > 10 * 60000L) { warn = true; return prob; }
            if (age > 5 * 60000L) { warn = age > 45 * 60000L; return T("ліміти оновлено ", "limits updated ") + Ago(age); }
            return null;
        }

        string ProblemTip()
        {
            List<string> parts = new List<string>();
            if (!anyFound) parts.Add(T("Не знайдено даних Claude Code, DeepSeek Harness чи Antigravity — жоден ще не запускався під цим користувачем. Щойно з'явиться, віджет підхопить сам.", "No Claude Code, DeepSeek Harness or Antigravity data found — none has run under this user yet. The widget picks them up automatically."));
            if (sessionsProblem == "noregistry") parts.Add(T("Ця версія Claude Code не веде реєстр сесій. Оновіть Claude Code.", "This Claude Code version keeps no session registry. Update Claude Code."));
            if (sessionsProblem == "format") parts.Add(T("Файли сесій не читаються — можливо, формат змінився. Оновіть ClaudeBar.", "Session files cannot be read — the format may have changed. Update ClaudeBar."));
            if (limitsProblem == "unsupported") parts.Add(T("Ця версія Claude Code не віддає ліміти (get_usage). Оновіть Claude Code.", "This Claude Code version does not report limits (get_usage). Update Claude Code."));
            if (limitsProblem == "noplan") parts.Add(T("Ліміти плану недоступні: вхід через API-ключ, сторонній провайдер або не виконано вхід.", "Plan limits unavailable: API key, third-party provider, or not signed in."));
            if (limitsProblem == "failed") parts.Add(T("Не вдалося оновити ліміти: ", "Could not refresh limits: ") + Data.ProbeDetail);
            if (parts.Count == 0) return "";
            parts.Add(T("Подробиці: правий клік → Діагностика", "Details: right-click → Diagnostics"));
            return string.Join("\n", parts.ToArray());
        }

        // ───────────────────────── розкладка ─────────────────────────

        int RowH { get { return cfg.Compact ? P(20) : P(36); } }
        int LimH { get { return cfg.Compact ? P(21) : P(41); } }
        int PadX { get { return cfg.Compact ? P(6) : P(8); } }
        int PadTop { get { return cfg.Compact ? P(3) : P(6); } }
        int PadBottom { get { return cfg.Compact ? P(2) : P(5); } }
        int SepH { get { return cfg.Compact ? P(7) : P(9); } }
        int EmptyH { get { return cfg.Compact ? P(20) : P(24); } }
        int HeadH { get { return cfg.Compact ? P(15) : P(18); } }
        // Ліміти є лише в Claude Code; без нього блок лімітів не показуємо зовсім.
        bool ShowLimits { get { return claudeFound || limits.Count > 0; } }

        int ComputeHeight()
        {
            int h = PadTop;
            bool grouped = Grouped;
            h += sessions.Count == 0 ? EmptyH : sessions.Count * RowH;
            if (grouped) h += GroupCount() * HeadH;
            if (ShowLimits)
            {
                h += grouped ? HeadH : SepH;
                h += limits.Count == 0 ? EmptyH : limits.Count * LimH;
                bool warn;
                if (FooterText(out warn) != null) h += P(15);
            }
            return h + PadBottom;
        }

        Rectangle DockBounds(int h)
        {
            Native.RECT tb;
            IntPtr trayWnd = Native.FindWindow("Shell_TrayWnd", null);
            if (trayWnd != IntPtr.Zero && Native.GetWindowRect(trayWnd, out tb) && tb.R - tb.L > 0)
            {
                int tw = tb.R - tb.L, th = tb.B - tb.T;
                if (th > tw && tw >= P(120))
                {
                    // вертикальна панель задач — сідаємо просто на неї, над зоною трею
                    int bottom = tb.B - P(164);
                    Native.RECT nr;
                    IntPtr notify = Native.FindWindowEx(trayWnd, IntPtr.Zero, "TrayNotifyWnd", null);
                    if (notify != IntPtr.Zero && Native.GetWindowRect(notify, out nr)
                        && nr.B - nr.T > 0 && nr.T > tb.T + th / 2 && nr.T < tb.B && nr.L >= tb.L - 2 && nr.R <= tb.R + 2)
                        bottom = nr.T - P(6);
                    return new Rectangle(tb.L + P(4), bottom - h, tw - P(8), h);
                }
            }
            // звичайна (горизонтальна або вузька) панель — плаваюча картка в куті робочої області
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            int w = P(184);
            return new Rectangle(wa.Right - w - P(8), wa.Bottom - P(8) - h, w, h);
        }

        void Reposition()
        {
            int h = ComputeHeight();
            Rectangle b;
            if (cfg.Custom && cfg.W > 0)
            {
                b = new Rectangle(cfg.X, cfg.Bottom - h, cfg.W, h);
                bool onScreen = false;
                foreach (Screen sc in Screen.AllScreens) if (sc.Bounds.IntersectsWith(b)) onScreen = true;
                if (!onScreen) { cfg.Custom = false; b = DockBounds(h); } // монітор відключили
            }
            else b = DockBounds(h);

            if (Bounds != b)
            {
                Bounds = b;
                using (GraphicsPath p = Round(new Rectangle(0, 0, Width, Height), P(8)))
                {
                    Region old = Region;
                    Region = new Region(p);
                    if (old != null) old.Dispose();
                }
            }
        }

        static GraphicsPath Round(Rectangle r, int rad)
        {
            int d = rad * 2;
            GraphicsPath p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        // ───────────────────────── малювання ─────────────────────────

        void Tx(Graphics g, string s, Font f, Color c, Rectangle r, bool right)
        {
            TextFormatFlags fl = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix
                | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | (right ? TextFormatFlags.Right : TextFormatFlags.Left);
            TextRenderer.DrawText(g, s, f, r, c, fl);
        }

        int TW(Graphics g, string s, Font f)
        {
            return TextRenderer.MeasureText(g, s, f, new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(cBg);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int W = Width, px = PadX;
            Rectangle clip = e.ClipRectangle;
            long now = Data.NowMs();
            double pulse = (Math.Sin(Environment.TickCount / 1000.0 * Math.PI * 2 / 1.3) + 1) / 2;

            int y = PadTop;
            Rectangle[] rects = new Rectangle[sessions.Count];
            if (sessions.Count == 0)
            {
                string prob = SessionsProblemText();
                Tx(g, prob ?? T("Немає активних чатів", "No active chats"), fSmall, prob != null ? cAmber : cDim, new Rectangle(px, y, W - px * 2, EmptyH), false);
                y += EmptyH;
            }
            bool grouped = Grouped;
            for (int i = 0; i < sessions.Count; i++)
            {
                Session s = sessions[i];
                if (grouped && (i == 0 || s.Provider != sessions[i - 1].Provider))
                {
                    DrawHeader(g, ProvName(s.Provider), y, W, px);
                    y += HeadH;
                }
                Rectangle r = new Rectangle(0, y, W, RowH);
                rects[i] = r;
                y += RowH;
                if (!r.IntersectsWith(clip)) continue;
                Color sc = StateColor(s, now);

                if (s.State == St.Attention)
                    using (SolidBrush b = new SolidBrush(Color.FromArgb(26 + (int)(30 * pulse), cAmber))) g.FillRectangle(b, r);
                else if (unseen.Contains(s.Id))
                    using (SolidBrush b = new SolidBrush(Color.FromArgb(34, cGreen))) g.FillRectangle(b, r);
                if (i == hover)
                    using (SolidBrush b = new SolidBrush(Color.FromArgb(20, cText))) g.FillRectangle(b, r);

                float cx = px + P(5), cy = cfg.Compact ? r.Top + r.Height / 2f : r.Top + P(11);
                DrawDot(g, s, sc, cx, cy, pulse);

                int tx = px + P(17), tw = W - tx - px;
                if (clip.Right <= tx) continue; // перемальовується лише індикатор
                if (cfg.Compact)
                {
                    string st = ShortStatus(s, now);
                    int sw = TW(g, st, fSmall);
                    Tx(g, st, fSmall, sc, new Rectangle(W - px - sw, r.Top, sw, r.Height), true);
                    Tx(g, s.Name, fMain, cText, new Rectangle(tx, r.Top, tw - sw - P(6), r.Height), false);
                }
                else
                {
                    Tx(g, s.Name, fMain, cText, new Rectangle(tx, r.Top + P(2), tw, P(17)), false);
                    // для DeepSeek/Antigravity програму вже названо в заголовку групи
                    string src = s.Provider == "claude" ? EntryLabel(s.Entry) : "";
                    int sw = src.Length > 0 ? TW(g, src, fSmall) : 0;
                    if (sw > 0) Tx(g, src, fSmall, cDim, new Rectangle(W - px - sw, r.Top + P(18), sw, P(14)), true);
                    Tx(g, StatusText(s, now), fSmall, sc, new Rectangle(tx, r.Top + P(18), tw - sw - (sw > 0 ? P(6) : 0), P(14)), false);
                }
            }
            rowRects = rects;

            if (!ShowLimits)
            {
                limRects = new Rectangle[0];
                using (GraphicsPath path = Round(new Rectangle(0, 0, Width - 1, Height - 1), P(8)))
                using (Pen pen = new Pen(cBorder))
                    g.DrawPath(pen, path);
                return;
            }
            if (grouped)
            {
                DrawHeader(g, "Claude · " + T("ліміти", "limits"), y, W, px);
                y += HeadH;
            }
            else
            {
                using (Pen pen = new Pen(cBorder)) g.DrawLine(pen, px, y + SepH / 2 - 1, W - px, y + SepH / 2 - 1);
                y += SepH;
            }

            if (limits.Count == 0)
            {
                string prob = LimitsProblemText();
                Tx(g, prob ?? T("Ліміти: ще немає даних", "Limits: no data yet"), fSmall, prob != null ? cAmber : cDim, new Rectangle(px, y, W - px * 2, EmptyH), false);
                y += EmptyH;
            }
            int pctCol = cfg.Compact ? TW(g, "100%", fBold) : 0; // рівна колонка відсотків
            Rectangle[] lrects = new Rectangle[limits.Count];
            for (int li = 0; li < limits.Count; li++)
            {
                LimitRow l = limits[li];
                lrects[li] = new Rectangle(0, y, W, LimH);
                if (!lrects[li].IntersectsWith(clip)) { y += LimH; continue; }
                double pct = EffPct(l);
                Color pc = pct >= 85 ? cRed : pct >= 60 ? cAmber : cGreen;
                string ps = Math.Round(pct) + "%";
                int pw = cfg.Compact ? pctCol : TW(g, ps, fBold);
                int iw = W - px * 2;
                bool reset = l.ResetsUtc.HasValue && l.ResetsUtc.Value <= DateTime.UtcNow;

                Tx(g, ps, fBold, pc, new Rectangle(W - px - pw, y, pw, cfg.Compact ? P(15) : P(16)), true);
                if (cfg.Compact)
                {
                    // один рядок: підпис · час скидання · %, під ним тонка смужка
                    string when = reset ? T("скинуто", "reset") : l.ResetsUtc.HasValue ? When(l.ResetsUtc.Value) : "";
                    int ww = when.Length > 0 ? TW(g, when, fSmall) : 0;
                    if (ww > 0) Tx(g, when, fSmall, cDim, new Rectangle(W - px - pw - P(4) - ww, y + P(1), ww, P(14)), true);
                    Tx(g, LimShort(l), fMain, cText, new Rectangle(px, y, iw - pw - ww - P(8), P(15)), false);
                    DrawBar(g, new Rectangle(px, y + P(17), iw, P(2)), pct, pc);
                }
                else
                {
                    Tx(g, LimLabel(l), fMain, cText, new Rectangle(px, y, iw - pw - P(6), P(16)), false);
                    DrawBar(g, new Rectangle(px, y + P(19), iw, P(4)), pct, pc);
                    string line;
                    if (reset) line = T("ліміт скинуто", "limit reset");
                    else if (!l.ResetsUtc.HasValue) line = "";
                    else
                    {
                        string when = When(l.ResetsUtc.Value), left = In(l.ResetsUtc.Value - DateTime.UtcNow);
                        line = T("скидання ", "resets ") + when + T(" · через ", " · in ") + left;
                        if (TW(g, line, fSmall) > iw) line = when + T(" · через ", " · in ") + left;
                        if (TW(g, line, fSmall) > iw) line = when + " · " + left;
                    }
                    Tx(g, line, fSmall, cDim, new Rectangle(px, y + P(25), iw, P(13)), false);
                }
                y += LimH;
            }
            limRects = lrects;

            bool warn;
            string foot = FooterText(out warn);
            if (foot != null) Tx(g, foot, fSmall, warn ? cAmber : cDim, new Rectangle(px, y, W - px * 2, P(14)), false);

            using (GraphicsPath path = Round(new Rectangle(0, 0, Width - 1, Height - 1), P(8)))
            using (Pen pen = new Pen(cBorder))
                g.DrawPath(pen, path);
        }

        // Заголовок групи: дрібний підпис і тонка лінія до правого краю.
        void DrawHeader(Graphics g, string text, int y, int W, int px)
        {
            int h = HeadH, tw = TW(g, text, fSmall);
            Tx(g, text, fSmall, cDim, new Rectangle(px, y + P(1), tw, h - P(1)), false);
            int ly = y + h / 2 + P(1);
            using (Pen pen = new Pen(cBorder)) g.DrawLine(pen, px + tw + P(5), ly, W - px, ly);
        }

        void DrawDot(Graphics g, Session s, Color c, float cx, float cy, double pulse)
        {
            float r = P(5);
            if (s.State == St.Busy)
            {
                float rr = r - 1;
                using (Pen track = new Pen(cTrack, 2f)) g.DrawEllipse(track, cx - rr, cy - rr, rr * 2, rr * 2);
                using (Pen arc = new Pen(c, 2f))
                {
                    arc.StartCap = LineCap.Round; arc.EndCap = LineCap.Round;
                    float a = (Environment.TickCount % 1000) / 1000f * 360f;
                    g.DrawArc(arc, cx - rr, cy - rr, rr * 2, rr * 2, a, 110);
                }
            }
            else if (s.State == St.Attention)
            {
                float h = r + (float)(3 * pulse * S);
                using (SolidBrush halo = new SolidBrush(Color.FromArgb((int)(110 * (1 - pulse)), c))) g.FillEllipse(halo, cx - h, cy - h, h * 2, h * 2);
                using (SolidBrush b = new SolidBrush(c)) g.FillEllipse(b, cx - r + 1, cy - r + 1, r * 2 - 2, r * 2 - 2);
            }
            else
            {
                float rr = r - 1.5f;
                using (SolidBrush b = new SolidBrush(c)) g.FillEllipse(b, cx - rr, cy - rr, rr * 2, rr * 2);
            }
        }

        void DrawBar(Graphics g, Rectangle r, double pct, Color c)
        {
            using (SolidBrush b = new SolidBrush(cTrack)) FillPill(g, b, r);
            int w = (int)Math.Round(r.Width * pct / 100.0);
            if (pct > 0 && w < r.Height) w = r.Height;
            if (w > 0) using (SolidBrush b = new SolidBrush(c)) FillPill(g, b, new Rectangle(r.X, r.Y, w, r.Height));
        }

        static void FillPill(Graphics g, Brush b, Rectangle r)
        {
            if (r.Width <= r.Height) { g.FillEllipse(b, r); return; }
            using (GraphicsPath p = Round(r, r.Height / 2)) g.FillPath(b, p);
        }

        // ───────────────────────── таймер, поверх вікон ─────────────────────────

        void OnTick()
        {
            tick++;
            if (Visible)
            {
                if (tick % 12 == 0) Invalidate(); // раз на секунду — лічильники часу
                else
                {
                    // між секундами перемальовуємо лише анімовані індикатори
                    for (int i = 0; i < sessions.Count && i < rowRects.Length; i++)
                    {
                        Session s = sessions[i];
                        if (s.State == St.Attention) Invalidate(rowRects[i]);
                        else if (s.State == St.Busy) Invalidate(new Rectangle(0, rowRects[i].Top, P(22), rowRects[i].Height));
                    }
                }
            }
            if (tick % 6 == 0) Maintain();
        }

        void Maintain()
        {
            bool fs = IsFullscreenForeground();
            if (fs != fsHidden)
            {
                fsHidden = fs;
                Visible = !cfg.Hidden && !fsHidden;
            }
            if (!Visible || menuOpen || dragging) return;
            if (!cfg.Custom) Reposition();
            // панель задач сама topmost і при кліку вилазить наверх — повертаємо себе над нею
            Native.SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0200);
        }

        bool IsFullscreenForeground()
        {
            IntPtr fg = Native.GetForegroundWindow();
            if (fg == IntPtr.Zero || fg == Handle) return false;
            string cls = Native.ClassOf(fg);
            if (cls == "Progman" || cls == "WorkerW" || cls.StartsWith("Shell_")) return false;
            Native.RECT r;
            if (!Native.GetWindowRect(fg, out r)) return false;
            Rectangle scr = Screen.FromRectangle(Bounds).Bounds;
            return r.L <= scr.Left && r.T <= scr.Top && r.R >= scr.Right && r.B >= scr.Bottom;
        }

        // ───────────────────────── миша ─────────────────────────

        void UpdateHover(Point p, bool showTip)
        {
            int h = -1, hl = -1;
            bool inside = ClientRectangle.Contains(p);
            if (inside)
            {
                for (int i = 0; i < rowRects.Length; i++) if (rowRects[i].Contains(p)) { h = i; break; }
                for (int i = 0; i < limRects.Length; i++) if (limRects[i].Contains(p)) { hl = i; break; }
            }
            bool other = inside && h < 0 && hl < 0;
            if (h == hover && hl == hoverLimit && other == hoverOther) return;
            hover = h;
            hoverLimit = hl;
            hoverOther = other;
            if (showTip)
            {
                string t = "";
                if (hl >= 0 && hl < limits.Count) t = LimitTip(limits[hl]);
                else if (h >= 0 && h < sessions.Count)
                {
                    Session s = sessions[h];
                    t = s.Name + (s.Cwd.Length > 0 ? "\n" + s.Cwd : "") + "\n" + StatusText(s, Data.NowMs());
                    string src = EntryLabel(s.Entry);
                    if (src.Length > 0) t += " · " + src;
                    if (!string.IsNullOrEmpty(s.Needs)) t += "\n" + s.Needs;
                    t += "\n" + T("Клік — відкрити вікно", "Click to open the window");
                }
                else if (other) t = ProblemTip();
                tip.SetToolTip(this, t);
            }
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            if (unseen.Count > 0) { unseen.Clear(); UpdateTray(); Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hoverLimit = -1;
            hoverOther = false;
            if (hover != -1) { hover = -1; Invalidate(); }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                mouseDown = true; dragging = false;
                downScreen = Cursor.Position; downLocation = Location;
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (mouseDown)
            {
                Point c = Cursor.Position;
                if (!dragging && (Math.Abs(c.X - downScreen.X) > P(5) || Math.Abs(c.Y - downScreen.Y) > P(5)))
                {
                    dragging = true;
                    tip.SetToolTip(this, "");
                }
                if (dragging) Location = new Point(downLocation.X + c.X - downScreen.X, downLocation.Y + c.Y - downScreen.Y);
                return;
            }
            UpdateHover(e.Location, true);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Right) { ShowMenu(); return; }
            if (e.Button != MouseButtons.Left) return;
            bool wasDrag = dragging;
            mouseDown = false; dragging = false;
            if (wasDrag)
            {
                cfg.Custom = true; cfg.X = Left; cfg.Bottom = Bottom; cfg.W = Width;
                cfg.Save();
            }
            else if (hover >= 0 && hover < sessions.Count) ActivateSession(sessions[hover]);
        }

        // Знаходить вікно-власника сесії (VS Code з цією текою або Claude Desktop) і виводить його наперед.
        void ActivateSession(Session s)
        {
            try
            {
                if (s.Provider != "claude")
                {
                    // у цих застосунків одне головне вікно — знаходимо його за іменем процесу
                    string pn = s.Provider == "dsh" ? Data.DshProcess : Data.AgyProcess;
                    foreach (Process p in Process.GetProcessesByName(pn))
                    {
                        using (p)
                        {
                            IntPtr w = p.MainWindowHandle;
                            if (w == IntPtr.Zero) continue;
                            if (Native.IsIconic(w)) Native.ShowWindow(w, 9);
                            Native.SetForegroundWindow(w);
                            break;
                        }
                    }
                    return;
                }
                Dictionary<int, int> parent = new Dictionary<int, int>();
                Dictionary<int, string> exe = new Dictionary<int, string>();
                IntPtr snap = Native.CreateToolhelp32Snapshot(2, 0);
                if (snap == new IntPtr(-1)) return;
                try
                {
                    Native.PROCESSENTRY32 pe = new Native.PROCESSENTRY32();
                    pe.dwSize = (uint)Marshal.SizeOf(typeof(Native.PROCESSENTRY32));
                    if (Native.Process32FirstW(snap, ref pe))
                        do { parent[(int)pe.th32ProcessID] = (int)pe.th32ParentProcessID; exe[(int)pe.th32ProcessID] = pe.szExeFile; }
                        while (Native.Process32NextW(snap, ref pe));
                }
                finally { Native.CloseHandle(snap); }

                HashSet<int> anc = new HashSet<int>();
                int cur = s.Pid;
                for (int i = 0; i < 12; i++)
                {
                    int par;
                    if (!parent.TryGetValue(cur, out par) || par <= 4) break;
                    string name;
                    if (exe.TryGetValue(par, out name) && string.Equals(name, "explorer.exe", StringComparison.OrdinalIgnoreCase)) break;
                    if (!anc.Add(par)) break;
                    cur = par;
                }
                if (anc.Count == 0) return;

                string leaf = Data.Leaf(s.Cwd).ToLowerInvariant();
                IntPtr best = IntPtr.Zero, any = IntPtr.Zero;
                Native.EnumWindows(delegate(IntPtr h, IntPtr l)
                {
                    if (!Native.IsWindowVisible(h) || Native.GetWindow(h, 4) != IntPtr.Zero) return true;
                    uint pid;
                    Native.GetWindowThreadProcessId(h, out pid);
                    if (!anc.Contains((int)pid)) return true;
                    StringBuilder sb = new StringBuilder(512);
                    Native.GetWindowText(h, sb, 512);
                    if (sb.Length == 0) return true;
                    if (any == IntPtr.Zero) any = h;
                    if (best == IntPtr.Zero && leaf.Length > 0 && sb.ToString().ToLowerInvariant().Contains(leaf)) best = h;
                    return true;
                }, IntPtr.Zero);

                IntPtr target = best != IntPtr.Zero ? best : any;
                if (target == IntPtr.Zero) return;
                if (Native.IsIconic(target)) Native.ShowWindow(target, 9);
                Native.SetForegroundWindow(target);
            }
            catch (Exception ex) { Data.Log("activate", "Cannot focus session window: " + ex.Message); }
        }

        // ───────────────────────── меню і трей ─────────────────────────

        void BuildMenu()
        {
            menu.Items.Clear();
            miCompact = new ToolStripMenuItem(T("Компактний вигляд", "Compact view"), null, delegate { cfg.Compact = !cfg.Compact; cfg.Save(); Reposition(); Invalidate(); });
            miSound = new ToolStripMenuItem(T("Звук, коли готово або потрібна відповідь", "Sound when done or input is needed"), null, delegate { cfg.Sound = !cfg.Sound; cfg.Save(); });
            miAuto = new ToolStripMenuItem(T("Запускати разом з Windows", "Start with Windows"), null, delegate { SetAutostart(!IsAutostart()); });
            miDock = new ToolStripMenuItem(T("Повернути на панель задач", "Dock back to the taskbar"), null, delegate { cfg.Custom = false; cfg.Save(); Reposition(); });
            miShow = new ToolStripMenuItem(T("Сховати віджет", "Hide widget"), null, delegate { ToggleHidden(); });

            ToolStripMenuItem lang = new ToolStripMenuItem("Мова / Language");
            miLangAuto = new ToolStripMenuItem(T("Авто (як у Windows)", "Auto (Windows language)"), null, delegate { SetLang("auto"); });
            miLangUk = new ToolStripMenuItem("Українська", null, delegate { SetLang("uk"); });
            miLangEn = new ToolStripMenuItem("English", null, delegate { SetLang("en"); });
            lang.DropDownItems.Add(miLangAuto);
            lang.DropDownItems.Add(miLangUk);
            lang.DropDownItems.Add(miLangEn);

            menu.Items.Add(miCompact);
            menu.Items.Add(miSound);
            menu.Items.Add(miAuto);
            menu.Items.Add(lang);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(miDock);
            menu.Items.Add(miShow);
            menu.Items.Add(new ToolStripMenuItem(T("Діагностика…", "Diagnostics…"), null, delegate { ShowDiagnostics(); }));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem(T("Вихід", "Exit"), null, delegate { Close(); }));
        }

        void SetLang(string lang)
        {
            cfg.Lang = lang;
            cfg.Save();
            Loc.Apply(lang);
            // меню перебудовуємо після закриття — зараз воно ще відкрите
            BeginInvoke((MethodInvoker)delegate { BuildMenu(); UpdateTray(); Reposition(); Invalidate(); });
        }

        void ShowMenu()
        {
            Native.SetForegroundWindow(Handle); // інакше меню не закриється кліком повз нього
            menu.Show(Cursor.Position);
        }

        void ToggleHidden()
        {
            cfg.Hidden = !cfg.Hidden;
            cfg.Save();
            Visible = !cfg.Hidden && !fsHidden;
            if (Visible) Reposition();
        }

        void ShowDiagnostics()
        {
            long now = Data.NowMs();
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("ClaudeBar " + Data.AppVersion);
            sb.AppendLine();
            string yes = T("знайдено", "found"), no = T("не знайдено", "not found"), run = T(", запущено", ", running"), stop = T(", не запущено", ", not running");
            sb.AppendLine(T("Агенти (шукаються автоматично):", "Agents (detected automatically):"));
            sb.AppendLine("  Claude Code — " + (Data.ClaudeFound ? yes : no) + "  [" + Data.ClaudeDir + "]");
            sb.AppendLine("  DeepSeek Harness — " + (Data.DshFound ? yes + (Data.DshRunning ? run : stop) : no) + (Data.DshErrors > 0 ? T(", нечитаних файлів: ", ", unreadable files: ") + Data.DshErrors : "") + "  [" + Data.DshRoot + "]");
            sb.AppendLine("  Antigravity — " + (Data.AgyFound ? yes + (Data.AgyRunning ? run : stop) : no) + (Data.AgyErrors > 0 ? T(", нечитаних журналів: ", ", unreadable transcripts: ") + Data.AgyErrors : "") + "  [" + Data.AgyRoots[0] + "]");
            sb.AppendLine();
            sb.AppendLine("Claude Code: " + (Data.Versions.Length > 0 ? Data.Versions : T("версію не визначено (немає живих сесій)", "version unknown (no live sessions)")));
            string sp = Data.SessionsProblem;
            sb.AppendLine(T("Реєстр сесій: ", "Session registry: ") + (sp == null ? "OK" : sp)
                + " — " + Data.SessionFiles + T(" файл(ів), помилок читання: ", " file(s), read errors: ") + Data.ParseErrors);
            sb.AppendLine(T("Активних чатів: ", "Active chats: ") + sessions.Count
                + (Data.UnknownStatus > 0 ? T(", з невідомим статусом: ", ", unknown status: ") + Data.UnknownStatus : ""));
            sb.AppendLine();
            sb.AppendLine(T("Ліміти: ", "Limits: ") + (limits.Count == 0 ? T("немає даних", "no data")
                : limits.Count + T(" рядк., джерело: ", " row(s), source: ") + Data.LimitsSource + T(", оновлено ", ", updated ") + Ago(now - limitsFetchedAt)));
            sb.AppendLine(T("Останній запит лімітів: ", "Last limits request: ") + Data.ProbeState
                + (Data.ProbeAt > 0 ? " (" + Ago(now - Data.ProbeAt) + ")" : "")
                + (Data.ProbeDetail.Length > 0 ? " — " + Data.ProbeDetail : ""));
            sb.AppendLine("claude: " + (Data.ClaudeExe ?? T("не знайдено", "not found")));
            if (Data.LastError.Length > 0) { sb.AppendLine(); sb.AppendLine(T("Остання помилка: ", "Last error: ") + Data.LastError); }
            sb.AppendLine();
            sb.AppendLine(T("Журнал: ", "Log: ") + Path.Combine(Data.AppDir, "claudebar.log"));
            sb.AppendLine(T("Ctrl+C копіює цей текст.", "Ctrl+C copies this text."));
            using (Form owner = new Form())
            {
                owner.TopMost = true;
                MessageBox.Show(owner, sb.ToString(), T("ClaudeBar — діагностика", "ClaudeBar — diagnostics"), MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        static string RunValue { get { return "\"" + Application.ExecutablePath + "\""; } }

        static bool IsAutostart()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
                    return k != null && k.GetValue("ClaudeBar") != null;
            }
            catch { return false; }
        }

        static void SetAutostart(bool on)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (k == null) return;
                    if (on) k.SetValue("ClaudeBar", RunValue);
                    else k.DeleteValue("ClaudeBar", false);
                }
            }
            catch (Exception ex) { Data.Log("autostart", "Cannot change autostart: " + ex.Message); }
        }

        // Перший запуск — вмикаємо автозапуск (далі керує користувач через меню).
        // Якщо exe перенесли в іншу теку — оновлюємо шлях у вже ввімкненому автозапуску.
        void InitAutostart()
        {
            if (!cfg.AutoInit)
            {
                SetAutostart(true);
                cfg.AutoInit = true;
                cfg.Save();
                return;
            }
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    object v = k == null ? null : k.GetValue("ClaudeBar");
                    if (v != null && !string.Equals(v.ToString(), RunValue, StringComparison.OrdinalIgnoreCase)) k.SetValue("ClaudeBar", RunValue);
                }
            }
            catch { }
        }

        void UpdateTray()
        {
            int att = 0, busy = 0, done = 0;
            foreach (Session s in sessions)
            {
                if (s.State == St.Attention) att++;
                else if (s.State == St.Busy) busy++;
                else done++;
            }
            LimitRow first = limits.Count > 0 ? limits[0] : null;
            string num = first != null ? Math.Round(EffPct(first)).ToString() : "";
            Color c = att > 0 ? cAmber : busy > 0 ? cBlue : unseen.Count > 0 ? cGreen : Color.FromArgb(120, 120, 132);
            string key = c.ToArgb() + "|" + num;
            if (key != trayKey)
            {
                trayKey = key;
                using (Bitmap bmp = new Bitmap(32, 32))
                {
                    using (Graphics g = Graphics.FromImage(bmp))
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                        g.Clear(Color.Transparent);
                        using (SolidBrush b = new SolidBrush(c)) g.FillEllipse(b, 1, 1, 30, 30);
                        if (num.Length > 0)
                            using (Font f = new Font("Segoe UI", num.Length > 2 ? 13f : 18f, FontStyle.Bold, GraphicsUnit.Pixel))
                            using (StringFormat sf = new StringFormat())
                            using (SolidBrush tb = new SolidBrush(Color.FromArgb(18, 18, 22)))
                            {
                                sf.Alignment = StringAlignment.Center; sf.LineAlignment = StringAlignment.Center;
                                g.DrawString(num, f, tb, new RectangleF(0, 1, 32, 32), sf);
                            }
                    }
                    IntPtr h = bmp.GetHicon();
                    tray.Icon = Icon.FromHandle(h);
                    if (trayIconHandle != IntPtr.Zero) Native.DestroyIcon(trayIconHandle);
                    trayIconHandle = h;
                }
            }

            List<string> parts = new List<string>();
            if (att > 0) parts.Add(att + T(" чекає", " waiting"));
            if (busy > 0) parts.Add(busy + T(" працює", " working"));
            if (done > 0) parts.Add(done + T(" готово", " done"));
            string text = "ClaudeBar: " + (parts.Count > 0 ? string.Join(", ", parts.ToArray()) : T("немає чатів", "no chats"));
            if (first != null) text += " · " + LimShort(first) + " " + num + "%";
            if (text.Length > 63) text = text.Substring(0, 63);
            tray.Text = text;
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            uiTimer.Stop();
            if (scanTimer != null) scanTimer.Dispose();
            tray.Visible = false;
            tray.Dispose();
            base.OnFormClosed(e);
        }
    }

    static class Program
    {
        [STAThread]
        static void Main()
        {
            bool created;
            using (Mutex m = new Mutex(true, "ClaudeBar_SingleInstance_7c1e", out created))
            {
                if (!created) return;
                try { Native.SetProcessDPIAware(); } catch { }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                // Помилка в одному кадрі чи кліку не має вбивати віджет — пишемо в журнал і працюємо далі.
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += delegate(object o, ThreadExceptionEventArgs e)
                {
                    Data.LastError = e.Exception.Message;
                    Data.Log("ui:" + e.Exception.GetType().Name + ":" + e.Exception.TargetSite, "UI error: " + e.Exception);
                };
                AppDomain.CurrentDomain.UnhandledException += delegate(object o, UnhandledExceptionEventArgs e)
                {
                    Data.Log("fatal", "Fatal: " + e.ExceptionObject);
                };
                Application.Run(new BarForm());
            }
        }
    }
}
