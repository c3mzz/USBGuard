using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace USBGuard
{
    public class DetectedUsbDevice
    {
        public string FriendlyName { get; set; }
        public string Manufacturer { get; set; }
        public string VendorId { get; set; }
        public string ProductId { get; set; }
        public string SerialNumber { get; set; }
        public string UsbInstanceId { get; set; }
        public string DiskInstanceId { get; set; }
        public bool IsStorage { get; set; }
        public bool IsLexarD400Hint { get; set; }

        public RegisteredUsbDevice ToRegisteredDevice(string customLabel)
        {
            string label = string.IsNullOrEmpty(customLabel) ? FriendlyName : customLabel.Trim();
            return new RegisteredUsbDevice
            {
                Label = label,
                FriendlyName = FriendlyName,
                VendorId = VendorId,
                ProductId = ProductId,
                SerialNumber = SerialNumber,
                UsbInstanceId = UsbInstanceId,
                DiskInstanceId = DiskInstanceId,
                AddedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
            };
        }
    }

    public static class DeviceInspector
    {
        public static readonly Guid GUID_DEVINTERFACE_DISK = new Guid("53F56307-B6BF-11D0-94F2-00A0C91EFB8B");
        public static readonly Guid GUID_DEVINTERFACE_USB_DEVICE = new Guid("A5DCBF10-6530-11D2-901F-00C04FB951ED");

        private const int DIGCF_PRESENT = 0x00000002;
        private const int DIGCF_DEVICEINTERFACE = 0x00000010;
        private const int SPDRP_DEVICEDESC = 0x00000000;
        private const int SPDRP_MFG = 0x0000000B;
        private const int SPDRP_FRIENDLYNAME = 0x0000000C;
        private const int CR_SUCCESS = 0;

        private static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);
        private static readonly Regex UsbVidPidSerialRegex = new Regex(
            @"VID_([0-9A-F]{4})&PID_([0-9A-F]{4})(?:&[^\\]+)?\\(.+)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVINFO_DATA
        {
            public uint cbSize;
            public Guid ClassGuid;
            public uint DevInst;
            public IntPtr Reserved;
        }

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevsW(
            ref Guid classGuid,
            string enumerator,
            IntPtr hwndParent,
            int flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInfo(
            IntPtr deviceInfoSet,
            uint memberIndex,
            ref SP_DEVINFO_DATA deviceInfoData);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiGetDeviceInstanceIdW(
            IntPtr deviceInfoSet,
            ref SP_DEVINFO_DATA deviceInfoData,
            StringBuilder deviceInstanceId,
            int deviceInstanceIdSize,
            out int requiredSize);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiGetDeviceRegistryPropertyW(
            IntPtr deviceInfoSet,
            ref SP_DEVINFO_DATA deviceInfoData,
            int property,
            out uint propertyRegDataType,
            byte[] propertyBuffer,
            int propertyBufferSize,
            out int requiredSize);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

        [DllImport("cfgmgr32.dll", SetLastError = true)]
        private static extern int CM_Get_Parent(out uint pdnDevInst, uint dnDevInst, int ulFlags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int CM_Get_Device_IDW(uint dnDevInst, StringBuilder buffer, int bufferLen, int ulFlags);

        public static string NormalizeDevicePathToInstanceId(string rawDevicePath)
        {
            if (string.IsNullOrEmpty(rawDevicePath))
            {
                return string.Empty;
            }

            string normalized = rawDevicePath.Trim('\0', ' ', '\t', '\r', '\n');

            if (normalized.StartsWith(@"\\?\", StringComparison.Ordinal) ||
                normalized.StartsWith(@"\\.\", StringComparison.Ordinal))
            {
                normalized = normalized.Substring(4);
            }

            int guidIndex = normalized.IndexOf("#{", StringComparison.Ordinal);
            if (guidIndex >= 0)
            {
                normalized = normalized.Substring(0, guidIndex);
            }

            normalized = normalized.Replace('#', '\\').Trim();
            return normalized.ToUpperInvariant();
        }

        public static bool ParseUsbInstanceId(string instanceId, out string vid, out string pid, out string serial)
        {
            vid = string.Empty;
            pid = string.Empty;
            serial = string.Empty;

            if (string.IsNullOrEmpty(instanceId))
            {
                return false;
            }

            string upper = instanceId.Trim().ToUpperInvariant();
            Match match = UsbVidPidSerialRegex.Match(upper);
            if (!match.Success)
            {
                return false;
            }

            vid = match.Groups[1].Value;
            pid = match.Groups[2].Value;
            serial = match.Groups[3].Value.Trim();

            if (upper.StartsWith("USBSTOR\\", StringComparison.OrdinalIgnoreCase) ||
                upper.StartsWith("SCSI\\", StringComparison.OrdinalIgnoreCase))
            {
                int ampIndex = serial.LastIndexOf('&');
                if (ampIndex > 0)
                {
                    serial = serial.Substring(0, ampIndex);
                }
            }

            return true;
        }

        public static bool IsPortGeneratedSerial(string serial)
        {
            return !string.IsNullOrEmpty(serial) && serial.Contains("&");
        }

        public static List<DetectedUsbDevice> GetConnectedUsbDevices(bool includeNonStorage)
        {
            List<DetectedUsbDevice> results = new List<DetectedUsbDevice>();
            HashSet<string> seenUsbIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Pass 1: USB storage devices (flash drives, UASP/USB3 drives, external USB disks)
            EnumerateInterfaceDevices(GUID_DEVINTERFACE_DISK, delegate(IntPtr devInfoSet, SP_DEVINFO_DATA devInfo, string diskId)
            {
                string usbParentId = FindParentUsbInstanceId(devInfo.DevInst);
                if (!diskId.StartsWith("USBSTOR\\", StringComparison.OrdinalIgnoreCase) &&
                    string.IsNullOrEmpty(usbParentId))
                {
                    return;
                }

                string friendlyName = GetRegistryPropertyString(devInfoSet, ref devInfo, SPDRP_FRIENDLYNAME);
                if (string.IsNullOrEmpty(friendlyName))
                {
                    friendlyName = GetRegistryPropertyString(devInfoSet, ref devInfo, SPDRP_DEVICEDESC);
                }
                if (string.IsNullOrEmpty(friendlyName))
                {
                    friendlyName = "USB Storage Drive";
                }

                string manufacturer = GetRegistryPropertyString(devInfoSet, ref devInfo, SPDRP_MFG);

                string vid;
                string pid;
                string serial;
                if (!ParseUsbInstanceId(usbParentId, out vid, out pid, out serial))
                {
                    vid = string.Empty;
                    pid = string.Empty;
                    serial = ExtractSerialFromUsbStorId(diskId);
                }

                if (!string.IsNullOrEmpty(usbParentId))
                {
                    seenUsbIds.Add(usbParentId);
                }

                bool lexarHint = IsLexarD400Match(friendlyName, diskId, manufacturer);

                results.Add(new DetectedUsbDevice
                {
                    FriendlyName = friendlyName,
                    Manufacturer = manufacturer,
                    VendorId = vid,
                    ProductId = pid,
                    SerialNumber = serial,
                    UsbInstanceId = usbParentId,
                    DiskInstanceId = diskId.ToUpperInvariant(),
                    IsStorage = true,
                    IsLexarD400Hint = lexarHint
                });
            });

            // Pass 2: Optionally include all other USB devices (for non-storage keys/dongles)
            if (includeNonStorage)
            {
                EnumerateInterfaceDevices(GUID_DEVINTERFACE_USB_DEVICE, delegate(IntPtr devInfoSet, SP_DEVINFO_DATA devInfo, string usbId)
                {
                    string upperUsbId = usbId.ToUpperInvariant();
                    if (!upperUsbId.StartsWith("USB\\VID_", StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }

                    if (seenUsbIds.Contains(upperUsbId))
                    {
                        return;
                    }

                    string friendlyName = GetRegistryPropertyString(devInfoSet, ref devInfo, SPDRP_FRIENDLYNAME);
                    if (string.IsNullOrEmpty(friendlyName))
                    {
                        friendlyName = GetRegistryPropertyString(devInfoSet, ref devInfo, SPDRP_DEVICEDESC);
                    }
                    if (string.IsNullOrEmpty(friendlyName))
                    {
                        friendlyName = "USB Device";
                    }

                    string manufacturer = GetRegistryPropertyString(devInfoSet, ref devInfo, SPDRP_MFG);

                    string vid;
                    string pid;
                    string serial;
                    ParseUsbInstanceId(upperUsbId, out vid, out pid, out serial);

                    seenUsbIds.Add(upperUsbId);

                    results.Add(new DetectedUsbDevice
                    {
                        FriendlyName = friendlyName,
                        Manufacturer = manufacturer,
                        VendorId = vid,
                        ProductId = pid,
                        SerialNumber = serial,
                        UsbInstanceId = upperUsbId,
                        DiskInstanceId = string.Empty,
                        IsStorage = false,
                        IsLexarD400Hint = IsLexarD400Match(friendlyName, upperUsbId, manufacturer)
                    });
                });
            }

            results.Sort(delegate(DetectedUsbDevice a, DetectedUsbDevice b)
            {
                int lexarCmp = b.IsLexarD400Hint.CompareTo(a.IsLexarD400Hint);
                if (lexarCmp != 0)
                {
                    return lexarCmp;
                }

                int storageCmp = b.IsStorage.CompareTo(a.IsStorage);
                if (storageCmp != 0)
                {
                    return storageCmp;
                }

                return string.Compare(a.FriendlyName, b.FriendlyName, StringComparison.OrdinalIgnoreCase);
            });

            return results;
        }

        public static List<RegisteredUsbDevice> GetConnectedRegisteredDevices(List<RegisteredUsbDevice> registered)
        {
            List<RegisteredUsbDevice> connected = new List<RegisteredUsbDevice>();
            if (registered == null || registered.Count == 0)
            {
                return connected;
            }

            List<string> presentIds = new List<string>();
            EnumerateInterfaceDevices(GUID_DEVINTERFACE_DISK, delegate(IntPtr devInfoSet, SP_DEVINFO_DATA devInfo, string diskId)
            {
                presentIds.Add(diskId.ToUpperInvariant());
                string usbParentId = FindParentUsbInstanceId(devInfo.DevInst);
                if (!string.IsNullOrEmpty(usbParentId))
                {
                    presentIds.Add(usbParentId);
                }
            });
            EnumerateInterfaceDevices(GUID_DEVINTERFACE_USB_DEVICE, delegate(IntPtr devInfoSet, SP_DEVINFO_DATA devInfo, string usbId)
            {
                presentIds.Add(usbId.ToUpperInvariant());
            });

            for (int i = 0; i < registered.Count; i++)
            {
                RegisteredUsbDevice reg = registered[i];
                if (reg == null)
                {
                    continue;
                }
                for (int j = 0; j < presentIds.Count; j++)
                {
                    if (reg.MatchesDevicePath(presentIds[j]))
                    {
                        connected.Add(reg);
                        break;
                    }
                }
            }

            return connected;
        }

        private delegate void EnumDeviceCallback(IntPtr devInfoSet, SP_DEVINFO_DATA devInfo, string instanceId);

        private static void EnumerateInterfaceDevices(Guid interfaceGuid, EnumDeviceCallback callback)
        {
            Guid guid = interfaceGuid;
            IntPtr devInfoSet = SetupDiGetClassDevsW(ref guid, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            if (devInfoSet == IntPtr.Zero || devInfoSet == INVALID_HANDLE_VALUE)
            {
                return;
            }

            try
            {
                uint index = 0;
                while (true)
                {
                    SP_DEVINFO_DATA devInfo = new SP_DEVINFO_DATA();
                    devInfo.cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVINFO_DATA));

                    if (!SetupDiEnumDeviceInfo(devInfoSet, index, ref devInfo))
                    {
                        break;
                    }

                    index++;
                    string instanceId = GetDeviceInstanceId(devInfoSet, ref devInfo);
                    if (!string.IsNullOrEmpty(instanceId))
                    {
                        callback(devInfoSet, devInfo, instanceId);
                    }
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(devInfoSet);
            }
        }

        private static string GetDeviceInstanceId(IntPtr devInfoSet, ref SP_DEVINFO_DATA devInfo)
        {
            StringBuilder sb = new StringBuilder(512);
            int requiredSize;
            if (SetupDiGetDeviceInstanceIdW(devInfoSet, ref devInfo, sb, sb.Capacity, out requiredSize))
            {
                return sb.ToString();
            }

            if (requiredSize > sb.Capacity)
            {
                StringBuilder larger = new StringBuilder(requiredSize + 16);
                if (SetupDiGetDeviceInstanceIdW(devInfoSet, ref devInfo, larger, larger.Capacity, out requiredSize))
                {
                    return larger.ToString();
                }
            }

            return string.Empty;
        }

        private static string GetRegistryPropertyString(IntPtr devInfoSet, ref SP_DEVINFO_DATA devInfo, int property)
        {
            uint regType;
            int requiredSize;
            byte[] buffer = new byte[512];
            if (!SetupDiGetDeviceRegistryPropertyW(devInfoSet, ref devInfo, property, out regType, buffer, buffer.Length, out requiredSize))
            {
                if (requiredSize <= 0)
                {
                    return string.Empty;
                }

                buffer = new byte[requiredSize];
                if (!SetupDiGetDeviceRegistryPropertyW(devInfoSet, ref devInfo, property, out regType, buffer, buffer.Length, out requiredSize))
                {
                    return string.Empty;
                }
            }

            int byteCount = Math.Min(requiredSize, buffer.Length) & ~1;
            if (byteCount <= 2)
            {
                return string.Empty;
            }

            return Encoding.Unicode.GetString(buffer, 0, byteCount).TrimEnd('\0').Trim();
        }

        public static string SelectPreferredUsbParentId(IList<string> ancestorIds)
        {
            if (ancestorIds == null || ancestorIds.Count == 0)
            {
                return string.Empty;
            }

            string compositeFallback = string.Empty;
            for (int i = 0; i < ancestorIds.Count; i++)
            {
                string raw = ancestorIds[i];
                if (string.IsNullOrEmpty(raw))
                {
                    continue;
                }

                string parentId = raw.Trim().ToUpperInvariant();
                if (!parentId.StartsWith("USB\\VID_", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Composite USB interfaces (USB\VID_...&MI_00\<port-id>) sit under the real
                // root USB device (USB\VID_...&PID_...\<hw-serial>). Prefer the non-MI parent.
                if (parentId.IndexOf("&MI_", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    return parentId;
                }

                if (string.IsNullOrEmpty(compositeFallback))
                {
                    compositeFallback = parentId;
                }
            }

            return compositeFallback;
        }

        private static string FindParentUsbInstanceId(uint devInst)
        {
            List<string> ancestors = new List<string>();
            uint current = devInst;
            for (int depth = 0; depth < 8; depth++)
            {
                uint parent;
                if (CM_Get_Parent(out parent, current, 0) != CR_SUCCESS)
                {
                    break;
                }

                StringBuilder sb = new StringBuilder(512);
                if (CM_Get_Device_IDW(parent, sb, sb.Capacity, 0) == CR_SUCCESS)
                {
                    string parentId = sb.ToString().Trim().ToUpperInvariant();
                    if (!string.IsNullOrEmpty(parentId))
                    {
                        ancestors.Add(parentId);
                    }
                }

                current = parent;
            }

            return SelectPreferredUsbParentId(ancestors);
        }

        private static string ExtractSerialFromUsbStorId(string diskId)
        {
            if (string.IsNullOrEmpty(diskId))
            {
                return string.Empty;
            }

            int lastSlash = diskId.LastIndexOf('\\');
            if (lastSlash < 0 || lastSlash + 1 >= diskId.Length)
            {
                return string.Empty;
            }

            string tail = diskId.Substring(lastSlash + 1).Trim().ToUpperInvariant();
            int ampIndex = tail.LastIndexOf('&');
            if (ampIndex > 0)
            {
                tail = tail.Substring(0, ampIndex);
            }
            return tail;
        }

        private static bool IsLexarD400Match(string friendlyName, string instanceId, string manufacturer)
        {
            string combined = string.Format("{0} {1} {2}",
                friendlyName ?? string.Empty,
                instanceId ?? string.Empty,
                manufacturer ?? string.Empty).ToUpperInvariant();

            return combined.Contains("LEXAR") || combined.Contains("D400");
        }
    }
}
