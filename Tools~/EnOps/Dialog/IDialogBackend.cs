using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace EnOps.Cli
{
    internal sealed class ModalDialogInfo
    {
        public string Hwnd { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public List<string> Buttons { get; set; } = new List<string>();
    }

    internal interface IDialogBackend
    {
        bool IsSupported { get; }
        ModalDialogInfo? ProbeBlockingDialog(int unityPid);
        List<ModalDialogInfo> ListDialogs(int unityPid);
        bool ClickButton(int unityPid, string buttonTextOrIndex, out string message);
    }

    internal sealed class NoopDialogBackend : IDialogBackend
    {
        public bool IsSupported => false;
        public ModalDialogInfo? ProbeBlockingDialog(int unityPid) => null;
        public List<ModalDialogInfo> ListDialogs(int unityPid) => new List<ModalDialogInfo>();
        public bool ClickButton(int unityPid, string buttonTextOrIndex, out string message)
        {
            message = "Modal dialog automation is only supported on Windows in v1.";
            return false;
        }
    }

    internal static class DialogBackendFactory
    {
        public static IDialogBackend Create() =>
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? new Win32DialogBackend()
                : new NoopDialogBackend();
    }
}
