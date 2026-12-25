using System.Runtime.InteropServices;

namespace BetterNotes.App.Controls;

/// <summary>
/// Direct Windows 10/11 WM_POINTER P/Invoke interop for 100% reliable hardware differentiation
/// between Pen (PT_PEN), Touch (PT_TOUCH), and Mouse (PT_MOUSE), including hardware barrel/eraser buttons
/// and high-frequency coalesced pen history.
/// </summary>
internal static class NativePointerInput
{
    public const int WM_POINTERUPDATE = 0x0245;
    public const int WM_POINTERDOWN = 0x0246;
    public const int WM_POINTERUP = 0x0247;
    public const int WM_POINTERCAPTURECHANGED = 0x024C;
    public const int WM_POINTERLEAVE = 0x024A;

    public const uint PT_POINTER = 1;
    public const uint PT_TOUCH = 2;
    public const uint PT_PEN = 3;
    public const uint PT_MOUSE = 4;
    public const uint PT_TOUCHPAD = 5;

    // POINTER_FLAGS
    public const uint POINTER_FLAG_INCONTACT = 0x00000004;
    public const uint POINTER_FLAG_FIRSTBUTTON = 0x00000010;
    public const uint POINTER_FLAG_SECONDBUTTON = 0x00000020;
    public const uint POINTER_FLAG_THIRDBUTTON = 0x00000040;

    // PEN_FLAGS
    public const uint PEN_FLAG_BARREL = 0x00000001;
    public const uint PEN_FLAG_INVERTED = 0x00000002;
    public const uint PEN_FLAG_ERASER = 0x00000004;

    // PEN_MASK
    public const uint PEN_MASK_PRESSURE = 0x00000001;

    // Legacy mouse-from-pen/touch signature in GetMessageExtraInfo()
    private const uint MI_WP_SIGNATURE = 0xFF515700;
    private const uint SIGNATURE_MASK = 0xFFFFFF00;

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINTER_INFO
    {
        public uint pointerType;
        public uint pointerId;
        public uint frameId;
        public uint pointerFlags;
        public nint sourceDevice;
        public nint hwndTarget;
        public POINT ptPixelLocation;
        public POINT ptHimetricLocation;
        public POINT ptPixelLocationRaw;
        public POINT ptHimetricLocationRaw;
        public uint dwTime;
        public uint historyCount;
        public int InputData;
        public uint dwKeyStates;
        public ulong PerformanceCount;
        public int ButtonChangeType;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINTER_PEN_INFO
    {
        public POINTER_INFO pointerInfo;
        public uint penFlags;
        public uint penMask;
        public uint pressure;
        public uint rotation;
        public int tiltX;
        public int tiltY;
    }

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool GetPointerType(uint pointerId, out uint pointerType);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool GetPointerInfo(uint pointerId, out POINTER_INFO pointerInfo);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool GetPointerPenInfo(uint pointerId, out POINTER_PEN_INFO penInfo);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool GetPointerPenInfoHistory(
        uint pointerId,
        ref uint entriesCount,
        [Out] POINTER_PEN_INFO[] penInfo);

    [DllImport("user32.dll")]
    private static extern nint GetMessageExtraInfo();

    [DllImport("user32.dll")]
    public static extern uint GetClipboardSequenceNumber();

    public static uint ExtractPointerId(nint wParam)
    {
        return (uint)(wParam.ToInt64() & 0xFFFF);
    }

    /// <summary>
    /// Returns true if the current Win32 mouse message was synthesized by Windows from a Pen or Touch contact.
    /// </summary>
    public static bool IsCurrentMouseEventSynthesizedFromPenOrTouch()
    {
        ulong extra = unchecked((ulong)GetMessageExtraInfo().ToInt64());
        return ((uint)(extra & 0xFFFFFFFFUL) & SIGNATURE_MASK) == MI_WP_SIGNATURE;
    }
}
