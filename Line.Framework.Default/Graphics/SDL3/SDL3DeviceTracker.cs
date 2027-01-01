using SDL3;

namespace Line.Framework.Default.Graphics.SDL3;

/// <summary>
/// SDL 外设句柄跟踪：SDL 只有打开过的 gamepad/joystick 才会产生按钮/轴事件，
/// 所以收到 Added 事件时必须调用 <c>SDL_OpenGamepad</c>/<c>SDL_OpenJoystick</c>，
/// Removed 时关闭对应句柄。
/// </summary>
internal static class SDL3DeviceTracker
{
    private static readonly Lock Gate = new();
    private static readonly Dictionary<uint, nint> Gamepads = [];
    private static readonly Dictionary<uint, nint> Joysticks = [];

    // CloseAll 之后不再接受新的打开请求：事件线程若晚一步处理 Added 事件，
    // 也不会在 CloseAll 清空字典后偷偷打开一个没人关闭的句柄（泄漏）。
    private static bool accepting = true;

    /// <summary>
    /// 模块重新初始化时恢复接受打开请求，并主动枚举当前已连接的设备重新打开句柄
    /// （子系统已被其他模块初始化过时，SDL 不会重新发 Added 事件，不枚举会漏掉已连接设备）。
    /// </summary>
    public static List<(bool IsGamepad, uint Id)> Enable()
    {
        var opened = new List<(bool, uint)>();
        lock (Gate)
            accepting = true;
        try
        {
            var joysticks = SDL.GetJoysticks(out int joystickCount);
            if (joysticks != null)
            {
                for (int i = 0; i < joystickCount && i < joysticks.Length; i++)
                {
                    if (OpenJoystick(joysticks[i]))
                        opened.Add((false, joysticks[i]));
                }
            }
            var pads = SDL.GetGamepads(out int padCount);
            if (pads != null)
            {
                for (int i = 0; i < padCount && i < pads.Length; i++)
                {
                    if (OpenGamepad(pads[i]))
                        opened.Add((true, pads[i]));
                }
            }
        }
        catch
        {
            // 枚举失败不影响后续热插拔事件
        }
        return opened;
    }

    public static bool OpenGamepad(uint which)
    {
        lock (Gate)
        {
            if (!accepting)
                return false;
            if (Gamepads.ContainsKey(which))
                return true;
            nint handle = 0;
            try
            {
                handle = SDL.OpenGamepad(which);
            }
            catch
            {
                handle = 0;
            }
            if (handle == 0)
                return false;
            Gamepads[which] = handle;
            return true;
        }
    }

    /// <summary>关闭指定 gamepad 句柄；返回该设备是否曾成功打开（供断开事件判断）。</summary>
    public static bool CloseGamepad(uint which)
    {
        nint handle;
        lock (Gate)
        {
            if (!Gamepads.Remove(which, out handle))
                return false;
        }
        try
        {
            if (handle != 0)
                SDL.CloseGamepad(handle);
        }
        catch { }
        return true;
    }

    public static bool OpenJoystick(uint which)
    {
        lock (Gate)
        {
            if (!accepting)
                return false;
            if (Joysticks.ContainsKey(which))
                return true;
            nint handle = 0;
            try
            {
                handle = SDL.OpenJoystick(which);
            }
            catch
            {
                handle = 0;
            }
            if (handle == 0)
                return false;
            Joysticks[which] = handle;
            return true;
        }
    }

    /// <summary>关闭指定 joystick 句柄；返回该设备是否曾成功打开（供断开事件判断）。</summary>
    public static bool CloseJoystick(uint which)
    {
        nint handle;
        lock (Gate)
        {
            if (!Joysticks.Remove(which, out handle))
                return false;
        }
        try
        {
            if (handle != 0)
                SDL.CloseJoystick(handle);
        }
        catch { }
        return true;
    }

    /// <summary>关闭所有由本跟踪器打开的句柄（模块卸载时调用）。</summary>
    public static void CloseAll()
    {
        List<nint> gamepads;
        List<nint> joysticks;
        lock (Gate)
        {
            accepting = false;
            gamepads = [.. Gamepads.Values];
            joysticks = [.. Joysticks.Values];
            Gamepads.Clear();
            Joysticks.Clear();
        }
        foreach (var h in gamepads)
        {
            try { if (h != 0) SDL.CloseGamepad(h); } catch { }
        }
        foreach (var h in joysticks)
        {
            try { if (h != 0) SDL.CloseJoystick(h); } catch { }
        }
    }
}
