using System.Runtime.InteropServices;

namespace WSLCC.App.Mini;

internal static class AnimationSettings
{
    private const uint SPI_GETCLIENTAREAANIMATION = 0x1042;
    private const uint SPI_GETANIMATION = 0x0048;
    private const int CacheMs = 5000;

    [StructLayout(LayoutKind.Sequential)]
    private struct ANIMATIONINFO
    {
        public uint cbSize;
        public int iMinAnimate;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoW(uint action, uint param, out bool value, uint winIni);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoW(uint action, uint param, ref ANIMATIONINFO value, uint winIni);

    private static bool _cached = true;
    private static long _cachedAt;

    public static bool Enabled
    {
        get
        {
            long now = Environment.TickCount64;
            if (_cachedAt != 0 && now - _cachedAt < CacheMs) return _cached;
            _cached = ReadEnabled();
            _cachedAt = now;
            return _cached;
        }
    }

    private static bool ReadEnabled()
    {
        try
        {
            if (SystemParametersInfoW(SPI_GETCLIENTAREAANIMATION, 0, out bool clientArea, 0) && !clientArea)
                return false;

            var info = new ANIMATIONINFO { cbSize = (uint)Marshal.SizeOf<ANIMATIONINFO>() };
            if (SystemParametersInfoW(SPI_GETANIMATION, info.cbSize, ref info, 0) && info.iMinAnimate == 0)
                return false;
        }
        catch
        {
        }
        return true;
    }

    public static int Scale(int durationMs) => Enabled ? durationMs : 0;
}
