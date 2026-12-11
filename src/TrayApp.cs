using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace USBGuard
{
    public enum GuardState
    {
        NoDevicesRegistered,
        Disarmed,
        WaitingForUsb,
        Armed,
        TriggeredDryRun
    }

    public sealed class TrayApp : ApplicationContext
    {
        private const int ResumeGraceMs = 4000;

        private readonly AppConfig _config;
        private readonly UsbMonitor _usbMonitor;
        private readonly NotifyIcon _notifyIcon;
        private readonly ContextMenuStrip _menu;
        private readonly Timer _arrivalRecheckTimer;
        private readonly Timer _resumeGraceTimer;
        private readonly Font _statusBoldFont;

        private readonly ToolStripMenuItem _statusItem;
        private readonly ToolStripMenuItem _manageItem;
        private readonly ToolStripMenuItem _monitoringItem;
        private readonly ToolStripMenuItem _dryRunItem;
        private readonly ToolStripMenuItem _floodScreenItem;
        private readonly ToolStripMenuItem _scrubRamItem;
        private readonly ToolStripMenuItem _clipboardItem;
        private readonly ToolStripMenuItem _startupItem;
        private readonly ToolStripMenuItem _openLogItem;
        private readonly ToolStripMenuItem _exitItem;

        private GuardState _state = GuardState.WaitingForUsb;
        private bool _monitoringEnabled = true;
        private bool _forceDryRunSession = false;
        private bool _isSuspended = false;
        private bool _inResumeGrace = false;
        private bool _wasArmedBeforeSuspend = false;
        private List<RegisteredUsbDevice> _armedDevicesBeforeSuspend = new List<RegisteredUsbDevice>();
        private List<RegisteredUsbDevice> _presentDevices = new List<RegisteredUsbDevice>();
        private DateTime _lastTriggerUtc = DateTime.MinValue;
        private Icon _currentTrayIcon = null;
        private IntPtr _currentIconHandle = IntPtr.Zero;
        private bool _hasCachedBadgeColor = false;
        private Color _lastBadgeColor = Color.Empty;
        private ManageDevicesForm _manageForm = null;
        private Form _dryRunAlertForm = null;
        private bool _suppressAlertClosedRefresh = false;
        private bool _cleanedUp = false;

        private bool IsEffectiveDryRun
        {
            get { return _forceDryRunSession || _config.DryRun; }
        }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        public TrayApp(bool forceDryRun)
        {
            _config = ConfigStore.Load(ConfigStore.ConfigPath);
            _forceDryRunSession = forceDryRun;

            _menu = new ContextMenuStrip();
            _statusBoldFont = new Font(_menu.Font, FontStyle.Bold);

            _statusItem = new ToolStripMenuItem("Status: Starting...");
            _statusItem.Enabled = false;
            _statusItem.Font = _statusBoldFont;

            _manageItem = new ToolStripMenuItem("Manage Registered USB Keys...");
            _manageItem.Click += delegate(object s, EventArgs e) { ShowManageDialog(); };

            _monitoringItem = new ToolStripMenuItem("Monitoring Enabled (Arm / Disarm)");
            _monitoringItem.CheckOnClick = false;
            _monitoringItem.Checked = true;
            _monitoringItem.Click += OnToggleMonitoring;

            _dryRunItem = new ToolStripMenuItem("Dry-Run Mode (Alert Only, No Shutdown)");
            _dryRunItem.CheckOnClick = false;
            _dryRunItem.Checked = IsEffectiveDryRun;
            _dryRunItem.Click += OnToggleDryRun;

            _floodScreenItem = new ToolStripMenuItem("Flood Screen on Trigger (Anti-Forensics)");
            _floodScreenItem.CheckOnClick = false;
            _floodScreenItem.Checked = _config.FloodScreenOnTrigger;
            _floodScreenItem.Click += OnToggleFloodScreen;

            _scrubRamItem = new ToolStripMenuItem("Scrub Free RAM on Trigger (Best-Effort)");
            _scrubRamItem.CheckOnClick = false;
            _scrubRamItem.Checked = _config.ScrubFreeRamOnTrigger;
            _scrubRamItem.Click += OnToggleScrubRam;

            _clipboardItem = new ToolStripMenuItem("Clear Clipboard on Trigger");
            _clipboardItem.CheckOnClick = false;
            _clipboardItem.Checked = _config.ClearClipboardOnTrigger;
            _clipboardItem.Click += OnToggleClipboard;

            _startupItem = new ToolStripMenuItem("Start with Windows");
            _startupItem.CheckOnClick = false;
            _startupItem.Checked = StartupManager.IsEnabled();
            _startupItem.Click += OnToggleStartup;

            _openLogItem = new ToolStripMenuItem("Open Event Log");
            _openLogItem.Click += OnOpenLog;

            _exitItem = new ToolStripMenuItem("Exit");
            _exitItem.Click += OnExit;

            _menu.Items.Add(_statusItem);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(_manageItem);
            _menu.Items.Add(_monitoringItem);
            _menu.Items.Add(_dryRunItem);
            _menu.Items.Add(_floodScreenItem);
            _menu.Items.Add(_scrubRamItem);
            _menu.Items.Add(_clipboardItem);
            _menu.Items.Add(_startupItem);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(_openLogItem);
            _menu.Items.Add(_exitItem);

            _notifyIcon = new NotifyIcon();
            _notifyIcon.ContextMenuStrip = _menu;
            _notifyIcon.Visible = true;
            _notifyIcon.DoubleClick += delegate(object s, EventArgs e) { ShowManageDialog(); };

            _arrivalRecheckTimer = new Timer();
            _arrivalRecheckTimer.Interval = 300;
            _arrivalRecheckTimer.Tick += delegate(object s, EventArgs e)
            {
                _arrivalRecheckTimer.Stop();
                if (!_isSuspended && !_inResumeGrace)
                {
                    RefreshStateFromConnectedDevices(true);
                }
            };

            _resumeGraceTimer = new Timer();
            _resumeGraceTimer.Interval = ResumeGraceMs;
            _resumeGraceTimer.Tick += OnResumeGraceElapsed;

            _usbMonitor = new UsbMonitor();
            _usbMonitor.DeviceArrived += OnDeviceArrived;
            _usbMonitor.DeviceRemoved += OnDeviceRemoved;
            _usbMonitor.DevNodesChanged += OnDevNodesChanged;
            _usbMonitor.PowerSuspending += OnPowerSuspending;
            _usbMonitor.PowerResumed += OnPowerResumed;
            _usbMonitor.TaskbarCreated += OnTaskbarCreated;

            SystemEvents.SessionSwitch += OnSessionSwitch;
            Application.ApplicationExit += OnApplicationExit;

            ConfigStore.AppendLog(string.Format(
                "STARTED DryRun={0} FloodScreen={1} ScrubFreeRam={2} ClearClipboard={3} RegisteredKeys={4}",
                IsEffectiveDryRun,
                _config.FloodScreenOnTrigger,
                _config.ScrubFreeRamOnTrigger,
                _config.ClearClipboardOnTrigger,
                _config.RegisteredDevices.Count));

            RefreshStateFromConnectedDevices(false);

            if (_config.RegisteredDevices.Count == 0)
            {
                ShowBalloonSafe(
                    4000,
                    "USBGuard - Setup Required",
                    "Plug in your Lexar D400 (or another USB key) and register it to arm USBGuard.",
                    ToolTipIcon.Info);
                ShowManageDialog();
            }
        }

        private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            ConfigStore.AppendLog("SESSION_SWITCH Reason=" + e.Reason + " State=" + _state);
        }

        private void OnTaskbarCreated()
        {
            if (_cleanedUp)
            {
                return;
            }

            ConfigStore.AppendLog("TASKBAR_CREATED restoring tray icon");
            try
            {
                _notifyIcon.Visible = false;
                _hasCachedBadgeColor = false;
                UpdateUi();
                _notifyIcon.Visible = true;
            }
            catch (Exception ex)
            {
                ConfigStore.AppendLog("WARNING failed to restore tray icon: " + ex.Message);
            }
        }

        private void OnPowerSuspending()
        {
            _isSuspended = true;
            _inResumeGrace = false;
            _resumeGraceTimer.Stop();
            _arrivalRecheckTimer.Stop();

            if (_monitoringEnabled && _state == GuardState.Armed && _presentDevices.Count > 0)
            {
                _wasArmedBeforeSuspend = true;
                _armedDevicesBeforeSuspend = new List<RegisteredUsbDevice>(_presentDevices);
            }
            else
            {
                _wasArmedBeforeSuspend = false;
                _armedDevicesBeforeSuspend = new List<RegisteredUsbDevice>();
            }

            ConfigStore.AppendLog("POWER_SUSPEND WasArmed=" + _wasArmedBeforeSuspend + " ArmedCount=" + _armedDevicesBeforeSuspend.Count);
        }

        private void OnPowerResumed()
        {
            if (!_wasArmedBeforeSuspend &&
                _monitoringEnabled &&
                _state == GuardState.Armed &&
                _presentDevices.Count > 0)
            {
                _wasArmedBeforeSuspend = true;
                _armedDevicesBeforeSuspend = new List<RegisteredUsbDevice>(_presentDevices);
            }

            _isSuspended = false;
            _inResumeGrace = true;
            _resumeGraceTimer.Stop();
            _resumeGraceTimer.Start();

            ConfigStore.AppendLog("POWER_RESUME GraceMs=" + ResumeGraceMs + " WasArmed=" + _wasArmedBeforeSuspend);
            UpdateUi();
        }

        private void OnResumeGraceElapsed(object sender, EventArgs e)
        {
            _resumeGraceTimer.Stop();
            _inResumeGrace = false;

            bool wasArmed = _wasArmedBeforeSuspend;
            List<RegisteredUsbDevice> expectedDevices = _armedDevicesBeforeSuspend;
            _wasArmedBeforeSuspend = false;
            _armedDevicesBeforeSuspend = new List<RegisteredUsbDevice>();

            List<RegisteredUsbDevice> stillRegisteredExpected = new List<RegisteredUsbDevice>();
            for (int i = 0; i < expectedDevices.Count; i++)
            {
                RegisteredUsbDevice dev = expectedDevices[i];
                if (dev != null && _config.RegisteredDevices.Contains(dev))
                {
                    stillRegisteredExpected.Add(dev);
                }
            }

            List<RegisteredUsbDevice> nowPresent = DeviceInspector.GetConnectedRegisteredDevices(_config.RegisteredDevices);
            if (wasArmed && _monitoringEnabled && stillRegisteredExpected.Count > 0)
            {
                RegisteredUsbDevice missingDevice = FindMissingDevice(stillRegisteredExpected, nowPresent);
                if (missingDevice != null)
                {
                    ConfigStore.AppendLog("POST_RESUME_KEY_MISSING Label=\"" + (missingDevice.Label ?? "USB Key") + "\"");
                    TriggerForDevice(missingDevice);
                    if (IsEffectiveDryRun && _manageForm != null && !_manageForm.IsDisposed)
                    {
                        _manageForm.RefreshAll();
                    }
                    return;
                }
            }

            RefreshStateFromConnectedDevices(false);
            ConfigStore.AppendLog("POWER_RESUME_SETTLED State=" + _state);
            if (_manageForm != null && !_manageForm.IsDisposed)
            {
                _manageForm.RefreshAll();
            }
        }

        private static RegisteredUsbDevice FindMissingDevice(
            List<RegisteredUsbDevice> previousDevices,
            List<RegisteredUsbDevice> currentDevices)
        {
            for (int i = 0; i < previousDevices.Count; i++)
            {
                RegisteredUsbDevice prev = previousDevices[i];
                if (prev == null)
                {
                    continue;
                }

                bool found = false;
                for (int j = 0; j < currentDevices.Count; j++)
                {
                    RegisteredUsbDevice cur = currentDevices[j];
                    if (cur == null)
                    {
                        continue;
                    }

                    if (object.ReferenceEquals(prev, cur) ||
                        (!string.IsNullOrEmpty(prev.UsbInstanceId) &&
                         string.Equals(prev.UsbInstanceId, cur.UsbInstanceId, StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrEmpty(prev.DiskInstanceId) &&
                         string.Equals(prev.DiskInstanceId, cur.DiskInstanceId, StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrEmpty(prev.SerialNumber) &&
                         string.Equals(prev.VendorId, cur.VendorId, StringComparison.OrdinalIgnoreCase) &&
                         string.Equals(prev.ProductId, cur.ProductId, StringComparison.OrdinalIgnoreCase) &&
                         string.Equals(prev.SerialNumber, cur.SerialNumber, StringComparison.OrdinalIgnoreCase)))
                    {
                        found = true;
                        break;
                    }
                }

                if (!found)
                {
                    return prev;
                }
            }

            return null;
        }

        private void RefreshStateFromConnectedDevices(bool notifyIfNewlyArmed)
        {
            GuardState previousState = _state;
            _presentDevices = DeviceInspector.GetConnectedRegisteredDevices(_config.RegisteredDevices);

            if (_config.RegisteredDevices.Count == 0)
            {
                _state = GuardState.NoDevicesRegistered;
            }
            else if (!_monitoringEnabled)
            {
                _state = GuardState.Disarmed;
            }
            else if (_presentDevices.Count > 0)
            {
                _state = GuardState.Armed;
            }
            else
            {
                _state = GuardState.WaitingForUsb;
            }

            UpdateUi();

            if (notifyIfNewlyArmed && previousState != GuardState.Armed && _state == GuardState.Armed)
            {
                string keyNames = BuildPresentNames();
                ConfigStore.AppendLog("ARMED Key=\"" + keyNames + "\"");
                ShowBalloonSafe(
                    2500,
                    "USBGuard Armed" + (IsEffectiveDryRun ? " (Dry-Run)" : ""),
                    "Monitoring registered USB: " + keyNames,
                    ToolTipIcon.Info);
            }
        }

        private void OnDeviceArrived(string normalizedInstanceId)
        {
            if (_isSuspended)
            {
                return;
            }

            if (_manageForm != null && !_manageForm.IsDisposed)
            {
                _manageForm.RefreshAll();
            }

            if (_inResumeGrace || _config.RegisteredDevices.Count == 0)
            {
                return;
            }

            // Delay briefly so Windows finishes binding USBSTOR child disk nodes.
            _arrivalRecheckTimer.Stop();
            _arrivalRecheckTimer.Start();
        }

        private void OnDeviceRemoved(string normalizedInstanceId)
        {
            if (_isSuspended || _inResumeGrace)
            {
                return;
            }

            // Hot path: evaluate kill-switch trigger BEFORE doing any UI/SetupDi refreshes.
            if (_monitoringEnabled && _state == GuardState.Armed)
            {
                RegisteredUsbDevice matched = null;
                for (int i = 0; i < _presentDevices.Count; i++)
                {
                    if (_presentDevices[i] != null && _presentDevices[i].MatchesDevicePath(normalizedInstanceId))
                    {
                        matched = _presentDevices[i];
                        break;
                    }
                }

                if (matched != null)
                {
                    TriggerForDevice(matched);
                    if (IsEffectiveDryRun && _manageForm != null && !_manageForm.IsDisposed)
                    {
                        _manageForm.RefreshAll();
                    }
                    return;
                }
            }
            else if (_state == GuardState.Disarmed || _state == GuardState.NoDevicesRegistered)
            {
                RefreshStateFromConnectedDevices(false);
            }

            if (_manageForm != null && !_manageForm.IsDisposed)
            {
                _manageForm.RefreshAll();
            }
        }

        private void OnDevNodesChanged()
        {
            if (_isSuspended || _inResumeGrace)
            {
                return;
            }

            // Hot path: check armed removal BEFORE refreshing ManageDevicesForm.
            if (_monitoringEnabled && _state == GuardState.Armed && _presentDevices.Count > 0)
            {
                List<RegisteredUsbDevice> stillPresent = DeviceInspector.GetConnectedRegisteredDevices(_config.RegisteredDevices);
                RegisteredUsbDevice missingDevice = FindMissingDevice(_presentDevices, stillPresent);
                if (missingDevice != null)
                {
                    TriggerForDevice(missingDevice);
                    if (IsEffectiveDryRun && _manageForm != null && !_manageForm.IsDisposed)
                    {
                        _manageForm.RefreshAll();
                    }
                    return;
                }
            }
            else if (_monitoringEnabled && _state == GuardState.WaitingForUsb && _config.RegisteredDevices.Count > 0)
            {
                // Some USB hubs/devices only raise DBT_DEVNODES_CHANGED on plug-in.
                _arrivalRecheckTimer.Stop();
                _arrivalRecheckTimer.Start();
            }

            if (_manageForm != null && !_manageForm.IsDisposed)
            {
                _manageForm.RefreshAll();
            }
        }

        private void TriggerForDevice(RegisteredUsbDevice matched)
        {
            // Debounce simultaneous disk + parent USB removal events from one physical pull.
            DateTime nowUtc = DateTime.UtcNow;
            if ((nowUtc - _lastTriggerUtc).TotalSeconds < 3.0)
            {
                return;
            }
            _lastTriggerUtc = nowUtc;

            bool effectiveDryRun = IsEffectiveDryRun;
            PowerController.TriggerShutdown(
                effectiveDryRun,
                _config.ClearClipboardOnTrigger,
                _config.FloodScreenOnTrigger,
                _config.ScrubFreeRamOnTrigger,
                matched,
                OnDryRunAlert);

            if (effectiveDryRun)
            {
                _presentDevices = DeviceInspector.GetConnectedRegisteredDevices(_config.RegisteredDevices);
                _state = GuardState.TriggeredDryRun;
                UpdateUi();
            }
        }

        private void OnDryRunAlert(string message)
        {
            ShowBalloonSafe(
                5000,
                "USBGuard TRIGGERED (Dry-Run)",
                message,
                ToolTipIcon.Warning);

            ShowDryRunAlertWindow(message);
        }

        private void ShowBalloonSafe(int timeoutMs, string title, string text, ToolTipIcon icon)
        {
            if (_cleanedUp || string.IsNullOrEmpty(text))
            {
                return;
            }

            try
            {
                string safeText = text.Replace("\r\n", " ").Replace("\n", " ");
                if (safeText.Length > 250)
                {
                    safeText = safeText.Substring(0, 247) + "...";
                }
                _notifyIcon.ShowBalloonTip(timeoutMs, title ?? "USBGuard", safeText, icon);
            }
            catch
            {
            }
        }

        private void ShowDryRunAlertWindow(string message)
        {
            if (_dryRunAlertForm != null && !_dryRunAlertForm.IsDisposed)
            {
                _suppressAlertClosedRefresh = true;
                try
                {
                    _dryRunAlertForm.Close();
                    _dryRunAlertForm.Dispose();
                }
                finally
                {
                    _suppressAlertClosedRefresh = false;
                }
                _dryRunAlertForm = null;
            }

            Font bodyFont = new Font("Segoe UI", 9.5F, FontStyle.Regular);
            Font bannerFont = new Font("Segoe UI", 12F, FontStyle.Bold);

            Form alert = new Form();
            alert.SuspendLayout();
            alert.Text = "USBGuard - Kill Switch Triggered (Dry-Run)";
            alert.ClientSize = new Size(520, 340);
            alert.StartPosition = FormStartPosition.CenterScreen;
            alert.FormBorderStyle = FormBorderStyle.FixedDialog;
            alert.MaximizeBox = false;
            alert.MinimizeBox = false;
            alert.TopMost = true;
            alert.BackColor = Color.FromArgb(42, 16, 16);
            alert.ForeColor = Color.White;
            alert.Font = bodyFont;

            Label banner = new Label();
            banner.Text = "KILL SWITCH TRIGGERED (DRY-RUN MODE)";
            banner.Font = bannerFont;
            banner.ForeColor = Color.FromArgb(255, 110, 110);
            banner.Location = new Point(18, 16);
            banner.AutoSize = true;
            alert.Controls.Add(banner);

            TextBox details = new TextBox();
            details.Multiline = true;
            details.ReadOnly = true;
            details.BorderStyle = BorderStyle.None;
            details.ScrollBars = ScrollBars.Vertical;
            details.TabStop = false;
            details.BackColor = alert.BackColor;
            details.ForeColor = Color.WhiteSmoke;
            details.Font = bodyFont;
            details.Location = new Point(18, 52);
            details.Size = new Size(484, 226);
            details.Text = (message ?? string.Empty).Replace("\r\n", "\n").Replace("\n", Environment.NewLine);
            details.SelectionStart = 0;
            details.SelectionLength = 0;
            alert.Controls.Add(details);

            Button okBtn = new Button();
            okBtn.Text = "Acknowledge";
            okBtn.Size = new Size(124, 34);
            okBtn.Location = new Point(378, 290);
            okBtn.BackColor = Color.FromArgb(220, 60, 60);
            okBtn.ForeColor = Color.White;
            okBtn.FlatStyle = FlatStyle.Flat;
            okBtn.Click += delegate(object s, EventArgs e)
            {
                alert.Close();
            };
            alert.Controls.Add(okBtn);
            alert.AcceptButton = okBtn;

            alert.AutoScaleDimensions = new SizeF(96F, 96F);
            alert.AutoScaleMode = AutoScaleMode.Dpi;
            alert.ResumeLayout(false);
            alert.PerformLayout();

            alert.FormClosed += delegate(object s, FormClosedEventArgs e)
            {
                if (object.ReferenceEquals(_dryRunAlertForm, alert))
                {
                    _dryRunAlertForm = null;
                }
                bannerFont.Dispose();
                bodyFont.Dispose();
                if (!_suppressAlertClosedRefresh && !_cleanedUp)
                {
                    RefreshStateFromConnectedDevices(false);
                }
            };

            _dryRunAlertForm = alert;
            alert.Show();
            alert.Activate();
            okBtn.Focus();
        }

        private void ShowManageDialog()
        {
            if (_manageForm != null && !_manageForm.IsDisposed)
            {
                _manageForm.BringToFront();
                _manageForm.Activate();
                return;
            }

            _manageForm = new ManageDevicesForm(_config);
            _manageForm.DevicesChanged += delegate()
            {
                RefreshStateFromConnectedDevices(false);
            };
            _manageForm.FormClosed += delegate(object s, FormClosedEventArgs e)
            {
                _manageForm = null;
                if (!_cleanedUp)
                {
                    RefreshStateFromConnectedDevices(false);
                }
            };
            _manageForm.Show();
        }

        private bool TrySaveConfig(string contextLabel)
        {
            try
            {
                ConfigStore.Save(_config, ConfigStore.ConfigPath);
                return true;
            }
            catch (Exception ex)
            {
                ConfigStore.AppendLog("ERROR saving config (" + contextLabel + "): " + ex.Message);
                MessageBox.Show(
                    "Could not save configuration to disk:\n" + ex.Message,
                    "USBGuard",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                return false;
            }
        }

        private void OnToggleMonitoring(object sender, EventArgs e)
        {
            _monitoringEnabled = !_monitoringEnabled;
            _monitoringItem.Checked = _monitoringEnabled;
            ConfigStore.AppendLog("MONITORING " + (_monitoringEnabled ? "ENABLED" : "DISARMED"));
            RefreshStateFromConnectedDevices(false);
        }

        private void OnToggleDryRun(object sender, EventArgs e)
        {
            bool currentlyDryRun = IsEffectiveDryRun;
            if (currentlyDryRun)
            {
                DialogResult confirm = MessageBox.Show(
                    "WARNING: Disabling Dry-Run Mode means pulling out any armed registered USB key will IMMEDIATELY force-shutdown Windows.\n\nEnable REAL instant shutdown?",
                    "USBGuard - Arm Real Shutdown?",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2);

                if (confirm != DialogResult.Yes)
                {
                    return;
                }
            }

            bool prevForce = _forceDryRunSession;
            bool prevConfig = _config.DryRun;
            _forceDryRunSession = false;
            _config.DryRun = !currentlyDryRun;

            if (!TrySaveConfig("DryRun"))
            {
                _forceDryRunSession = prevForce;
                _config.DryRun = prevConfig;
                _dryRunItem.Checked = IsEffectiveDryRun;
                return;
            }

            _dryRunItem.Checked = IsEffectiveDryRun;
            ConfigStore.AppendLog("DRY_RUN " + (IsEffectiveDryRun ? "ON" : "OFF (REAL SHUTDOWN ARMED)"));
            UpdateUi();
        }

        private void OnToggleFloodScreen(object sender, EventArgs e)
        {
            bool previous = _config.FloodScreenOnTrigger;
            _config.FloodScreenOnTrigger = !previous;
            if (!TrySaveConfig("FloodScreenOnTrigger"))
            {
                _config.FloodScreenOnTrigger = previous;
                _floodScreenItem.Checked = previous;
                return;
            }
            _floodScreenItem.Checked = _config.FloodScreenOnTrigger;
            ConfigStore.AppendLog("FLOOD_SCREEN " + (_config.FloodScreenOnTrigger ? "ON" : "OFF"));
        }

        private void OnToggleScrubRam(object sender, EventArgs e)
        {
            bool previous = _config.ScrubFreeRamOnTrigger;
            _config.ScrubFreeRamOnTrigger = !previous;
            if (!TrySaveConfig("ScrubFreeRamOnTrigger"))
            {
                _config.ScrubFreeRamOnTrigger = previous;
                _scrubRamItem.Checked = previous;
                return;
            }
            _scrubRamItem.Checked = _config.ScrubFreeRamOnTrigger;
            ConfigStore.AppendLog("SCRUB_FREE_RAM " + (_config.ScrubFreeRamOnTrigger ? "ON" : "OFF"));
        }

        private void OnToggleClipboard(object sender, EventArgs e)
        {
            bool previous = _config.ClearClipboardOnTrigger;
            _config.ClearClipboardOnTrigger = !previous;
            if (!TrySaveConfig("ClearClipboardOnTrigger"))
            {
                _config.ClearClipboardOnTrigger = previous;
                _clipboardItem.Checked = previous;
                return;
            }
            _clipboardItem.Checked = _config.ClearClipboardOnTrigger;
            ConfigStore.AppendLog("CLEAR_CLIPBOARD " + (_config.ClearClipboardOnTrigger ? "ON" : "OFF"));
        }

        private void OnToggleStartup(object sender, EventArgs e)
        {
            bool target = !StartupManager.IsEnabled();
            if (StartupManager.SetEnabled(target))
            {
                _startupItem.Checked = target;
                ConfigStore.AppendLog("STARTUP_AUTORUN " + (target ? "ENABLED" : "DISABLED"));
            }
            else
            {
                MessageBox.Show(
                    "Could not update Windows startup registry entry.",
                    "USBGuard",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
        }

        private void OnOpenLog(object sender, EventArgs e)
        {
            if (!File.Exists(ConfigStore.LogPath))
            {
                ConfigStore.AppendLog("Log opened.");
            }

            try
            {
                Process.Start("notepad.exe", "\"" + ConfigStore.LogPath + "\"");
            }
            catch (Exception ex)
            {
                MessageBox.Show("Unable to open log file: " + ex.Message, "USBGuard");
            }
        }

        private void OnApplicationExit(object sender, EventArgs e)
        {
            CleanupResources();
        }

        private void OnExit(object sender, EventArgs e)
        {
            ConfigStore.AppendLog("EXITED");
            CleanupResources();
            ExitThread();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                CleanupResources();
            }
            base.Dispose(disposing);
        }

        private void CleanupResources()
        {
            if (_cleanedUp)
            {
                return;
            }
            _cleanedUp = true;

            try { SystemEvents.SessionSwitch -= OnSessionSwitch; } catch { }
            try { Application.ApplicationExit -= OnApplicationExit; } catch { }

            try
            {
                _arrivalRecheckTimer.Stop();
                _arrivalRecheckTimer.Dispose();
            }
            catch { }

            try
            {
                _resumeGraceTimer.Stop();
                _resumeGraceTimer.Dispose();
            }
            catch { }

            if (_manageForm != null && !_manageForm.IsDisposed)
            {
                try
                {
                    _manageForm.Close();
                    _manageForm.Dispose();
                }
                catch { }
                _manageForm = null;
            }

            if (_dryRunAlertForm != null && !_dryRunAlertForm.IsDisposed)
            {
                _suppressAlertClosedRefresh = true;
                try
                {
                    _dryRunAlertForm.Close();
                    _dryRunAlertForm.Dispose();
                }
                catch { }
                _suppressAlertClosedRefresh = false;
                _dryRunAlertForm = null;
            }

            try { _usbMonitor.Dispose(); } catch { }

            try
            {
                _notifyIcon.Visible = false;
                _notifyIcon.Icon = null;
                _notifyIcon.Dispose();
            }
            catch { }

            try { _menu.Dispose(); } catch { }
            try { _statusBoldFont.Dispose(); } catch { }
            ReleaseTrayIcon();
        }

        private string BuildPresentNames()
        {
            if (_presentDevices.Count == 0)
            {
                return "None";
            }

            List<string> names = new List<string>();
            for (int i = 0; i < _presentDevices.Count; i++)
            {
                if (_presentDevices[i] != null)
                {
                    names.Add(_presentDevices[i].Label ?? _presentDevices[i].FriendlyName ?? "USB Key");
                }
            }
            return names.Count > 0 ? string.Join(", ", names.ToArray()) : "None";
        }

        private void UpdateUi()
        {
            if (_cleanedUp)
            {
                return;
            }

            string modeSuffix = IsEffectiveDryRun ? " [DRY-RUN]" : " [REAL SHUTDOWN]";
            string statusText;
            Color badgeColor;

            if (_inResumeGrace)
            {
                statusText = "Resuming (Settling USB...)" + modeSuffix;
                badgeColor = Color.FromArgb(230, 165, 25);
            }
            else
            {
                switch (_state)
                {
                    case GuardState.NoDevicesRegistered:
                        statusText = "No USB Keys Registered" + modeSuffix;
                        badgeColor = Color.Gray;
                        break;
                    case GuardState.Disarmed:
                        statusText = "Disarmed (Paused)" + modeSuffix;
                        badgeColor = Color.Gray;
                        break;
                    case GuardState.WaitingForUsb:
                        statusText = "Waiting for Registered USB" + modeSuffix;
                        badgeColor = Color.FromArgb(230, 165, 25);
                        break;
                    case GuardState.Armed:
                        statusText = "ARMED: " + BuildPresentNames() + modeSuffix;
                        badgeColor = Color.FromArgb(38, 175, 80);
                        break;
                    case GuardState.TriggeredDryRun:
                        statusText = "TRIGGERED (Dry-Run Alert)" + modeSuffix;
                        badgeColor = Color.FromArgb(215, 45, 45);
                        break;
                    default:
                        statusText = "USBGuard";
                        badgeColor = Color.Gray;
                        break;
                }
            }

            _statusItem.Text = statusText;
            _monitoringItem.Checked = _monitoringEnabled;
            _dryRunItem.Checked = IsEffectiveDryRun;
            _floodScreenItem.Checked = _config.FloodScreenOnTrigger;
            _scrubRamItem.Checked = _config.ScrubFreeRamOnTrigger;
            _clipboardItem.Checked = _config.ClearClipboardOnTrigger;
            _startupItem.Checked = StartupManager.IsEnabled();

            string tooltip = "USBGuard - " + statusText;
            if (tooltip.Length > 63)
            {
                tooltip = tooltip.Substring(0, 60) + "...";
            }
            _notifyIcon.Text = tooltip;

            SetTrayIconColor(badgeColor);
        }

        private void SetTrayIconColor(Color color)
        {
            if (_hasCachedBadgeColor && _lastBadgeColor == color && _currentTrayIcon != null)
            {
                return;
            }

            using (Bitmap bmp = new Bitmap(16, 16))
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);

                using (SolidBrush outer = new SolidBrush(Color.FromArgb(24, 24, 28)))
                {
                    g.FillEllipse(outer, 0, 0, 15, 15);
                }

                using (SolidBrush inner = new SolidBrush(color))
                {
                    g.FillEllipse(inner, 2, 2, 11, 11);
                }

                using (Pen border = new Pen(Color.White, 1F))
                {
                    g.DrawEllipse(border, 2, 2, 11, 11);
                }

                IntPtr hIcon = bmp.GetHicon();
                Icon newIcon = Icon.FromHandle(hIcon);
                _notifyIcon.Icon = newIcon;
                ReleaseTrayIcon();
                _currentTrayIcon = newIcon;
                _currentIconHandle = hIcon;
                _lastBadgeColor = color;
                _hasCachedBadgeColor = true;
            }
        }

        private void ReleaseTrayIcon()
        {
            if (_currentTrayIcon != null)
            {
                _currentTrayIcon.Dispose();
                _currentTrayIcon = null;
            }

            if (_currentIconHandle != IntPtr.Zero)
            {
                DestroyIcon(_currentIconHandle);
                _currentIconHandle = IntPtr.Zero;
            }

            _hasCachedBadgeColor = false;
        }
    }
}
