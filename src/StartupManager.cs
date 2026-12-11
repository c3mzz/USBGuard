using System;
using System.Windows.Forms;
using Microsoft.Win32;

namespace USBGuard
{
    public static class StartupManager
    {
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string ValueName = "USBGuard";

        public static bool IsEnabled()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
                {
                    if (key == null)
                    {
                        return false;
                    }

                    object val = key.GetValue(ValueName);
                    if (val == null)
                    {
                        return false;
                    }

                    string stored = ExtractExecutablePath(val.ToString());
                    if (string.IsNullOrEmpty(stored))
                    {
                        return false;
                    }

                    return string.Equals(stored, Application.ExecutablePath, StringComparison.OrdinalIgnoreCase);
                }
            }
            catch
            {
                return false;
            }
        }

        public static string ExtractExecutablePath(string commandLine)
        {
            if (string.IsNullOrEmpty(commandLine))
            {
                return string.Empty;
            }

            string trimmed = commandLine.Trim();
            if (trimmed.Length == 0)
            {
                return string.Empty;
            }

            if (trimmed[0] == '"')
            {
                int closingQuote = trimmed.IndexOf('"', 1);
                if (closingQuote > 1)
                {
                    return trimmed.Substring(1, closingQuote - 1).Trim();
                }
                return trimmed.Trim('"').Trim();
            }

            int spaceIdx = trimmed.IndexOf(' ');
            if (spaceIdx > 0)
            {
                return trimmed.Substring(0, spaceIdx).Trim();
            }

            return trimmed;
        }

        public static bool SetEnabled(bool enabled)
        {
            try
            {
                if (enabled)
                {
                    using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKeyPath))
                    {
                        if (key == null)
                        {
                            return false;
                        }

                        string exePath = string.Format("\"{0}\"", Application.ExecutablePath);
                        key.SetValue(ValueName, exePath, RegistryValueKind.String);
                        return true;
                    }
                }
                else
                {
                    using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
                    {
                        if (key == null)
                        {
                            return true;
                        }

                        key.DeleteValue(ValueName, false);
                        return true;
                    }
                }
            }
            catch
            {
                return false;
            }
        }
    }
}
