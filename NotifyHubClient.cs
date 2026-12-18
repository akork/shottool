// NotifyHubClient.cs — минимальный клиент NotifyHub для .NET Framework 4.x.
//
// Скопируйте этот файл в своё приложение (достаточно System, System.IO,
// System.IO.Pipes, System.Diagnostics, Microsoft.Win32). Клиент:
//   • отправляет готовую JSON-строку запроса notifyhub/1 в named pipe;
//   • если канала нет, находит NotifyHub.exe и запускает его скрыто;
//   • возвращает сырую JSON-строку ответа (её разбирает приложение).
//
// API:
//   NotifyHubClient.SendRequest(json, timeoutMs) — отправить запрос.
//   NotifyHubClient.FindHubExecutable()          — где установлен NotifyHub.
//   NotifyHubClient.Log                          — необязательный журнал клиента.
//
// Поиск NotifyHub.exe: %NOTIFYHUB_EXE% → HKCU\Software\NotifyHub\InstallPath →
// %LOCALAPPDATA%\NotifyHub\NotifyHub.exe → папка текущего приложения.
// Протокол и примеры JSON — в PROTOCOL.md проекта NotifyHub.

using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace NotifyHub.Client
{
    public static class NotifyHubClient
    {
        public const string Protocol = "notifyhub/1";
        public static Action<string> Log = delegate { };

        public static string PipeName
        {
            get { return "NotifyHub.v1.s" + Process.GetCurrentProcess().SessionId; }
        }

        /// <summary>Отправить JSON-запрос. При отсутствии сервера один раз пытается его запустить.</summary>
        public static string SendRequest(string requestJson, int timeoutMs = 5000)
        {
            if (string.IsNullOrEmpty(requestJson)) throw new ArgumentException("requestJson is empty", "requestJson");
            if (timeoutMs < 100) timeoutMs = 100;

            Stopwatch elapsed = Stopwatch.StartNew();
            string response;
            // Если сервера нет, не тратим полную секунду на Connect: сразу
            // переходим к запуску. Если сервер есть — даём ему обычный шанс.
            bool hubRunning = HubMutexExists();
            int firstTimeout = Math.Min(timeoutMs, hubRunning ? 1000 : 150);
            if (TrySend(requestJson, firstTimeout, out response))
            {
                HubLog("send ok in " + elapsed.ElapsedMilliseconds + "ms");
                return response;
            }

            string exe = FindHubExecutable();
            if (string.IsNullOrEmpty(exe))
                throw new InvalidOperationException("NotifyHub is not installed (NotifyHub.exe not found)");

            // Elevated processes must not launch NotifyHub directly: the server
            // would inherit High integrity and could then execute actions for
            // medium-integrity clients. Explorer is medium and launches the
            // server at the normal user level.
            bool elevated = IsElevated();
            HubLog((elevated ? "starting via explorer " : "starting ") + exe
                + " after " + elapsed.ElapsedMilliseconds + "ms");
            ProcessStartInfo info;
            if (elevated)
            {
                info = new ProcessStartInfo("explorer.exe", "\"" + exe + "\"");
            }
            else
            {
                info = new ProcessStartInfo(exe);
            }
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            info.WindowStyle = ProcessWindowStyle.Hidden;
            info.WorkingDirectory = Path.GetDirectoryName(exe);
            Process.Start(info);

            int waited = 0;
            while (waited < Math.Min(timeoutMs, 8000))
            {
                Thread.Sleep(100);
                waited += 100;
                if (TrySend(requestJson, Math.Min(timeoutMs, 1000), out response))
                {
                    HubLog("send ok after startup in " + elapsed.ElapsedMilliseconds + "ms");
                    return response;
                }
            }
            HubLog("send gave up after " + elapsed.ElapsedMilliseconds + "ms");
            throw new InvalidOperationException("NotifyHub did not start in time");
        }

        static bool TrySend(string requestJson, int timeoutMs, out string response)
        {
            response = null;
            try
            {
                using (NamedPipeClientStream pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut))
                {
                    int connectTimeout = Math.Max(100, Math.Min(timeoutMs, 1000));
                    pipe.Connect(connectTimeout);
                    byte[] request = Encoding.UTF8.GetBytes(requestJson + "\n");
                    pipe.Write(request, 0, request.Length);
                    pipe.Flush();

                    using (StreamReader reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, true))
                    {
                        response = reader.ReadLine();
                    }
                }
                return !string.IsNullOrEmpty(response);
            }
            catch (Exception ex)
            {
                HubLog("send failed: " + ex.GetType().Name + ": " + ex.Message);
                response = null;
                return false;
            }
        }

        /// <summary>Найти установленный NotifyHub.exe по известным местам.</summary>
        public static string FindHubExecutable()
        {
            string candidate = Environment.GetEnvironmentVariable("NOTIFYHUB_EXE");
            if (IsFile(candidate)) return candidate;

            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\NotifyHub"))
                {
                    if (key != null)
                    {
                        candidate = key.GetValue("InstallPath") as string;
                        if (IsFile(candidate)) return candidate;
                    }
                }
            }
            catch
            {
            }

            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            candidate = Path.Combine(local, "NotifyHub", "NotifyHub.exe");
            if (IsFile(candidate)) return candidate;

            candidate = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "NotifyHub.exe");
            if (IsFile(candidate)) return candidate;

            candidate = Path.Combine(local, "Programs", "NotifyHub", "NotifyHub.exe");
            return IsFile(candidate) ? candidate : null;
        }

        static bool IsFile(string path)
        {
            try { return !string.IsNullOrEmpty(path) && File.Exists(path); }
            catch { return false; }
        }

        static bool HubMutexExists()
        {
            try
            {
                using (Mutex mutex = Mutex.OpenExisting(
                    "Local\\NotifyHub.v1.s" + Process.GetCurrentProcess().SessionId))
                {
                    return true;
                }
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                // Mutex есть, но открыть его нельзя — сервер, вероятно, жив.
                return true;
            }
            catch
            {
                return false;
            }
        }

        static bool IsElevated()
        {
            try
            {
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                {
                    return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch { return false; }
        }

        static void HubLog(string message)
        {
            Action<string> log = Log;
            if (log != null)
            {
                try { log(message); } catch { }
            }
        }
    }
}
