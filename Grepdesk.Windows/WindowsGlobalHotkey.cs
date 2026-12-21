using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Grepdesk.Core;

namespace Grepdesk.Windows;

/// <summary>
/// <c>RegisterHotKey</c> on a thread of its own. Windows posts WM_HOTKEY to the
/// thread that registered, so it needs a message loop, and the shortcut must be
/// released on that same thread.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsGlobalHotkey : IGlobalHotkey
{
    private const int HotkeyId = 1;
    private const uint WM_QUIT = 0x0012, WM_HOTKEY = 0x0312, MOD_NOREPEAT = 0x4000, VK_SPACE = 0x20;

    private Thread? _thread;
    private uint _threadId;

    public event Action? Pressed;

    public bool Register(HotkeyGesture gesture)
    {
        Unregister();

        var registered = false;
        using var ready = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            _threadId = GetCurrentThreadId();
            // Creates the message queue, so the WM_QUIT from Unregister always has somewhere to go.
            PeekMessage(out _, IntPtr.Zero, 0, 0, 0);
            // HotkeyModifiers has the values of MOD_ALT, MOD_CONTROL, MOD_SHIFT and MOD_WIN.
            registered = RegisterHotKey(IntPtr.Zero, HotkeyId, (uint)gesture.Modifiers | MOD_NOREPEAT, VK_SPACE);
            var ok = registered;
            ready.Set();
            if (!ok) return;

            while (GetMessage(out var message, IntPtr.Zero, 0, 0) > 0)
                if (message.Message == WM_HOTKEY) Pressed?.Invoke();
            UnregisterHotKey(IntPtr.Zero, HotkeyId);
        }) { IsBackground = true, Name = "Global hotkey" };
        thread.Start();
        ready.Wait();

        if (registered) _thread = thread;
        return registered;
    }

    public void Unregister()
    {
        if (_thread is not { } thread) return;
        _thread = null;
        PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        thread.Join(TimeSpan.FromSeconds(1));
    }

    public void Dispose() => Unregister();

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr Window;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll", EntryPoint = "GetMessageW")]
    private static extern int GetMessage(out Msg message, IntPtr hWnd, uint min, uint max);

    [DllImport("user32.dll", EntryPoint = "PeekMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessage(out Msg message, IntPtr hWnd, uint min, uint max, uint remove);

    [DllImport("user32.dll", EntryPoint = "PostThreadMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessage(uint threadId, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
