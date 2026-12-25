using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace BetterNotes.App.Controls;

/// <summary>
/// Invokes the Windows 10/11 Touch Keyboard (TabTip / TextInputHost) via the official
/// ITipInvocation COM interface when a user starts editing text via touch or pen.
/// Checks IFrameworkInputPane first so it never toggles an already-visible keyboard closed.
/// </summary>
public static class TouchKeyboardHelper
{
    public static void TryShowTouchKeyboard()
    {
        try
        {
            if (IsTouchKeyboardVisible())
            {
                return;
            }

            if (TryToggleViaCom())
            {
                return;
            }

            // Fallback: start TabTip.exe if TextInputHost / TabletInputService isn't active yet
            string commonFiles = Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles);
            string tabTipPath = Path.Combine(commonFiles, "microsoft shared", "ink", "TabTip.exe");
            if (File.Exists(tabTipPath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = tabTipPath,
                    UseShellExecute = true
                });
            }
        }
        catch
        {
            // Never disrupt text editing if the OS touch keyboard service is unavailable or disabled.
        }
    }

    private static bool IsTouchKeyboardVisible()
    {
        object? paneObj = null;
        try
        {
            var paneType = Type.GetTypeFromCLSID(new Guid("D5120AA3-46BA-44C5-822D-CA8092C1FC72"));
            if (paneType == null) return false;

            paneObj = Activator.CreateInstance(paneType);
            if (paneObj is IFrameworkInputPane pane)
            {
                int hr = pane.Location(out RECT rect);
                if (hr == 0 && (rect.Right - rect.Left) > 0 && (rect.Bottom - rect.Top) > 0)
                {
                    return true;
                }
            }
        }
        catch
        {
            // Ignore COM errors; fall through to invoke attempt.
        }
        finally
        {
            if (paneObj != null && Marshal.IsComObject(paneObj))
            {
                Marshal.FinalReleaseComObject(paneObj);
            }
        }

        return false;
    }

    private static bool TryToggleViaCom()
    {
        object? tipObj = null;
        try
        {
            var tipType = Type.GetTypeFromCLSID(new Guid("4CE576FA-83DC-4F88-951C-9D0782B4E376"));
            if (tipType == null) return false;

            tipObj = Activator.CreateInstance(tipType);
            if (tipObj is ITipInvocation tip)
            {
                tip.Toggle(GetDesktopWindow());
                return true;
            }
        }
        catch
        {
            return false;
        }
        finally
        {
            if (tipObj != null && Marshal.IsComObject(tipObj))
            {
                Marshal.FinalReleaseComObject(tipObj);
            }
        }

        return false;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetDesktopWindow();

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [ComImport]
    [Guid("37C994E7-432B-4834-A2F7-DCE1F13B834B")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITipInvocation
    {
        void Toggle(IntPtr hwnd);
    }

    [ComImport]
    [Guid("5752238B-24F0-495A-82F1-2FD593056796")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFrameworkInputPane
    {
        int Advise(IntPtr pWindow, IntPtr pHandler, out int pdwCookie);
        int AdviseWithHWND(IntPtr hwnd, IntPtr pHandler, out int pdwCookie);
        int Unadvise(int dwCookie);
        int Location(out RECT prcInputPaneScreenLocation);
    }
}
