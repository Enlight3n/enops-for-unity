using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace EnOps.Cli
{
    /// <summary>
    /// Out-of-process Win32 #32770 modal dialog detector and clicker.
    /// Requires both class #32770 and disabled owner window (!IsWindowEnabled(owner)) to exclude modeless floating panels.
    /// </summary>
    internal sealed class Win32DialogBackend : IDialogBackend
    {
        public bool IsSupported => true;

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);

        private const uint GW_OWNER = 4;
        private const uint BM_CLICK = 0x00F5;
        private const uint WM_CLOSE = 0x0010;

        public ModalDialogInfo? ProbeBlockingDialog(int unityPid)
        {
            var list = ListDialogs(unityPid);
            return list.Count > 0 ? list[0] : null;
        }

        public List<ModalDialogInfo> ListDialogs(int unityPid)
        {
            var results = new List<ModalDialogInfo>();
            if (unityPid <= 0)
                return results;

            var mainWindows = new List<IntPtr>();
            var candidateDialogs = new List<IntPtr>();

            EnumWindows((hWnd, _) =>
            {
                if (!IsWindowVisible(hWnd))
                    return true;

                GetWindowThreadProcessId(hWnd, out uint pid);
                if (pid != (uint)unityPid)
                    return true;

                var cls = ReadClassName(hWnd);
                if (string.Equals(cls, "#32770", StringComparison.Ordinal))
                    candidateDialogs.Add(hWnd);
                else
                    mainWindows.Add(hWnd);

                return true;
            }, IntPtr.Zero);

            bool anyMainDisabled = false;
            for (int i = 0; i < mainWindows.Count; i++)
            {
                if (!IsWindowEnabled(mainWindows[i]))
                {
                    anyMainDisabled = true;
                    break;
                }
            }

            foreach (var dlg in candidateDialogs)
            {
                IntPtr owner = GetWindow(dlg, GW_OWNER);
                bool ownerDisabled = owner != IntPtr.Zero && !IsWindowEnabled(owner);
                if (!ownerDisabled && !anyMainDisabled)
                    continue;

                var info = InspectDialogControls(dlg, out _);
                results.Add(info);
            }

            return results;
        }

        public bool ClickButton(int unityPid, string buttonTextOrIndex, out string message)
        {
            message = string.Empty;
            if (unityPid <= 0)
            {
                message = "Invalid Unity PID.";
                return false;
            }

            IntPtr matchedDialog = IntPtr.Zero;
            List<(string Label, IntPtr Hwnd)> matchedButtons = new List<(string, IntPtr)>();

            var dialogs = ListDialogs(unityPid);
            if (dialogs.Count == 0)
            {
                message = $"No blocking #32770 modal dialog found for Unity PID {unityPid}.";
                return false;
            }

            var targetHwndHex = dialogs[0].Hwnd;
            EnumWindows((hWnd, _) =>
            {
                if ($"0x{hWnd.ToInt64():X}" == targetHwndHex)
                {
                    matchedDialog = hWnd;
                    InspectDialogControls(hWnd, out matchedButtons);
                    return false;
                }

                return true;
            }, IntPtr.Zero);

            if (matchedDialog == IntPtr.Zero)
            {
                message = "Modal dialog closed before click could be sent.";
                return false;
            }

            if (string.Equals(buttonTextOrIndex, "close", StringComparison.OrdinalIgnoreCase))
            {
                SendMessageW(matchedDialog, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                message = "Sent WM_CLOSE to modal dialog.";
                return true;
            }

            IntPtr buttonHwnd = IntPtr.Zero;
            string clickedLabel = string.Empty;

            if (int.TryParse(buttonTextOrIndex, out int idx) && idx >= 0 && idx < matchedButtons.Count)
            {
                buttonHwnd = matchedButtons[idx].Hwnd;
                clickedLabel = matchedButtons[idx].Label;
            }
            else
            {
                foreach (var b in matchedButtons)
                {
                    var normalized = NormalizeMnemonic(b.Label);
                    if (string.Equals(normalized, buttonTextOrIndex, StringComparison.OrdinalIgnoreCase)
                        || normalized.IndexOf(buttonTextOrIndex, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        buttonHwnd = b.Hwnd;
                        clickedLabel = normalized;
                        break;
                    }
                }
            }

            if (buttonHwnd == IntPtr.Zero)
            {
                var available = string.Join(", ", dialogs[0].Buttons);
                message = $"Button '{buttonTextOrIndex}' not found. Available buttons: [{available}].";
                return false;
            }

            SetForegroundWindow(matchedDialog);
            SendMessageW(buttonHwnd, BM_CLICK, IntPtr.Zero, IntPtr.Zero);
            message = $"Clicked modal dialog button '{clickedLabel}'.";
            return true;
        }

        private static ModalDialogInfo InspectDialogControls(IntPtr dlgHwnd, out List<(string Label, IntPtr Hwnd)> buttonHandles)
        {
            var buttons = new List<(string Label, IntPtr Hwnd)>();
            var texts = new List<string>();

            EnumChildWindows(dlgHwnd, (child, _) =>
            {
                if (!IsWindowVisible(child))
                    return true;

                var cls = ReadClassName(child);
                var txt = ReadWindowText(child).Trim();
                if (string.IsNullOrEmpty(txt))
                    return true;

                if (string.Equals(cls, "Button", StringComparison.OrdinalIgnoreCase))
                    buttons.Add((NormalizeMnemonic(txt), child));
                else if (string.Equals(cls, "Static", StringComparison.OrdinalIgnoreCase))
                    texts.Add(txt);

                return true;
            }, IntPtr.Zero);

            buttonHandles = buttons;
            var info = new ModalDialogInfo
            {
                Hwnd = $"0x{dlgHwnd.ToInt64():X}",
                Title = ReadWindowText(dlgHwnd),
                Message = string.Join(" ", texts)
            };
            foreach (var b in buttons)
                info.Buttons.Add(b.Label);
            return info;
        }

        private static string NormalizeMnemonic(string label) =>
            label.Replace("&", string.Empty).Trim();

        private static string ReadClassName(IntPtr hWnd)
        {
            var sb = new StringBuilder(128);
            int len = GetClassNameW(hWnd, sb, sb.Capacity);
            return len > 0 ? sb.ToString(0, len) : string.Empty;
        }

        private static string ReadWindowText(IntPtr hWnd)
        {
            var sb = new StringBuilder(1024);
            int len = GetWindowTextW(hWnd, sb, sb.Capacity);
            return len > 0 ? sb.ToString(0, len) : string.Empty;
        }
    }
}
