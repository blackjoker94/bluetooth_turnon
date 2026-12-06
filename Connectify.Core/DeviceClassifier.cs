using System;
using System.Text.RegularExpressions;

namespace bluetooth_turnon
{
    /// <summary>
    /// Categorizes a connected Bluetooth device so the UI can show the right icon.
    /// </summary>
    public enum BluetoothDeviceType
    {
        Unknown = 0,
        Earbuds,      // Wireless earbuds — AirPods, Galaxy Buds, Nothing Ear, Soundcore
        Headphones,   // Over-ear / on-ear — Sony WH, Bose QC, SteelSeries
        Headset,      // Headset with mic (hands-free)
        Speaker,      // Bluetooth speaker — JBL, Sony, Anker
        Microphone,   // Standalone BT mic
        Mouse,        // Bluetooth mouse
        Keyboard,     // Bluetooth keyboard
        Controller,   // Game controller — PS5 DualSense, Xbox, 8BitDo
        Phone,        // Smartphone
        Smartwatch,   // Wearable / smartwatch
        Computer,     // PC, laptop, tablet
        AudioDevice,  // Generic audio device
    }

    /// <summary>
    /// Pure classification rules based on BLE Appearance, Classic Class of Device (CoD),
    /// and device name patterns.
    /// </summary>
    public static class DeviceClassifier
    {
        /// <summary>
        /// Classifies a BLE device from its GAP Appearance category and sub-category.
        /// Supports both WinRT 10-bit category codes (from BluetoothLEDevice.Appearance.Category)
        /// and legacy unshifted 16-bit SIG base appearance values.
        /// </summary>
        public static BluetoothDeviceType ClassifyByAppearance(ushort category, ushort subCategory)
        {
            switch (NormalizeAppearanceCategory(category))
            {
                case 0x000F: // Human Interface Device (unshifted 0x03C0)
                    if (subCategory == 1) return BluetoothDeviceType.Keyboard;
                    if (subCategory == 2) return BluetoothDeviceType.Mouse;
                    if (subCategory == 3 || subCategory == 4) return BluetoothDeviceType.Controller;
                    return BluetoothDeviceType.Mouse;
                case 0x0001: // Phone (unshifted 0x0040)
                    return BluetoothDeviceType.Phone;
                case 0x0002: // Computer (unshifted 0x0080)
                    return BluetoothDeviceType.Computer;
                case 0x0003: // Watch / Wearable (unshifted 0x00C0)
                    return BluetoothDeviceType.Smartwatch;
                case 0x0021: // Audio Sink / Media Audio (unshifted 0x0840, Fix Issue #32)
                    switch (subCategory)
                    {
                        case 1: return BluetoothDeviceType.Earbuds;     // Wearable Audio / In-ear
                        case 2: return BluetoothDeviceType.Headphones;  // Over-ear headphones
                        case 3: return BluetoothDeviceType.Speaker;     // Loudspeaker
                        case 4: return BluetoothDeviceType.Speaker;     // Soundbar
                        default: return BluetoothDeviceType.AudioDevice;
                    }
                case 0x0025: // Wearable Audio Device (unshifted 0x0940)
                    switch (subCategory)
                    {
                        case 1: return BluetoothDeviceType.Earbuds;     // In-ear / Earbuds
                        case 2: return BluetoothDeviceType.Headset;     // Headset with mic
                        case 3: return BluetoothDeviceType.Headphones;  // Over-ear headphones
                        case 4: return BluetoothDeviceType.Headphones;  // Neckband
                        default: return BluetoothDeviceType.Headphones;
                    }
                default:
                    return BluetoothDeviceType.Unknown;
            }
        }

        private static ushort NormalizeAppearanceCategory(ushort category)
        {
            // WinRT BluetoothLEAppearance.Category already shifts the 10-bit category right by 6 bits.
            // Normalize known legacy unshifted 16-bit SIG base values so existing callers/tests stay compatible.
            switch (category)
            {
                case 0x0040:
                case 0x0080:
                case 0x00C0:
                case 0x03C0:
                case 0x0840:
                case 0x0940:
                    return (ushort)(category >> 6);
                default:
                    return category;
            }
        }

        public static BluetoothDeviceType ClassifyByCod(int major, int minor)
        {
            switch (major)
            {
                case 0x04: // Audio / Video
                    switch (minor)
                    {
                        case 0x01: return BluetoothDeviceType.Earbuds;     // Wearable headset (earbuds / AirPod style)
                        case 0x02: return BluetoothDeviceType.Headset;     // Hands-free device
                        case 0x04: return BluetoothDeviceType.Microphone;  // Microphone
                        case 0x05: return BluetoothDeviceType.Speaker;     // Loudspeaker
                        case 0x06: return BluetoothDeviceType.Headphones;  // Headphones (over-ear)
                        case 0x07: return BluetoothDeviceType.AudioDevice; // Portable audio
                        case 0x08: return BluetoothDeviceType.AudioDevice; // Car audio
                        case 0x0A: return BluetoothDeviceType.AudioDevice; // HiFi audio
                        default:   return BluetoothDeviceType.AudioDevice;
                    }

                case 0x05: // Peripheral (mouse / keyboard / controller)
                    {
                        int inputKind = (minor >> 4) & 0x03; // bits 5-4
                        int subType   =  minor       & 0x0F; // bits 3-0
                        if (inputKind == 0x01) return BluetoothDeviceType.Keyboard;
                        if (inputKind == 0x02) return BluetoothDeviceType.Mouse;
                        if (inputKind == 0x03) return BluetoothDeviceType.Keyboard; // Combo (Keyboard + Mouse)
                        if (subType == 0x01 || subType == 0x02)
                            return BluetoothDeviceType.Controller; // Joystick / Gamepad
                        return BluetoothDeviceType.Mouse; // generic peripheral
                    }

                case 0x02: return BluetoothDeviceType.Phone;
                case 0x01: return BluetoothDeviceType.Computer;
                case 0x07: return BluetoothDeviceType.Smartwatch; // Wearable
                case 0x08: return BluetoothDeviceType.Controller; // Toy (8BitDo etc. may use this)
                default:   return BluetoothDeviceType.Unknown;
            }
        }

        /// <summary>
        /// Checks whether a specific word or token exists in text matching word boundaries (\b).
        /// Prevents false positives where short substrings match unrelated models (e.g. "mp3" or "mk2").
        /// </summary>
        public static bool ContainsWord(string text, string word)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(word))
                return false;

            return Regex.IsMatch(text, $@"\b{Regex.Escape(word)}\b", RegexOptions.IgnoreCase);
        }

        /// <summary>
        /// Name-pattern fallback for devices whose CoD is Uncategorized or 0.
        /// Matches common brand/model keywords case-insensitively.
        /// Uses word boundaries for short tokens to prevent false positives.
        /// Evaluates phone before keyboard (prevents "Joanne's iPhone" -> Keyboard, Fix Issue #32).
        /// </summary>
        public static BluetoothDeviceType ClassifyByName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return BluetoothDeviceType.Unknown;

            string n = name.ToLowerInvariant();

            // ── Earbuds & In-Ear (evaluated before phone brands so "Pixel Buds", "OnePlus Buds", "FreeBuds" don't become Phone)
            if (n.Contains("airpod")   || n.Contains("galaxy bud") || ContainsWord(n, "buds") ||
                n.Contains("freebuds") || n.Contains("nothing ear")|| n.Contains("earbud")  ||
                n.Contains("wf-")      || n.Contains("tws"))
                return BluetoothDeviceType.Earbuds;

            // ── Soundcore resolution (speakers vs earbuds)
            if (n.Contains("soundcore"))
            {
                if (n.Contains("motion") || n.Contains("flare") || n.Contains("mini") ||
                    n.Contains("rave")   || n.Contains("party") || n.Contains("boom") ||
                    n.Contains("glow")   || n.Contains("speaker") || n.Contains("select"))
                    return BluetoothDeviceType.Speaker;
                return BluetoothDeviceType.Earbuds;
            }

            // ── Over-ear headphones / headset (Pulse 3D is a headset, not a speaker)
            if (n.Contains("pulse 3d") || n.Contains("wh-")     || n.Contains("xm4")    ||
                n.Contains("xm5")      || n.Contains("qc45")    || n.Contains("qc35")   ||
                n.Contains("qc700")    || n.Contains("momentum")|| n.Contains("arctis") ||
                ContainsWord(n, "nova") || ContainsWord(n, "void") || ContainsWord(n, "cloud") ||
                n.Contains("hyperx")   || n.Contains("stealth") || n.Contains("headphone") || n.Contains("headset"))
                return BluetoothDeviceType.Headphones;

            // ── Speakers (no bare pulse/charge/flip false-positives) ─────────
            if (n.Contains("speaker")     || n.Contains("soundbar")   || ContainsWord(n, "echo") ||
                n.Contains("homepod")     || n.Contains("boombox")    || n.Contains("ue boom") ||
                n.Contains("wonderboom")  || n.Contains("jbl flip")   || n.Contains("jbl charge") ||
                n.Contains("jbl pulse")   || n.Contains("charge 3")   || n.Contains("charge 4") ||
                n.Contains("charge 5")    || n.Contains("flip 4")     || n.Contains("flip 5") ||
                n.Contains("flip 6")      || n.Contains("xtreme"))
                return BluetoothDeviceType.Speaker;

            // ── Other Earbuds / Headset brands
            if (n.Contains("liberty") || n.Contains("jabra"))
                return BluetoothDeviceType.Earbuds;

            // ── Smartwatch (evaluated before phone brands so "Pixel Watch", "OnePlus Watch", "Huawei Watch", "Redmi Watch", "Honor Band" don't become Phone)
            if (n.Contains("watch")    || n.Contains("galaxy watch") || ContainsWord(n, "gear") ||
                n.Contains("mi band")  || n.Contains("smart band")   || n.Contains("fitbit") ||
                n.Contains("garmin")   || n.Contains("vivosmart")    || ContainsWord(n, "band"))
                return BluetoothDeviceType.Smartwatch;

            // ── Phones (evaluated after audio/watch so phone brand buds/watches don't collide)
            if (n.Contains("iphone")   || n.Contains("galaxy s") || n.Contains("galaxy a") ||
                n.Contains("galaxy z") || n.Contains("pixel")    || n.Contains("oneplus")  ||
                n.Contains("redmi")    || n.Contains("poco")     || n.Contains("realme")   ||
                n.Contains("huawei")   || n.Contains("honor")    || n.Contains("xperia")   ||
                n.Contains("smartphone"))
                return BluetoothDeviceType.Phone;

            // ── Controllers ───────────────────────────────────────────────────
            if (n.Contains("dualsense") || n.Contains("dualshock") || n.Contains("xbox") ||
                n.Contains("8bitdo")    || n.Contains("controller") || n.Contains("gamepad") ||
                n.Contains("joycon")    || n.Contains("pro con"))
                return BluetoothDeviceType.Controller;

            // ── Mouse ─────────────────────────────────────────────────────────
            if (n.Contains("mouse")   || n.Contains("mx master") || n.Contains("mx any") ||
                n.Contains("pro click")|| n.Contains("basilisk") || n.Contains("deathadder") ||
                ContainsWord(n, "pebble") || n.Contains("trackball"))
                return BluetoothDeviceType.Mouse;

            // ── Keyboard ─────────────────────────────────────────────────────
            if (n.Contains("keyboard") || n.Contains("keychron") || n.Contains("mx keys") ||
                ContainsWord(n, "anne pro") || n.Contains("ducky")    ||
                ContainsWord(n, "k2")  || ContainsWord(n, "k4")   ||
                ContainsWord(n, "k8")  || ContainsWord(n, "k10"))
                return BluetoothDeviceType.Keyboard;

            // ── Computers ────────────────────────────────────────────────────
            if (n.Contains("desktop") || n.Contains("laptop") || n.Contains("macbook") ||
                n.Contains("surface") || ContainsWord(n, "pc"))
                return BluetoothDeviceType.Computer;

            return BluetoothDeviceType.Unknown;
        }

        public static bool IsPeripheralType(BluetoothDeviceType type)
        {
            return type == BluetoothDeviceType.Mouse ||
                   type == BluetoothDeviceType.Keyboard ||
                   type == BluetoothDeviceType.Controller;
        }
    }
}
