using System.Runtime.InteropServices;

namespace ModelHop.Ui;

/// <summary>Global hotkey Ctrl+Alt+C (message-only window).</summary>
internal sealed class HotkeyWindow : NativeWindow, IDisposable
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private const int WmHotkey = 0x0312;
    private const int Id = 0x4353; // "CS"
    private const uint ModAlt = 0x1, ModControl = 0x2, ModNoRepeat = 0x4000;

    public HotkeyWindow() => CreateHandle(new CreateParams());

    public event Action? Pressed;

    public bool IsRegistered { get; private set; }

    public bool Register()
    {
        if (IsRegistered) return true;
        IsRegistered = RegisterHotKey(Handle, Id, ModControl | ModAlt | ModNoRepeat, (uint)Keys.C);
        return IsRegistered;
    }

    public void Unregister()
    {
        if (!IsRegistered) return;
        UnregisterHotKey(Handle, Id);
        IsRegistered = false;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmHotkey && m.WParam.ToInt32() == Id) Pressed?.Invoke();
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        Unregister();
        DestroyHandle();
    }
}
