using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace USBGuard
{
    [DataContract]
    public class RegisteredUsbDevice
    {
        [DataMember]
        public string Label { get; set; }

        [DataMember]
        public string FriendlyName { get; set; }

        [DataMember]
        public string VendorId { get; set; }

        [DataMember]
        public string ProductId { get; set; }

        [DataMember]
        public string SerialNumber { get; set; }

        [DataMember]
        public string UsbInstanceId { get; set; }

        [DataMember]
        public string DiskInstanceId { get; set; }

        [DataMember]
        public string AddedAt { get; set; }

        public bool MatchesDevicePath(string normalizedInstanceId)
        {
            if (string.IsNullOrEmpty(normalizedInstanceId))
            {
                return false;
            }

            string candidate = normalizedInstanceId.Trim().ToUpperInvariant();

            if (!string.IsNullOrEmpty(UsbInstanceId) &&
                string.Equals(UsbInstanceId.Trim(), candidate, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (!string.IsNullOrEmpty(DiskInstanceId) &&
                string.Equals(DiskInstanceId.Trim(), candidate, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (!string.IsNullOrEmpty(SerialNumber))
            {
                string serialUpper = SerialNumber.Trim().ToUpperInvariant();

                int sepIndex = Math.Max(candidate.LastIndexOf('\\'), candidate.LastIndexOf('#'));
                string candidateSerial = (sepIndex >= 0 && sepIndex + 1 < candidate.Length)
                    ? candidate.Substring(sepIndex + 1).Trim()
                    : string.Empty;

                bool isStorageClass =
                    candidate.StartsWith("USBSTOR\\", StringComparison.OrdinalIgnoreCase) ||
                    candidate.StartsWith("SCSI\\", StringComparison.OrdinalIgnoreCase);

                if (isStorageClass)
                {
                    int ampIndex = candidateSerial.LastIndexOf('&');
                    if (ampIndex > 0)
                    {
                        candidateSerial = candidateSerial.Substring(0, ampIndex);
                    }

                    // USBSTOR/SCSI paths do not carry VID/PID tokens; allow serial fallback
                    // only for real hardware serials (port-generated serials contain '&').
                    if (serialUpper.IndexOf('&') < 0 &&
                        string.Equals(candidateSerial, serialUpper, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                else if (!string.IsNullOrEmpty(VendorId) && !string.IsNullOrEmpty(ProductId))
                {
                    string vidPidToken = string.Format("VID_{0}&PID_{1}", VendorId.Trim().ToUpperInvariant(), ProductId.Trim().ToUpperInvariant());
                    string vidPidSlash = vidPidToken + "\\";
                    string vidPidAmp = vidPidToken + "&";
                    bool hasVidPid = candidate.Contains(vidPidSlash) || candidate.Contains(vidPidAmp);

                    if (hasVidPid &&
                        string.Equals(candidateSerial, serialUpper, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }

            return false;
        }
    }

    [DataContract]
    public class AppConfig
    {
        [DataMember]
        public bool DryRun { get; set; }

        [DataMember]
        public bool ClearClipboardOnTrigger { get; set; }

        [DataMember]
        public bool FloodScreenOnTrigger { get; set; }

        [DataMember]
        public bool ScrubFreeRamOnTrigger { get; set; }

        [DataMember]
        public List<RegisteredUsbDevice> RegisteredDevices { get; set; }

        public AppConfig()
        {
            ApplyDefaults();
        }

        [OnDeserializing]
        private void OnDeserializing(StreamingContext context)
        {
            ApplyDefaults();
        }

        [OnDeserialized]
        private void OnDeserialized(StreamingContext context)
        {
            if (RegisteredDevices == null)
            {
                RegisteredDevices = new List<RegisteredUsbDevice>();
            }
            else
            {
                for (int i = RegisteredDevices.Count - 1; i >= 0; i--)
                {
                    if (RegisteredDevices[i] == null)
                    {
                        RegisteredDevices.RemoveAt(i);
                    }
                }
            }
        }

        private void ApplyDefaults()
        {
            DryRun = true;
            ClearClipboardOnTrigger = true;
            FloodScreenOnTrigger = true;
            ScrubFreeRamOnTrigger = true;
            if (RegisteredDevices == null)
            {
                RegisteredDevices = new List<RegisteredUsbDevice>();
            }
        }
    }

    public static class ConfigStore
    {
        private static readonly object LogLock = new object();
        private static readonly object ConfigLock = new object();

        public static string ConfigPath
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.json"); }
        }

        public static string LogPath
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "usbguard.log"); }
        }

        public static AppConfig Load(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return new AppConfig();
            }

            lock (ConfigLock)
            {
                try
                {
                    using (FileStream fs = File.OpenRead(path))
                    {
                        // Strip leading UTF-8 BOM (0xEF 0xBB 0xBF) if present so manually edited
                        // UTF-8-with-BOM files load cleanly without corrupting/resetting config.
                        if (fs.Length >= 3)
                        {
                            int b0 = fs.ReadByte();
                            int b1 = fs.ReadByte();
                            int b2 = fs.ReadByte();
                            if (!(b0 == 0xEF && b1 == 0xBB && b2 == 0xBF))
                            {
                                fs.Position = 0;
                            }
                        }

                        DataContractJsonSerializer serializer = new DataContractJsonSerializer(typeof(AppConfig));
                        AppConfig loaded = serializer.ReadObject(fs) as AppConfig;
                        if (loaded == null)
                        {
                            return new AppConfig();
                        }

                        if (loaded.RegisteredDevices == null)
                        {
                            loaded.RegisteredDevices = new List<RegisteredUsbDevice>();
                        }

                        return loaded;
                    }
                }
                catch (Exception ex)
                {
                    AppendLog("WARNING: Failed to load config \"" + path + "\": " + ex.Message + " (backing up corrupt config and using safe defaults).");
                    try
                    {
                        File.Copy(path, path + ".corrupt", true);
                    }
                    catch
                    {
                        // Best-effort backup of corrupt config.
                    }
                    return new AppConfig();
                }
            }
        }

        public static void Save(AppConfig config, string path)
        {
            if (config == null || string.IsNullOrEmpty(path))
            {
                return;
            }

            if (config.RegisteredDevices == null)
            {
                config.RegisteredDevices = new List<RegisteredUsbDevice>();
            }

            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            lock (ConfigLock)
            {
                string tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (FileStream fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        DataContractJsonSerializer serializer = new DataContractJsonSerializer(typeof(AppConfig));
                        serializer.WriteObject(fs, config);
                        fs.Flush(true);
                    }

                    if (File.Exists(path))
                    {
                        try
                        {
                            File.Replace(tempPath, path, path + ".bak", true);
                        }
                        catch
                        {
                            File.Delete(path);
                            File.Move(tempPath, path);
                        }
                    }
                    else
                    {
                        File.Move(tempPath, path);
                    }
                }
                finally
                {
                    try
                    {
                        if (File.Exists(tempPath))
                        {
                            File.Delete(tempPath);
                        }
                    }
                    catch
                    {
                        // Best-effort cleanup of temp file.
                    }
                }
            }
        }

        public static void AppendLog(string message)
        {
            AppendLogTo(LogPath, message);
        }

        public static void AppendLogTo(string logFilePath, string message)
        {
            if (string.IsNullOrEmpty(logFilePath))
            {
                return;
            }

            try
            {
                string line = string.Format("[{0}] {1}{2}",
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
                    message,
                    Environment.NewLine);

                lock (LogLock)
                {
                    File.AppendAllText(logFilePath, line, Encoding.UTF8);
                }
            }
            catch
            {
                // Best-effort logging; never block trigger path on file lock.
            }
        }
    }
}
