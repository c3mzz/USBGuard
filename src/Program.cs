using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace USBGuard
{
    internal static class Program
    {
        private const int ATTACH_PARENT_PROCESS = -1;
        private const int PROCESS_PER_MONITOR_DPI_AWARE = 2;
        private const int E_ACCESSDENIED = unchecked((int)0x80070005);
        private static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new IntPtr(-4);
        private static string _dpiAwarenessMode = "Unaware";

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AttachConsole(int dwProcessId);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

        [DllImport("shcore.dll")]
        private static extern int SetProcessDpiAwareness(int awareness);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetProcessDPIAware();

        private static void TrySetProcessDpiAware()
        {
            // Priority 1: Windows 10 1703+ Per-Monitor V2 DPI Awareness
            try
            {
                if (SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2))
                {
                    _dpiAwarenessMode = "PerMonitorV2";
                    return;
                }
            }
            catch
            {
                // API unavailable on older Windows versions; try fallback.
            }

            // Priority 2: Windows 8.1+ Per-Monitor DPI Awareness
            try
            {
                int hr = SetProcessDpiAwareness(PROCESS_PER_MONITOR_DPI_AWARE);
                if (hr == 0 || hr == E_ACCESSDENIED)
                {
                    _dpiAwarenessMode = "PerMonitor";
                    return;
                }
            }
            catch
            {
                // shcore.dll unavailable on Windows 7/Vista; try fallback.
            }

            // Priority 3: Legacy System DPI Awareness
            try
            {
                if (SetProcessDPIAware())
                {
                    _dpiAwarenessMode = "System";
                }
            }
            catch
            {
                // Best-effort on older/restricted environments.
            }
        }

        [STAThread]
        private static int Main(string[] args)
        {
            // Must run before any WinForms/User32/GDI display query so both the tray app
            // and --self-test operate in true Per-Monitor V2 physical coordinates.
            TrySetProcessDpiAware();

            bool runSelfTest = false;
            bool listUsb = false;
            bool forceDryRun = false;

            if (args != null)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    string arg = (args[i] ?? string.Empty).Trim().ToLowerInvariant();
                    if (arg == "--self-test")
                    {
                        runSelfTest = true;
                    }
                    else if (arg == "--list-usb")
                    {
                        listUsb = true;
                    }
                    else if (arg == "--dry-run")
                    {
                        forceDryRun = true;
                    }
                }
            }

            if (runSelfTest || listUsb)
            {
                if (!Console.IsOutputRedirected)
                {
                    AttachConsole(ATTACH_PARENT_PROCESS);
                }

                if (runSelfTest)
                {
                    return RunSelfTests();
                }

                return RunListUsb();
            }

            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e)
            {
                ConfigStore.AppendLog("UNHANDLED_UI_EXCEPTION: " + (e.Exception != null ? e.Exception.ToString() : "Unknown"));
            };
            AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e)
            {
                ConfigStore.AppendLog("UNHANDLED_DOMAIN_EXCEPTION: " + (e.ExceptionObject != null ? e.ExceptionObject.ToString() : "Unknown"));
            };

            bool ownsMutex = false;
            using (Mutex singleInstance = new Mutex(false, @"Local\USBGuard_SingleInstance_Mutex"))
            {
                try
                {
                    ownsMutex = singleInstance.WaitOne(0, false);
                }
                catch (AbandonedMutexException)
                {
                    // Previous instance terminated abnormally while holding the mutex;
                    // we now cleanly own it.
                    ownsMutex = true;
                    ConfigStore.AppendLog("RECOVERED_ABANDONED_MUTEX");
                }

                if (!ownsMutex)
                {
                    MessageBox.Show(
                        "USBGuard is already running in the system tray.",
                        "USBGuard",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                    return 0;
                }

                try
                {
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    Application.Run(new TrayApp(forceDryRun));
                    return 0;
                }
                finally
                {
                    try
                    {
                        singleInstance.ReleaseMutex();
                    }
                    catch
                    {
                    }
                }
            }
        }

        private static int RunListUsb()
        {
            try
            {
                List<DetectedUsbDevice> devices = DeviceInspector.GetConnectedUsbDevices(true);
                Console.WriteLine("Detected USB devices: " + devices.Count);
                for (int i = 0; i < devices.Count; i++)
                {
                    DetectedUsbDevice d = devices[i];
                    Console.WriteLine(string.Format(
                        "[{0}] Name=\"{1}\" VID={2} PID={3} Serial={4} Storage={5} LexarHint={6} UsbId={7}",
                        i + 1,
                        d.FriendlyName,
                        d.VendorId,
                        d.ProductId,
                        d.SerialNumber,
                        d.IsStorage,
                        d.IsLexarD400Hint,
                        d.UsbInstanceId));
                }
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("ERROR listing USB devices: " + ex);
                return 1;
            }
        }

        private static int RunSelfTests()
        {
            const int totalTests = 13;
            int failures = 0;

            // Test 1: Normalize device interface path to instance ID (incl. trailing NUL)
            try
            {
                string rawUsb = @"\\?\USB#VID_21C4&PID_0CD1#0372821050000123#{a5dcbf10-6530-11d2-901f-00c04fb951ed}" + "\0\0";
                string normUsb = DeviceInspector.NormalizeDevicePathToInstanceId(rawUsb);
                string expectedUsb = @"USB\VID_21C4&PID_0CD1\0372821050000123";
                if (!string.Equals(normUsb, expectedUsb, StringComparison.Ordinal))
                {
                    throw new Exception("Expected " + expectedUsb + " but got " + normUsb);
                }

                string rawDisk = @"\\?\USBSTOR#Disk&Ven_Lexar&Prod_USB_Flash_Drive&Rev_1100#0372821050000123&0#{53f56307-b6bf-11d0-94f2-00a0c91efb8b}";
                string normDisk = DeviceInspector.NormalizeDevicePathToInstanceId(rawDisk);
                string expectedDisk = @"USBSTOR\DISK&VEN_LEXAR&PROD_USB_FLASH_DRIVE&REV_1100\0372821050000123&0";
                if (!string.Equals(normDisk, expectedDisk, StringComparison.Ordinal))
                {
                    throw new Exception("Expected " + expectedDisk + " but got " + normDisk);
                }

                Console.WriteLine("PASS [1/" + totalTests + "] Device path normalization");
            }
            catch (Exception ex)
            {
                failures++;
                Console.WriteLine("FAIL [1/" + totalTests + "] Device path normalization: " + ex.Message);
            }

            // Test 2: Parse VID, PID, Serial
            try
            {
                string vid;
                string pid;
                string serial;
                bool ok = DeviceInspector.ParseUsbInstanceId(@"USB\VID_21C4&PID_0CD1\0372821050000123", out vid, out pid, out serial);
                if (!ok || vid != "21C4" || pid != "0CD1" || serial != "0372821050000123")
                {
                    throw new Exception(string.Format("Unexpected parse result: ok={0} vid={1} pid={2} serial={3}", ok, vid, pid, serial));
                }
                Console.WriteLine("PASS [2/" + totalTests + "] VID/PID/Serial parsing");
            }
            catch (Exception ex)
            {
                failures++;
                Console.WriteLine("FAIL [2/" + totalTests + "] VID/PID/Serial parsing: " + ex.Message);
            }

            // Test 3: ConfigStore JSON round-trip with multiple devices and new privacy flags
            string tempConfigPath = Path.Combine(Path.GetTempPath(), "usbguard_test_" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                AppConfig cfg = new AppConfig();
                cfg.DryRun = true;
                cfg.ClearClipboardOnTrigger = true;
                cfg.FloodScreenOnTrigger = true;
                cfg.ScrubFreeRamOnTrigger = false;
                cfg.RegisteredDevices.Add(new RegisteredUsbDevice
                {
                    Label = "Lexar D400 Primary",
                    FriendlyName = "Lexar JumpDrive D400",
                    VendorId = "21C4",
                    ProductId = "0CD1",
                    SerialNumber = "LEXAR_SERIAL_001",
                    UsbInstanceId = @"USB\VID_21C4&PID_0CD1\LEXAR_SERIAL_001",
                    DiskInstanceId = @"USBSTOR\DISK&VEN_LEXAR&PROD_D400\LEXAR_SERIAL_001&0",
                    AddedAt = "2026-12-11 08:30:00"
                });
                cfg.RegisteredDevices.Add(new RegisteredUsbDevice
                {
                    Label = "SanDisk Backup Key",
                    FriendlyName = "SanDisk Ultra",
                    VendorId = "0781",
                    ProductId = "5581",
                    SerialNumber = "SANDISK_SERIAL_999",
                    UsbInstanceId = @"USB\VID_0781&PID_5581\SANDISK_SERIAL_999",
                    DiskInstanceId = @"USBSTOR\DISK&VEN_SANDISK&PROD_ULTRA\SANDISK_SERIAL_999&0",
                    AddedAt = "2026-12-11 08:31:00"
                });

                ConfigStore.Save(cfg, tempConfigPath);
                AppConfig reloaded = ConfigStore.Load(tempConfigPath);

                if (!reloaded.DryRun ||
                    !reloaded.ClearClipboardOnTrigger ||
                    !reloaded.FloodScreenOnTrigger ||
                    reloaded.ScrubFreeRamOnTrigger ||
                    reloaded.RegisteredDevices.Count != 2 ||
                    reloaded.RegisteredDevices[0].SerialNumber != "LEXAR_SERIAL_001" ||
                    reloaded.RegisteredDevices[1].Label != "SanDisk Backup Key")
                {
                    throw new Exception("Round-trip values did not match.");
                }

                Console.WriteLine("PASS [3/" + totalTests + "] Multi-device JSON config round-trip");
            }
            catch (Exception ex)
            {
                failures++;
                Console.WriteLine("FAIL [3/" + totalTests + "] Multi-device JSON config round-trip: " + ex.Message);
            }
            finally
            {
                TryDeleteFile(tempConfigPath);
                TryDeleteFile(tempConfigPath + ".bak");
            }

            // Test 4: Exact physical serial matching, USBSTOR/SCSI fallback & non-match rejection
            try
            {
                RegisteredUsbDevice lexar = new RegisteredUsbDevice
                {
                    Label = "Lexar D400",
                    VendorId = "21C4",
                    ProductId = "0CD1",
                    SerialNumber = "LEXAR_SERIAL_001",
                    UsbInstanceId = @"USB\VID_21C4&PID_0CD1\LEXAR_SERIAL_001",
                    DiskInstanceId = @"USBSTOR\DISK&VEN_LEXAR&PROD_D400\LEXAR_SERIAL_001&0"
                };

                RegisteredUsbDevice backup = new RegisteredUsbDevice
                {
                    Label = "Backup Key",
                    VendorId = "0781",
                    ProductId = "5581",
                    SerialNumber = "SANDISK_SERIAL_999",
                    UsbInstanceId = @"USB\VID_0781&PID_5581\SANDISK_SERIAL_999",
                    DiskInstanceId = @"USBSTOR\DISK&VEN_SANDISK&PROD_ULTRA\SANDISK_SERIAL_999&0"
                };

                if (!lexar.MatchesDevicePath(@"USB\VID_21C4&PID_0CD1\LEXAR_SERIAL_001"))
                {
                    throw new Exception("Exact Lexar USB path failed to match.");
                }
                if (!lexar.MatchesDevicePath(@"SCSI\DISK&VEN_LEXAR&PROD_D400\LEXAR_SERIAL_001&1"))
                {
                    throw new Exception("UASP/SCSI hardware serial fallback failed to match.");
                }
                if (!backup.MatchesDevicePath(@"USB\VID_0781&PID_5581\SANDISK_SERIAL_999"))
                {
                    throw new Exception("Second registered USB failed to match.");
                }
                if (lexar.MatchesDevicePath(@"USB\VID_21C4&PID_0CD1\OTHER_LEXAR_SERIAL"))
                {
                    throw new Exception("Different serial of same Lexar model matched falsely.");
                }
                if (lexar.MatchesDevicePath(@"USB\VID_046D&PID_C52B\5&1234ABCD&0&2"))
                {
                    throw new Exception("Unrelated mouse USB matched falsely.");
                }

                Console.WriteLine("PASS [4/" + totalTests + "] Exact physical serial matching and UASP fallback");
            }
            catch (Exception ex)
            {
                failures++;
                Console.WriteLine("FAIL [4/" + totalTests + "] Exact physical serial matching and UASP fallback: " + ex.Message);
            }

            // Test 5: Dry-Run trigger verification (must NOT shut down or flash screen in CLI self-test)
            try
            {
                RegisteredUsbDevice lexar = new RegisteredUsbDevice
                {
                    Label = "Lexar D400",
                    FriendlyName = "Lexar JumpDrive D400",
                    VendorId = "21C4",
                    ProductId = "0CD1",
                    SerialNumber = "LEXAR_SERIAL_001"
                };

                string capturedAlert = null;
                PowerController.TriggerShutdown(
                    true,
                    true,
                    false,
                    true,
                    lexar,
                    delegate(string alertMsg)
                    {
                        capturedAlert = alertMsg;
                    });

                if (string.IsNullOrEmpty(capturedAlert) ||
                    !capturedAlert.Contains("Dry-Run Mode") ||
                    !capturedAlert.Contains("LEXAR_SERIAL_001") ||
                    !capturedAlert.Contains("Screen Flood:") ||
                    !capturedAlert.Contains("Free-RAM Scrub: Verified") ||
                    !capturedAlert.Contains("Clipboard Wipe:"))
                {
                    throw new Exception("Dry-Run callback did not receive expected alert details: " + capturedAlert);
                }

                Console.WriteLine("PASS [5/" + totalTests + "] Dry-run trigger callback, RAM check, and alert summary");
            }
            catch (Exception ex)
            {
                failures++;
                Console.WriteLine("FAIL [5/" + totalTests + "] Dry-run trigger callback, RAM check, and alert summary: " + ex.Message);
            }

            // Test 6: Composite USB parsing, parent selection (&MI_ skipping), & port-generated serial detection
            try
            {
                string vid;
                string pid;
                string serial;
                bool ok = DeviceInspector.ParseUsbInstanceId(@"USB\VID_21C4&PID_0CD1&MI_00\LEXAR_SERIAL_001", out vid, out pid, out serial);
                if (!ok || vid != "21C4" || pid != "0CD1" || serial != "LEXAR_SERIAL_001")
                {
                    throw new Exception(string.Format("Composite parse failed: ok={0} vid={1} pid={2} serial={3}", ok, vid, pid, serial));
                }

                string chosenParent = DeviceInspector.SelectPreferredUsbParentId(new string[]
                {
                    @"USB\VID_21C4&PID_0CD1&MI_00\7&1234ABCD&0&0000",
                    @"USB\VID_21C4&PID_0CD1\0372821050000123",
                    @"USB\ROOT_HUB30\4&11223344&0&0"
                });
                if (!string.Equals(chosenParent, @"USB\VID_21C4&PID_0CD1\0372821050000123", StringComparison.Ordinal))
                {
                    throw new Exception("Composite parent selection did not prefer root USB device: " + chosenParent);
                }

                if (!DeviceInspector.IsPortGeneratedSerial("6&7E781F5&0&4"))
                {
                    throw new Exception("Port-generated serial was not flagged.");
                }
                if (DeviceInspector.IsPortGeneratedSerial("0372821050000123"))
                {
                    throw new Exception("Hardware serial was falsely flagged as port-generated.");
                }

                Console.WriteLine("PASS [6/" + totalTests + "] Composite USB parsing, parent resolution, and port-serial detection");
            }
            catch (Exception ex)
            {
                failures++;
                Console.WriteLine("FAIL [6/" + totalTests + "] Composite USB parsing, parent resolution, and port-serial detection: " + ex.Message);
            }

            // Test 7: Serial prefix boundary rejection
            try
            {
                RegisteredUsbDevice shortSerialKey = new RegisteredUsbDevice
                {
                    Label = "Short Serial Key",
                    VendorId = "21C4",
                    ProductId = "0CD1",
                    SerialNumber = "1234",
                    UsbInstanceId = @"USB\VID_21C4&PID_0CD1\1234",
                    DiskInstanceId = @"USBSTOR\DISK&VEN_LEXAR&PROD_D400\1234&0"
                };

                if (shortSerialKey.MatchesDevicePath(@"USB\VID_21C4&PID_0CD1\12345678"))
                {
                    throw new Exception("Prefix serial 1234 falsely matched 12345678.");
                }
                if (shortSerialKey.MatchesDevicePath(@"USBSTOR\DISK&VEN_LEXAR&PROD_D400\12345678&0"))
                {
                    throw new Exception("Prefix serial 1234 falsely matched USBSTOR 12345678&0.");
                }
                if (!shortSerialKey.MatchesDevicePath(@"USB\VID_21C4&PID_0CD1\1234"))
                {
                    throw new Exception("Exact serial 1234 failed to match.");
                }
                if (!shortSerialKey.MatchesDevicePath(@"USBSTOR\DISK&VEN_LEXAR&PROD_D400\1234&0"))
                {
                    throw new Exception("Exact USBSTOR serial 1234&0 failed to match.");
                }

                Console.WriteLine("PASS [7/" + totalTests + "] Serial prefix boundary rejection");
            }
            catch (Exception ex)
            {
                failures++;
                Console.WriteLine("FAIL [7/" + totalTests + "] Serial prefix boundary rejection: " + ex.Message);
            }

            // Test 8: Config [OnDeserializing] backward compatibility, UTF-8 BOM tolerance, & corrupt JSON handling
            string legacyConfigPath = Path.Combine(Path.GetTempPath(), "usbguard_legacy_" + Guid.NewGuid().ToString("N") + ".json");
            string bomConfigPath = Path.Combine(Path.GetTempPath(), "usbguard_bom_" + Guid.NewGuid().ToString("N") + ".json");
            string corruptConfigPath = Path.Combine(Path.GetTempPath(), "usbguard_corrupt_" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                Encoding utf8NoBom = new UTF8Encoding(false);
                Encoding utf8WithBom = new UTF8Encoding(true);

                // Empty JSON object (no BOM): missing booleans MUST stay true via [OnDeserializing]
                // and must NOT create a .corrupt backup.
                File.WriteAllText(legacyConfigPath, "{}", utf8NoBom);
                AppConfig legacy = ConfigStore.Load(legacyConfigPath);
                if (File.Exists(legacyConfigPath + ".corrupt"))
                {
                    throw new Exception("Empty JSON object unexpectedly triggered corrupt fallback.");
                }
                if (!legacy.DryRun || !legacy.ClearClipboardOnTrigger || !legacy.FloodScreenOnTrigger || !legacy.ScrubFreeRamOnTrigger || legacy.RegisteredDevices == null)
                {
                    throw new Exception(string.Format(
                        "Legacy defaults violated: DryRun={0} Clipboard={1} Flood={2} Scrub={3}",
                        legacy.DryRun, legacy.ClearClipboardOnTrigger, legacy.FloodScreenOnTrigger, legacy.ScrubFreeRamOnTrigger));
                }

                // Legacy JSON (no BOM) with DryRun=false and old schema (no FloodScreen/ScrubFreeRam/ClearClipboard fields).
                // DryRun=false proves deserialization actually succeeded (not fallback to new AppConfig()) while
                // [OnDeserializing] preserved omitted defaults and [OnDeserialized] filtered null entries.
                File.WriteAllText(legacyConfigPath, "{\"DryRun\":false,\"RegisteredDevices\":[null]}", utf8NoBom);
                AppConfig partial = ConfigStore.Load(legacyConfigPath);
                if (File.Exists(legacyConfigPath + ".corrupt"))
                {
                    throw new Exception("Partial legacy config unexpectedly triggered corrupt fallback.");
                }
                if (partial.DryRun || !partial.FloodScreenOnTrigger || !partial.ScrubFreeRamOnTrigger || !partial.ClearClipboardOnTrigger || partial.RegisteredDevices.Count != 0)
                {
                    throw new Exception("Partial legacy config did not preserve defaults or filter null devices.");
                }

                // UTF-8 BOM-prefixed JSON MUST load cleanly without creating a .corrupt backup.
                File.WriteAllText(bomConfigPath, "{\"DryRun\":false,\"ClearClipboardOnTrigger\":false,\"RegisteredDevices\":[]}", utf8WithBom);
                AppConfig bomLoaded = ConfigStore.Load(bomConfigPath);
                if (File.Exists(bomConfigPath + ".corrupt"))
                {
                    throw new Exception("UTF-8 BOM-prefixed config unexpectedly triggered corrupt fallback.");
                }
                if (bomLoaded.DryRun || bomLoaded.ClearClipboardOnTrigger || !bomLoaded.FloodScreenOnTrigger || !bomLoaded.ScrubFreeRamOnTrigger)
                {
                    throw new Exception("UTF-8 BOM-prefixed config did not deserialize expected values.");
                }

                // Corrupt JSON should back up to .corrupt and return safe defaults
                File.WriteAllText(corruptConfigPath, "{ not valid json !!!", utf8NoBom);
                AppConfig recovered = ConfigStore.Load(corruptConfigPath);
                if (!recovered.DryRun || !recovered.FloodScreenOnTrigger || !recovered.ScrubFreeRamOnTrigger)
                {
                    throw new Exception("Corrupt config recovery did not return safe defaults.");
                }
                if (!File.Exists(corruptConfigPath + ".corrupt"))
                {
                    throw new Exception("Corrupt config backup (.corrupt) was not created.");
                }

                Console.WriteLine("PASS [8/" + totalTests + "] Config [OnDeserializing] defaults, UTF-8 BOM handling & corrupt recovery");
            }
            catch (Exception ex)
            {
                failures++;
                Console.WriteLine("FAIL [8/" + totalTests + "] Config [OnDeserializing] defaults, UTF-8 BOM handling & corrupt recovery: " + ex.Message);
            }
            finally
            {
                TryDeleteFile(legacyConfigPath);
                TryDeleteFile(legacyConfigPath + ".corrupt");
                TryDeleteFile(bomConfigPath);
                TryDeleteFile(bomConfigPath + ".corrupt");
                TryDeleteFile(corruptConfigPath);
                TryDeleteFile(corruptConfigPath + ".corrupt");
            }

            // Test 9: MemoryScrubber dry-run scrub & headroom budget math
            try
            {
                long scrubbedBytes;
                bool ok = MemoryScrubber.ScrubFreeRam(true, out scrubbedBytes);
                if (!ok || scrubbedBytes != MemoryScrubber.DryRunDiagnosticBufferBytes)
                {
                    throw new Exception(string.Format("Unexpected dry-run scrub result: ok={0} bytes={1}", ok, scrubbedBytes));
                }

                // 16 GB total, 2 GB available => 25% headroom = 4 GB > 2 GB available => budget MUST be 0 (no paging!)
                ulong lowBudget = MemoryScrubber.ComputeSafeScrubBudgetBytes(
                    16UL * 1024 * 1024 * 1024,
                    2UL * 1024 * 1024 * 1024,
                    8UL * 1024 * 1024 * 1024,
                    128UL * 1024 * 1024 * 1024,
                    true);
                if (lowBudget != 0UL)
                {
                    throw new Exception("Expected 0 budget when available RAM is below headroom, got " + lowBudget);
                }

                // 16 GB total, 10 GB available => 4 GB headroom leaves 6 GB, capped at 1 GB on 64-bit
                ulong highBudget = MemoryScrubber.ComputeSafeScrubBudgetBytes(
                    16UL * 1024 * 1024 * 1024,
                    10UL * 1024 * 1024 * 1024,
                    16UL * 1024 * 1024 * 1024,
                    128UL * 1024 * 1024 * 1024,
                    true);
                if (highBudget == 0UL || highBudget > 1024UL * 1024 * 1024)
                {
                    throw new Exception("Expected bounded non-zero budget (<= 1 GB), got " + highBudget);
                }

                Console.WriteLine("PASS [9/" + totalTests + "] MemoryScrubber dry-run & headroom budget guardrails");
            }
            catch (Exception ex)
            {
                failures++;
                Console.WriteLine("FAIL [9/" + totalTests + "] MemoryScrubber dry-run & headroom budget guardrails: " + ex.Message);
            }

            // Test 10: UsbMonitor DEV_BROADCAST_DEVICEINTERFACE bounds safety
            IntPtr testBuf = IntPtr.Zero;
            try
            {
                if (!string.IsNullOrEmpty(UsbMonitor.ExtractDeviceInterfacePath(IntPtr.Zero, 64)))
                {
                    throw new Exception("Null pointer did not return empty string.");
                }

                string sample = @"\\?\USB#VID_21C4&PID_0CD1#ABC123";
                byte[] nameBytes = Encoding.Unicode.GetBytes(sample); // intentionally NOT null-terminated
                int totalSize = 28 + nameBytes.Length;
                testBuf = Marshal.AllocHGlobal(totalSize + 16);
                // Fill trailing bytes with 'X' to prove reader stops strictly at dbch_size
                byte[] canary = Encoding.Unicode.GetBytes("XXXXXXXX");
                Marshal.Copy(new byte[28], 0, testBuf, 28);
                Marshal.Copy(nameBytes, 0, IntPtr.Add(testBuf, 28), nameBytes.Length);
                Marshal.Copy(canary, 0, IntPtr.Add(testBuf, totalSize), canary.Length);

                if (!string.IsNullOrEmpty(UsbMonitor.ExtractDeviceInterfacePath(testBuf, 28)))
                {
                    throw new Exception("Truncated dbch_size=28 did not return empty string.");
                }

                string extracted = UsbMonitor.ExtractDeviceInterfacePath(testBuf, totalSize);
                if (!string.Equals(extracted, sample, StringComparison.Ordinal))
                {
                    throw new Exception("Bounded extract mismatch: expected '" + sample + "' got '" + extracted + "'");
                }

                Console.WriteLine("PASS [10/" + totalTests + "] DEV_BROADCAST_DEVICEINTERFACE bounds safety");
            }
            catch (Exception ex)
            {
                failures++;
                Console.WriteLine("FAIL [10/" + totalTests + "] DEV_BROADCAST_DEVICEINTERFACE bounds safety: " + ex.Message);
            }
            finally
            {
                if (testBuf != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(testBuf);
                }
            }

            // Test 11: StartupManager executable path extraction
            try
            {
                string quoted = StartupManager.ExtractExecutablePath("\"C:\\Program Files\\USBGuard\\USBGuard.exe\" --dry-run");
                if (!string.Equals(quoted, @"C:\Program Files\USBGuard\USBGuard.exe", StringComparison.Ordinal))
                {
                    throw new Exception("Quoted command parse failed: " + quoted);
                }

                string unquoted = StartupManager.ExtractExecutablePath(@"C:\Tools\USBGuard.exe");
                if (!string.Equals(unquoted, @"C:\Tools\USBGuard.exe", StringComparison.Ordinal))
                {
                    throw new Exception("Unquoted command parse failed: " + unquoted);
                }

                Console.WriteLine("PASS [11/" + totalTests + "] StartupManager command-line parsing");
            }
            catch (Exception ex)
            {
                failures++;
                Console.WriteLine("FAIL [11/" + totalTests + "] StartupManager command-line parsing: " + ex.Message);
            }

            // Test 12: ScreenBlackout non-invasive physical monitor enumeration check
            try
            {
                List<Rectangle> bounds = ScreenBlackout.GetMonitorBounds();
                int monitorCount = ScreenBlackout.GetMonitorCount();
                if (bounds == null || bounds.Count != monitorCount)
                {
                    throw new Exception("Monitor count mismatch between GetMonitorBounds() and GetMonitorCount().");
                }

                StringBuilder monSummary = new StringBuilder();
                for (int i = 0; i < bounds.Count; i++)
                {
                    Rectangle r = bounds[i];
                    if (r.Width <= 0 || r.Height <= 0)
                    {
                        throw new Exception(string.Format("Monitor {0} had non-positive bounds: {1}", i, r));
                    }
                    if (i > 0)
                    {
                        monSummary.Append(", ");
                    }
                    monSummary.AppendFormat("[{0}]=({1},{2},{3}x{4})", i, r.X, r.Y, r.Width, r.Height);
                }

                if (bounds.Count > 0)
                {
                    Rectangle union = ScreenBlackout.ComputeVirtualBounds(bounds);
                    for (int i = 0; i < bounds.Count; i++)
                    {
                        if (!union.Contains(bounds[i]))
                        {
                            throw new Exception(string.Format("Virtual union {0} did not contain monitor {1} {2}", union, i, bounds[i]));
                        }
                    }
                }

                Console.WriteLine(string.Format(
                    "PASS [12/{0}] ScreenBlackout physical monitor detection (DPI={1}, count={2}: {3})",
                    totalTests,
                    _dpiAwarenessMode,
                    bounds.Count,
                    monSummary.Length > 0 ? monSummary.ToString() : "none"));
            }
            catch (Exception ex)
            {
                failures++;
                Console.WriteLine("FAIL [12/" + totalTests + "] ScreenBlackout physical monitor detection: " + ex.Message);
            }

            // Test 13: Multi-monitor normalization & virtual union (including negative coordinates & mixed sizes)
            try
            {
                Rectangle[] synthetic = new Rectangle[]
                {
                    new Rectangle(-1920, 0, 1920, 1080),     // Left secondary (negative X)
                    new Rectangle(0, -1200, 1920, 1200),     // Above secondary (negative Y)
                    new Rectangle(0, 0, 1920, 1080),         // Primary
                    new Rectangle(1920, 0, 1920, 1200),      // Right taller secondary
                    new Rectangle(0, 0, 1920, 1080),         // Duplicate primary
                    new Rectangle(0, 0, 0, 1080),            // Invalid zero width
                    new Rectangle(100, 100, 800, -600)       // Invalid negative height
                };

                List<Rectangle> normalized = ScreenBlackout.NormalizeMonitorBounds(synthetic);
                if (normalized.Count != 4)
                {
                    throw new Exception("Expected 4 valid unique monitors, got " + normalized.Count);
                }
                if (normalized[0].X != -1920 || normalized[1].Y != -1200 || normalized[3].Height != 1200)
                {
                    throw new Exception("Normalized monitor rects lost negative coordinates or dimensions.");
                }

                Rectangle union = ScreenBlackout.ComputeVirtualBounds(normalized);
                Rectangle expectedUnion = new Rectangle(-1920, -1200, 5760, 2400);
                if (union != expectedUnion)
                {
                    throw new Exception(string.Format("Expected virtual union {0}, got {1}", expectedUnion, union));
                }

                Console.WriteLine("PASS [13/" + totalTests + "] Multi-monitor normalization & negative-coordinate union math");
            }
            catch (Exception ex)
            {
                failures++;
                Console.WriteLine("FAIL [13/" + totalTests + "] Multi-monitor normalization & negative-coordinate union math: " + ex.Message);
            }

            return failures == 0 ? 0 : 1;
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
            }
        }
    }
}
