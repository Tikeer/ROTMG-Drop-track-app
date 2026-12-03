using System.Runtime.InteropServices;
using Photino.NET;

namespace RotmgTrackerV1.Desktop;

/// <summary>
/// Matches the native OS window titlebar / chrome (Windows 10/11 DWM &amp; macOS AppKit NSWindow)
/// to the active RotMG Tracker color theme (Midnight Dark, Daylight Light, Obsidian Gold, Forest Slate).
/// Keeps 100% native OS close/minimize/maximize buttons and drag behavior.
/// </summary>
public static class WindowChromeTheme
{
    private readonly record struct ThemeChromePalette(bool IsDark, byte R, byte G, byte B, byte TextR, byte TextG, byte TextB, byte BorderR, byte BorderG, byte BorderB);

    private static ThemeChromePalette GetPalette(string theme) => theme switch
    {
        "light" => new(false, 0xFF, 0xFF, 0xFF, 0x0F, 0x17, 0x2A, 0xCB, 0xD5, 0xE1),
        "obsidian" => new(true, 0x11, 0x0E, 0x0B, 0xF5, 0xEF, 0xE6, 0x2C, 0x24, 0x1B),
        "emerald" => new(true, 0x0C, 0x17, 0x13, 0xEC, 0xFD, 0xF5, 0x1F, 0x36, 0x2D),
        _ => new(true, 0x0E, 0x0E, 0x11, 0xF4, 0xF4, 0xF5, 0x27, 0x27, 0x2A)
    };

    public static void Apply(PhotinoWindow window, string theme)
    {
        try
        {
            window.Invoke(() => ApplyOnUiThread(window, theme));
        }
        catch
        {
            // Ignore if window is not yet created or already closing
        }
    }

    private static void ApplyOnUiThread(PhotinoWindow window, string theme)
    {
        try
        {
            IntPtr handle = window.WindowHandle;
            if (handle == IntPtr.Zero) return;

            var palette = GetPalette(theme);
            if (OperatingSystem.IsWindows())
                ApplyWindows(handle, palette);
            else if (OperatingSystem.IsMacOS())
                ApplyMacOS(handle, palette);
        }
        catch
        {
            // Native chrome theming is best-effort and must never crash the app
        }
    }

    // ==================== WINDOWS 10 / 11 (dwmapi.dll) ====================
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_CAPTION_COLOR = 35;
    private const int DWMWA_TEXT_COLOR = 36;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private static int ToColorRef(byte r, byte g, byte b) => r | (g << 8) | (b << 16);

    private static void ApplyWindows(IntPtr hwnd, ThemeChromePalette p)
    {
        int dark = p.IsDark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

        int caption = ToColorRef(p.R, p.G, p.B);
        DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref caption, sizeof(int));

        int text = ToColorRef(p.TextR, p.TextG, p.TextB);
        DwmSetWindowAttribute(hwnd, DWMWA_TEXT_COLOR, ref text, sizeof(int));

        int border = ToColorRef(p.BorderR, p.BorderG, p.BorderB);
        DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref border, sizeof(int));
    }

    // ==================== macOS (AppKit NSWindow via ObjC runtime) ====================
    private const string ObjCLib = "/usr/lib/libobjc.A.dylib";

    [DllImport(ObjCLib)]
    private static extern IntPtr objc_getClass(string name);

    [DllImport(ObjCLib)]
    private static extern IntPtr sel_registerName(string name);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern IntPtr ObjcSend_IntPtr_String(IntPtr receiver, IntPtr selector, IntPtr arg1);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern void ObjcSend_Void_Byte(IntPtr receiver, IntPtr selector, byte arg1);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern void ObjcSend_Void_IntPtr(IntPtr receiver, IntPtr selector, IntPtr arg1);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern IntPtr ObjcSend_NSColor(IntPtr receiver, IntPtr selector, double r, double g, double b, double a);

    [DllImport(ObjCLib, EntryPoint = "objc_msgSend")]
    private static extern IntPtr ObjcSend_NSStringFromUtf8(IntPtr receiver, IntPtr selector, [MarshalAs(UnmanagedType.LPUTF8Str)] string utf8);

    private static void ApplyMacOS(IntPtr nsWindow, ThemeChromePalette p)
    {
        // Make titlebar transparent so it inherits the NSWindow background color seamlessly
        ObjcSend_Void_Byte(nsWindow, sel_registerName("setTitlebarAppearsTransparent:"), 1);

        // Set exact theme background color on NSWindow
        IntPtr nsColorClass = objc_getClass("NSColor");
        if (nsColorClass != IntPtr.Zero)
        {
            IntPtr color = ObjcSend_NSColor(
                nsColorClass,
                sel_registerName("colorWithSRGBRed:green:blue:alpha:"),
                p.R / 255.0,
                p.G / 255.0,
                p.B / 255.0,
                1.0);
            if (color != IntPtr.Zero)
                ObjcSend_Void_IntPtr(nsWindow, sel_registerName("setBackgroundColor:"), color);
        }

        // Switch NSAppearance (DarkAqua vs Aqua) so title text & vibrancy match light/dark theme
        IntPtr nsStringClass = objc_getClass("NSString");
        IntPtr nsAppearanceClass = objc_getClass("NSAppearance");
        if (nsStringClass != IntPtr.Zero && nsAppearanceClass != IntPtr.Zero)
        {
            string appearanceName = p.IsDark ? "NSAppearanceNameDarkAqua" : "NSAppearanceNameAqua";
            IntPtr nsStr = ObjcSend_NSStringFromUtf8(nsStringClass, sel_registerName("stringWithUTF8String:"), appearanceName);
            if (nsStr != IntPtr.Zero)
            {
                IntPtr appearance = ObjcSend_IntPtr_String(nsAppearanceClass, sel_registerName("appearanceNamed:"), nsStr);
                if (appearance != IntPtr.Zero)
                    ObjcSend_Void_IntPtr(nsWindow, sel_registerName("setAppearance:"), appearance);
            }
        }
    }
}
