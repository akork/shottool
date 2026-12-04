// Патч ShareX: редактор открывается сразу в режиме обрезки и без панелей.
// Патченные ShareX.ImageEditor-*.dll кладутся рядом с ShotTool.exe при установке;
// при старте приложение выбирает файл под установленную версию ShareX, сверяет хэш
// и при необходимости дозаливает после обновлений ShareX.

using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;

namespace ShotTool
{
    static class ShareXPatch
    {
        public const string PatchedFile = "ShareX.ImageEditor-patched.dll";
        public const string TargetFile = "ShareX.ImageEditor.dll";

        /// <summary>Проверяет и при необходимости накладывает патч; true — редактор патченный.</summary>
        public static bool EnsureApplied()
        {
            try
            {
                string exe = ShareXInfo.Exe;
                if (!File.Exists(exe))
                {
                    Log.Write("sharex patch: ShareX not found at " + exe);
                    return false;
                }

                string version = FileVersionInfo.GetVersionInfo(exe).ProductVersion ?? "";
                string mm = MajorMinor(version);
                if (mm == null)
                {
                    Log.Write("sharex patch: cannot parse version '" + version + "'");
                    return false;
                }

                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string patched = Path.Combine(baseDir, "ShareX.ImageEditor-patched-" + mm + ".dll");
                if (!File.Exists(patched)) patched = Path.Combine(baseDir, PatchedFile);
                if (!File.Exists(patched))
                {
                    Log.Write("sharex patch: no patch for ShareX " + mm);
                    return false;
                }

                string patchedVersion = FileVersionInfo.GetVersionInfo(patched).ProductVersion ?? "";
                if (MajorMinor(patchedVersion) != mm)
                {
                    Log.Write("sharex patch: patch is for " + patchedVersion + ", ShareX is " + version + " — skipped");
                    return false;
                }

                string dir = Path.GetDirectoryName(exe);
                string target = Path.Combine(dir, TargetFile);
                if (!File.Exists(target))
                {
                    Log.Write("sharex patch: " + TargetFile + " not found at " + dir);
                    return false;
                }

                string patchedHash = Hash(patched);
                string targetHash = Hash(target);
                if (patchedHash == targetHash)
                {
                    Log.Write("sharex patch: already applied (" + mm + ")");
                    return true;
                }

                string backup = target + ".orig";
                if (!File.Exists(backup))
                {
                    try { File.Copy(target, backup, false); }
                    catch (Exception ex) { Log.Write("sharex patch: backup failed: " + ex.Message); }
                }

                // ShareX может ещё держать DLL (обновление/закрытие) — пробуем несколько раз.
                Exception last = null;
                for (int attempt = 0; attempt < 5; attempt++)
                {
                    try
                    {
                        File.Copy(patched, target, true);
                        last = null;
                        break;
                    }
                    catch (Exception ex)
                    {
                        last = ex;
                        System.Threading.Thread.Sleep(400);
                    }
                }

                if (last != null)
                {
                    Log.Write("sharex patch: copy failed: " + last.Message);
                    return false;
                }

                bool ok = Hash(target) == patchedHash;
                Log.Write("sharex patch: applied, ok=" + ok + " (ShareX " + mm + ")");
                return ok;
            }
            catch (Exception ex)
            {
                Log.Write("sharex patch: " + ex.Message);
                return false;
            }
        }

        static string MajorMinor(string version)
        {
            if (string.IsNullOrEmpty(version)) return null;
            string[] parts = version.Split('.');
            if (parts.Length < 2) return null;
            return parts[0] + "." + parts[1];
        }

        static string Hash(string path)
        {
            using (SHA256 sha = SHA256.Create())
            using (FileStream fs = File.OpenRead(path))
            {
                return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "");
            }
        }
    }
}
