using System.Runtime.InteropServices;
using System.Text;

namespace Crux.Core;

public enum ColorMode
{
    TrueColor,
    Mono
}

/// <summary>终端能力检测结果。</summary>
public sealed class TerminalInfo
{
    public bool Vt;
    public bool Italic;
    public int Width;
    public int Height;
    public ColorMode Mode;
    public Glyphs Glyphs;
    public string Note;

    public bool Narrow => Width < 80;
}

/// <summary>
/// 终端初始化与能力探测。
/// 平台特定实现：Windows 需通过 SetConsoleMode 打开 ENABLE_VIRTUAL_TERMINAL_PROCESSING，
/// 该 API 仅 Windows 有效；非 Windows 平台直接按 TERM 环境变量判定，见 docs/系统适配说明。
/// </summary>
public static class Terminal
{
    private const int StdOutputHandle = -11;
    private const int StdInputHandle = -10;
    private const uint EnableVirtualTerminalProcessing = 0x0004;
    private const uint EnableProcessedOutput = 0x0001;
    private const uint EnableMouseInput = 0x0010;
    private const uint EnableWindowInput = 0x0008;
    private const uint EnableVirtualTerminalInput = 0x0200;

    private static IntPtr _inputHandle;
    private static uint _savedInputMode;
    private static bool _inputModeSaved;
    private static bool _altScreen;
    private static bool _setupActive;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetConsoleMode(IntPtr handle, out uint mode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleMode(IntPtr handle, uint mode);

    /// <summary>Windows 专用：启用 ANSI 转义序列。返回是否成功。</summary>
    private static bool TryEnableVtWindows()
    {
        try
        {
            var handle = GetStdHandle(StdOutputHandle);
            if (handle == IntPtr.Zero || handle == new IntPtr(-1)) return false;
            if (!GetConsoleMode(handle, out uint mode)) return false;
            if ((mode & EnableVirtualTerminalProcessing) != 0) return true;
            return SetConsoleMode(handle, mode | EnableVirtualTerminalProcessing | EnableProcessedOutput);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>探测终端能力；失败不抛异常，回退到无 VT 纯文本模式。</summary>
    public static TerminalInfo Detect()
    {
        var info = new TerminalInfo();
        bool redirected = Console.IsOutputRedirected;

        bool vt = false;
        if (OperatingSystem.IsWindows())
            vt = !redirected && TryEnableVtWindows();
        else
            vt = !redirected && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TERM"));

        if (redirected && (Environment.GetEnvironmentVariable("CRUX_FORCE_VT") == "1" || Environment.GetEnvironmentVariable("TIANSHU_FORCE_VT") == "1")) vt = true;

        string term = Environment.GetEnvironmentVariable("TERM") ?? string.Empty;
        bool colorOff = Environment.GetEnvironmentVariable("CRUX_NO_COLOR") == "1" || Environment.GetEnvironmentVariable("TIANSHU_NO_COLOR") == "1";
        if (colorOff) vt = true; // 保留布局，关闭颜色

        info.Vt = vt;
        info.Italic = vt && (term.Contains("xterm") || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WT_SESSION")));

        try
        {
            info.Width = Console.WindowWidth;
            info.Height = Console.WindowHeight;
        }
        catch
        {
            info.Width = 100;
            info.Height = 30;
        }
        if (info.Width < 20) info.Width = 80;
        if (info.Height < 8) info.Height = 24;

        info.Mode = !vt || colorOff ? ColorMode.Mono : ColorMode.TrueColor;
        info.Glyphs = Glyphs.For(!vt);
        info.Note = info.Mode == ColorMode.Mono ? "纯文本布局" : "真彩";
        return info;
    }

    /// <summary>
    /// Windows 控制台输入默认会接收鼠标/窗口事件，滚轮会被 ReadKey 的消费循环误判成连续方向输入。
    /// 这里只清掉 MOUSE/WINDOW/VT-input 三个标志，退出时按原值恢复；非 Windows 不改动。
    /// </summary>
    private static void SuppressMouseInput()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var h = GetStdHandle(StdInputHandle);
            if (h == IntPtr.Zero || h == new IntPtr(-1)) return;
            if (!GetConsoleMode(h, out uint mode)) return;
            _inputHandle = h;
            _savedInputMode = mode;
            _inputModeSaved = true;
            uint next = mode & ~(EnableMouseInput | EnableWindowInput | EnableVirtualTerminalInput);
            SetConsoleMode(h, next);
        }
        catch
        {
            // 无控制台句柄、ConHost 受限时忽略
        }
    }

    private static void RestoreInputMode()
    {
        if (!_inputModeSaved || _inputHandle == IntPtr.Zero) return;
        try { SetConsoleMode(_inputHandle, _savedInputMode); }
        catch { }
        _inputModeSaved = false;
    }

    /// <summary>非交互模式（自检、快照、批处理）只统一编码，不切屏、不隐藏光标。</summary>
    public static void PrepareTextConsole()
    {
        try
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            Console.InputEncoding = new UTF8Encoding(false);
        }
        catch
        {
            // 输入输出被重定向时改编码会失败，忽略并继续
        }
    }

    /// <summary>启动时序第 1 步：标题、UTF-8、隐藏光标、清屏。</summary>
    public static void Setup(string title, TerminalInfo info)
    {
        _setupActive = true;
        PrepareTextConsole();

        SuppressMouseInput();

        try
        {
            bool interactive = info.Vt && !Console.IsOutputRedirected;
            if (interactive)
            {
                Console.Write("\u001b]0;" + title + "\u0007");
                Console.Write("\u001b[?25l");
                // 备用屏：让整屏界面拥有独立缓冲，鼠标滚轮不会滚动主屏历史、
                // 也不会把重绘推到 scrollback 里造成“整屏重复出现”。
                Console.Write("\u001b[?1049h");
                _altScreen = true;
                // 关掉终端可能继承的鼠标追踪，滚轮只留在主屏，不会变成输入事件。
                Console.Write("\u001b[?1000l\u001b[?1002l\u001b[?1003l\u001b[?1006l\u001b[?1007l\u001b[?1015l");
                Console.Write("\u001b[2J\u001b[H");
            }
            Console.CursorVisible = false;
        }
        catch (IOException)
        {
            // 输出被重定向（-Dump/CI）时无光标句柄，忽略
        }
    }

    public static void Restore(TerminalInfo info)
    {
        try
        {
            if (!_setupActive)
            {
                try { Console.CursorVisible = true; } catch { }
                RestoreInputMode();
                return;
            }
            if (info != null && info.Vt && !Console.IsOutputRedirected)
            {
                Console.Write("\u001b[0m\u001b[?25h");
                if (_altScreen) Console.Write("\u001b[?1049l");
                else Console.Write("\u001b[2J\u001b[H");
            }
            Console.CursorVisible = true;
        }
        catch (IOException)
        {
            // 无控制台句柄时忽略
        }
        catch
        {
            // 退出阶段终端可能已关闭，忽略
        }
        finally
        {
            _setupActive = false;
            _altScreen = false;
            RestoreInputMode();
        }
    }

    public static void Bell(TerminalInfo info)
    {
        if (info != null && info.Vt) Console.Write("\u0007");
    }
}
