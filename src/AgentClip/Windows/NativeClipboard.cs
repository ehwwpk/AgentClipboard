using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace AgentClip;

internal sealed class NativeClipboard : IDisposable
{
    private readonly Policy policy;
    private readonly ClipboardWindow? window;
    private readonly Formats formats = new();
    private readonly bool session;
    private readonly byte[] stationId;
    private readonly SemaphoreSlim pipeline = new(1);
    private readonly Channel<uint> notifications = Channel.CreateBounded<uint>(new BoundedChannelOptions(1) { SingleReader = true, SingleWriter = true });
    private int waiting, dropped;
    internal string Station { get; }

    private readonly Func<uint, nint, nint> publish;
    internal NativeClipboard(Policy policy, Func<uint, nint, nint>? publish = null)
    {
        this.policy = policy;
        this.publish = publish ?? Win32.SetClipboardData;
        (Station, session) = Win32.Identity();
        stationId = session ? Convert.FromHexString(Station) : [];
        if (session && formats.Valid)
            window = new ClipboardWindow(sequence =>
            {
                if (!notifications.Writer.TryWrite(sequence)) Interlocked.Increment(ref dropped);
            });
    }

    internal JsonObject Status()
    {
        bool available = window is not null && window.Ready.Wait(TimeSpan.FromMilliseconds(1000)) && window.Available;
        return new JsonObject
        {
            ["interactive_session"] = session && Environment.UserInteractive,
            ["clipboard_available"] = available,
            ["native_working_budget_bytes"] = ImageCodec.WorkingLimit(policy),
            ["sequence"] = available ? Token(Win32.GetClipboardSequenceNumber()) : null
        };
    }

    internal async Task<ClipData> CaptureAsync(string? afterSequence, int waitMs, string? expectKind, bool strict, CancellationToken ct)
    {
        uint? prior = afterSequence is null ? null : ParseToken(afterSequence);
        return await Bounded(async () =>
        {
            if (window is null) throw Win32.Unavailable();
            var timer = Stopwatch.StartNew();
            do
            {
                ct.ThrowIfCancellationRequested();
                uint sequence = Win32.GetClipboardSequenceNumber();
                if (prior is null || sequence != prior)
                {
                    var raw = await WhileOpen(_ =>
                    {
                        uint current = Win32.GetClipboardSequenceNumber();
                        if (afterSequence is not null) ParseToken(afterSequence);
                        if (prior.HasValue && current == 0) throw Inconclusive();
                        return prior == current ? null : ReadOpen(strict, watcher: false);
                    }, ct).ConfigureAwait(false);
                    if (raw is not null)
                    {
                        var data = ConvertRaw(raw);
                        ct.ThrowIfCancellationRequested();
                        if (expectKind is not null && !data.Kinds.Contains(expectKind)) throw new ClipError("wrong_kind", "The clipboard does not contain the expected kind.", "Verify the source selection and copy the required representation.");
                        return data;
                    }
                }
                if (timer.ElapsedMilliseconds >= waitMs) break;
                await Task.Delay((int)Math.Clamp(waitMs - timer.ElapsedMilliseconds, 1, 30), ct).ConfigureAwait(false);
            } while (true);
            if (Win32.GetClipboardSequenceNumber() == 0) throw Inconclusive();
            throw new ClipError("clipboard_unchanged", "No different clipboard sequence was observable before the wait ended.", "Verify the copy action and allow the source to finish rendering before retrying.", true, new JsonObject { ["freshness"] = "inconclusive" });
        }, ct).ConfigureAwait(false);
    }

    private sealed class Raw
    {
        internal byte[]? Text, Html, Files, Image;
        internal bool Png, CloudRestricted;
        internal JsonObject? Source;
        internal List<string> Omitted = [];
    }

    private Raw ReadOpen(bool strict, bool watcher)
    {
        var ids = Win32.Enumerate();
        // Inspect marker presence and values before requesting ANY content.
        bool excluded = ids.Contains(formats.Exclude);
        string? history = !excluded && ids.Contains(formats.History) ? Win32.MarkerState(formats.History) : null;
        if (excluded || history is not (null or "allowed"))
        {
            if (watcher && ids.Contains(formats.Provenance)) throw new ClipError("own_stage", "A previously staged item was skipped.", "Continue watching.");
            throw new ClipError("protected_clip", "The source's privacy marker prevents this capture.",
                "Use a permitted source or bind an existing saved ID.", details: new JsonObject {
                    ["marker"] = excluded ? "ExcludeClipboardContentFromMonitorProcessing" : "CanIncludeInClipboardHistory",
                    ["marker_state"] = excluded ? "present" : history });
        }
        if (watcher && ids.Contains(formats.Provenance)) throw new ClipError("own_stage", "An item with the staging marker was skipped.", "Continue watching.");
        var raw = new Raw { CloudRestricted = ids.Contains(formats.Cloud) && Win32.MarkerState(formats.Cloud) != "allowed",
            Source = policy.RecordSourceApp ? Win32.SourceApp() : null };
        var unknown = ids.Where(id => !formats.Recognized(id)).Take(13).Select(formats.Name).ToList();
        if (unknown.Count == 13) unknown[12] = "(more formats)";
        raw.Omitted = unknown;
        if (strict && unknown.Count != 0) throw Unsupported(unknown);
        int remaining = (int)Math.Min(policy.MaxNativeBytes, ImageCodec.WorkingLimit(policy) / 2);
        byte[] Read(uint id)
        {
            var bytes = Win32.Read(id, remaining);
            remaining -= bytes.Length;
            return bytes;
        }
        if (Win32.IsClipboardFormatAvailable(Win32.Text) != 0) raw.Text = Read(Win32.Text);
        if (ids.Contains(formats.Html)) raw.Html = Read(formats.Html);
        if (ids.Contains(Win32.HDrop)) raw.Files = Read(Win32.HDrop);
        if (ids.Contains(formats.Png)) { raw.Png = true; raw.Image = Read(formats.Png); }
        else
        {
            // Enumeration order puts a producer's original representation ahead
            // of Windows' synthesized variants. HBITMAP is never GlobalLock'ed.
            var first = ids.FirstOrDefault(i => i is Win32.Bitmap or Win32.Dib or Win32.DibV5);
            if (first == Win32.Bitmap) raw.Image = Win32.ReadBitmap(remaining, policy);
            else if (first != 0) raw.Image = Read(first);
        }
        if (raw.Text is null && raw.Html is null && raw.Files is null && raw.Image is null) throw Unsupported(unknown);
        return raw;
    }

    private ClipData ConvertRaw(Raw raw)
    {
        var clip = new ClipData { Omitted = raw.Omitted, CloudRestricted = raw.CloudRestricted, Source = raw.Source };
        if (raw.Text is not null) clip.Text = ClipboardFormats.Text(raw.Text);
        if (raw.Html is not null) clip.Html = ClipboardFormats.Html(raw.Html);
        if (raw.Files is not null) { clip.Files = ClipboardFormats.Files(raw.Files, policy.MaxFiles); clip.FileMode = "reference"; }
        if (raw.Image is not null)
        {
            if (raw.Png)
            {
                clip.Png = ImageCodec.ExtractClipboardPng(raw.Image, policy);
                (int w, int h) = ImageCodec.ValidatePng(clip.Png, policy);
                clip.Width = w; clip.Height = h;
                clip.Transformations.Add("DIBV5 derived from PNG as 8-bit BGRA");
            }
            else
            {
                (byte[] png, int w, int h) = ImageCodec.FromDib(raw.Image, policy);
                clip.Png = png; clip.Width = w; clip.Height = h;
                clip.Transformations.Add("Bitmap converted to 8-bit PNG; source color profiles are not applied");
            }
        }
        if (clip.NativeBytes > policy.MaxNativeBytes) throw ImageCodec.TooLarge();
        return clip;
    }

    private void PreflightStageMemory(ClipData data, string asKind)
    {
        bool Wants(string kind) => asKind == "auto" || asKind == kind;
        long nativeBuffers = 4 * 16; // rounded privacy/provenance HGLOBALs
        long scratch = 0;
        long wic = 0;
        void Count(long bytes, bool transient)
        {
            nativeBuffers += (bytes + 15) / 16 * 16;
            if (transient) scratch = Math.Max(scratch, bytes);
        }
        if (Wants("files") && data.Files.Count != 0)
        {
            Count(22 + data.Files.Sum(f => 2L * (1 + (f.Path?.Length ?? 0))), true);
            Count(4, false);
        }
        if (Wants("html") && data.Html is not null) Count(data.Html.LongLength + 1, true);
        if (Wants("text") && data.Text is not null) Count(2L * (data.Text.Length + 1), true);
        if (Wants("image") && data.Png is not null)
        {
            var footprint = ImageCodec.PngFootprint(data.Png, policy);
            Count(data.Png.LongLength, false);
            Count(124 + footprint.BgraBytes, true);
            // Exact-capacity sanitized stream, source and decoder/conversion surfaces.
            wic = data.Png.LongLength + 2 * footprint.SourceBytes;
        }
        ImageCodec.CheckWorking(data.NativeBytes + nativeBuffers + scratch + wic, policy);
    }

    internal async Task<JsonObject> StageAsync(ClipData data, string asKind, string? ifSequence, CancellationToken ct)
    {
        if (asKind != "auto" && !data.Kinds.Contains(asKind))
            throw new ClipError("format_unavailable", "The clip does not contain the requested representation.", "Read its metadata and stage one of its available kinds.");
        uint? expected = ifSequence is null ? null : ParseToken(ifSequence);
        return await Bounded(async () =>
        {
            if (window is null) throw Win32.Unavailable();
            PreflightStageMemory(data, asKind);
            List<Win32.Buffer> buffers = [];
            List<string> content = [];
            try
            {
                void Add(uint id, string name, byte[] bytes, bool isContent = true)
                {
                    ct.ThrowIfCancellationRequested();
                    buffers.Add(new Win32.Buffer(id, name, bytes));
                    if (isContent) content.Add(name);
                }
                Add(formats.Exclude, "ExcludeClipboardContentFromMonitorProcessing", [0,0,0,0], false);
                Add(formats.History, "CanIncludeInClipboardHistory", [0,0,0,0], false);
                Add(formats.Cloud, "CanUploadToCloudClipboard", [0,0,0,0], false);
                var publicationId = Guid.NewGuid().ToByteArray();
                Add(formats.Provenance, "AgentClipboard.Source.v1", publicationId, false);
                bool Wants(string kind) => asKind == "auto" || asKind == kind;
                if (Wants("files") && data.Files.Count != 0)
                {
                    Add(Win32.HDrop, "CF_HDROP", ClipboardFormats.Files(data.Files, policy));
                    Add(formats.Effect, "Preferred DropEffect", [1,0,0,0]); // DROPEFFECT_COPY
                }
                if (Wants("image") && data.Png is not null)
                {
                    Add(formats.Png, "PNG", data.Png);
                    Add(Win32.DibV5, "CF_DIBV5", ImageCodec.ToDibV5(data.Png, policy));
                }
                if (Wants("html") && data.Html is not null) Add(formats.Html, "HTML Format", [..data.Html, 0]);
                if (Wants("text") && data.Text is not null) Add(Win32.Text, "CF_UNICODETEXT", ClipboardFormats.Text(data.Text));
                if (content.Count == 0) throw Unsupported([]);
                return await WhileOpen(hwnd =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (ifSequence is not null) ParseToken(ifSequence);
                    uint before = Win32.GetClipboardSequenceNumber();
                    if (expected.HasValue && (before == 0 || before != expected))
                        throw new ClipError("sequence_conflict", "The clipboard has changed since the observation.", "Inspect status and confirm that replacing the current clipboard is still intended.", true);
                    if (Win32.EmptyClipboard() == 0) throw ClipboardWindow.Busy();
                    // No cancellation, further allocation of output buffers or retry
                    // beyond this mutation boundary. Each successful transfer is final.
                    List<string> published = [];
                    foreach (var buffer in buffers)
                    {
                        if (publish(buffer.Format, buffer.Handle) == 0)
                            throw new ClipError("clipboard_write_incomplete", "Windows stopped accepting formats after clearing the clipboard.", "Inspect status, then deliberately stage again before pasting.", false,
                                new JsonObject { ["clipboard_changed"] = true, ["formats"] = JsonSerializer.SerializeToNode(published, ClipJson.Default.ListString) });
                        buffer.Transfer();
                        published.Add(buffer.Name);
                    }
                    return new JsonObject
                    {
                        ["ok"] = true, ["state"] = "staged",
                        ["formats"] = JsonSerializer.SerializeToNode(content, ClipJson.Default.ListString),
                        ["policy_formats"] = JsonSerializer.SerializeToNode(published.Take(4).ToArray(), ClipJson.Default.StringArray),
                        ["sequence"] = null
                    };
                }, ct, (hwnd, receipt) =>
                {
                    // Closing can advance the sequence as Windows synthesizes
                    // formats. Re-open once to attest the finished publication.
                    // An intervening writer/busy station gets an unavailable token.
                    if (Win32.OpenClipboard(hwnd) == 0) return receipt;
                    try
                    {
                        if (Win32.GetClipboardOwner() == hwnd && Win32.IsClipboardFormatAvailable(formats.Provenance) != 0)
                        {
                            var stamp = Win32.Read(formats.Provenance, 64);
                            if (stamp.AsSpan().StartsWith(publicationId)) receipt["sequence"] = Token(Win32.GetClipboardSequenceNumber());
                        }
                    }
                    catch (ClipError) { /* Staging succeeded; observation is optional. */ }
                    finally { Win32.CloseClipboard(); }
                    return receipt;
                }).ConfigureAwait(false);
            }
            finally { foreach (var buffer in buffers) buffer.Dispose(); }
        }, ct).ConfigureAwait(false);
    }

    internal async Task<bool?> ReferencesDirectoryAsync(string directory, CancellationToken ct)
    {
        if (window is null) return null;
        try
        {
            var bytes = await WhileOpen(_ => Win32.IsClipboardFormatAvailable(Win32.HDrop) == 0 ? null : Win32.Read(Win32.HDrop, policy.MaxNativeBytes), ct).ConfigureAwait(false);
            if (bytes is null) return false;
            string root = LocalFiles.Normalize(directory);
            string prefix = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
            bool InLease(string path) => string.Equals(path, root, StringComparison.OrdinalIgnoreCase) || path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
            foreach (var item in ClipboardFormats.Files(bytes, policy.MaxFiles))
            {
                ct.ThrowIfCancellationRequested();
                if (item.Path is null) return null;
                if (InLease(LocalFiles.Normalize(item.Path))) return true;
                // An alias, junction, unavailable source or remote path cannot
                // establish absence. Check a local no-reparse handle outside
                // the clipboard lock and defer on uncertainty.
                using var file = LocalFiles.OpenSource(item.Path, null, false);
                if (InLease(LocalFiles.DosPath(file))) return true;
            }
            return false;
        }
        catch (Exception ex) when (ex is ClipError or IOException or ArgumentException) { return null; }
    }

    internal async Task WatchAsync(Func<ClipData,CancellationToken,Task> onCapture, Action<string> skipped, CancellationToken ct)
    {
        if (window is null || await window.Invoke(h => Win32.AddClipboardFormatListener(h), ct).ConfigureAwait(false) == 0) throw Win32.Unavailable();
        uint last = 0;
        try
        {
            await foreach (var signal in notifications.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (Interlocked.Exchange(ref dropped, 0) > 0) skipped("coalesced");
                try
                {
                    var result = await Bounded(async () =>
                    {
                        var observed = await WhileOpen(_ =>
                        {
                            uint sequence = Win32.GetClipboardSequenceNumber();
                            return (Sequence: sequence, Data: sequence != 0 && sequence == last ? null : ReadOpen(false, watcher: true));
                        }, ct).ConfigureAwait(false);
                        return (observed.Sequence, Data: observed.Data is null ? null : ConvertRaw(observed.Data));
                    }, ct).ConfigureAwait(false);
                    last = result.Sequence;
                    if (result.Data is null) { skipped("coalesced"); continue; }
                    if (signal != 0 && signal != result.Sequence) skipped("coalesced");
                    ct.ThrowIfCancellationRequested();
                    await onCapture(result.Data, ct).ConfigureAwait(false);
                }
                catch (ClipError ex) { skipped(ex.Code); }
            }
        }
        finally { await window.Invoke(h => Win32.RemoveClipboardFormatListener(h), CancellationToken.None).ConfigureAwait(false); }
    }

    private async Task<T> WhileOpen<T>(Func<nint,T> operation, CancellationToken ct, Func<nint,T,T>? afterClose = null)
    {
        if (window is null) throw Win32.Unavailable();
        var timer = Stopwatch.StartNew();
        do
        {
            var attempt = await window.Invoke(hwnd =>
            {
                if (Win32.OpenClipboard(hwnd) == 0) return (false, default(T));
                T result;
                try { ct.ThrowIfCancellationRequested(); result = operation(hwnd); }
                finally { Win32.CloseClipboard(); }
                return (true, afterClose is null ? result : afterClose(hwnd, result));
            }, ct).ConfigureAwait(false);
            if (attempt.Item1) return attempt.Item2!;
            await Task.Delay(Random.Shared.Next(12, 36), ct).ConfigureAwait(false);
        } while (timer.ElapsedMilliseconds < 320);
        throw ClipboardWindow.Busy();
    }

    private async Task<T> Bounded<T>(Func<Task<T>> operation, CancellationToken ct)
    {
        if (Interlocked.Increment(ref waiting) > 16) { Interlocked.Decrement(ref waiting); throw ClipboardWindow.Busy(); }
        try
        {
            if (!await pipeline.WaitAsync(TimeSpan.FromSeconds(7), ct).ConfigureAwait(false)) throw ClipboardWindow.Busy();
            try { return await operation().ConfigureAwait(false); }
            finally { pipeline.Release(); }
        }
        finally { Interlocked.Decrement(ref waiting); }
    }

    private string? Token(uint sequence)
    {
        if (sequence == 0 || stationId.Length == 0) return null;
        Span<byte> fields = stackalloc byte[28];
        stationId.CopyTo(fields);
        BinaryPrimitives.WriteInt64LittleEndian(fields[16..], Environment.TickCount64);
        BinaryPrimitives.WriteUInt32LittleEndian(fields[24..], sequence);
        return Convert.ToBase64String(fields).TrimEnd('=').Replace('+','-').Replace('/','_');
    }

    private uint ParseToken(string token)
    {
        Span<byte> fields = stackalloc byte[28];
        if (token.Length == 38 && Convert.TryFromBase64String(token.Replace('-','+').Replace('_','/') + "==", fields, out int length) && length == 28 &&
            fields[..16].SequenceEqual(stationId))
        {
            long issued = BinaryPrimitives.ReadInt64LittleEndian(fields[16..]), now = Environment.TickCount64;
            uint sequence = BinaryPrimitives.ReadUInt32LittleEndian(fields[24..]);
            if (issued >= 0 && issued <= now && now - issued <= 120000 && sequence != 0) return sequence;
        }
        throw new ClipError("stale_sequence", "The clipboard observation is invalid, expired or belongs to a different station.", "Call clip_status in the intended session and use its current sequence.");
    }

    private static ClipError Inconclusive() => new("sequence_unavailable", "Windows could not establish a fresh clipboard change.", "Complete the source copy and obtain a new observation.", true);
    private static ClipError Unsupported(List<string> formats) => new("unsupported_format", "The clipboard contains an unsupported data representation.", "Copy as Unicode text, HTML, pixels or local files, or allow a partial capture.", false,
        new JsonObject { ["unsupported_formats"] = JsonSerializer.SerializeToNode(formats, ClipJson.Default.ListString) });

    public void Dispose() { window?.Dispose(); }
    private sealed class Formats
    {
        internal readonly uint Png = Win32.RegisterClipboardFormat("PNG"), Html = Win32.RegisterClipboardFormat("HTML Format");
        internal readonly uint Exclude = Win32.RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
        internal readonly uint History = Win32.RegisterClipboardFormat("CanIncludeInClipboardHistory"), Cloud = Win32.RegisterClipboardFormat("CanUploadToCloudClipboard");
        internal readonly uint Effect = Win32.RegisterClipboardFormat("Preferred DropEffect"), Provenance = Win32.RegisterClipboardFormat("AgentClipboard.Source.v1");
        private readonly HashSet<uint> otherControl = new[] { "Performed DropEffect", "Logical Performed DropEffect", "Paste Succeeded", "DataObject", "Ole Private Data" }.Select(Win32.RegisterClipboardFormat).ToHashSet();
        internal bool Valid => Png != 0 && Html != 0 && Exclude != 0 && History != 0 && Cloud != 0 && Effect != 0 && Provenance != 0;
        internal bool Recognized(uint id) => id is 1 or 2 or 7 or 8 or 9 or 13 or 15 or 16 or 17 ||
            id == Png || id == Html || id == Exclude || id == History || id == Cloud || id == Effect || id == Provenance || otherControl.Contains(id);
        internal string Name(uint id)
        {
            if (id < 0xc000) return $"format_0x{id:X4}";
            var builder = new StringBuilder(128);
            if (Win32.GetClipboardFormatName(id, builder, builder.Capacity) == 0) return $"format_0x{id:X4}";
            return new string(builder.ToString().Take(64).Select(c => char.IsControl(c) ? '?' : c).ToArray());
        }
    }
}
