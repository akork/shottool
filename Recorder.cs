// Recorder.cs — ПЕРЕНОСИМЫЙ модуль записи экрана через ffmpeg (ddagrab).
// Входит: выбор ffmpeg и кодека, командная строка ffmpeg, список мониторов, Job Object
// (ffmpeg умирает вместе с приложением), лимит времени и контроль места на диске,
// оформление файла и JSON с таймингами.
// Не входит: настройки и журнал приложения, всплывающие уведомления, перевод строк, папка
// данных — всё это задаёт приложение через статические поля ниже. От остального кода приложения
// модуль не зависит.
//
// Подключение в приложении:
//   Recorder.Log = delegate(string s) { ... };                        // журнал
//   Recorder.Notify = delegate(string text, bool important) { ... };  // всплывающее сообщение
//   Recorder.Translate = delegate(string ru) { ... };                 // перевод строк (необязательно)
//   Recorder.Options = delegate { return new RecorderSettings { ... }; }; // текущие настройки
//   Recorder.StateChanged += delegate { ... };                        // запись началась/остановилась
//   Recorder.Toggle();   // старт или стоп; есть также Start(), Stop(), IsRecording
//   Recorder.Warmup(); ForgetProbe(); StatusText(); RecordingsDir();
//   Recorder.DescribeFfmpeg(); DescribeEncoders();
//
// Зависимости — Win32 (P/Invoke ниже) и System.Windows.Forms (список мониторов);
// от остального кода приложения не зависит.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace Recording
{
    /// <summary>
    /// Запись экрана через ffmpeg (ddagrab). Командная строка и выбор кодека — в RecorderArgs (там же тесты).
    /// Старт и стоп идут под одной блокировкой; ffmpeg живёт в Job Object с KILL_ON_JOB_CLOSE
    /// (умрёт вместе с приложением, в том числе вместе с дочерним процессом за shim-оболочкой);
    /// неожиданный выход ffmpeg замечается по событию Exited. Аппаратный кодек, который не запустился,
    /// заменяется следующим (в конце концов x264), лимит времени и свободное место на диске проверяются раз в 5 секунд.
    /// </summary>
    public static class Recorder
    {

        // ---------- что задаёт приложение ----------

        /// <summary>Журнал: модуль пишет сюда технические строки (из любого потока).</summary>
        public static Action<string> Log = delegate { };

        /// <summary>Всплывающее сообщение: текст и признак «важное» (ошибка, показывать всегда).</summary>
        public static Action<string, bool> Notify = delegate { };

        /// <summary>Перевод строк интерфейса (русский ключ → язык приложения); null — русские строки как есть.</summary>
        public static Func<string, string> Translate = delegate(string s) { return s; };

        /// <summary>Текущие настройки записи (снимок настроек приложения); вызывается, когда модулю нужны настройки.</summary>
        public static Func<RecorderSettings> Options = delegate { return new RecorderSettings(); };

        /// <summary>Запись началась или закончилась. Вызывается из любого потока.</summary>
        public static event Action StateChanged;

        internal static void LogLine(string message)
        {
            Action<string> h = Log;
            if (h == null) return;
            try { h(message); }
            catch { }
        }

        static void UserNotify(string text, bool important)
        {
            Action<string, bool> h = Notify;
            if (h == null) return;
            try { h(text, important); }
            catch { }
        }

        internal static string T(string ru)
        {
            Func<string, string> t = Translate;
            return t == null ? ru : t(ru);
        }

        internal static string F(string ru, params object[] args)
        {
            return string.Format(T(ru), args);
        }

        static RecorderSettings CurrentOptions()
        {
            Func<RecorderSettings> f = Options;
            RecorderSettings s = null;
            if (f != null)
            {
                try { s = f(); }
                catch (Exception e) { LogLine("recorder: settings ERR " + e.Message); }
            }
            return s == null ? new RecorderSettings() : s;
        }

        static bool? elevated;

        static bool IsElevated()
        {
            if (!elevated.HasValue)
            {
                try
                {
                    elevated = new System.Security.Principal.WindowsPrincipal(
                        System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(
                        System.Security.Principal.WindowsBuiltInRole.Administrator);
                }
                catch { elevated = false; }
            }
            return elevated.Value;
        }
        /// <summary>Сколько после запуска ждём первого кадра: кодек, который не запускается, падает сразу.</summary>
        const int EarlyWindowMs = 2500;
        /// <summary>Сколько ждём после первого кадра, чтобы успеть заметить кодек, который не смог открыться.</summary>
        const int SettleMs = 400;

        static readonly object gate = new object();
        static Process proc;
        static bool stopping;   // идёт штатная остановка: Exited, поднятый WaitForExit на нашем потоке, игнорируем
        static IntPtr job;
        static string currentPath;
        static string outputPath;
        static string currentDir;
        static RecOptions currentOpts;
        static DateTime t0Local;
        static DateTime t1Local;
        static DateTime tFirstLocal;
        static int firstFrameSeen;
        static long startedMs;
        static System.Threading.Timer watchTimer;
        static int limitStopping;
        static bool diskWarned;

        // кодеки: список из ffmpeg запоминается для найденного ffmpeg; незапустившиеся — до перезапуска программы или «проверить заново»
        static readonly object probeGate = new object();
        static string probedFor;
        static List<string> probed;
        static readonly HashSet<string> failedEncoders = new HashSet<string>();
        static readonly Queue<string> errTail = new Queue<string>();


        public static bool IsRecording
        {
            get
            {
                Process p = proc;
                try { return p != null && !p.HasExited; }
                catch { return false; }
            }
        }

        /// <summary>Для строки состояния: идёт ли запись, сколько и чем; пустая строка, если записи нет.</summary>
        public static string StatusText()
        {
            RecOptions o = currentOpts;
            if (!IsRecording || o == null) return "";
            TimeSpan t = TimeSpan.FromMilliseconds(Math.Max(0, RecNative.NowMs() - startedMs));
            string time = ((int)t.TotalHours).ToString("00", CultureInfo.InvariantCulture) + ":" + t.Minutes.ToString("00", CultureInfo.InvariantCulture)
                + ":" + t.Seconds.ToString("00", CultureInfo.InvariantCulture);
            return F("идёт запись: {0}, {1} fps, {2}", time, o.Fps, RecorderArgs.EncoderTitle(o.Encoder));
        }

        /// <summary>Файл текущей или последней записи (до переименования — временное имя). Пусто, если файла нет.</summary>
        public static string OutputPath
        {
            get { return outputPath; }
        }

        /// <summary>F10: старт или стоп. Пока идёт старт или остановка (до 8 с), повторное нажатие игнорируется.</summary>
        public static void Toggle()
        {
            if (!Monitor.TryEnter(gate))
            {
                LogLine("recorder: busy, toggle ignored");
                return;
            }
            try
            {
                if (IsRecording) StopLocked(); else StartLocked();
            }
            finally { Monitor.Exit(gate); }
        }

        /// <summary>Старт записи (если она ещё не идёт).</summary>
        public static void Start()
        {
            if (!Monitor.TryEnter(gate))
            {
                LogLine("recorder: busy, start ignored");
                return;
            }
            try
            {
                if (!IsRecording) StartLocked();
            }
            finally { Monitor.Exit(gate); }
        }

        public static void Stop()
        {
            lock (gate) { StopLocked(); }
        }

        static string Iso(DateTime t)
        {
            return t.ToString("yyyy-MM-ddTHH:mm:ss.fffK", CultureInfo.InvariantCulture);
        }

        static void RaiseStateChanged()
        {
            Action h = StateChanged;
            if (h == null) return;
            try { h(); }
            catch (Exception e) { LogLine("recorder: state handler ERR " + e.Message); }
        }

        // ---------- выбор ffmpeg ----------

        /// <summary>
        /// Выбирает ffmpeg. Повышенный процесс не должен запускать exe из папки, куда пишет обычный
        /// пользователь (подмена файла дала бы запуск кода от администратора без UAC), поэтому:
        /// доверенные кандидаты (рядом с exe и путь из доверенного файла настроек приложения) берутся
        /// как есть, а путь из пользовательских настроек и PATH — только из системных папок.
        /// Не повышенный процесс (ручной запуск) берёт любой найденный ffmpeg.
        /// Чистая функция: проверки диска передаются снаружи (так её проверяют тесты).
        /// </summary>
        internal static string PickFfmpeg(IEnumerable<string> trustedCandidates, IEnumerable<string> userCandidates,
            IEnumerable<string> protectedRoots, bool elevated, Func<string, bool> exists, out string rejected)
        {
            rejected = null;
            foreach (string c in trustedCandidates)
            {
                if (!string.IsNullOrEmpty(c) && exists(c)) return c;
            }
            foreach (string c in userCandidates)
            {
                if (string.IsNullOrEmpty(c) || !exists(c)) continue;
                if (!elevated || IsUnderAny(c, protectedRoots)) return c;
                if (rejected == null) rejected = c;
            }
            return null;
        }

        /// <summary>Лежит ли файл внутри одной из папок (без учёта регистра, с нормализацией «..»).</summary>
        internal static bool IsUnderAny(string path, IEnumerable<string> roots)
        {
            string full;
            try { full = Path.GetFullPath(path); }
            catch { return false; }
            foreach (string root in roots)
            {
                if (string.IsNullOrEmpty(root)) continue;
                string prefix = root.TrimEnd('\\', '/') + "\\";
                if (full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        static string ResolveFfmpeg(out string rejected)
        {
            RecorderSettings cfg = CurrentOptions();
            var trusted = new List<string>();
            if (!string.IsNullOrEmpty(cfg.TrustedFfmpegPath)) trusted.Add(cfg.TrustedFfmpegPath);
            trusted.Add(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ffmpeg.exe"));

            var user = new List<string>();
            user.Add(cfg.FfmpegPath);
            string pathVar = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrEmpty(pathVar))
            {
                foreach (string entry in pathVar.Split(';'))
                {
                    string dir = entry.Trim().Trim('"');
                    if (dir.Length == 0) continue;
                    try { user.Add(Path.Combine(dir, "ffmpeg.exe")); }
                    catch { }
                }
            }

            var roots = new List<string>();
            roots.Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
            roots.Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
            roots.Add(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
            return PickFfmpeg(trusted, user, roots, IsElevated(), File.Exists, out rejected);
        }

        /// <summary>Что нашлось бы сейчас для записи (для отчёта диагностики): путь или причина отказа.</summary>
        internal static string DescribeFfmpeg()
        {
            string rejected;
            string ff = ResolveFfmpeg(out rejected);
            if (ff != null) return F("найден: {0}", ff);
            if (rejected != null)
                return F("НЕ используется: лежит в пользовательской папке, повышенному процессу его запускать нельзя ({0}). Положите ffmpeg.exe рядом с ShotTool.exe или укажите trusted_ffmpeg_path в recorder.txt", rejected);
            return T("не найден (ни в PATH, ни рядом с exe, ни в ffmpeg_path)");
        }

        // ---------- кодеки ----------

        /// <summary>
        /// Спрашивает у ffmpeg список кодеков («ffmpeg -encoders», не дольше 4 секунд) и запоминает его для этого ffmpeg.
        /// null — узнать не удалось (тогда пробуются все кодеки по очереди).
        /// </summary>
        static List<string> ProbeEncoders(string ffmpegPath)
        {
            lock (probeGate)
            {
                if (probed != null && string.Equals(probedFor, ffmpegPath, StringComparison.OrdinalIgnoreCase)) return probed;
                List<string> found;
                try
                {
                    ProcessStartInfo psi = new ProcessStartInfo(ffmpegPath, "-hide_banner -encoders");
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    psi.RedirectStandardOutput = true;
                    psi.RedirectStandardError = true;
                    StringBuilder output = new StringBuilder();
                    using (Process p = Process.Start(psi))
                    {
                        // обе трубы читаем асинхронно, иначе ffmpeg может зависнуть на заполненном буфере
                        p.OutputDataReceived += delegate(object sender, DataReceivedEventArgs ev)
                        {
                            if (ev.Data != null)
                            {
                                lock (output) { output.AppendLine(ev.Data); }
                            }
                        };
                        p.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs ev) { };
                        p.BeginOutputReadLine();
                        p.BeginErrorReadLine();
                        if (!p.WaitForExit(4000))
                        {
                            try { p.Kill(); }
                            catch { }
                            LogLine("recorder: ffmpeg -encoders did not finish in 4 s");
                            return null;
                        }
                        p.WaitForExit();
                    }
                    string text;
                    lock (output) { text = output.ToString(); }
                    found = RecorderArgs.ParseEncoders(text);
                }
                catch (Exception e)
                {
                    LogLine("recorder: encoder probe ERR " + e.Message);
                    return null;
                }
                probedFor = ffmpegPath;
                probed = found;
                LogLine("recorder: encoders in ffmpeg: " + (found.Count == 0 ? "none of x264/nvenc/qsv/amf" : string.Join(", ", found.ToArray())));
                return found;
            }
        }

        static string PickEncoder(RecorderSettings cfg, List<string> available)
        {
            lock (probeGate)
            {
                return RecorderArgs.Pick(cfg.Encoder, available, failedEncoders);
            }
        }

        /// <summary>Проверяет кодеки заранее (в фоне при запуске), чтобы первая запись не ждала.</summary>
        /// <summary>Проверяет кодеки заранее (в фоне при запуске), чтобы первая запись не ждала.</summary>
        public static void Warmup()
        {
            try
            {
                string rejected;
                string ff = ResolveFfmpeg(out rejected);
                if (ff == null) return;
                ProbeEncoders(ff);
            }
            catch (Exception e) { LogLine("recorder warmup ERR " + e.Message); }
        }

        /// <summary>Забывает список кодеков и все неудачи: следующая запись проверит всё заново (после обновления драйвера или ffmpeg).</summary>
        public static void ForgetProbe()
        {
            lock (probeGate)
            {
                probed = null;
                probedFor = null;
                failedEncoders.Clear();
            }
            LogLine("recorder: encoder cache cleared");
        }

        /// <summary>Что известно о кодеках (для отчёта): без запуска ffmpeg, только то, что уже проверено.</summary>
        internal static string DescribeEncoders()
        {
            RecorderSettings cfg = CurrentOptions();
            lock (probeGate)
            {
                string avail = probed == null ? T("ещё не проверялись") : (probed.Count == 0 ? "-" : string.Join(", ", probed.ToArray()));
                string failed = failedEncoders.Count == 0 ? "-" : string.Join(", ", new List<string>(failedEncoders).ToArray());
                string pick = RecorderArgs.Pick(cfg.Encoder, probed, failedEncoders);
                return F("настройка {0}; в ffmpeg: {1}; не запустились: {2}; будет выбран: {3}", cfg.Encoder, avail, failed, pick);
            }
        }

        // ---------- Job Object ----------

        static void EnsureJob()
        {
            if (job != IntPtr.Zero) return;
            IntPtr h = RecNative.CreateJobObjectW(IntPtr.Zero, null);
            if (h == IntPtr.Zero)
            {
                LogLine("recorder: CreateJobObject failed, err=" + Marshal.GetLastWin32Error());
                return;
            }
            var info = new RecNative.JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags = RecNative.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            int size = Marshal.SizeOf(typeof(RecNative.JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, buffer, false);
                if (!RecNative.SetInformationJobObject(h, RecNative.JobObjectExtendedLimitInformation, buffer, (uint)size))
                {
                    LogLine("recorder: SetInformationJobObject failed, err=" + Marshal.GetLastWin32Error());
                    RecNative.CloseHandle(h);
                    return;
                }
            }
            finally { Marshal.FreeHGlobal(buffer); }
            job = h;
        }

        static void AttachToJob(Process p)
        {
            try
            {
                EnsureJob();
                if (job == IntPtr.Zero) return;
                if (!RecNative.AssignProcessToJobObject(job, p.Handle))
                    LogLine("recorder: AssignProcessToJobObject failed, err=" + Marshal.GetLastWin32Error());
            }
            catch (Exception e) { LogLine("recorder: job ERR " + e.Message); }
        }

        /// <summary>Убивает ffmpeg вместе с дочерними процессами (за shim-оболочкой scoop их два).</summary>
        static void KillTree(Process p)
        {
            try
            {
                if (job != IntPtr.Zero && RecNative.TerminateJobObject(job, 1))
                {
                    // После TerminateJobObject это задание больше не используем: следующая запись создаст новое.
                    IntPtr old = job;
                    job = IntPtr.Zero;
                    RecNative.CloseHandle(old);
                    p.WaitForExit(2000);
                    return;
                }
            }
            catch { }
            try { p.Kill(); p.WaitForExit(2000); }
            catch { }
        }

        // ---------- старт ----------

        /// <summary>Папка для записей: Dir из настроек, а если она не годится — DefaultDir (по умолчанию «Видео\Recorder»).</summary>
        static string ResolveDir(RecorderSettings cfg)
        {
            string fallback = cfg.DefaultDir;
            if (string.IsNullOrEmpty(fallback))
                fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Recorder");
            string dir = cfg.Dir;
            if (!string.IsNullOrEmpty(dir))
            {
                try
                {
                    if (!Path.IsPathRooted(dir)) throw new ArgumentException("not an absolute path");
                    Directory.CreateDirectory(dir);
                    return dir;
                }
                catch (Exception e)
                {
                    LogLine("recorder: dir '" + dir + "' is not usable (" + e.Message + "), using " + fallback);
                }
            }
            Directory.CreateDirectory(fallback);
            return fallback;
        }

        /// <summary>Папка, куда сейчас пишутся записи (для пункта меню «Открыть папку записей»); создаётся, если её нет.</summary>
        public static string RecordingsDir()
        {
            return ResolveDir(CurrentOptions());
        }

        /// <summary>Параметры записи из настроек: монитор, частота, область. Кодек и пути заполняются позже.</summary>
        static RecOptions BuildOptions(RecorderSettings cfg)
        {
            RecOptions o = new RecOptions();
            o.Fragmented = cfg.Fragmented;
            o.Monitor = Math.Max(0, cfg.Monitor);
            MonitorInfo m = Monitors.Find(o.Monitor);
            if (m != null && m.Index != o.Monitor)
            {
                LogLine("recorder: monitor " + o.Monitor + " not found, recording monitor " + m.Index);
                o.Monitor = m.Index;
            }
            o.Fps = RecorderArgs.ResolveFps(cfg.Fps, m == null ? 0 : m.Hz);
            int x, y, w, h;
            if (RecorderArgs.TryParseArea(cfg.Area, out x, out y, out w, out h))
            {
                o.HasArea = true;
                o.AreaX = x;
                o.AreaY = y;
                o.AreaW = w;
                o.AreaH = h;
            }
            else if (!string.IsNullOrEmpty(cfg.Area)) LogLine("recorder: rec_area '" + cfg.Area + "' is invalid, recording the whole screen");
            return o;
        }

        static void StartLocked()
        {
            try
            {
                if (proc != null) FinalizeLocked(true);   // прошлая запись оборвалась, а Exited ещё не обработан
                outputPath = "";

                string rejected;
                string ff = ResolveFfmpeg(out rejected);
                if (ff == null)
                {
                    if (rejected != null)
                    {
                        LogLine("recorder: ffmpeg refused, not in a protected folder: " + rejected
                            + " (put ffmpeg.exe next to ShotTool.exe or set trusted_ffmpeg_path in recorder.txt)");
                        UserNotify(T("ffmpeg лежит в пользовательской папке, повышенному процессу его запускать нельзя. См. журнал"), true);
                    }
                    else
                    {
                        LogLine("recorder: ffmpeg not found (PATH, ffmpeg.exe next to the exe, ffmpeg_path)");
                        UserNotify(T("ffmpeg не найден: добавьте его в PATH или положите рядом с exe"), true);
                    }
                    return;
                }

                RecorderSettings cfg = CurrentOptions();
                currentDir = ResolveDir(cfg);
                List<string> available = ProbeEncoders(ff);
                RecOptions o = BuildOptions(cfg);
                string encoder = PickEncoder(cfg, available);
                List<string> blamed = new List<string>();
                string failure = null;
                for (int attempt = 0; attempt < 5; attempt++)
                {
                    o.Encoder = encoder;
                    if (TryStart(ff, o, out failure))
                    {
                        Announce(ff, o);
                        return;
                    }
                    if (!RecorderArgs.IsHardware(encoder)) break;
                    // аппаратный кодек не запустился: запоминаем и пробуем следующий (в конце x264)
                    lock (probeGate) { failedEncoders.Add(encoder); }
                    blamed.Add(encoder);
                    string next = PickEncoder(cfg, available);
                    LogLine("recorder: encoder " + encoder + " did not start, trying " + next);
                    encoder = next;
                }
                // Не запустилось и последнее: виноват, скорее всего, не кодек (например, нельзя снять экран), так что
                // аппаратные кодеки, на которые мы грешили, возвращаем в строй.
                lock (probeGate)
                {
                    foreach (string b in blamed) failedEncoders.Remove(b);
                }
                string reason = string.IsNullOrEmpty(failure) ? T("ffmpeg завершился без сообщений") : failure;
                UserNotify(F("Запись не запустилась: {0}", reason), true);
            }
            catch (Exception e) { LogLine("recorder ERR " + e.Message); }
        }

        /// <summary>
        /// Одна попытка запуска ffmpeg с заданными параметрами. Успех — процесс жив и через 2,5 секунды (или раньше,
        /// как только пришёл первый кадр). Неудача — процесс завершился сразу: причина в failure.
        /// </summary>
        static bool TryStart(string ff, RecOptions o, out string failure)
        {
            failure = null;
            lock (errTail) { errTail.Clear(); }
            t0Local = DateTime.Now;
            tFirstLocal = DateTime.MinValue;
            Interlocked.Exchange(ref firstFrameSeen, 0);
            currentPath = Path.Combine(currentDir, "rec-" + t0Local.ToString("yyyy-MM-dd_HH-mm-ss") + ".mp4");
            outputPath = currentPath;
            o.CreationTime = Iso(t0Local);
            o.OutputPath = currentPath;

            ProcessStartInfo psi = new ProcessStartInfo(ff);
            psi.Arguments = RecorderArgs.Build(o);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardInput = true;
            psi.RedirectStandardError = true;
            Process p = Process.Start(psi);
            t1Local = DateTime.Now;
            startedMs = RecNative.NowMs();
            AttachToJob(p);
            currentOpts = o;
            proc = p;   // OnExited берёт gate, поэтому увидит proc уже заполненным
            p.ErrorDataReceived += OnErrorLine;
            p.Exited += OnExited;          // подписка раньше EnableRaisingEvents: быстрый выход ffmpeg не потеряется
            p.EnableRaisingEvents = true;
            p.BeginErrorReadLine();

            long until = RecNative.NowMs() + EarlyWindowMs;
            bool firstSeen = false;
            while (RecNative.NowMs() < until)
            {
                if (Thread.VolatileRead(ref firstFrameSeen) != 0 && !firstSeen)
                {
                    // Кадр пошёл через фильтр, но кодировщик открывается уже после него: если он
                    // не может открыться (например, h264_nvenc без nvcuda.dll), ffmpeg упадёт
                    // через десятки миллисекунд. Даём ему дооткрыться и только потом считаем запуск
                    // удачным — иначе такой кодек не попадёт в список неработающих и не будет
                    // заменён следующим (qsv/x264).
                    firstSeen = true;
                    until = Math.Min(until, RecNative.NowMs() + SettleMs);
                }
                bool exited;
                try { exited = p.HasExited; }
                catch { exited = true; }
                if (exited)
                {
                    try { p.WaitForExit(1500); }   // дочитать stderr
                    catch { }
                    int code = -1;
                    try { code = p.ExitCode; }
                    catch { }
                    failure = LastErrorLine();
                    LogLine("recorder: ffmpeg exited right after start, code " + code + ", encoder " + o.Encoder + ": " + failure);
                    // отвязываем, чтобы запоздалый Exited не принял эту попытку за запись
                    p.ErrorDataReceived -= OnErrorLine;
                    p.Exited -= OnExited;
                    proc = null;
                    currentOpts = null;
                    try { p.Dispose(); }
                    catch { }
                    try
                    {
                        if (File.Exists(currentPath)) File.Delete(currentPath);
                    }
                    catch { }
                    return false;
                }
                Thread.Sleep(40);
            }
            return true;
        }

        static void Announce(string ff, RecOptions o)
        {
            LogLine("recording started: " + currentPath + " (ffmpeg: " + ff + ", encoder " + o.Encoder + ", " + o.Fps + " fps, monitor " + o.Monitor
                + (o.HasArea ? ", area " + RecorderArgs.FormatArea(o.AreaX, o.AreaY, o.AreaW, o.AreaH) : "") + ")");
            LogLine("timing: request=" + Iso(t0Local) + " ffmpeg=" + Iso(t1Local) + " start-latency=" + (int)(t1Local - t0Local).TotalMilliseconds + "ms");
            UserNotify(F("Запись начата ({0} fps, {1})", o.Fps, RecorderArgs.EncoderTitle(o.Encoder)), false);
            Interlocked.Exchange(ref limitStopping, 0);
            diskWarned = false;
            StartWatch();
            RaiseStateChanged();
        }

        static string LastErrorLine()
        {
            lock (errTail)
            {
                string last = "";
                foreach (string l in errTail)
                {
                    if (l.Trim().Length > 0) last = l.Trim();
                }
                return last.Length > 200 ? last.Substring(0, 200) : last;
            }
        }

        static void OnErrorLine(object sender, DataReceivedEventArgs ev)
        {
            string line = ev.Data;
            if (line == null) return;
            // Строка «config in time_base…» тоже содержит «showinfo» и печатается ещё до открытия
            // кодировщика, поэтому кадром считаем только строку кадра («… n:   0 pts: …»).
            if (line.IndexOf("showinfo", StringComparison.Ordinal) >= 0
                && line.IndexOf(" n:", StringComparison.Ordinal) >= 0)
            {
                if (Interlocked.CompareExchange(ref firstFrameSeen, 1, 0) == 0)
                {
                    tFirstLocal = DateTime.Now;
                    LogLine("timing: first frame at " + Iso(tFirstLocal) + " (+" + (int)(tFirstLocal - t1Local).TotalMilliseconds + "ms after ffmpeg start)");
                }
                return;
            }
            lock (errTail)
            {
                errTail.Enqueue(line);
                while (errTail.Count > 12) errTail.Dequeue();
            }
            LogLine("ffmpeg: " + line);
        }

        /// <summary>ffmpeg завершился сам (сбой, закрыли окно, кончилось место): оформляем запись и сообщаем.</summary>
        static void OnExited(object sender, EventArgs e)
        {
            try
            {
                // Блокироваться здесь нельзя: запуск/остановка (StartLocked/StopLocked) держат gate и сами
                // разбираются с неудачным запуском; а вызов p.Dispose() в этот момент может ждать этот
                // колбэк (у Process свои блокировки), получается вечный дедлок — «запись занята».
                if (!Monitor.TryEnter(gate, 200)) return;
                try
                {
                    // WaitForExit(таймаут) может поднять Exited прямо на потоке остановки: тогда её оформит StopLocked.
                    if (stopping || !object.ReferenceEquals(sender, proc)) return;
                    LogLine("recorder: ffmpeg exited unexpectedly");
                    FinalizeLocked(true);
                }
                finally { Monitor.Exit(gate); }
            }
            catch (Exception ex) { LogLine("recorder exited ERR " + ex.Message); }
        }

        // ---------- лимит времени и место на диске ----------

        static void StartWatch()
        {
            StopWatch();
            watchTimer = new System.Threading.Timer(Watch, null, 5000, 5000);
        }

        static void StopWatch()
        {
            System.Threading.Timer t = watchTimer;
            watchTimer = null;
            if (t != null)
            {
                try { t.Dispose(); }
                catch { }
            }
        }

        /// <summary>Раз в 5 секунд: не вышел ли лимит времени, хватает ли места на диске.</summary>
        static void Watch(object state)
        {
            try
            {
                if (!IsRecording) return;
                RecorderSettings cfg = CurrentOptions();
                if (RecorderArgs.LimitReached(RecNative.NowMs() - startedMs, cfg.LimitMin))
                {
                    if (Interlocked.Exchange(ref limitStopping, 1) != 0) return;
                    LogLine("recorder: time limit reached (" + cfg.LimitMin + " min), stopping");
                    UserNotify(F("Запись остановлена: достигнут лимит {0} мин", cfg.LimitMin), true);
                    Stop();
                    return;
                }
                string dir = currentDir;
                if (string.IsNullOrEmpty(dir)) return;
                ulong freeToCaller, total, totalFree;
                if (!RecNative.GetDiskFreeSpaceExW(dir, out freeToCaller, out total, out totalFree)) return;
                long freeMb = (long)(freeToCaller / (1024UL * 1024UL));
                int disk = RecorderArgs.DiskState(freeMb, cfg.WarnMb, cfg.StopMb);
                if (disk == 2)
                {
                    if (Interlocked.Exchange(ref limitStopping, 1) != 0) return;
                    LogLine("recorder: disk space is out (" + freeMb + " MB free), stopping");
                    UserNotify(F("Запись остановлена: на диске осталось {0} МБ", freeMb), true);
                    Stop();
                }
                else if (disk == 1 && !diskWarned)
                {
                    diskWarned = true;
                    LogLine("recorder: low disk space (" + freeMb + " MB free)");
                    UserNotify(F("Мало места на диске для записи: {0} МБ", freeMb), true);
                }
            }
            catch (Exception e) { LogLine("recorder watch ERR " + e.Message); }
        }

        // ---------- стоп ----------

        static void StopLocked()
        {
            Process p = proc;
            if (p == null) return;
            stopping = true;
            try
            {
                if (!p.HasExited)
                {
                    try { p.StandardInput.WriteLine("q"); p.StandardInput.Flush(); }
                    catch { }
                    if (!p.WaitForExit(8000))
                    {
                        LogLine("recorder: ffmpeg did not stop in 8 s, killing");
                        KillTree(p);
                    }
                }
            }
            catch (Exception e) { LogLine("recorder stop ERR " + e.Message); }
            FinalizeLocked(false);
        }

        /// <summary>Переименование файла, запись JSON с таймингами и уведомление. Вызывать под gate.</summary>
        static void FinalizeLocked(bool unexpected)
        {
            Process p = proc;
            RecOptions o = currentOpts;
            proc = null;
            stopping = false;
            StopWatch();
            try
            {
                int exitCode = -1;
                try { if (p != null && p.HasExited) exitCode = p.ExitCode; }
                catch { }
                if (!File.Exists(currentPath))
                {
                    outputPath = "";
                    LogLine("recorder: no output file " + currentPath + ", ffmpeg exit code " + exitCode);
                    UserNotify(T("Запись не получилась: файл не создан (см. журнал)"), true);
                    return;
                }
                DateTime tStop = DateTime.Now;
                // Итоговое имя: точное время первого кадра, чтобы его было видно без открытия файлов.
                string finalPath = currentPath;
                DateTime nameTime = tFirstLocal != DateTime.MinValue ? tFirstLocal : t1Local;
                try
                {
                    if (File.Exists(currentPath))
                    {
                        string dir = Path.GetDirectoryName(currentPath);
                        string baseName = "rec-" + nameTime.ToString("yyyy-MM-dd_HH-mm-ss.fff");
                        string candidate = Path.Combine(dir, baseName + ".mp4");
                        int n = 2;
                        while (File.Exists(candidate)) { candidate = Path.Combine(dir, baseName + "_" + n + ".mp4"); n++; }
                        File.Move(currentPath, candidate);
                        finalPath = candidate;
                    }
                }
                catch (Exception ex) { LogLine("recorder rename ERR " + ex.Message); }
                outputPath = File.Exists(finalPath) ? finalPath : "";
                long size = 0;
                try { if (File.Exists(finalPath)) size = new FileInfo(finalPath).Length; } catch { }
                int fps = o == null ? 120 : o.Fps;
                string encoder = o == null ? "x264" : o.Encoder;
                string firstFrame = tFirstLocal == DateTime.MinValue ? "null" : "\"" + Iso(tFirstLocal) + "\"";
                string firstOffset = tFirstLocal == DateTime.MinValue ? "null" : ((int)(tFirstLocal - t1Local).TotalMilliseconds).ToString(CultureInfo.InvariantCulture);
                string dur = ((tStop - t1Local).TotalSeconds).ToString("0.000", CultureInfo.InvariantCulture);
                var sb = new StringBuilder();
                sb.AppendLine("{");
                sb.AppendLine("  \"file\": \"" + finalPath.Replace("\\", "\\\\") + "\",");
                sb.AppendLine("  \"recorded_at_local\": \"" + Iso(t0Local) + "\",");
                sb.AppendLine("  \"recorded_at_utc\": \"" + Iso(t0Local.ToUniversalTime()) + "\",");
                sb.AppendLine("  \"ffmpeg_started_local\": \"" + Iso(t1Local) + "\",");
                sb.AppendLine("  \"ffmpeg_start_latency_ms\": " + (int)(t1Local - t0Local).TotalMilliseconds + ",");
                sb.AppendLine("  \"first_frame_local\": " + firstFrame + ",");
                sb.AppendLine("  \"first_frame_offset_ms\": " + firstOffset + ",");
                sb.AppendLine("  \"first_frame_note\": \"first frame detected via ffmpeg showinfo (n:0); frame N time = first_frame_local + N/" + fps + " s\",");
                sb.AppendLine("  \"stopped_local\": \"" + Iso(tStop) + "\",");
                sb.AppendLine("  \"duration_sec\": " + dur + ",");
                sb.AppendLine("  \"fps\": " + fps + ",");
                sb.AppendLine("  \"encoder\": \"" + encoder + "\",");
                sb.AppendLine("  \"monitor\": " + (o == null ? 0 : o.Monitor) + ",");
                sb.AppendLine("  \"area\": " + (o != null && o.HasArea ? "\"" + RecorderArgs.FormatArea(o.AreaX, o.AreaY, o.AreaW, o.AreaH) + "\"" : "null") + ",");
                sb.AppendLine("  \"stopped_unexpectedly\": " + (unexpected ? "true" : "false") + ",");
                sb.AppendLine("  \"bytes\": " + size);
                sb.AppendLine("}");
                string meta = Path.ChangeExtension(finalPath, ".json");
                File.WriteAllText(meta, sb.ToString());
                LogLine("recording stopped: " + finalPath + " (" + size + " bytes, ffmpeg exit code " + exitCode + ")");
                LogLine("timing: first_frame=" + (tFirstLocal == DateTime.MinValue ? "unknown" : Iso(tFirstLocal)) + " stopped=" + Iso(tStop) + " meta=" + meta);
                if (unexpected) UserNotify(F("Запись оборвалась (ffmpeg завершился сам): {0}", Path.GetFileName(finalPath)), true);
                else UserNotify(F("Запись сохранена: {0}", Path.GetFileName(finalPath)), false);
            }
            catch (Exception e) { LogLine("recorder stop ERR " + e.Message); }
            finally
            {
                try { if (p != null) p.Dispose(); }
                catch { }
                RaiseStateChanged();
            }
        }
    }

    /// <summary>Настройки записи (снимок настроек приложения); поля читаются модулем через Recorder.Options.</summary>
    public sealed class RecorderSettings
    {
        /// <summary>Кодек: auto | x264 | nvenc | qsv | amf.</summary>
        public string Encoder = "auto";
        /// <summary>Кадров в секунду; 0 — по частоте монитора.</summary>
        public int Fps = 120;
        /// <summary>Номер монитора (output_idx ddagrab), 0 — основной.</summary>
        public int Monitor = 0;
        /// <summary>Область записи "x,y,w,h"; пусто — весь экран.</summary>
        public string Area = "";
        /// <summary>Папка записей; пусто — DefaultDir.</summary>
        public string Dir = "";
        /// <summary>Папка записей, если Dir пуст или не годится; пусто — «Видео\Recorder».</summary>
        public string DefaultDir = "";
        /// <summary>Фрагментированный MP4 (файл проигрывается, даже если запись оборвалась).</summary>
        public bool Fragmented = true;
        /// <summary>Остановить запись через N минут; 0 — без лимита.</summary>
        public int LimitMin = 0;
        /// <summary>Предупредить, если на диске меньше N МБ; 0 — выключено.</summary>
        public int WarnMb = 0;
        /// <summary>Остановить, если на диске меньше N МБ; 0 — выключено.</summary>
        public int StopMb = 0;
        /// <summary>Путь к ffmpeg из настроек приложения (в повышенном процессе — только из защищённых папок).</summary>
        public string FfmpegPath = "";
        /// <summary>Путь к ffmpeg из доверенного файла приложения рядом с exe (необязательно).</summary>
        public string TrustedFfmpegPath = "";
    }

    /// <summary>Параметры одной записи экрана.</summary>
    public sealed class RecOptions
    {
        /// <summary>Ключ кодека: x264, nvenc, qsv или amf.</summary>
        public string Encoder = "x264";
        public int Fps = 120;
        /// <summary>Номер выхода для ddagrab (output_idx); 0 — первый.</summary>
        public int Monitor;
        public bool HasArea;
        public int AreaX;
        public int AreaY;
        public int AreaW;
        public int AreaH;
        public bool Fragmented = true;
        public string CreationTime = "";
        public string OutputPath = "";
    }

    /// <summary>
    /// Чистая логика записи экрана: командная строка ffmpeg, выбор кодека, частота кадров, область, пороги диска.
    /// Для настроек по умолчанию (x264, 120 кадров/с, первый монитор, весь экран) строка совпадает с той,
    /// что строил ScreenRecorder до версии 1.5.0.
    /// </summary>
    public static class RecorderArgs
    {
        public const int MinFps = 5;
        public const int MaxFps = 240;
        public const int MinArea = 16;

        /// <summary>Допустимые значения настройки rec_encoder.</summary>
        public static readonly string[] EncoderKeys = { "auto", "x264", "nvenc", "qsv", "amf" };

        /// <summary>Порядок перебора, когда кодек выбирается автоматически (x264 — запасной вариант).</summary>
        static readonly string[] autoOrder = { "nvenc", "amf", "qsv" };

        /// <summary>Командная строка ffmpeg целиком (кроме пути к самому ffmpeg).</summary>
        public static string Build(RecOptions o)
        {
            bool hw = IsHardware(o.Encoder);
            var sb = new StringBuilder();
            sb.Append("-hide_banner -loglevel info -y -init_hw_device d3d11va=d3d -f lavfi -i \"ddagrab=framerate=");
            sb.Append(o.Fps.ToString(CultureInfo.InvariantCulture));
            if (o.Monitor > 0) sb.Append(":output_idx=").Append(o.Monitor.ToString(CultureInfo.InvariantCulture));
            if (o.HasArea)
            {
                sb.Append(":offset_x=").Append(o.AreaX.ToString(CultureInfo.InvariantCulture));
                sb.Append(":offset_y=").Append(o.AreaY.ToString(CultureInfo.InvariantCulture));
                sb.Append(":video_size=").Append(o.AreaW.ToString(CultureInfo.InvariantCulture));
                sb.Append('x').Append(o.AreaH.ToString(CultureInfo.InvariantCulture));
            }
            sb.Append("\" ");
            sb.Append("-vf \"hwdownload,format=bgra,showinfo");
            if (hw) sb.Append(",format=nv12");
            sb.Append("\" ");
            sb.Append(EncoderArgs(o.Encoder));
            sb.Append(" -fps_mode cfr -r ").Append(o.Fps.ToString(CultureInfo.InvariantCulture));
            sb.Append(" -metadata creation_time=\"").Append(o.CreationTime).Append('"');
            if (o.Fragmented) sb.Append(" -movflags +frag_keyframe+empty_moov+default_base_moof");
            sb.Append(" \"").Append(o.OutputPath).Append('"');
            return sb.ToString();
        }

        public static bool IsHardware(string encoder)
        {
            return encoder == "nvenc" || encoder == "qsv" || encoder == "amf";
        }

        /// <summary>Часть командной строки с кодеком. Неизвестный ключ означает x264.</summary>
        public static string EncoderArgs(string encoder)
        {
            switch (encoder)
            {
                case "nvenc": return "-c:v h264_nvenc -preset p1 -tune ll -rc vbr -cq 21 -b:v 0";
                case "qsv": return "-c:v h264_qsv -preset veryfast -global_quality 21";
                case "amf": return "-c:v h264_amf -quality speed -rc cqp -qp_i 22 -qp_p 22";
            }
            return "-c:v libx264 -preset ultrafast -crf 20 -pix_fmt yuv420p";
        }

        /// <summary>Понятное название кодека для сообщений и журнала.</summary>
        public static string EncoderTitle(string encoder)
        {
            switch (encoder)
            {
                case "nvenc": return "NVIDIA NVENC (h264_nvenc)";
                case "qsv": return "Intel Quick Sync (h264_qsv)";
                case "amf": return "AMD AMF (h264_amf)";
            }
            return "x264 (libx264)";
        }

        /// <summary>
        /// Разбирает вывод «ffmpeg -encoders» и возвращает ключи найденных видеокодеров H.264 из набора
        /// x264, nvenc, qsv, amf. В списке ffmpeg кодек есть, даже если подходящего железа нет:
        /// это лишь предварительный отбор, окончательно решает пробный запуск.
        /// </summary>
        public static List<string> ParseEncoders(string output)
        {
            var found = new List<string>();
            if (string.IsNullOrEmpty(output)) return found;
            string[] lines = output.Split('\n');
            foreach (string raw in lines)
            {
                string[] tok = raw.Trim().Split(new char[] { ' ', '\t', '\r' }, StringSplitOptions.RemoveEmptyEntries);
                if (tok.Length < 2 || tok[0].Length < 2 || tok[0][0] != 'V') continue;
                string key = null;
                if (tok[1] == "libx264") key = "x264";
                else if (tok[1] == "h264_nvenc") key = "nvenc";
                else if (tok[1] == "h264_qsv") key = "qsv";
                else if (tok[1] == "h264_amf") key = "amf";
                if (key != null && !found.Contains(key)) found.Add(key);
            }
            return found;
        }

        /// <summary>
        /// Какой кодек использовать. Явный выбор берётся как есть, если он есть в ffmpeg и не подводил
        /// в этом запуске программы; «auto» перебирает NVENC, AMF, QSV и в крайнем случае берёт x264.
        /// available — результат ParseEncoders (null — список неизвестен, тогда пробуются все),
        /// failed — кодеки, которые уже не запустились.
        /// </summary>
        public static string Pick(string setting, ICollection<string> available, ICollection<string> failed)
        {
            string s = string.IsNullOrEmpty(setting) ? "auto" : setting.Trim().ToLowerInvariant();
            if (s == "x264") return "x264";
            if (s == "nvenc" || s == "qsv" || s == "amf")
                return Usable(s, available, failed) ? s : "x264";
            foreach (string k in autoOrder)
            {
                if (Usable(k, available, failed)) return k;
            }
            return "x264";
        }

        static bool Usable(string key, ICollection<string> available, ICollection<string> failed)
        {
            if (failed != null && failed.Contains(key)) return false;
            if (available != null && !available.Contains(key)) return false;
            return true;
        }

        /// <summary>
        /// Частота кадров: положительное значение настройки (в пределах 5..240) или, при 0,
        /// частота обновления монитора (если она неизвестна или нелепа — 60).
        /// </summary>
        public static int ResolveFps(int setting, int monitorHz)
        {
            if (setting > 0) return Math.Max(MinFps, Math.Min(MaxFps, setting));
            if (monitorHz >= 24 && monitorHz <= 360) return Math.Min(MaxFps, monitorHz);
            return 60;
        }

        /// <summary>
        /// Область записи «x,y,w,h» (пиксели относительно выбранного монитора). Ширина и высота
        /// округляются вниз до чётных: кодеки с цветом 4:2:0 нечётных размеров не принимают.
        /// Пустая строка — весь экран (возвращает false).
        /// </summary>
        public static bool TryParseArea(string text, out int x, out int y, out int w, out int h)
        {
            x = 0;
            y = 0;
            w = 0;
            h = 0;
            if (string.IsNullOrEmpty(text)) return false;
            string[] p = text.Split(new char[] { ',', ';' });
            if (p.Length != 4) return false;
            int a, b, c, d;
            NumberStyles ns = NumberStyles.Integer;
            if (!int.TryParse(p[0].Trim(), ns, CultureInfo.InvariantCulture, out a)) return false;
            if (!int.TryParse(p[1].Trim(), ns, CultureInfo.InvariantCulture, out b)) return false;
            if (!int.TryParse(p[2].Trim(), ns, CultureInfo.InvariantCulture, out c)) return false;
            if (!int.TryParse(p[3].Trim(), ns, CultureInfo.InvariantCulture, out d)) return false;
            if (a < 0 || b < 0 || a > 32767 || b > 32767) return false;
            c = c & ~1;
            d = d & ~1;
            if (c < MinArea || d < MinArea || c > 16384 || d > 16384) return false;
            x = a;
            y = b;
            w = c;
            h = d;
            return true;
        }

        public static string FormatArea(int x, int y, int w, int h)
        {
            return x.ToString(CultureInfo.InvariantCulture) + "," + y.ToString(CultureInfo.InvariantCulture) + ","
                + w.ToString(CultureInfo.InvariantCulture) + "," + h.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>Состояние диска: 0 — места хватает, 1 — пора предупредить, 2 — пора остановить запись. Порог 0 выключает проверку.</summary>
        public static int DiskState(long freeMb, int warnMb, int stopMb)
        {
            if (stopMb > 0 && freeMb < stopMb) return 2;
            if (warnMb > 0 && freeMb < warnMb) return 1;
            return 0;
        }

        /// <summary>Истёк ли лимит длительности записи (0 минут — без лимита).</summary>
        public static bool LimitReached(long elapsedMs, int limitMinutes)
        {
            return limitMinutes > 0 && elapsedMs >= (long)limitMinutes * 60000L;
        }
    }

    /// <summary>Один монитор для выбора при записи экрана.</summary>
    public sealed class MonitorInfo
    {
        /// <summary>Номер для output_idx в ddagrab: основной монитор — 0, остальные по порядку Windows.</summary>
        public int Index;
        public string Device = "";
        public int X;
        public int Y;
        public int Width;
        public int Height;
        public bool Primary;
        /// <summary>Частота обновления в герцах; 0 — неизвестна.</summary>
        public int Hz;

        public string Title
        {
            get
            {
                string s = (Index + 1) + ": " + Width + "x" + Height;
                if (Hz > 0) s += ", " + Hz + " " + Recorder.T("Гц");
                if (Primary) s += " (" + Recorder.T("основной") + ")";
                return s;
            }
        }
    }

    /// <summary>
    /// Мониторы и их частота обновления. Порядок: основной первым, дальше как в Windows. С номерами выходов DXGI,
    /// которые считает ddagrab, он обычно совпадает, но Windows это не гарантирует: если записался не тот монитор,
    /// поменяйте rec_monitor.
    /// </summary>
    public static class Monitors
    {
        public static List<MonitorInfo> List()
        {
            List<MonitorInfo> list = new List<MonitorInfo>();
            try
            {
                Screen[] all = Screen.AllScreens;
                for (int i = 0; i < all.Length; i++)
                {
                    MonitorInfo m = new MonitorInfo();
                    m.Device = all[i].DeviceName;
                    m.X = all[i].Bounds.X;
                    m.Y = all[i].Bounds.Y;
                    m.Width = all[i].Bounds.Width;
                    m.Height = all[i].Bounds.Height;
                    m.Primary = all[i].Primary;
                    m.Hz = RefreshRate(m.Device);
                    if (m.Primary) list.Insert(0, m);
                    else list.Add(m);
                }
            }
            catch (Exception e) { Recorder.LogLine("monitors ERR " + e.Message); }
            for (int i = 0; i < list.Count; i++) list[i].Index = i;
            return list;
        }

        /// <summary>Частота обновления монитора по имени устройства (\\.\DISPLAY1); 0 — неизвестна.</summary>
        public static int RefreshRate(string device)
        {
            if (string.IsNullOrEmpty(device)) return 0;
            IntPtr dc = IntPtr.Zero;
            try
            {
                dc = RecNative.CreateDCW("DISPLAY", device, null, IntPtr.Zero);
                if (dc == IntPtr.Zero) return 0;
                int hz = RecNative.GetDeviceCaps(dc, 116); // VREFRESH
                return hz > 1 ? hz : 0;
            }
            catch { return 0; }
            finally
            {
                if (dc != IntPtr.Zero) RecNative.DeleteDC(dc);
            }
        }

        /// <summary>Монитор по номеру; если такого нет (монитор отключили) — основной. null, если список получить не удалось.</summary>
        public static MonitorInfo Find(int index)
        {
            List<MonitorInfo> list = List();
            if (list.Count == 0) return null;
            if (index >= 0 && index < list.Count) return list[index];
            return list[0];
        }
    }

    /// <summary>Win32-вызовы, нужные записи: Job Object, свободное место на диске, частота монитора.</summary>
    internal static class RecNative
    {
        public const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;
        public const int JobObjectExtendedLimitInformation = 9;

        [StructLayout(LayoutKind.Sequential)]
        public struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateJobObjectW(IntPtr attributes, string name);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint infoLength);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool TerminateJobObject(IntPtr job, uint exitCode);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool GetDiskFreeSpaceExW(string directory, out ulong freeToCaller, out ulong total, out ulong totalFree);

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr CreateDCW(string driver, string device, string port, IntPtr devMode);
        [DllImport("gdi32.dll")]
        public static extern int GetDeviceCaps(IntPtr dc, int index);
        [DllImport("gdi32.dll")]
        public static extern bool DeleteDC(IntPtr dc);

        /// <summary>Монотонные миллисекунды (Stopwatch).</summary>
        public static long NowMs()
        {
            return (long)(Stopwatch.GetTimestamp() / (Stopwatch.Frequency / 1000.0));
        }
    }
}
