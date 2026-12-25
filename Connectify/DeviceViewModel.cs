using System;
using System.Drawing;

namespace bluetooth_turnon
{
    /// <summary>
    /// View model representing the presentation state of a device card in the UI.
    /// Decouples raw hardware DeviceInfo and in-flight operation state from WinForms card controls.
    /// </summary>
    public sealed class DeviceViewModel
    {
        public ulong Address { get; }
        public string Name { get; }
        public BluetoothDeviceType DeviceType { get; }
        public bool IsConnected { get; }
        public int? BatteryPercent { get; }

        public bool IsAutoConnect { get; }
        public bool IsInFlight { get; }
        public bool IsErrorHold { get; }
        public bool IsCriticalBattery { get; }

        public Color BaseBgColor { get; }
        public Color HoverBgColor { get; }
        public Color AccentColor { get; }
        public Color NameColor { get; }
        public string TypeLabelText { get; }
        public Color TypeLabelColor { get; }
        public Color StatusDotColor { get; }
        public string BatteryText { get; }
        public Color BatteryColor { get; }
        public string BatteryIconFileName { get; }
        public string DeviceIconFileName { get; }

        public DeviceViewModel(
            DeviceInfo device,
            int index,
            string inFlightText,
            Color inFlightColor,
            Color baseBgColor,
            Color hoverBgColor,
            Color accentColor,
            Color nameColor,
            string typeLabelText,
            Color typeLabelColor,
            string batteryText,
            Color batteryColor,
            string batteryIconFileName,
            string deviceIconFileName,
            bool isAutoConnect = false,
            bool isInFlight = false,
            bool isErrorHold = false,
            Color statusDotColor = default)
        {
            if (device == null) throw new ArgumentNullException(nameof(device));
            Address = device.Address;
            Name = device.Name ?? "Unknown Device";
            DeviceType = device.DeviceType;
            IsConnected = device.IsConnected;
            BatteryPercent = device.BatteryPercent;

            IsAutoConnect = isAutoConnect;
            IsInFlight = isInFlight;
            IsErrorHold = isErrorHold;
            IsCriticalBattery = device.IsConnected && device.BatteryPercent.HasValue && device.BatteryPercent.Value <= 20;

            BaseBgColor = baseBgColor;
            HoverBgColor = hoverBgColor;
            AccentColor = accentColor;
            NameColor = nameColor;

            if (!string.IsNullOrEmpty(inFlightText))
            {
                TypeLabelText = inFlightText;
                TypeLabelColor = inFlightColor;
            }
            else
            {
                TypeLabelText = typeLabelText;
                TypeLabelColor = typeLabelColor;
            }

            StatusDotColor = statusDotColor;
            BatteryText = batteryText;
            BatteryColor = batteryColor;
            BatteryIconFileName = batteryIconFileName;
            DeviceIconFileName = deviceIconFileName;
        }
    }
}
