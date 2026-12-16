// Связка приложения с переносимым модулем записи экрана (Recorder.cs):
// подставляет журнал, уведомления и настройки; сам модуль о ShotTool не знает.
using System;
using System.Diagnostics;
using System.IO;
using NotifyUi;
using Recording;

namespace ShotTool
{
    /// <summary>Запись экрана по команде извне (шорткат обрабатывает InputHelper и присылает команды).</summary>
    static class RecorderHost
    {
        static RecorderHost()
        {
            Recorder.Log = Log.Write;
            Recorder.Translate = delegate(string s) { return s; };
            Recorder.Notify = delegate(string text, bool important)
            {
                // Клик по уведомлению о записи открывает её файл в Проводнике (с выделением).
                if (!string.IsNullOrEmpty(Recorder.OutputPath))
                    Notifications.Show(text, delegate { Reveal(Recorder.OutputPath); }, Recorder.OutputPath);
                else
                    Notifications.Show(text);
            };
            Recorder.Options = BuildOptions;
            Recorder.StateChanged += delegate
            {
                Log.Write("recorder state: " + (Recorder.IsRecording ? "recording" : "stopped"));
            };
        }

        /// <summary>Запись началась или закончилась (может прийти из фонового потока).</summary>
        public static event Action StateChanged
        {
            add { Recorder.StateChanged += value; }
            remove { Recorder.StateChanged -= value; }
        }

        public static bool IsRecording { get { return Recorder.IsRecording; } }

        public static void Toggle() { Recorder.Toggle(); }
        public static void Stop() { Recorder.Stop(); }
        public static void Warmup() { Recorder.Warmup(); }
        public static string StatusText() { return Recorder.StatusText(); }
        public static string RecordingsDir() { return Recorder.RecordingsDir(); }

        /// <summary>Открывает Проводник с выделением файла записи (или хотя бы его папку).</summary>
        static void Reveal(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    Process.Start("explorer.exe", "/select,\"" + path + "\"");
                    Log.Write("recording reveal: " + path);
                    return;
                }
                string dir = string.IsNullOrEmpty(path) ? null : Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                {
                    Process.Start("explorer.exe", "\"" + dir + "\"");
                    Log.Write("recording reveal folder: " + dir);
                }
            }
            catch (Exception ex) { Log.Write("recording reveal ERR: " + ex.Message); }
        }

        /// <summary>Настройки записи: необязательный файл %APPDATA%\ShotTool\recorder.txt (key=value).</summary>
        static RecorderSettings BuildOptions()
        {
            RecorderSettings o = new RecorderSettings();
            o.Encoder = "auto";
            o.Fps = 120;
            o.Monitor = 0;
            o.Area = "";
            o.Dir = "";
            o.DefaultDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "ShotTool");
            o.Fragmented = true;
            o.LimitMin = 0;
            o.WarnMb = 2048;
            o.StopMb = 300;
            o.FfmpegPath = "";
            o.TrustedFfmpegPath = "";

            try
            {
                string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ShotTool", "recorder.txt");
                if (!File.Exists(path)) return o;
                foreach (string raw in File.ReadAllLines(path))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim().ToLowerInvariant();
                    string val = line.Substring(eq + 1).Trim();
                    int n;
                    switch (key)
                    {
                        case "fps":
                            if (int.TryParse(val, out n) && (n == 0 || (n >= RecorderArgs.MinFps && n <= RecorderArgs.MaxFps))) o.Fps = n;
                            break;
                        case "encoder":
                            val = val.ToLowerInvariant();
                            if (Array.IndexOf(RecorderArgs.EncoderKeys, val) >= 0) o.Encoder = val;
                            break;
                        case "monitor":
                            if (int.TryParse(val, out n) && n >= 0 && n <= 15) o.Monitor = n;
                            break;
                        case "area":
                            int ax, ay, aw, ah;
                            o.Area = RecorderArgs.TryParseArea(val, out ax, out ay, out aw, out ah)
                                ? RecorderArgs.FormatArea(ax, ay, aw, ah) : "";
                            break;
                        case "dir": o.Dir = val; break;
                        case "fragmented": o.Fragmented = ParseBool(val, o.Fragmented); break;
                        case "limit_min":
                            if (int.TryParse(val, out n) && n >= 0 && n <= 1440) o.LimitMin = n;
                            break;
                        case "warn_mb":
                            if (int.TryParse(val, out n) && n >= 0) o.WarnMb = n;
                            break;
                        case "stop_mb":
                            if (int.TryParse(val, out n) && n >= 0) o.StopMb = n;
                            break;
                        case "ffmpeg_path": o.FfmpegPath = val; break;
                        case "trusted_ffmpeg_path": o.TrustedFfmpegPath = val; break;
                    }
                }
            }
            catch (Exception ex) { Log.Write("recorder: config ERR " + ex.Message); }
            return o;
        }

        static bool ParseBool(string v, bool fallback)
        {
            v = v.Trim().ToLowerInvariant();
            if (v == "1" || v == "true" || v == "on" || v == "yes") return true;
            if (v == "0" || v == "false" || v == "off" || v == "no") return false;
            return fallback;
        }
    }
}
