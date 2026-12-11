using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace USBGuard
{
    public sealed class UsbMonitor : NativeWindow, IDisposable
    {
        private const int WM_POWERBROADCAST = 0x0218;
        private const int PBT_APMSUSPEND = 0x0004;
        private const int PBT_APMRESUMESUSPEND = 0x0007;
        private const int PBT_APMRESUMEAUTOMATIC = 0x0012;

        private const int WM_DEVICECHANGE = 0x0219;
        private const int DBT_DEVNODES_CHANGED = 0x0007;
        private const int DBT_DEVICEARRIVAL = 0x8000;
        private const int DBT_DEVICEREMOVECOMPLETE = 0x8004;
        private const int DBT_DEVTYP_DEVICEINTERFACE = 0x00000005;
        private const int DEVICE_NOTIFY_WINDOW_HANDLE = 0x00000000;

        private static readonly int HeaderSize = Marshal.SizeOf(typeof(DEV_BROADCAST_HDR));
        private static readonly int DeviceInterfaceNameOffset =
            Marshal.OffsetOf(typeof(DEV_BROADCAST_DEVICEINTERFACE), "dbcc_name").ToInt32();

        private readonly int _taskbarCreatedMsg;
        private IntPtr _usbNotifyHandle = IntPtr.Zero;
        private IntPtr _diskNotifyHandle = IntPtr.Zero;
        private bool _disposed = false;

        public event Action<string> DeviceArrived;
        public event Action<string> DeviceRemoved;
        public event Action DevNodesChanged;
        public event Action PowerSuspending;
        public event Action PowerResumed;
        public event Action TaskbarCreated;

        [StructLayout(LayoutKind.Sequential)]
        private struct DEV_BROADCAST_HDR
        {
            public int dbch_size;
            public int dbch_devicetype;
            public int dbch_reserved;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DEV_BROADCAST_DEVICEINTERFACE
        {
            public int dbcc_size;
            public int dbcc_devicetype;
            public int dbcc_reserved;
            public Guid dbcc_classguid;
            public short dbcc_name;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr RegisterDeviceNotificationW(
            IntPtr hRecipient,
            IntPtr notificationFilter,
            int flags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterDeviceNotification(IntPtr handle);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint RegisterWindowMessageW(string lpString);

        public UsbMonitor()
        {
            uint taskbarMsg = RegisterWindowMessageW("TaskbarCreated");
            _taskbarCreatedMsg = unchecked((int)taskbarMsg);

            CreateParams cp = new CreateParams();
            cp.Caption = "USBGuardHiddenMonitor";
            CreateHandle(cp);

            _usbNotifyHandle = RegisterInterface(DeviceInspector.GUID_DEVINTERFACE_USB_DEVICE);
            if (_usbNotifyHandle == IntPtr.Zero)
            {
                ConfigStore.AppendLog("WARNING RegisterDeviceNotificationW(USB) failed Win32=" + Marshal.GetLastWin32Error());
            }

            _diskNotifyHandle = RegisterInterface(DeviceInspector.GUID_DEVINTERFACE_DISK);
            if (_diskNotifyHandle == IntPtr.Zero)
            {
                ConfigStore.AppendLog("WARNING RegisterDeviceNotificationW(DISK) failed Win32=" + Marshal.GetLastWin32Error());
            }
        }

        public static string ExtractDeviceInterfacePath(IntPtr lParam, int bufferSizeBytes)
        {
            if (lParam == IntPtr.Zero || bufferSizeBytes <= DeviceInterfaceNameOffset)
            {
                return string.Empty;
            }

            int availableBytes = bufferSizeBytes - DeviceInterfaceNameOffset;
            int maxChars = availableBytes / 2;
            if (maxChars <= 0)
            {
                return string.Empty;
            }

            if (maxChars > 4096)
            {
                maxChars = 4096;
            }

            IntPtr namePtr = IntPtr.Add(lParam, DeviceInterfaceNameOffset);
            string raw = Marshal.PtrToStringUni(namePtr, maxChars);
            if (string.IsNullOrEmpty(raw))
            {
                return string.Empty;
            }

            int nullIndex = raw.IndexOf('\0');
            if (nullIndex >= 0)
            {
                raw = raw.Substring(0, nullIndex);
            }

            return raw;
        }

        private IntPtr RegisterInterface(Guid interfaceGuid)
        {
            DEV_BROADCAST_DEVICEINTERFACE filter = new DEV_BROADCAST_DEVICEINTERFACE();
            filter.dbcc_size = Marshal.SizeOf(typeof(DEV_BROADCAST_DEVICEINTERFACE));
            filter.dbcc_devicetype = DBT_DEVTYP_DEVICEINTERFACE;
            filter.dbcc_reserved = 0;
            filter.dbcc_classguid = interfaceGuid;
            filter.dbcc_name = 0;

            IntPtr buffer = Marshal.AllocHGlobal(filter.dbcc_size);
            try
            {
                Marshal.StructureToPtr(filter, buffer, false);
                return RegisterDeviceNotificationW(Handle, buffer, DEVICE_NOTIFY_WINDOW_HANDLE);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        protected override void WndProc(ref Message m)
        {
            try
            {
                if (_taskbarCreatedMsg != 0 && m.Msg == _taskbarCreatedMsg)
                {
                    if (TaskbarCreated != null)
                    {
                        TaskbarCreated();
                    }
                }
                else if (m.Msg == WM_POWERBROADCAST)
                {
                    int powerEvent = unchecked((int)m.WParam.ToInt64()) & 0xFFFF;
                    if (powerEvent == PBT_APMSUSPEND)
                    {
                        if (PowerSuspending != null)
                        {
                            PowerSuspending();
                        }
                    }
                    else if (powerEvent == PBT_APMRESUMEAUTOMATIC || powerEvent == PBT_APMRESUMESUSPEND)
                    {
                        if (PowerResumed != null)
                        {
                            PowerResumed();
                        }
                    }
                }
                else if (m.Msg == WM_DEVICECHANGE)
                {
                    int dbtEvent = unchecked((int)m.WParam.ToInt64()) & 0xFFFF;
                    bool isArrival = (dbtEvent == DBT_DEVICEARRIVAL);
                    bool isRemoval = (dbtEvent == DBT_DEVICEREMOVECOMPLETE);
                    bool isDevNodes = (dbtEvent == DBT_DEVNODES_CHANGED);

                    if (isDevNodes)
                    {
                        if (DevNodesChanged != null)
                        {
                            DevNodesChanged();
                        }
                    }
                    else if ((isArrival || isRemoval) && m.LParam != IntPtr.Zero)
                    {
                        DEV_BROADCAST_HDR header = (DEV_BROADCAST_HDR)Marshal.PtrToStructure(
                            m.LParam,
                            typeof(DEV_BROADCAST_HDR));

                        if (header.dbch_size >= HeaderSize &&
                            header.dbch_devicetype == DBT_DEVTYP_DEVICEINTERFACE &&
                            header.dbch_size > DeviceInterfaceNameOffset)
                        {
                            string rawDevicePath = ExtractDeviceInterfacePath(m.LParam, header.dbch_size);
                            string normalizedId = DeviceInspector.NormalizeDevicePathToInstanceId(rawDevicePath);

                            if (!string.IsNullOrEmpty(normalizedId))
                            {
                                if (isArrival && DeviceArrived != null)
                                {
                                    DeviceArrived(normalizedId);
                                }
                                else if (isRemoval && DeviceRemoved != null)
                                {
                                    DeviceRemoved(normalizedId);
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ConfigStore.AppendLog("WARNING UsbMonitor.WndProc exception: " + ex.Message);
            }

            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;

            if (_usbNotifyHandle != IntPtr.Zero)
            {
                UnregisterDeviceNotification(_usbNotifyHandle);
                _usbNotifyHandle = IntPtr.Zero;
            }

            if (_diskNotifyHandle != IntPtr.Zero)
            {
                UnregisterDeviceNotification(_diskNotifyHandle);
                _diskNotifyHandle = IntPtr.Zero;
            }

            if (Handle != IntPtr.Zero)
            {
                DestroyHandle();
            }
        }
    }
}
