// Связка уведомлений ShotTool с NotifyHub.
//
// ShotTool больше не рисует собственную плашку: он описывает уведомление и
// привязки по протоколу notifyhub/1, а NotifyHub показывает его в отдельной
// плашке приложения (appId = shottool) и выполняет действия.
//
// Действия:
//   • снимок/файл в буфере — Ctrl+C при наведении копирует файл;
//   • уведомления записи экрана — левый клик открывает Проводник с файлом
//     (или папку, если файла ещё нет), Ctrl+C копирует файл;
//   • «Программа уже запущена» — левый клик переводит курсор на иконку в трее
//     через `ShotTool.exe --command tray.cursor` (обходной путь для
//     внутрипроцессного действия, которого нет в общем протоколе).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using NotifyHub.Client;

namespace ShotTool
{
    static class HubNotify
    {
        public const string AppId = "shottool";
        public const string Title = "ShotTool";
        const int DurationSeconds = 10;

        public static void Initialize()
        {
            NotifyHubClient.Log = Log.Write;
        }

        /// <summary>Уведомление без действий.</summary>
        public static void Show(string text)
        {
            Send(text, null);
        }

        /// <summary>Уведомление с файлом: клик ничего не делает, Ctrl+C копирует файл.</summary>
        public static void ShowCopy(string text, string filePath)
        {
            List<Dictionary<string, object>> bindings = new List<Dictionary<string, object>>();
            if (!string.IsNullOrEmpty(filePath) && File.Exists(filePath))
            {
                bindings.Add(KeyBinding("C", "ctrl", CopyAction(filePath)));
            }
            Send(text, bindings);
        }

        /// <summary>
        /// Уведомление записи экрана: клик открывает файл в Проводнике, Ctrl+C
        /// копирует его. Если файла ещё нет, клик открывает папку.
        /// </summary>
        public static void ShowRecording(string text, string filePath)
        {
            List<Dictionary<string, object>> bindings = new List<Dictionary<string, object>>();
            if (!string.IsNullOrEmpty(filePath) && File.Exists(filePath))
            {
                bindings.Add(ClickBinding("left", RevealAction(filePath)));
                bindings.Add(KeyBinding("C", "ctrl", CopyAction(filePath)));
            }
            else if (!string.IsNullOrEmpty(filePath))
            {
                string directory = null;
                try { directory = Path.GetDirectoryName(filePath); } catch { }
                if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
                {
                    bindings.Add(ClickBinding("left", OpenAction(directory)));
                }
            }
            Send(text, bindings);
        }

        /// <summary>Уведомление второго запуска: клик переводит курсор на иконку в трее.</summary>
        public static void ShowAlreadyRunning(string text)
        {
            Dictionary<string, object> action = new Dictionary<string, object>();
            action["type"] = "run";
            action["program"] = Application.ExecutablePath;
            action["arguments"] = new string[] { "--command", CommandNames.TrayCursor };
            action["hidden"] = true;
            List<Dictionary<string, object>> bindings = new List<Dictionary<string, object>>();
            bindings.Add(ClickBinding("left", action));
            Send(text, bindings);
        }

        static void Send(string text, List<Dictionary<string, object>> bindings)
        {
            if (string.IsNullOrEmpty(text)) return;
            string requestId = "shottool-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            long createdAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Stopwatch sendWatch = Stopwatch.StartNew();
            Log.Write("notifyhub: send id=" + requestId + " createdAt=" + createdAtMs);
            try
            {
                JavaScriptSerializer serializer = new JavaScriptSerializer();
                Dictionary<string, object> request = new Dictionary<string, object>();
                request["protocol"] = "notifyhub/1";
                request["id"] = requestId;
                request["type"] = "show";
                request["appId"] = AppId;
                request["title"] = Title;
                request["text"] = text;
                request["icon"] = Application.ExecutablePath;
                request["createdAt"] = createdAtMs;
                request["durationSeconds"] = DurationSeconds;

                Dictionary<string, object> theme = new Dictionary<string, object>();
                theme["accent"] = "#B23A3A";
                theme["accentDark"] = "#7A2020";
                theme["text"] = "#F8F2F2";
                theme["time"] = "#D6A8A8";
                request["theme"] = theme;

                if (bindings != null && bindings.Count > 0) request["bindings"] = bindings;

                string reply = NotifyHubClient.SendRequest(serializer.Serialize(request), 6000);
                Dictionary<string, object> response = null;
                try { response = serializer.Deserialize<Dictionary<string, object>>(reply); }
                catch { }
                object okValue;
                bool ok = response != null && response.TryGetValue("ok", out okValue) && okValue is bool && (bool)okValue;
                if (ok)
                {
                    Log.Write("notifyhub: sent id=" + requestId + " in " + sendWatch.ElapsedMilliseconds + "ms");
                }
                else
                {
                    Log.Write("notifyhub: " + requestId + " failed in " + sendWatch.ElapsedMilliseconds
                        + "ms: " + ErrorMessage(response));
                }
            }
            catch (Exception ex)
            {
                Log.Write("notifyhub: " + requestId + " exception in " + sendWatch.ElapsedMilliseconds
                    + "ms: " + ex.Message);
            }
        }

        static string ErrorMessage(Dictionary<string, object> response)
        {
            if (response == null) return "no response";
            object errorValue;
            if (response.TryGetValue("error", out errorValue) && errorValue != null)
            {
                Dictionary<string, object> error = errorValue as Dictionary<string, object>;
                object message;
                if (error != null && error.TryGetValue("message", out message) && message != null)
                    return Convert.ToString(message);
                return Convert.ToString(errorValue);
            }
            return "request failed";
        }

        static Dictionary<string, object> ClickBinding(string button, Dictionary<string, object> action)
        {
            Dictionary<string, object> binding = new Dictionary<string, object>();
            binding["event"] = "click";
            binding["button"] = button;
            binding["action"] = action;
            return binding;
        }

        static Dictionary<string, object> KeyBinding(string key, string modifier, Dictionary<string, object> action)
        {
            Dictionary<string, object> binding = new Dictionary<string, object>();
            binding["event"] = "key";
            binding["scope"] = "hover";
            binding["key"] = key;
            binding["modifiers"] = new string[] { modifier };
            binding["action"] = action;
            return binding;
        }

        static Dictionary<string, object> RevealAction(string path)
        {
            Dictionary<string, object> action = new Dictionary<string, object>();
            action["type"] = "reveal";
            action["path"] = path;
            return action;
        }

        static Dictionary<string, object> OpenAction(string target)
        {
            Dictionary<string, object> action = new Dictionary<string, object>();
            action["type"] = "open";
            action["target"] = target;
            return action;
        }

        static Dictionary<string, object> CopyAction(string path)
        {
            Dictionary<string, object> action = new Dictionary<string, object>();
            action["type"] = "copy";
            action["files"] = new string[] { path };
            return action;
        }
    }
}
