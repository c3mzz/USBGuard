using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace USBGuard
{
    public class ManageDevicesForm : Form
    {
        private readonly AppConfig _config;
        private readonly ListView _registeredList;
        private readonly ListView _connectedList;
        private readonly CheckBox _showAllUsbCheck;
        private readonly TextBox _labelBox;
        private readonly Button _addBtn;
        private readonly Button _removeBtn;
        private readonly Button _refreshBtn;
        private readonly Button _closeBtn;
        private readonly Font _formFont;
        private readonly Font _boldFont;

        private List<DetectedUsbDevice> _currentDetected = new List<DetectedUsbDevice>();
        private bool _suppressSelectionLabelUpdate = false;
        private string _lastSelectedConnectedKey = string.Empty;

        public event Action DevicesChanged;

        public ManageDevicesForm(AppConfig config)
        {
            _config = config;
            _formFont = new Font("Segoe UI", 9F, FontStyle.Regular);
            _boldFont = new Font("Segoe UI", 9F, FontStyle.Bold);

            SuspendLayout();

            Text = "USBGuard - Manage Registered USB Keys";
            ClientSize = new Size(744, 514);
            MinimumSize = new Size(680, 480);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.Sizable;
            Font = _formFont;

            Label regHeader = new Label();
            regHeader.Text = "Registered USB Keys (Unplugging any of these while armed triggers USBGuard):";
            regHeader.Location = new Point(14, 12);
            regHeader.AutoSize = true;
            regHeader.Font = _boldFont;
            Controls.Add(regHeader);

            _registeredList = new ListView();
            _registeredList.Location = new Point(14, 34);
            _registeredList.Size = new Size(716, 150);
            _registeredList.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            _registeredList.View = View.Details;
            _registeredList.FullRowSelect = true;
            _registeredList.GridLines = true;
            _registeredList.MultiSelect = false;
            _registeredList.Columns.Add("Label", 150);
            _registeredList.Columns.Add("Model / Name", 210);
            _registeredList.Columns.Add("VID:PID", 95);
            _registeredList.Columns.Add("Serial Number", 160);
            _registeredList.Columns.Add("Status", 90);
            _registeredList.SelectedIndexChanged += delegate(object s, EventArgs e)
            {
                _removeBtn.Enabled = _registeredList.SelectedIndices.Count > 0;
            };
            Controls.Add(_registeredList);

            _removeBtn = new Button();
            _removeBtn.Text = "Remove Selected Key";
            _removeBtn.Location = new Point(14, 192);
            _removeBtn.Size = new Size(160, 28);
            _removeBtn.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            _removeBtn.Enabled = false;
            _removeBtn.Click += OnRemoveClicked;
            Controls.Add(_removeBtn);

            Label connHeader = new Label();
            connHeader.Text = "Connected USB Drives (Plug in your Lexar D400 or another key, select it, and click Add):";
            connHeader.Location = new Point(14, 234);
            connHeader.AutoSize = true;
            connHeader.Font = _boldFont;
            Controls.Add(connHeader);

            _showAllUsbCheck = new CheckBox();
            _showAllUsbCheck.Text = "Show all USB devices (not only flash drives)";
            _showAllUsbCheck.Location = new Point(14, 256);
            _showAllUsbCheck.AutoSize = true;
            _showAllUsbCheck.CheckedChanged += delegate(object s, EventArgs e)
            {
                RefreshConnectedList();
            };
            Controls.Add(_showAllUsbCheck);

            _refreshBtn = new Button();
            _refreshBtn.Text = "Refresh List";
            _refreshBtn.Location = new Point(620, 252);
            _refreshBtn.Size = new Size(110, 26);
            _refreshBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _refreshBtn.Click += delegate(object s, EventArgs e)
            {
                RefreshAll();
            };
            Controls.Add(_refreshBtn);

            _connectedList = new ListView();
            _connectedList.Location = new Point(14, 284);
            _connectedList.Size = new Size(716, 170);
            _connectedList.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            _connectedList.View = View.Details;
            _connectedList.FullRowSelect = true;
            _connectedList.GridLines = true;
            _connectedList.MultiSelect = false;
            _connectedList.Columns.Add("Model / Name", 250);
            _connectedList.Columns.Add("VID:PID", 95);
            _connectedList.Columns.Add("Serial Number", 190);
            _connectedList.Columns.Add("Type", 160);
            _connectedList.SelectedIndexChanged += OnConnectedSelectionChanged;
            Controls.Add(_connectedList);

            Label labelPrompt = new Label();
            labelPrompt.Text = "Custom Label:";
            labelPrompt.Location = new Point(14, 472);
            labelPrompt.AutoSize = true;
            labelPrompt.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            Controls.Add(labelPrompt);

            _labelBox = new TextBox();
            _labelBox.Location = new Point(106, 469);
            _labelBox.Size = new Size(250, 24);
            _labelBox.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(_labelBox);

            _addBtn = new Button();
            _addBtn.Text = "Add Selected USB Key";
            _addBtn.Location = new Point(368, 467);
            _addBtn.Size = new Size(175, 28);
            _addBtn.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            _addBtn.Enabled = false;
            _addBtn.Click += OnAddClicked;
            Controls.Add(_addBtn);

            _closeBtn = new Button();
            _closeBtn.Text = "Done";
            _closeBtn.Location = new Point(630, 467);
            _closeBtn.Size = new Size(100, 28);
            _closeBtn.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            _closeBtn.Click += delegate(object s, EventArgs e)
            {
                Close();
            };
            Controls.Add(_closeBtn);

            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            ResumeLayout(false);
            PerformLayout();

            RefreshAll();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_boldFont != null)
                {
                    _boldFont.Dispose();
                }
                if (_formFont != null)
                {
                    _formFont.Dispose();
                }
            }
            base.Dispose(disposing);
        }

        private static string GetDetectedDeviceKey(DetectedUsbDevice dev)
        {
            if (dev == null)
            {
                return string.Empty;
            }
            if (!string.IsNullOrEmpty(dev.UsbInstanceId))
            {
                return "USB:" + dev.UsbInstanceId.ToUpperInvariant();
            }
            if (!string.IsNullOrEmpty(dev.DiskInstanceId))
            {
                return "DISK:" + dev.DiskInstanceId.ToUpperInvariant();
            }
            return string.Format("ID:{0}:{1}:{2}",
                dev.VendorId ?? string.Empty,
                dev.ProductId ?? string.Empty,
                dev.SerialNumber ?? string.Empty).ToUpperInvariant();
        }

        public void RefreshAll()
        {
            RefreshRegisteredList();
            RefreshConnectedList();
        }

        private void RefreshRegisteredList()
        {
            RegisteredUsbDevice prevSelected = (_registeredList.SelectedItems.Count > 0)
                ? (_registeredList.SelectedItems[0].Tag as RegisteredUsbDevice)
                : null;

            _registeredList.BeginUpdate();
            try
            {
                _registeredList.Items.Clear();
                List<RegisteredUsbDevice> present = DeviceInspector.GetConnectedRegisteredDevices(_config.RegisteredDevices);

                for (int i = 0; i < _config.RegisteredDevices.Count; i++)
                {
                    RegisteredUsbDevice dev = _config.RegisteredDevices[i];
                    if (dev == null)
                    {
                        continue;
                    }
                    bool isPluggedIn = present.Contains(dev);

                    string vidPid = string.Format("{0}:{1}",
                        string.IsNullOrEmpty(dev.VendorId) ? "????" : dev.VendorId,
                        string.IsNullOrEmpty(dev.ProductId) ? "????" : dev.ProductId);

                    ListViewItem item = new ListViewItem(dev.Label ?? "");
                    item.SubItems.Add(dev.FriendlyName ?? "");
                    item.SubItems.Add(vidPid);
                    item.SubItems.Add(string.IsNullOrEmpty(dev.SerialNumber) ? "(None)" : dev.SerialNumber);
                    item.SubItems.Add(isPluggedIn ? "Plugged In" : "Not Present");
                    item.Tag = dev;

                    if (isPluggedIn)
                    {
                        item.BackColor = Color.FromArgb(228, 248, 232);
                    }

                    _registeredList.Items.Add(item);

                    if (prevSelected != null && object.ReferenceEquals(dev, prevSelected))
                    {
                        item.Selected = true;
                        item.Focused = true;
                    }
                }
            }
            finally
            {
                _registeredList.EndUpdate();
            }

            _removeBtn.Enabled = _registeredList.SelectedIndices.Count > 0;
        }

        private void RefreshConnectedList()
        {
            string prevSelectedKey = string.Empty;
            if (_connectedList.SelectedItems.Count > 0)
            {
                DetectedUsbDevice prevDev = _connectedList.SelectedItems[0].Tag as DetectedUsbDevice;
                prevSelectedKey = GetDetectedDeviceKey(prevDev);
            }

            _suppressSelectionLabelUpdate = true;
            _connectedList.BeginUpdate();
            try
            {
                _connectedList.Items.Clear();
                _currentDetected = DeviceInspector.GetConnectedUsbDevices(_showAllUsbCheck.Checked);

                for (int i = 0; i < _currentDetected.Count; i++)
                {
                    DetectedUsbDevice dev = _currentDetected[i];
                    string vidPid = string.Format("{0}:{1}",
                        string.IsNullOrEmpty(dev.VendorId) ? "????" : dev.VendorId,
                        string.IsNullOrEmpty(dev.ProductId) ? "????" : dev.ProductId);

                    string typeText = dev.IsStorage ? "USB Flash / Disk" : "USB Device";
                    if (dev.IsLexarD400Hint)
                    {
                        typeText = typeText + " (Lexar match)";
                    }

                    ListViewItem item = new ListViewItem(dev.FriendlyName ?? "USB Device");
                    item.SubItems.Add(vidPid);
                    item.SubItems.Add(string.IsNullOrEmpty(dev.SerialNumber) ? "(No Serial)" : dev.SerialNumber);
                    item.SubItems.Add(typeText);
                    item.Tag = dev;

                    if (dev.IsLexarD400Hint)
                    {
                        item.BackColor = Color.FromArgb(225, 242, 255);
                    }

                    _connectedList.Items.Add(item);

                    if (!string.IsNullOrEmpty(prevSelectedKey) &&
                        string.Equals(GetDetectedDeviceKey(dev), prevSelectedKey, StringComparison.OrdinalIgnoreCase))
                    {
                        item.Selected = true;
                        item.Focused = true;
                    }
                }
            }
            finally
            {
                _connectedList.EndUpdate();
                _suppressSelectionLabelUpdate = false;
            }

            if (_connectedList.SelectedIndices.Count == 0)
            {
                _lastSelectedConnectedKey = string.Empty;
            }
            _addBtn.Enabled = _connectedList.SelectedIndices.Count > 0;
        }

        private void OnConnectedSelectionChanged(object sender, EventArgs e)
        {
            if (_connectedList.SelectedItems.Count == 0)
            {
                _addBtn.Enabled = false;
                return;
            }

            DetectedUsbDevice selected = _connectedList.SelectedItems[0].Tag as DetectedUsbDevice;
            _addBtn.Enabled = selected != null;
            if (selected == null || _suppressSelectionLabelUpdate)
            {
                return;
            }

            string key = GetDetectedDeviceKey(selected);
            if (string.Equals(key, _lastSelectedConnectedKey, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            _lastSelectedConnectedKey = key;

            if (selected.IsLexarD400Hint &&
                selected.FriendlyName != null &&
                selected.FriendlyName.ToUpperInvariant().Contains("D400"))
            {
                _labelBox.Text = selected.FriendlyName;
            }
            else if (selected.IsLexarD400Hint)
            {
                _labelBox.Text = "Lexar D400";
            }
            else
            {
                _labelBox.Text = selected.FriendlyName ?? "USB Key";
            }
        }

        private void OnAddClicked(object sender, EventArgs e)
        {
            if (_connectedList.SelectedItems.Count == 0)
            {
                return;
            }

            DetectedUsbDevice selected = _connectedList.SelectedItems[0].Tag as DetectedUsbDevice;
            if (selected == null)
            {
                return;
            }

            if (string.IsNullOrEmpty(selected.SerialNumber))
            {
                DialogResult noSerialConfirm = MessageBox.Show(
                    this,
                    "This USB device does not report a hardware serial number. Matching without a serial number is less specific.\n\nAdd anyway?",
                    "USBGuard",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning);

                if (noSerialConfirm != DialogResult.Yes)
                {
                    return;
                }
            }
            else if (DeviceInspector.IsPortGeneratedSerial(selected.SerialNumber))
            {
                DialogResult portSerialConfirm = MessageBox.Show(
                    this,
                    "This USB device appears to use a Windows port-based ID (" + selected.SerialNumber + ") rather than a unique hardware serial number. It will only match when plugged into this exact USB port.\n\nAdd anyway?",
                    "USBGuard",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning);

                if (portSerialConfirm != DialogResult.Yes)
                {
                    return;
                }
            }

            for (int i = 0; i < _config.RegisteredDevices.Count; i++)
            {
                RegisteredUsbDevice existing = _config.RegisteredDevices[i];
                if (existing == null)
                {
                    continue;
                }
                bool sameInstance = !string.IsNullOrEmpty(selected.UsbInstanceId) &&
                    string.Equals(existing.UsbInstanceId, selected.UsbInstanceId, StringComparison.OrdinalIgnoreCase);
                bool sameDisk = !string.IsNullOrEmpty(selected.DiskInstanceId) &&
                    string.Equals(existing.DiskInstanceId, selected.DiskInstanceId, StringComparison.OrdinalIgnoreCase);
                bool sameIdentity = !string.IsNullOrEmpty(selected.SerialNumber) &&
                    string.Equals(existing.VendorId, selected.VendorId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(existing.ProductId, selected.ProductId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(existing.SerialNumber, selected.SerialNumber, StringComparison.OrdinalIgnoreCase);

                if (sameInstance || sameDisk || sameIdentity)
                {
                    MessageBox.Show(
                        this,
                        "This physical USB key is already registered as \"" + existing.Label + "\".",
                        "USBGuard",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                    return;
                }
            }

            RegisteredUsbDevice newEntry = selected.ToRegisteredDevice(_labelBox.Text);
            _config.RegisteredDevices.Add(newEntry);
            try
            {
                ConfigStore.Save(_config, ConfigStore.ConfigPath);
            }
            catch (Exception ex)
            {
                _config.RegisteredDevices.Remove(newEntry);
                ConfigStore.AppendLog("ERROR saving config on enroll: " + ex.Message);
                MessageBox.Show(
                    this,
                    "Failed to save configuration file:\n" + ex.Message,
                    "USBGuard",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                return;
            }
            ConfigStore.AppendLog(string.Format(
                "ENROLLED Label=\"{0}\" Model=\"{1}\" VID={2} PID={3} Serial={4}",
                newEntry.Label,
                newEntry.FriendlyName,
                newEntry.VendorId,
                newEntry.ProductId,
                newEntry.SerialNumber));

            RefreshRegisteredList();
            if (DevicesChanged != null)
            {
                DevicesChanged();
            }
        }

        private void OnRemoveClicked(object sender, EventArgs e)
        {
            if (_registeredList.SelectedItems.Count == 0)
            {
                return;
            }

            RegisteredUsbDevice selected = _registeredList.SelectedItems[0].Tag as RegisteredUsbDevice;
            if (selected == null)
            {
                return;
            }

            int idx = _config.RegisteredDevices.IndexOf(selected);
            _config.RegisteredDevices.Remove(selected);
            try
            {
                ConfigStore.Save(_config, ConfigStore.ConfigPath);
            }
            catch (Exception ex)
            {
                if (idx >= 0 && idx <= _config.RegisteredDevices.Count)
                {
                    _config.RegisteredDevices.Insert(idx, selected);
                }
                else
                {
                    _config.RegisteredDevices.Add(selected);
                }
                ConfigStore.AppendLog("ERROR saving config on remove: " + ex.Message);
                MessageBox.Show(
                    this,
                    "Failed to save configuration file:\n" + ex.Message,
                    "USBGuard",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                return;
            }
            ConfigStore.AppendLog(string.Format(
                "REMOVED_KEY Label=\"{0}\" Serial={1}",
                selected.Label,
                selected.SerialNumber));

            RefreshRegisteredList();
            if (DevicesChanged != null)
            {
                DevicesChanged();
            }
        }
    }
}
