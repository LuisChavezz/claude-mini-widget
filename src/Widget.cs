// Claude Mini Widget: limites de uso (5 h / semana) y sesiones activas de Claude Code.
// Compila con el csc.exe de .NET Framework 4.8 (C# 5): ver build.ps1.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

// Declarar .NET 4.8 activa el manejo moderno de rutas (necesario para el prefijo \\?\).
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8")]

namespace ClaudeMiniWidget
{
    static class Paths
    {
        public static readonly string ClaudeDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        public static readonly string StateDir = Path.Combine(ClaudeDir, "mini-widget", "sessions");
        public static readonly string CredFile = Path.Combine(ClaudeDir, ".credentials.json");
    }

    static class J
    {
        public static readonly JavaScriptSerializer Js = new JavaScriptSerializer();

        public static Dictionary<string, object> Parse(string s)
        {
            return Js.Deserialize<Dictionary<string, object>>(s);
        }

        public static string Str(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return null;
            return v.ToString();
        }
    }

    // ---------- Modo hook: Claude Code lo invoca y escribe el estado de la sesion ----------
    static class Hook
    {
        public static void Run(string evt)
        {
            // Las llamadas de renovacion del propio widget no son sesiones del usuario.
            if (Environment.GetEnvironmentVariable("CLAUDE_MINI_WIDGET_SKIP") == "1") return;
            try
            {
                string input;
                using (var sr = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8))
                    input = sr.ReadToEnd();
                var d = J.Parse(input);
                string sid = J.Str(d, "session_id");
                if (string.IsNullOrEmpty(sid)) return;
                string cwd = J.Str(d, "cwd");
                string transcript = J.Str(d, "transcript_path");

                Directory.CreateDirectory(Paths.StateDir);
                string safe = new string(sid.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_').ToArray());
                string file = Path.Combine(Paths.StateDir, safe + ".json");

                if (evt == "SessionEnd")
                {
                    if (File.Exists(file)) File.Delete(file);
                    return;
                }

                string prev = null;
                if (File.Exists(file))
                {
                    try
                    {
                        var p = J.Parse(File.ReadAllText(file));
                        prev = J.Str(p, "state");
                        if (string.IsNullOrEmpty(cwd)) cwd = J.Str(p, "cwd");
                        if (string.IsNullOrEmpty(transcript)) transcript = J.Str(p, "transcript");
                    }
                    catch { }
                }

                string state;
                switch (evt)
                {
                    case "SessionStart": state = "idle"; break;
                    case "PreToolUse":
                        // Preguntas al usuario y salida del modo plan dejan la sesion esperando respuesta.
                        string tool = J.Str(d, "tool_name") ?? "";
                        state = tool == "AskUserQuestion" || tool == "ExitPlanMode" ? "waiting" : "working";
                        break;
                    case "UserPromptSubmit":
                    case "PostToolUse": state = "working"; break;
                    case "Notification":
                        string msg = J.Str(d, "message") ?? "";
                        if (msg.IndexOf("permission", StringComparison.OrdinalIgnoreCase) >= 0 || prev == "working") state = "waiting";
                        else state = prev ?? "idle";
                        break;
                    case "Stop":
                        // En la app de escritorio, un turno que termina bloqueado esperando al
                        // usuario (wrap_up con "blocked":true) se muestra en amarillo: esperando.
                        state = TurnAsksUser(transcript) ? "waiting" : "done";
                        break;
                    default: return;
                }

                var o = new Dictionary<string, object>();
                o["id"] = sid;
                o["cwd"] = cwd ?? "";
                o["transcript"] = transcript ?? "";
                o["state"] = state;
                o["updated"] = DateTime.UtcNow.ToString("o");
                string tmp = file + ".tmp";
                File.WriteAllText(tmp, J.Js.Serialize(o));
                File.Copy(tmp, file, true);
                File.Delete(tmp);
            }
            catch { }
        }

        // Revisa el ultimo turno del historial: si su wrap_up marca la sesion como
        // bloqueada ("blocked":true), el turno espera al usuario.
        public static bool TurnAsksUser(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            try
            {
                string full = path.Length >= 248 && !path.StartsWith(@"\\?\") ? @"\\?\" + path : path;
                using (var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    const int tail = 512 * 1024;
                    long start = Math.Max(0, fs.Length - tail);
                    fs.Seek(start, SeekOrigin.Begin);
                    var buf = new byte[fs.Length - start];
                    int read = 0, n;
                    while (read < buf.Length && (n = fs.Read(buf, read, buf.Length - read)) > 0) read += n;
                    var lines = Encoding.UTF8.GetString(buf, 0, read).Split('\n');
                    // De atras hacia adelante, hasta el mensaje del usuario que abrio el turno.
                    for (int i = lines.Length - 1; i >= 0; i--)
                    {
                        string l = lines[i];
                        // Solo "blocked":true pone la sesion en amarillo en la app; una pregunta
                        // opcional ("ask") sin bloqueo se muestra como terminada.
                        if (l.IndexOf("\"name\":\"mcp__ccd_turn__wrap_up\"", StringComparison.Ordinal) >= 0)
                            return l.IndexOf("\"blocked\":true", StringComparison.Ordinal) >= 0;
                        if (l.IndexOf("\"type\":\"user\"", StringComparison.Ordinal) >= 0
                            && l.IndexOf("tool_result", StringComparison.Ordinal) < 0
                            && l.IndexOf("\"isMeta\":true", StringComparison.Ordinal) < 0)
                            return false;
                    }
                }
            }
            catch { }
            return false;
        }
    }

    // ---------- Datos ----------
    class UsageWindow
    {
        public double? Pct;
        public DateTime? ResetsAt;
    }

    class UsageResult
    {
        public UsageWindow FiveHour;
        public UsageWindow Week;
        public string Error;
        public bool RateLimited;
        public DateTime FetchedAt;
    }

    class Sess
    {
        public string Id, Cwd, State, Transcript, Title, File;
        public DateTime Updated;

        // Titulo de la sesion si ya lo tiene; si no, la carpeta.
        public string Name
        {
            get
            {
                if (!string.IsNullOrEmpty(Title)) return Title;
                if (string.IsNullOrEmpty(Cwd)) return "(sin carpeta)";
                string n = Path.GetFileName(Cwd.TrimEnd('\\', '/'));
                return string.IsNullOrEmpty(n) ? Cwd : n;
            }
        }
    }

    static class Data
    {
        // Ultimo uso bueno, para mostrarlo al arrancar sin volver a consultar a Anthropic.
        static readonly string CacheFile = Path.Combine(Paths.ClaudeDir, "mini-widget", "usage.json");

        static Dictionary<string, object> WinToDict(UsageWindow u)
        {
            if (u == null) return null;
            var d = new Dictionary<string, object>();
            d["pct"] = u.Pct;
            d["reset"] = u.ResetsAt.HasValue ? u.ResetsAt.Value.ToUniversalTime().ToString("o") : null;
            return d;
        }

        static UsageWindow DictToWin(Dictionary<string, object> parent, string key)
        {
            object o;
            if (!parent.TryGetValue(key, out o)) return null;
            var d = o as Dictionary<string, object>;
            if (d == null) return null;
            var u = new UsageWindow();
            string pct = J.Str(d, "pct"), reset = J.Str(d, "reset");
            double p;
            if (pct != null && double.TryParse(pct, NumberStyles.Float, CultureInfo.InvariantCulture, out p)) u.Pct = p;
            DateTimeOffset t;
            if (reset != null && DateTimeOffset.TryParse(reset, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out t)) u.ResetsAt = t.LocalDateTime;
            return u;
        }

        public static void SaveCache(UsageResult r)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(CacheFile));
                var o = new Dictionary<string, object>();
                o["fetched"] = r.FetchedAt.ToUniversalTime().ToString("o");
                o["five_hour"] = WinToDict(r.FiveHour);
                o["seven_day"] = WinToDict(r.Week);
                File.WriteAllText(CacheFile, J.Js.Serialize(o));
            }
            catch { }
        }

        public static UsageResult LoadCache()
        {
            try
            {
                if (!File.Exists(CacheFile)) return null;
                var d = J.Parse(File.ReadAllText(CacheFile));
                DateTimeOffset t;
                if (!DateTimeOffset.TryParse(J.Str(d, "fetched") ?? "", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out t)) return null;
                var r = new UsageResult();
                r.FetchedAt = t.LocalDateTime;
                r.FiveHour = DictToWin(d, "five_hour");
                r.Week = DictToWin(d, "seven_day");
                return r.FiveHour != null ? r : null;
            }
            catch { return null; }
        }

        // Consulta el uso; si el token del CLI caduco o fue rechazado, lo renueva y reintenta una vez.
        public static UsageResult FetchUsage()
        {
            bool authProblem;
            var r = FetchOnce(out authProblem);
            if (authProblem)
            {
                if (Refresher.TryRefresh()) r = FetchOnce(out authProblem);
                if (authProblem) r.Error = Refresher.LastError ?? "Token vencido: ejecuta claude en una terminal";
            }
            return r;
        }

        static UsageResult FetchOnce(out bool authProblem)
        {
            authProblem = false;
            var r = new UsageResult();
            r.FetchedAt = DateTime.Now;
            try
            {
                if (!File.Exists(Paths.CredFile)) { r.Error = "No hay sesión de Claude Code en este equipo"; return r; }
                var cred = J.Parse(File.ReadAllText(Paths.CredFile));
                object oo;
                var oauth = cred.TryGetValue("claudeAiOauth", out oo) ? oo as Dictionary<string, object> : null;
                string token = J.Str(oauth, "accessToken");
                if (string.IsNullOrEmpty(token)) { r.Error = "No hay token de Claude Code"; return r; }
                string exp = J.Str(oauth, "expiresAt");
                long ms;
                if (exp != null && long.TryParse(exp, out ms) && DateTimeOffset.FromUnixTimeMilliseconds(ms) < DateTimeOffset.UtcNow)
                {
                    authProblem = true;
                    r.Error = "Token vencido";
                    return r;
                }

                var req = (HttpWebRequest)WebRequest.Create("https://api.anthropic.com/api/oauth/usage");
                req.Method = "GET";
                req.Timeout = 15000;
                req.Headers["Authorization"] = "Bearer " + token;
                req.Headers["anthropic-beta"] = "oauth-2025-04-20";
                req.UserAgent = "claude-mini-widget/1.0";
                req.Accept = "application/json";
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    var d = J.Parse(sr.ReadToEnd());
                    r.FiveHour = Win(d, "five_hour");
                    r.Week = Win(d, "seven_day");
                }
            }
            catch (WebException ex)
            {
                var hr = ex.Response as HttpWebResponse;
                int code = hr != null ? (int)hr.StatusCode : 0;
                if (code == 429) { r.Error = "Demasiadas consultas; reintento en 5 min"; r.RateLimited = true; }
                else if (code == 401 || code == 403) { authProblem = true; r.Error = "Token rechazado"; }
                else r.Error = "Sin conexión con Anthropic";
            }
            catch (Exception ex)
            {
                r.Error = "Error: " + ex.Message;
            }
            return r;
        }

        static UsageWindow Win(Dictionary<string, object> d, string key)
        {
            object o;
            if (d == null || !d.TryGetValue(key, out o)) return null;
            var w = o as Dictionary<string, object>;
            if (w == null) return null;
            var u = new UsageWindow();
            object v;
            if (w.TryGetValue("utilization", out v) && v != null)
                u.Pct = Convert.ToDouble(v, CultureInfo.InvariantCulture);
            if (w.TryGetValue("resets_at", out v) && v != null)
            {
                DateTimeOffset dto;
                if (DateTimeOffset.TryParse(v.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out dto))
                    u.ResetsAt = dto.LocalDateTime;
            }
            return u;
        }

        static int Rank(string s)
        {
            switch (s)
            {
                case "waiting": return 0;
                case "working": return 1;
                case "idle": return 2;
                default: return 3;
            }
        }

        public static List<Sess> LoadSessions()
        {
            var list = new List<Sess>();
            if (!Directory.Exists(Paths.StateDir)) return list;
            foreach (var f in Directory.GetFiles(Paths.StateDir, "*.json"))
            {
                try
                {
                    // Sesiones sin actividad en 12 h se consideran cerradas.
                    if (DateTime.Now - File.GetLastWriteTime(f) > TimeSpan.FromHours(12)) { File.Delete(f); continue; }
                    var d = J.Parse(File.ReadAllText(f));
                    var s = new Sess();
                    s.Id = J.Str(d, "id");
                    s.Cwd = J.Str(d, "cwd");
                    s.State = J.Str(d, "state") ?? "idle";
                    s.File = f;
                    s.Transcript = J.Str(d, "transcript");
                    s.Title = Titles.Get(s.Transcript);
                    if ((s.State == "working" || s.State == "waiting") && Titles.IsInterrupted(s.Transcript))
                        s.State = "done";
                    DateTimeOffset t;
                    s.Updated = DateTimeOffset.TryParse(J.Str(d, "updated") ?? "", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out t)
                        ? t.LocalDateTime : File.GetLastWriteTime(f);
                    list.Add(s);
                }
                catch { }
            }
            return list.OrderBy(s => Rank(s.State)).ThenByDescending(s => s.Updated).ToList();
        }
    }

    // ---------- Renovacion del token ----------
    // La app de escritorio autentica sus sesiones por su cuenta y no renueva ~/.claude/.credentials.json.
    // Una llamada minima del CLI (Haiku, sin herramientas, sin guardar sesion, sin ajustes de usuario
    // y por tanto sin hooks) obliga a Claude Code a renovar el token y reescribir ese archivo.
    static class Refresher
    {
        static DateTime lastTry = DateTime.MinValue;
        public static string LastError;

        public static bool TryRefresh()
        {
            // Como mucho un intento cada 10 min, para no gastar uso si algo falla.
            if ((DateTime.Now - lastTry).TotalMinutes < 10) return false;
            lastTry = DateTime.Now;
            LastError = null;

            string cli = FindCli();
            if (cli == null) { LastError = "Token vencido y no encontré el CLI de Claude Code"; return false; }
            try
            {
                string dir = Path.Combine(Path.GetTempPath(), "claude-mini-widget-refresh");
                Directory.CreateDirectory(dir);
                var psi = new System.Diagnostics.ProcessStartInfo(cli,
                    "-p ok --model haiku --no-session-persistence --tools \"\" --strict-mcp-config --setting-sources local");
                psi.WorkingDirectory = dir;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                // Sin variables de una sesion anfitriona: debe usar su propio inicio de sesion.
                foreach (string k in psi.EnvironmentVariables.Keys.Cast<string>().ToList())
                    if (k.StartsWith("claude", StringComparison.OrdinalIgnoreCase) || k.StartsWith("anthropic", StringComparison.OrdinalIgnoreCase))
                        psi.EnvironmentVariables.Remove(k);
                psi.EnvironmentVariables["CLAUDE_MINI_WIDGET_SKIP"] = "1";

                using (var p = System.Diagnostics.Process.Start(psi))
                {
                    p.StandardOutput.ReadToEndAsync();
                    p.StandardError.ReadToEndAsync();
                    if (!p.WaitForExit(120000)) { try { p.Kill(); } catch { } LastError = "Token vencido: la renovación tardó demasiado"; return false; }
                }
                if (!TokenValid()) { LastError = "Token vencido: no se pudo renovar; ejecuta claude en una terminal"; return false; }
                return true;
            }
            catch { LastError = "Token vencido: no se pudo ejecutar el CLI de Claude Code"; return false; }
        }

        static bool TokenValid()
        {
            try
            {
                var cred = J.Parse(File.ReadAllText(Paths.CredFile));
                object oo;
                var oauth = cred.TryGetValue("claudeAiOauth", out oo) ? oo as Dictionary<string, object> : null;
                long ms;
                return long.TryParse(J.Str(oauth, "expiresAt") ?? "", out ms)
                    && DateTimeOffset.FromUnixTimeMilliseconds(ms) > DateTimeOffset.UtcNow;
            }
            catch { return false; }
        }

        static string FindCli()
        {
            var candidates = new List<string>
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "claude.cmd"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "claude.exe"),
            };
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                if (dir.Trim().Length == 0) continue;
                candidates.Add(Path.Combine(dir.Trim(), "claude.exe"));
                candidates.Add(Path.Combine(dir.Trim(), "claude.cmd"));
            }
            foreach (var c in candidates)
                try { if (File.Exists(c)) return c; } catch { }
            return null;
        }
    }

    // ---------- Titulos de sesion ----------
    // Claude Code escribe el titulo en el historial (.jsonl) como {"type":"custom-title","customTitle":"..."}.
    // Se lee solo lo que se agrego desde la ultima vez, asi que el costo es minimo.
    static class Titles
    {
        class Entry { public long Offset; public string Title; public bool Interrupted; }

        // Detener una sesion no dispara el hook Stop, pero deja "[Request interrupted by user]"
        // en el historial. Si eso es lo ultimo que paso, la sesion ya no esta trabajando.
        public static bool IsInterrupted(string path)
        {
            Entry e;
            return !string.IsNullOrEmpty(path) && Cache.TryGetValue(path, out e) && e.Interrupted;
        }

        static readonly Dictionary<string, Entry> Cache = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        static readonly Regex Rx = new Regex("\"customTitle\":\"((?:[^\"\\\\]|\\\\.)*)\"");
        const long FirstReadMax = 8L * 1024 * 1024; // primera lectura: solo los ultimos 8 MB

        public static string Get(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            try
            {
                // Los historiales suelen pasar de 260 caracteres: prefijo de ruta larga.
                string full = path.Length >= 248 && !path.StartsWith(@"\\?\") ? @"\\?\" + path : path;
                var fi = new FileInfo(full);
                if (!fi.Exists) return null;
                Entry e;
                if (!Cache.TryGetValue(path, out e)) { e = new Entry(); Cache[path] = e; }
                if (fi.Length < e.Offset) { e.Offset = 0; e.Title = null; } // archivo reescrito
                if (e.Offset == 0 && fi.Length > FirstReadMax) e.Offset = fi.Length - FirstReadMax;
                if (fi.Length == e.Offset) return e.Title;

                using (var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    fs.Seek(e.Offset, SeekOrigin.Begin);
                    var buf = new byte[fi.Length - e.Offset];
                    int read = 0, n;
                    while (read < buf.Length && (n = fs.Read(buf, read, buf.Length - read)) > 0) read += n;
                    if (read == 0) return e.Title;
                    // Solo lineas completas; la ultima puede estar a medio escribir.
                    int lastNl = Array.LastIndexOf(buf, (byte)'\n', read - 1);
                    if (lastNl < 0) return e.Title;
                    string text = Encoding.UTF8.GetString(buf, 0, lastNl + 1);
                    foreach (var line in text.Split('\n'))
                    {
                        if (line.IndexOf("\"type\":\"user\"", StringComparison.Ordinal) >= 0)
                        {
                            if (line.IndexOf("[Request interrupted by user", StringComparison.Ordinal) >= 0) e.Interrupted = true;
                            else if (line.IndexOf("tool_result", StringComparison.Ordinal) < 0
                                     && line.IndexOf("\"isMeta\":true", StringComparison.Ordinal) < 0) e.Interrupted = false;
                        }
                        else if (line.IndexOf("\"type\":\"assistant\"", StringComparison.Ordinal) >= 0) e.Interrupted = false;

                        if (line.IndexOf("\"custom-title\"", StringComparison.Ordinal) < 0) continue;
                        var m = Rx.Match(line);
                        if (!m.Success) continue;
                        try { e.Title = Clean(J.Js.Deserialize<string>("\"" + m.Groups[1].Value + "\"")); } catch { }
                    }
                    e.Offset += lastNl + 1;
                }
                return e.Title;
            }
            catch { return null; }
        }

        // Quita emojis y simbolos (Inter no los tiene y GDI+ los dibuja como un cuadro).
        static string Clean(string s)
        {
            if (s == null) return null;
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (char.IsSurrogate(c)) continue;                                // emojis fuera del BMP
                if (c == '‍' || (c >= '︀' && c <= '️')) continue; // uniones y selectores
                var cat = char.GetUnicodeCategory(c);
                if (cat == UnicodeCategory.OtherSymbol) continue;                 // simbolos como los de 2600-27BF
                sb.Append(c);
            }
            string r = Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
            return r.Length > 0 ? r : null;
        }
    }

    // ---------- Fuentes ----------
    // Inter (OFL 1.1, rsms/inter v4.1) embebida en el exe; si falla, Segoe UI.
    static class Fonts
    {
        static readonly PrivateFontCollection Pfc = new PrivateFontCollection();
        static readonly FontFamily Regular, SemiBold;

        static Fonts()
        {
            try
            {
                Load("Inter-Regular.ttf");
                Load("Inter-SemiBold.ttf");
                foreach (var f in Pfc.Families)
                {
                    if (f.Name == "Inter") Regular = f;
                    else if (f.Name == "Inter SemiBold") SemiBold = f;
                }
            }
            catch { }
        }

        static void Load(string name)
        {
            using (var s = typeof(Fonts).Assembly.GetManifestResourceStream(name))
            {
                if (s == null) return;
                var data = new byte[s.Length];
                s.Read(data, 0, data.Length);
                // GDI+ necesita la memoria viva mientras se use la fuente: no se libera.
                IntPtr p = Marshal.AllocCoTaskMem(data.Length);
                Marshal.Copy(data, 0, p, data.Length);
                Pfc.AddMemoryFont(p, data.Length);
            }
        }

        public static Font Body(float size)
        {
            return Regular != null ? new Font(Regular, size) : new Font("Segoe UI", size);
        }

        public static Font Semi(float size)
        {
            return SemiBold != null ? new Font(SemiBold, size) : new Font("Segoe UI Semibold", size);
        }
    }

    // ---------- Estilo ----------
    static class Ui
    {
        public static readonly Color Bg = Color.FromArgb(28, 28, 32);
        public static readonly Color Track = Color.FromArgb(58, 58, 66);
        public static readonly Color Text = Color.FromArgb(236, 236, 240);
        public static readonly Color Muted = Color.FromArgb(150, 150, 160);
        public static readonly Color Line = Color.FromArgb(52, 52, 58);
        public static readonly Color Green = Color.FromArgb(34, 160, 107);
        public static readonly Color Amber = Color.FromArgb(245, 179, 1);
        public static readonly Color Red = Color.FromArgb(229, 72, 77);
        public static readonly Color Gray = Color.FromArgb(107, 114, 128);
        public static readonly Color Blue = Color.FromArgb(76, 141, 255);

        // Umbrales pedidos: verde < 70 %, ambar 70-89 %, rojo >= 90 %.
        public static Color ForPct(double? p)
        {
            if (!p.HasValue) return Gray;
            if (p.Value >= 90) return Red;
            if (p.Value >= 70) return Amber;
            return Green;
        }

        public static Color ForState(string s)
        {
            switch (s)
            {
                case "waiting": return Amber;
                case "working": return Blue;
                case "done": return Green;
                default: return Gray;
            }
        }

        public static string StateLabel(string s)
        {
            switch (s)
            {
                case "waiting": return "esperando";
                case "working": return "trabajando";
                case "done": return "lista";
                default: return "inactiva";
            }
        }

        public static GraphicsPath Round(RectangleF r, float rad)
        {
            var p = new GraphicsPath();
            float d = Math.Min(rad * 2, Math.Min(r.Width, r.Height));
            if (d <= 0) { p.AddRectangle(r); return p; }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static string Until(DateTime? t)
        {
            if (!t.HasValue) return "";
            TimeSpan left = t.Value - DateTime.Now;
            if (left.TotalMinutes < 1) return "Se reinicia ya";
            if (left.TotalHours < 24)
            {
                int h = (int)left.TotalHours, m = left.Minutes;
                return "Reinicia en " + (h > 0 ? h + " h " : "") + m + " min";
            }
            return "Reinicia " + t.Value.ToString("ddd d, HH:mm", new CultureInfo("es-MX")).Replace(".", "");
        }

        public static string Ago(DateTime t)
        {
            TimeSpan a = DateTime.Now - t;
            if (a.TotalSeconds < 60) return "hace un momento";
            if (a.TotalMinutes < 60) return "hace " + (int)a.TotalMinutes + " min";
            return "hace " + (int)a.TotalHours + " h";
        }
    }

    // ---------- Panel ----------
    class InfoPanel : Form
    {
        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int val, int size);

        [DllImport("user32.dll")]
        static extern bool ReleaseCapture();

        [DllImport("user32.dll")]
        static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);

        static readonly string WinFile = Path.Combine(Paths.ClaudeDir, "mini-widget", "window.json");

        // Insignia propia: recuadro terracota con un medidor blanco. Se dibuja por codigo,
        // asi que es nitida a cualquier escala y no depende de recursos de terceros.
        static readonly Color BadgeColor = Color.FromArgb(218, 117, 83);

        public static void DrawBadge(Graphics g, float x, float y, float s)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var b = new SolidBrush(BadgeColor))
            using (var path = Ui.Round(new RectangleF(x, y, s, s), s * 0.22f))
                g.FillPath(b, path);

            // Arco del medidor (media luna superior) y aguja hacia arriba a la derecha.
            float cx = x + s / 2f, cy = y + s * 0.64f, r = s * 0.30f;
            using (var arc = new Pen(Color.White, s * 0.11f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawArc(arc, cx - r, cy - r, 2 * r, 2 * r, 180, 180);
            double a = -50 * Math.PI / 180;
            float nl = r * 0.82f;
            using (var needle = new Pen(Color.White, s * 0.085f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawLine(needle, cx, cy, cx + (float)(Math.Cos(a) * nl), cy + (float)(Math.Sin(a) * nl));
            float hub = s * 0.075f;
            using (var w = new SolidBrush(Color.White))
                g.FillEllipse(w, cx - hub, cy - hub, 2 * hub, 2 * hub);
        }

        public UsageResult Usage;
        public List<Sess> Sessions = new List<Sess>();
        public bool StartVisible = true;
        public Action SessionsChanged;   // la bandeja recarga la lista
        RectangleF cleanRect = RectangleF.Empty;
        bool cleanHover;
        float k = 1f;

        // Quita de la lista las sesiones inactivas (borra solo su archivo de estado;
        // si la sesion vuelve a tener actividad, el hook la registra de nuevo).
        void CleanIdle()
        {
            foreach (var s in Sessions.Where(x => x.State == "idle"))
                try { if (s.File != null) File.Delete(s.File); } catch { }
            cleanHover = false;
            Cursor = Cursors.Default;
            if (SessionsChanged != null) SessionsChanged();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            bool over = cleanRect.Contains(e.Location);
            if (over != cleanHover)
            {
                cleanHover = over;
                Cursor = over ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (cleanHover) { cleanHover = false; Cursor = Cursors.Default; Invalidate(); }
        }

        public InfoPanel()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Ui.Bg;
            DoubleBuffered = true;
            ResizeRedraw = true;
            using (var g = CreateGraphics()) k = g.DpiX / 96f;
            // Alto minimo: cabecera, dos barras y una fila de sesiones.
            MinimumSize = new Size(S(200), S(250));
            Size = new Size(S(270), S(360));
            RestoreState();
        }

        // No roba el foco al aparecer.
        protected override bool ShowWithoutActivation { get { return true; } }

        int S(float v) { return (int)Math.Round(v * k); }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ClassStyle |= 0x20000; // CS_DROPSHADOW
                cp.ExStyle |= 0x80 | 0x8; // WS_EX_TOOLWINDOW | WS_EX_TOPMOST
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { int round = 2; DwmSetWindowAttribute(Handle, 33, ref round, 4); } catch { }
        }

        // Bordes redimensionables en una ventana sin marco.
        protected override void WndProc(ref Message m)
        {
            const int WM_NCHITTEST = 0x84;
            if (m.Msg == WM_NCHITTEST)
            {
                base.WndProc(ref m);
                long lp = m.LParam.ToInt64();
                var p = PointToClient(new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF)));
                int e = S(6), corner = S(14);
                bool l = p.X < e, r = p.X >= Width - e, t = p.Y < e, b = p.Y >= Height - e;
                int hit = 0;
                if (p.X >= Width - corner && p.Y >= Height - corner) hit = 17; // esquina inferior derecha
                else if (t && l) hit = 13;
                else if (t && r) hit = 14;
                else if (b && l) hit = 16;
                else if (b && r) hit = 17;
                else if (l) hit = 10;
                else if (r) hit = 11;
                else if (t) hit = 12;
                else if (b) hit = 15;
                if (hit != 0) m.Result = (IntPtr)hit;
                return;
            }
            base.WndProc(ref m);
        }

        // Arrastrar desde cualquier punto de la ventana.
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left && cleanRect.Contains(e.Location))
            {
                CleanIdle();
                return;
            }
            if (e.Button == MouseButtons.Left)
            {
                ReleaseCapture();
                SendMessage(Handle, 0xA1, (IntPtr)2, IntPtr.Zero); // WM_NCLBUTTONDOWN, HTCAPTION
            }
        }

        protected override void OnResizeEnd(EventArgs e)
        {
            base.OnResizeEnd(e);
            SaveState();
        }

        public void SaveState()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(WinFile));
                var o = new Dictionary<string, object>();
                o["x"] = Left; o["y"] = Top; o["w"] = Width; o["h"] = Height; o["visible"] = Visible;
                File.WriteAllText(WinFile, J.Js.Serialize(o));
            }
            catch { }
        }

        void RestoreState()
        {
            var wa = Screen.PrimaryScreen.WorkingArea;
            var r = new Rectangle(wa.Right - Width - S(16), wa.Bottom - Height - S(16), Width, Height);
            try
            {
                if (File.Exists(WinFile))
                {
                    var d = J.Parse(File.ReadAllText(WinFile));
                    var saved = new Rectangle(Convert.ToInt32(d["x"]), Convert.ToInt32(d["y"]),
                        Math.Max(MinimumSize.Width, Convert.ToInt32(d["w"])), Math.Max(MinimumSize.Height, Convert.ToInt32(d["h"])));
                    // Solo si sigue cayendo dentro de algun monitor.
                    if (Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(saved))) r = saved;
                    object v;
                    if (d.TryGetValue("visible", out v) && v != null) StartVisible = Convert.ToBoolean(v);
                }
            }
            catch { }
            Bounds = r;
        }

        public void Refresh2()
        {
            if (Visible) Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            int pad = S(16), w = Width - 2 * pad, y = S(16);

            using (var fTitle = Fonts.Semi(10.5f))
            using (var fBody = Fonts.Body(9f))
            using (var fBold = Fonts.Semi(9f))
            using (var fSmall = Fonts.Body(8f))
            using (var bText = new SolidBrush(Ui.Text))
            using (var bMuted = new SolidBrush(Ui.Muted))
            {
                var right = new StringFormat { Alignment = StringAlignment.Far };
                var ell = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };

                // Cabecera
                int titleX = pad;
                int ls = S(20);
                DrawBadge(g, pad, y, ls);
                titleX += ls + S(8);
                // Titulo y "hace X" centrados verticalmente con la insignia.
                var vLeft = new StringFormat { LineAlignment = StringAlignment.Center };
                var vRight = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center };
                g.DrawString("Uso de Claude", fTitle, bText, new RectangleF(titleX, y, w, ls), vLeft);
                if (Usage != null)
                    g.DrawString(Ui.Ago(Usage.FetchedAt), fSmall, bMuted, new RectangleF(pad, y, w, ls), vRight);
                y += S(30);

                // Barras
                DrawBar(g, "Sesión (5 h)", Usage != null ? Usage.FiveHour : null, pad, w, ref y, fBold, fSmall, bText, bMuted, right);
                DrawBar(g, "Semana", Usage != null ? Usage.Week : null, pad, w, ref y, fBold, fSmall, bText, bMuted, right);

                if (Usage != null && Usage.Error != null)
                {
                    using (var bAmb = new SolidBrush(Ui.Amber))
                        g.DrawString(Usage.Error, fSmall, bAmb, new RectangleF(pad, y, w, S(22)), ell);
                    y += S(26);
                }

                // Separador
                using (var pen = new Pen(Ui.Line, 1))
                    g.DrawLine(pen, pad, y + S(6), pad + w, y + S(6));
                y += S(14);

                g.DrawString("Sesiones activas", fBold, bText, pad, y);
                // Cantidad junto a la etiqueta.
                float lblW = g.MeasureString("Sesiones activas", fBold, PointF.Empty, StringFormat.GenericTypographic).Width;
                g.DrawString(Sessions.Count.ToString(), fBody, bMuted, pad + lblW + S(8), y);

                // Enlace "Limpiar": solo si hay sesiones inactivas.
                cleanRect = RectangleF.Empty;
                if (Sessions.Any(s => s.State == "idle"))
                {
                    const string link = "Limpiar";
                    using (var fLink = new Font(fSmall, cleanHover ? FontStyle.Underline : FontStyle.Regular))
                    using (var bLink = new SolidBrush(cleanHover ? Ui.Text : Ui.Blue))
                    {
                        var sz = g.MeasureString(link, fLink);
                        cleanRect = new RectangleF(pad + w - sz.Width, y + S(1), sz.Width, S(20));
                        g.DrawString(link, fLink, bLink, cleanRect.X, cleanRect.Y);
                    }
                }
                y += S(26);

                if (Sessions.Count == 0)
                {
                    g.DrawString("Ninguna por ahora", fBody, bMuted, pad, y);
                }
                // Muestra las que quepan segun el alto de la ventana.
                int fit = Math.Max(0, (Height - y - S(8)) / S(24));
                int shown = Sessions.Count <= fit ? Sessions.Count : Math.Max(0, fit - 1);
                foreach (var s in Sessions.Take(shown))
                {
                    // Punto, nombre y estado centrados en la misma linea de la fila.
                    float rowH = S(24), dot = S(8);
                    using (var bDot = new SolidBrush(Ui.ForState(s.State)))
                        g.FillEllipse(bDot, pad, y + (rowH - dot) / 2f, dot, dot);
                    string label = Ui.StateLabel(s.State);
                    var lblSize = g.MeasureString(label, fSmall);
                    var mid = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center };
                    g.DrawString(label, fSmall, bMuted, new RectangleF(pad, y, w, rowH), mid);
                    var midEll = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
                    g.DrawString(s.Name, fBody, bText, new RectangleF(pad + S(16), y, w - S(16) - lblSize.Width - S(8), rowH), midEll);
                    y += S(24);
                }
                if (shown < Sessions.Count && fit > 0)
                    g.DrawString("+" + (Sessions.Count - shown) + " más (agranda la ventana)", fSmall, bMuted, pad, y + S(2));

                DrawGrip(g);
            }
        }

        // Agarradera de redimension en la esquina inferior derecha.
        void DrawGrip(Graphics g)
        {
            using (var bGrip = new SolidBrush(Ui.Track))
            {
                int d = S(2), x0 = Width - S(6), y0 = Height - S(6);
                for (int i = 0; i < 3; i++)
                    for (int j = 0; j <= i; j++)
                        g.FillRectangle(bGrip, x0 - j * S(4), y0 - (i - j) * S(4), d, d);
            }
        }

        // Bloque: etiqueta + porcentaje grande en color; reset debajo del porcentaje; barra.
        void DrawBar(Graphics g, string title, UsageWindow u, int x, int w, ref int y,
            Font fBold, Font fSmall, Brush bText, Brush bMuted, StringFormat right)
        {
            double? p = u != null ? u.Pct : null;
            using (var fPct = Fonts.Semi(20f))
            using (var bPct = new SolidBrush(p.HasValue ? Ui.ForPct(p) : Ui.Muted))
            {
                string pct = p.HasValue ? Math.Round(p.Value) + "%" : "--";
                // Porcentaje abajo, pegado a la barra; ocupa el alto de etiqueta + reinicio.
                g.DrawString(pct, fPct, bPct, new RectangleF(x, y + S(5), w, S(40)), right);
                g.DrawString(title, fBold, bText, x, y + S(4));
            }
            // Reinicio pegado a la etiqueta, con algo de aire antes de la barra.
            g.DrawString(u != null ? Ui.Until(u.ResetsAt) : "", fSmall, bMuted, new RectangleF(x, y + S(24), w, S(18)));
            y += S(46);

            float bh = S(8);
            var track = new RectangleF(x, y, w, bh);
            using (var bt = new SolidBrush(Ui.Track))
            using (var path = Ui.Round(track, bh / 2))
                g.FillPath(bt, path);
            if (p.HasValue && p.Value > 0)
            {
                var fill = new RectangleF(x, y, Math.Max(bh, (float)(w * Math.Min(100, p.Value) / 100.0)), bh);
                using (var bf = new SolidBrush(Ui.ForPct(p)))
                using (var path = Ui.Round(fill, bh / 2))
                    g.FillPath(bf, path);
            }
            y += S(8) + S(14);
        }

    }

    // ---------- Bandeja ----------
    class TrayApp : ApplicationContext
    {
        [DllImport("user32.dll")]
        static extern bool DestroyIcon(IntPtr h);

        readonly NotifyIcon tray = new NotifyIcon();
        readonly InfoPanel panel = new InfoPanel();
        readonly System.Windows.Forms.Timer usageTimer = new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer sessTimer = new System.Windows.Forms.Timer();
        Icon current;
        bool fetching;

        const int UsageEveryMs = 2 * 60 * 1000;   // cada 2 min
        const int BackoffMs = 5 * 60 * 1000;      // tras un 429

        public TrayApp()
        {
            var h = panel.Handle; // crea el handle para BeginInvoke

            var menu = new ContextMenuStrip();
            menu.Items.Add("Mostrar / ocultar ventana", null, delegate { ToggleWindow(); });
            menu.Items.Add("Actualizar ahora", null, delegate { FetchAsync(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Salir", null, delegate { ExitThread(); });
            tray.ContextMenuStrip = menu;
            panel.ContextMenuStrip = menu;
            panel.SessionsChanged = ReloadSessions;
            tray.Text = "Claude: cargando...";
            SetIcon(null);
            tray.Visible = true;
            tray.MouseClick += OnTrayClick;

            usageTimer.Interval = UsageEveryMs;
            usageTimer.Tick += delegate { FetchAsync(); };
            usageTimer.Start();

            sessTimer.Interval = 5000;
            sessTimer.Tick += delegate { ReloadSessions(); };
            sessTimer.Start();

            ReloadSessions();
            // Arranca con el ultimo uso guardado; solo consulta ya si tiene mas de 2 min.
            var cached = Data.LoadCache();
            if (cached != null)
            {
                panel.Usage = cached;
                SetIcon(cached.FiveHour.Pct);
                UpdateTooltip();
            }
            if (cached == null || (DateTime.Now - cached.FetchedAt).TotalMilliseconds > UsageEveryMs) FetchAsync();
            if (panel.StartVisible) panel.Show();
        }

        void OnTrayClick(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) ToggleWindow();
        }

        void ToggleWindow()
        {
            if (panel.Visible) panel.Hide();
            else { ReloadSessions(); panel.Show(); panel.Invalidate(); }
            panel.SaveState();
        }

        void ReloadSessions()
        {
            panel.Sessions = Data.LoadSessions();
            panel.Refresh2();
            UpdateTooltip();
        }

        void FetchAsync()
        {
            if (fetching) return;
            fetching = true;
            ThreadPool.QueueUserWorkItem(delegate
            {
                var r = Data.FetchUsage();
                try
                {
                    panel.BeginInvoke((MethodInvoker)delegate
                    {
                        fetching = false;
                        // Si falla, conserva los ultimos valores buenos.
                        if (r.Error != null && panel.Usage != null && panel.Usage.FiveHour != null)
                        {
                            panel.Usage.Error = r.Error;
                        }
                        else panel.Usage = r;
                        if (r.Error == null) Data.SaveCache(r);
                        usageTimer.Interval = r.RateLimited ? BackoffMs : UsageEveryMs;
                        SetIcon(panel.Usage.FiveHour != null ? panel.Usage.FiveHour.Pct : null);
                        UpdateTooltip();
                        panel.Refresh2();
                    });
                }
                catch { fetching = false; }
            });
        }

        void UpdateTooltip()
        {
            var u = panel.Usage;
            string t;
            if (u == null) t = "Claude: cargando...";
            else if (u.FiveHour == null) t = "Claude: " + (u.Error ?? "sin datos");
            else
            {
                t = "5 h: " + Pct(u.FiveHour) + "  |  Semana: " + Pct(u.Week);
                int waiting = panel.Sessions.Count(s => s.State == "waiting");
                if (waiting > 0) t += "\n" + waiting + " sesión(es) esperando";
            }
            tray.Text = t.Length > 63 ? t.Substring(0, 63) : t;
        }

        static string Pct(UsageWindow w)
        {
            return w != null && w.Pct.HasValue ? Math.Round(w.Pct.Value) + "%" : "--";
        }

        void SetIcon(double? pct)
        {
            Icon ic = MakeIcon(pct);
            tray.Icon = ic;
            if (current != null) current.Dispose();
            current = ic;
        }

        public static Icon MakeIcon(double? pct)
        {
            int s = Math.Max(16, SystemInformation.SmallIconSize.Width);
            using (var bmp = new Bitmap(s, s))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    Color bg = Ui.ForPct(pct);
                    using (var b = new SolidBrush(bg))
                    using (var path = Ui.Round(new RectangleF(0, 0, s, s), s / 5f))
                        g.FillPath(b, path);

                    string txt = "-";
                    if (pct.HasValue)
                    {
                        int v = (int)Math.Round(pct.Value);
                        txt = v >= 100 ? "!" : v.ToString();
                    }
                    Color fg = bg == Ui.Amber ? Color.FromArgb(26, 26, 26) : Color.White;
                    float size = s * (txt.Length >= 2 ? 0.62f : 0.75f);
                    using (var f = new Font("Segoe UI", size, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var tb = new SolidBrush(fg))
                    {
                        var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                        g.DrawString(txt, f, tb, new RectangleF(-s, 0, s * 3, s + 1), sf);
                    }
                }
                IntPtr hi = bmp.GetHicon();
                Icon ic = (Icon)Icon.FromHandle(hi).Clone();
                DestroyIcon(hi);
                return ic;
            }
        }

        protected override void ExitThreadCore()
        {
            panel.SaveState();
            tray.Visible = false;
            tray.Dispose();
            panel.Dispose();
            base.ExitThreadCore();
        }
    }

    static class Program
    {
        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main(string[] args)
        {
            if (args.Length >= 2 && args[0] == "hook") { Hook.Run(args[1]); return; }

            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;

            if (args.Length >= 1 && args[0] == "test")
            {
                // Diagnostico: imprime el resultado sin mostrar el token.
                var r = Data.FetchUsage();
                Console.WriteLine("error: " + (r.Error ?? "-"));
                if (r.FiveHour != null) Console.WriteLine("5h: " + r.FiveHour.Pct + " reset " + r.FiveHour.ResetsAt);
                if (r.Week != null) Console.WriteLine("semana: " + r.Week.Pct + " reset " + r.Week.ResetsAt);
                foreach (var s in Data.LoadSessions())
                    Console.WriteLine("sesion: " + s.State + " | " + s.Name);
                return;
            }

            if (args.Length >= 2 && args[0] == "icon")
            {
                // Diagnostico: guarda el icono para un porcentaje dado.
                double p = double.Parse(args[1], CultureInfo.InvariantCulture);
                using (var ic = TrayApp.MakeIcon(p)) using (var b = ic.ToBitmap()) b.Save(args[2]);
                return;
            }

            if (args.Length >= 2 && args[0] == "asks")
            {
                // Diagnostico: indica si el ultimo turno de un historial espera al usuario.
                Console.WriteLine(Hook.TurnAsksUser(args[1]));
                return;
            }

            if (args.Length >= 1 && args[0] == "refresh")
            {
                // Diagnostico: ejecuta la renovacion del token y muestra el resultado.
                var sw = System.Diagnostics.Stopwatch.StartNew();
                bool ok = Refresher.TryRefresh();
                Console.WriteLine("ok=" + ok + " ms=" + sw.ElapsedMilliseconds + " error=" + (Refresher.LastError ?? "-"));
                return;
            }

            if (args.Length >= 3 && args[0] == "badge")
            {
                // Diagnostico: guarda la insignia a un tamano dado.
                int s = int.Parse(args[1]);
                using (var b = new Bitmap(s, s))
                {
                    using (var g = Graphics.FromImage(b)) InfoPanel.DrawBadge(g, 0, 0, s);
                    b.Save(args[2]);
                }
                return;
            }

            bool created;
            using (var m = new Mutex(true, "Local\\ClaudeMiniWidget", out created))
            {
                if (!created) return;
                try { SetProcessDPIAware(); } catch { }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayApp());
            }
        }
    }
}
