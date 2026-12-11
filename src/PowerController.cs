using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace USBGuard
{
    public static class PowerController
    {
        private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
        private const uint TOKEN_QUERY = 0x0008;
        private const uint SE_PRIVILEGE_ENABLED = 0x00000002;
        private const string SE_SHUTDOWN_NAME = "SeShutdownPrivilege";
        private const int ERROR_NOT_ALL_ASSIGNED = 1300;

        private const uint EWX_POWEROFF = 0x00000008;
        private const uint EWX_FORCE = 0x00000004;
        private const uint SHTDN_REASON_FLAG_PLANNED = 0x80000000;

        [StructLayout(LayoutKind.Sequential)]
        private struct LUID
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TOKEN_PRIVILEGES
        {
            public uint PrivilegeCount;
            public LUID Luid;
            public uint Attributes;
        }

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool OpenProcessToken(
            IntPtr processHandle,
            uint desiredAccess,
            out IntPtr tokenHandle);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool LookupPrivilegeValueW(
            string lpSystemName,
            string lpName,
            out LUID lpLuid);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AdjustTokenPrivileges(
            IntPtr tokenHandle,
            [MarshalAs(UnmanagedType.Bool)] bool disableAllPrivileges,
            ref TOKEN_PRIVILEGES newState,
            uint bufferLength,
            IntPtr previousState,
            IntPtr returnLength);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool InitiateSystemShutdownExW(
            string lpMachineName,
            string lpMessage,
            uint dwTimeout,
            [MarshalAs(UnmanagedType.Bool)] bool bForceAppsClosed,
            [MarshalAs(UnmanagedType.Bool)] bool bRebootAfterShutdown,
            uint dwReason);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ExitWindowsEx(uint uFlags, uint dwReason);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool OpenClipboard(IntPtr hWndNewOwner);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EmptyClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseClipboard();

        public static void TriggerShutdown(
            bool dryRun,
            bool clearClipboard,
            RegisteredUsbDevice matchedDevice,
            Action<string> onDryRunAlert)
        {
            TriggerShutdown(dryRun, clearClipboard, false, false, matchedDevice, onDryRunAlert);
        }

        public static void TriggerShutdown(
            bool dryRun,
            bool clearClipboard,
            bool floodScreen,
            bool scrubFreeRam,
            RegisteredUsbDevice matchedDevice,
            Action<string> onDryRunAlert)
        {
            string label = matchedDevice != null && !string.IsNullOrEmpty(matchedDevice.Label)
                ? matchedDevice.Label
                : "Registered USB Key";
            string friendly = matchedDevice != null && !string.IsNullOrEmpty(matchedDevice.FriendlyName)
                ? matchedDevice.FriendlyName
                : "Unknown Model";
            string vid = matchedDevice != null && !string.IsNullOrEmpty(matchedDevice.VendorId)
                ? matchedDevice.VendorId
                : "????";
            string pid = matchedDevice != null && !string.IsNullOrEmpty(matchedDevice.ProductId)
                ? matchedDevice.ProductId
                : "????";
            string serial = matchedDevice != null && !string.IsNullOrEmpty(matchedDevice.SerialNumber)
                ? matchedDevice.SerialNumber
                : "N/A";
            string timeText = DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);

            if (dryRun)
            {
                ExecuteDryRun(
                    clearClipboard,
                    floodScreen,
                    scrubFreeRam,
                    label,
                    friendly,
                    vid,
                    pid,
                    serial,
                    timeText,
                    onDryRunAlert);
                return;
            }

            // REAL SHUTDOWN PATH:
            // Every pre-shutdown step and every shutdown API is individually guarded so no exception
            // can abort shutdown before fallbacks run. If all shutdown methods fail, ReleaseOverlays()
            // runs in finally so the user is never stranded behind black overlays with a hidden cursor.
            bool shutdownInitiated = false;
            try
            {
                // (1) Immediately flood all screens (noise -> solid black, staying black until power off).
                int monitorsFlooded = 0;
                if (floodScreen)
                {
                    try
                    {
                        monitorsFlooded = ScreenBlackout.FloodAllScreens(false);
                    }
                    catch
                    {
                    }
                }

                try
                {
                    ConfigStore.AppendLog(string.Format(
                        "TRIGGER [FAST_FORCED_SHUTDOWN] Label=\"{0}\" Model=\"{1}\" VID={2} PID={3} Serial={4} FloodScreen={5}({6}) ScrubFreeRam={7} ClearClipboard={8}",
                        label,
                        friendly,
                        vid,
                        pid,
                        serial,
                        floodScreen,
                        monitorsFlooded,
                        scrubFreeRam,
                        clearClipboard));
                }
                catch
                {
                }

                // (2) Clear clipboard (fast single-shot Win32 call, never stalls).
                if (clearClipboard)
                {
                    try
                    {
                        TryClearClipboard();
                    }
                    catch
                    {
                    }
                }

                // (3) Bounded user-mode free-RAM scrub (preserves headroom so Windows never pages to disk).
                if (scrubFreeRam)
                {
                    try
                    {
                        long bytesScrubbed;
                        bool scrubOk = MemoryScrubber.ScrubFreeRam(false, out bytesScrubbed);
                        try
                        {
                            ConfigStore.AppendLog(string.Format(
                                CultureInfo.InvariantCulture,
                                "RAM_SCRUB [REAL] ok={0} bytes={1} ({2:F1} MB)",
                                scrubOk,
                                bytesScrubbed,
                                bytesScrubbed / (1024.0 * 1024.0)));
                        }
                        catch
                        {
                        }
                    }
                    catch
                    {
                    }
                }

                // (4) Power off monitors (non-blocking) and execute immediate forced shutdown.
                if (floodScreen)
                {
                    try
                    {
                        ScreenBlackout.TryPowerOffMonitors();
                    }
                    catch
                    {
                    }
                }

                shutdownInitiated = ExecuteRealShutdown();
            }
            finally
            {
                if (!shutdownInitiated)
                {
                    try
                    {
                        ScreenBlackout.ReleaseOverlays();
                    }
                    catch
                    {
                    }
                }
            }
        }

        private static void ExecuteDryRun(
            bool clearClipboard,
            bool floodScreen,
            bool scrubFreeRam,
            string label,
            string friendly,
            string vid,
            string pid,
            string serial,
            string timeText,
            Action<string> onDryRunAlert)
        {
            // SAFETY INVARIANT: Dry-Run NEVER calls EnableShutdownPrivilege, ExitWindowsEx,
            // InitiateSystemShutdownExW, shutdown.exe, or SC_MONITORPOWER.
            string screenStatus = "Disabled";
            if (floodScreen)
            {
                int monitorsFlooded = ScreenBlackout.FloodAllScreens(true);
                screenStatus = monitorsFlooded > 0
                    ? string.Format("Previewed on {0} monitor(s) (noise -> black)", monitorsFlooded)
                    : "Enabled (no display surface detected)";
            }

            string ramStatus = "Disabled";
            long bytesScrubbed = 0;
            bool scrubOk = false;
            if (scrubFreeRam)
            {
                scrubOk = MemoryScrubber.ScrubFreeRam(true, out bytesScrubbed);
                ramStatus = scrubOk
                    ? string.Format(
                        CultureInfo.InvariantCulture,
                        "Verified ({0:F1} MB safe diagnostic buffer)",
                        bytesScrubbed / (1024.0 * 1024.0))
                    : "Enabled (diagnostic allocation failed)";
            }

            string clipboardStatus = clearClipboard
                ? "Armed (skipped in Dry-Run)"
                : "Disabled";

            ConfigStore.AppendLog(string.Format(
                "TRIGGER [DRY_RUN] Label=\"{0}\" Model=\"{1}\" VID={2} PID={3} Serial={4} ScreenFlood=\"{5}\" RamScrub=\"{6}\" Clipboard=\"{7}\"",
                label,
                friendly,
                vid,
                pid,
                serial,
                screenStatus,
                ramStatus,
                clipboardStatus));

            StringBuilder sb = new StringBuilder();
            sb.AppendFormat(
                "TRIGGERED (Dry-Run Mode - No Shutdown)\n\nRegistered USB removed:\n{0} ({1})\nVID:{2} PID:{3} Serial:{4}\nTime: {5}",
                label,
                friendly,
                vid,
                pid,
                serial,
                timeText);
            sb.Append("\n\nAnti-Forensics Actions:");
            sb.Append("\n- Screen Flood: ").Append(screenStatus);
            sb.Append("\n- Free-RAM Scrub: ").Append(ramStatus);
            sb.Append("\n- Clipboard Wipe: ").Append(clipboardStatus);
            sb.Append("\n\nWindows was NOT shut down because Dry-Run Mode is enabled.");

            if (onDryRunAlert != null)
            {
                onDryRunAlert(sb.ToString());
            }
        }

        private static bool ExecuteRealShutdown()
        {
            try
            {
                EnableShutdownPrivilege();
            }
            catch (Exception ex)
            {
                try
                {
                    ConfigStore.AppendLog("EnableShutdownPrivilege threw: " + ex.Message);
                }
                catch
                {
                }
            }

            try
            {
                bool ok = ExitWindowsEx(EWX_POWEROFF | EWX_FORCE, SHTDN_REASON_FLAG_PLANNED);
                if (ok)
                {
                    return true;
                }

                int exitErr = Marshal.GetLastWin32Error();
                try
                {
                    ConfigStore.AppendLog("ExitWindowsEx failed (Win32=" + exitErr + "), trying InitiateSystemShutdownExW");
                }
                catch
                {
                }
            }
            catch (Exception ex)
            {
                try
                {
                    ConfigStore.AppendLog("ExitWindowsEx threw: " + ex.Message + ", trying InitiateSystemShutdownExW");
                }
                catch
                {
                }
            }

            try
            {
                bool initOk = InitiateSystemShutdownExW(
                    null,
                    null,
                    0,
                    true,
                    false,
                    SHTDN_REASON_FLAG_PLANNED);
                if (initOk)
                {
                    return true;
                }

                int initErr = Marshal.GetLastWin32Error();
                try
                {
                    ConfigStore.AppendLog("InitiateSystemShutdownExW failed (Win32=" + initErr + "), falling back to system32\\shutdown.exe /s /f /t 0");
                }
                catch
                {
                }
            }
            catch (Exception ex)
            {
                try
                {
                    ConfigStore.AppendLog("InitiateSystemShutdownExW threw: " + ex.Message + ", falling back to system32\\shutdown.exe /s /f /t 0");
                }
                catch
                {
                }
            }

            try
            {
                string shutdownExePath = Path.Combine(Environment.SystemDirectory, "shutdown.exe");
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = shutdownExePath;
                psi.Arguments = "/s /f /t 0";
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                Process proc = Process.Start(psi);
                if (proc != null)
                {
                    using (proc)
                    {
                        if (!proc.WaitForExit(3000) || proc.ExitCode == 0)
                        {
                            return true;
                        }

                        try
                        {
                            ConfigStore.AppendLog("Fallback shutdown.exe exited with code " + proc.ExitCode);
                        }
                        catch
                        {
                        }
                    }
                }
                else
                {
                    try
                    {
                        ConfigStore.AppendLog("Fallback shutdown.exe failed to start (null process).");
                    }
                    catch
                    {
                    }
                }
            }
            catch (Exception ex)
            {
                try
                {
                    ConfigStore.AppendLog("Fallback shutdown.exe failed: " + ex.Message);
                }
                catch
                {
                }
            }

            try
            {
                ConfigStore.AppendLog("ERROR: All shutdown methods failed; releasing blackout overlays.");
            }
            catch
            {
            }

            return false;
        }

        private static void TryClearClipboard()
        {
            bool opened = false;
            try
            {
                // Single-shot Win32 clipboard clear: works on any thread and never hangs
                // waiting on another process (unlike WinForms Clipboard.Clear's 10x100ms retries).
                opened = OpenClipboard(IntPtr.Zero);
                if (opened)
                {
                    EmptyClipboard();
                }
            }
            catch
            {
                // Never delay shutdown if clipboard is locked by another app.
            }
            finally
            {
                if (opened)
                {
                    try
                    {
                        CloseClipboard();
                    }
                    catch
                    {
                    }
                }
            }
        }

        private static void EnableShutdownPrivilege()
        {
            IntPtr tokenHandle = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out tokenHandle))
                {
                    ConfigStore.AppendLog("OpenProcessToken failed (Win32=" + Marshal.GetLastWin32Error() + ")");
                    return;
                }

                LUID luid;
                if (!LookupPrivilegeValueW(null, SE_SHUTDOWN_NAME, out luid))
                {
                    ConfigStore.AppendLog("LookupPrivilegeValueW failed (Win32=" + Marshal.GetLastWin32Error() + ")");
                    return;
                }

                TOKEN_PRIVILEGES tp = new TOKEN_PRIVILEGES();
                tp.PrivilegeCount = 1;
                tp.Luid = luid;
                tp.Attributes = SE_PRIVILEGE_ENABLED;

                bool adjusted = AdjustTokenPrivileges(tokenHandle, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
                int lastErr = Marshal.GetLastWin32Error();
                if (!adjusted || lastErr == ERROR_NOT_ALL_ASSIGNED)
                {
                    ConfigStore.AppendLog("AdjustTokenPrivileges(SeShutdownPrivilege) incomplete (ok=" + adjusted + ", Win32=" + lastErr + ")");
                }
            }
            catch (Exception ex)
            {
                try
                {
                    ConfigStore.AppendLog("EnableShutdownPrivilege failed: " + ex.Message);
                }
                catch
                {
                }
            }
            finally
            {
                if (tokenHandle != IntPtr.Zero)
                {
                    try
                    {
                        CloseHandle(tokenHandle);
                    }
                    catch
                    {
                    }
                }
            }
        }
    }
}
