using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace AgentClip;

// The HWND, listener and all calls that open the clipboard belong to this STA.
// Work is posted through the normal Windows message queue, never via SendMessage.
internal sealed class ClipboardWindow : IDisposable
{
    internal const uint Work = 0x8000 + 0x302;
    private const uint Stop = Work + 1;
    private readonly Thread thread;
    private readonly TaskCompletionSource<nint> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentQueue<Action> queue = new();
    private readonly object lifecycle = new();
    private readonly Action<uint> changed;
    private readonly WindowProc proc;
    private nint previous, hwnd;
    private bool closing;

    internal ClipboardWindow(Action<uint> changed)
    {
        this.changed = changed;
        proc = HandleMessage;
        thread = new Thread(Run) { Name = "AgentClipboard Win32", IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    internal bool Available => ready.Task.IsCompletedSuccessfully && ready.Task.Result != 0;
    internal Task<nint> Ready => ready.Task;

    internal async Task<T> Invoke<T>(Func<nint, T> action, CancellationToken ct)
    {
        var handle = await ready.Task.WaitAsync(ct).ConfigureAwait(false);
        if (handle == 0) throw Win32.Unavailable();
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        int state = 0; // 0 queued, 1 running, 2 cancelled before start
        using var registration = ct.Register(() =>
        {
            if (Interlocked.CompareExchange(ref state, 2, 0) == 0) done.TrySetCanceled(ct);
        });
        using var admissionTimer = new Timer(_ =>
        {
            if (Interlocked.CompareExchange(ref state, 2, 0) == 0) done.TrySetException(Busy());
        }, null, TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);
        lock (lifecycle)
        {
            if (closing || !thread.IsAlive) throw Win32.Unavailable();
            if (queue.Count >= 24) throw Busy();
            queue.Enqueue(() =>
            {
                if (Interlocked.CompareExchange(ref state, 1, 0) != 0) return;
                try { ct.ThrowIfCancellationRequested(); done.TrySetResult(action(handle)); }
                catch (OperationCanceledException) { done.TrySetCanceled(ct); }
                catch (Exception ex) { done.TrySetException(ex); }
            });
            if (PostMessage(handle, Work, 0, 0) == 0)
            {
                Interlocked.Exchange(ref state, 2);
                throw Win32.Unavailable();
            }
        }
        return await done.Task.ConfigureAwait(false);
    }

    internal static ClipError Busy() => new("clipboard_busy", "The clipboard or its worker is busy.", "Retry after the other clipboard operation finishes.", true);

    private void Run()
    {
        try
        {
            hwnd = CreateWindowEx(0, "STATIC", "AgentClipboard", 0, 0, 0, 0, 0, -3, 0, 0, 0);
            if (hwnd == 0) return;
            previous = SetWindowLongPtr(hwnd, -4, Marshal.GetFunctionPointerForDelegate(proc));
            if (previous == 0) return;
            ready.TrySetResult(hwnd);
            while (GetMessage(out var msg, 0, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }
        finally
        {
            ready.TrySetResult(0);
            if (hwnd != 0)
            {
                if (previous != 0) SetWindowLongPtr(hwnd, -4, previous);
                DestroyWindow(hwnd);
            }
        }
    }

    private nint HandleMessage(nint window, uint message, nuint wParam, nint lParam)
    {
        switch (message)
        {
            case Work:
                if (queue.TryDequeue(out var job)) job();
                return 0;
            case Stop:
                PostQuitMessage(0);
                return 0;
            case Win32.ClipboardUpdate:
                changed(Win32.GetClipboardSequenceNumber());
                return 0;
            default:
                return CallWindowProc(previous, window, message, wParam, lParam);
        }
    }

    public void Dispose()
    {
        lock (lifecycle)
        {
            if (closing) return;
            closing = true;
        }
        // A synchronous delayed-render owner can hold up GetClipboardData.
        // Eager SetClipboardData operations already in progress always finish.
        if (ready.Task.Wait(TimeSpan.FromSeconds(2)) && ready.Task.Result != 0)
            PostMessage(ready.Task.Result, Stop, 0, 0);
        thread.Join(TimeSpan.FromSeconds(2));
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint WindowProc(nint window, uint message, nuint wParam, nint lParam);
    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public nint Hwnd;
        public uint Message;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public int X, Y;
        public uint Private;
    }
    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(uint exStyle, string className, string title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)] private static extern nint SetWindowLongPtr(nint window, int index, nint value);
    [DllImport("user32.dll", EntryPoint = "CallWindowProcW")] private static extern nint CallWindowProc(nint proc, nint window, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)] private static extern int PostMessage(nint hwnd, uint msg, nuint wParam, nint lParam);
    [DllImport("user32.dll", EntryPoint = "GetMessageW")] private static extern int GetMessage(out Msg msg, nint window, uint min, uint max);
    [DllImport("user32.dll")] private static extern int TranslateMessage(ref Msg msg);
    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")] private static extern nint DispatchMessage(ref Msg msg);
    [DllImport("user32.dll")] private static extern int DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int code);
}
