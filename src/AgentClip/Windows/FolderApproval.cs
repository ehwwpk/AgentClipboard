using System.Runtime.InteropServices;

namespace AgentClip;

internal sealed class ApprovalSession
{
    private readonly HashSet<(string Access, string Identity)> declined = [];
    private int active;

    internal void Confirm(string workspace, string access, string name, string path, string identity, CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref active, 1, 0) != 0)
            throw new ClipError("approval_pending","A folder decision is already open.","Finish the open Windows confirmation and retry.",true);
        try
        {
            if (declined.Count >= 64 || declined.Contains((access,identity))) throw Refused();
            ct.ThrowIfCancellationRequested();
            if (!Environment.UserInteractive)
                throw new ClipError("approval_unavailable","Windows cannot show a confirmation in this session.",
                    "Run agentclip roots allow from the signed-in Windows desktop.");
            string action = access == "import" ? "read files from" : "create and replace files in";
            string details = $"Workspace: {workspace}\nFolder name: @{name}\n\n{path}\n\nAll agents using this workspace and vault may {action} this folder and its subfolders until you revoke access.";
            bool accepted = FolderApproval.Ask(details,ct);
            ct.ThrowIfCancellationRequested();
            if (!accepted) { declined.Add((access,identity)); throw Refused(); }
        }
        finally { Volatile.Write(ref active,0); }
    }

    private static ClipError Refused() => new("path_denied","The folder permission was declined or expired.",
        "Use an already approved folder. The user can grant a folder later from agentclip roots allow.");
}

internal static class FolderApproval
{
    // TASKDIALOGCONFIG in CommCtrl.h is byte-packed. The common controls activation
    // context is declared in the application manifest. Only IDYES grants permission.
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int DialogCallback(nint window, uint notification, nuint wParam, nint lParam, nint data);

    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode, Pack=1)]
    private struct DialogConfig
    {
        public uint Size;
        public nint Parent, Instance;
        public uint Flags, Buttons;
        public string Title;
        public nint MainIcon;
        public string Instruction, Content;
        public uint ButtonCount;
        public nint ButtonArray;
        public int DefaultButton;
        public uint RadioCount;
        public nint RadioArray;
        public int DefaultRadio;
        public nint Verification, Expanded, ExpandedText, CollapsedText, FooterIcon, Footer;
        public DialogCallback Callback;
        public nint CallbackData;
        public uint Width;
    }

    internal static bool Ask(string content, CancellationToken ct)
    {
        long start = Environment.TickCount64;
        int Tick(nint window, uint message, nuint wparam, nint lparam, nint data)
        {
            if (message == 4 && (ct.IsCancellationRequested || Environment.TickCount64 - start >= 90_000))
                PostMessageW(window, 0x400 + 102, 7, 0);
            return 0;
        }
        var config = new DialogConfig { Size=(uint)Marshal.SizeOf<DialogConfig>(), Flags=0x0800|0x0008,
            Buttons=0x0002|0x0004, DefaultButton=7, Title="AgentClipboard folder approval",
            Instruction="Allow this folder permission?", Content=content, Callback=Tick, Width=300 };
        int hr = TaskDialogIndirect(ref config,out int button,0,0);
        GC.KeepAlive(config.Callback);
        if (hr < 0) throw new ClipError("approval_unavailable","Windows could not display the folder confirmation.",
            "Run agentclip roots allow in your signed-in Windows session.");
        return button == 6 && !ct.IsCancellationRequested && Environment.TickCount64 - start < 90_000;
    }

    [DllImport("comctl32.dll", ExactSpelling=true)]
    private static extern int TaskDialogIndirect(ref DialogConfig config, out int button, nint radio, nint checkedBox);
    [DllImport("user32.dll", ExactSpelling=true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(nint window,uint message,nuint wparam,nint lparam);
}
