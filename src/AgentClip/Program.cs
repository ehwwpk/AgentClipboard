using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using ModelContextProtocol.Protocol;

namespace AgentClip;

internal static class Program
{
    public const string Version = "1.0.0";
    private const string Help = """
        AgentClipboard 1.0.0 · portable named clipboard for Windows
        agentclip serve                    MCP over standard input and output
        agentclip doctor [--json]          Inspect the vault and desktop
        agentclip watch                    Record allowed clipboard changes until Ctrl+C
        agentclip save <slot>              Save after Copy
        agentclip stage <slot-or-id>       Stage before Paste
        agentclip call <tool>              Read a UTF-8 JSON object from stdin
        agentclip --version | --help
        Options: --workspace NAME   --allow-root LOCAL_PATH (repeatable)
                 --data-dir LOCAL_PATH   --diagnostics (doctor only)
        """;

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        Console.InputEncoding = new UTF8Encoding(false,true);
        if (args.Length == 0 || args is ["--help"] or ["-h"]) { Console.WriteLine(Help); return 0; }
        if (args is ["--version"]) { Console.WriteLine(Version); return 0; }
        using var untilClose = new CancellationTokenSource();
        Console.CancelKeyPress += (_,e) => { e.Cancel = true; untilClose.Cancel(); };
        try
        {
            var words = new List<string>(); var roots = new List<string>();
            string? workspace = null, root = null; bool diagnostic = false, json = false;
            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (arg is "--workspace" or "--allow-root" or "--data-dir")
                {
                    if (++i == args.Length || args[i].StartsWith("--",StringComparison.Ordinal))
                        throw ClipError.Argument("A launch option requires a value.");
                    if (arg == "--workspace" && workspace == null) workspace = args[i];
                    else if (arg == "--allow-root") roots.Add(args[i]);
                    else if (arg == "--data-dir" && root == null) root = args[i];
                    else throw ClipError.Argument("A launch option was supplied twice.");
                }
                else if (arg == "--diagnostics" && !diagnostic) diagnostic = true;
                else if (arg == "--json" && !json) json = true;
                else if (arg.StartsWith('-')) throw ClipError.Argument("Unknown or repeated launch option. Run agentclip --help.");
                else words.Add(arg);
            }
            string[] command = [..words];
            if (diagnostic && command is not ["doctor"]) throw ClipError.Argument("Use --diagnostics only with doctor.");
            var policy = Policy.Load(root,workspace,roots);
            using var service = new ClipService(policy);
            if (command is ["serve"])
            {
                await Serve(service,untilClose.Token);
                return 0;
            }
            if (command is ["watch"])
            {
                Console.Error.WriteLine("Foreground clipboard history. Press Ctrl+C to stop.");
                await service.Watch(untilClose.Token);
                return 0;
            }
            Reply reply;
            switch (command)
            {
                case ["doctor"]:
                    reply = await service.Call("clip_status",new(),untilClose.Token);
                    if (diagnostic)
                    {
                        reply.Data["vault_path"] = policy.DataDir;
                        reply.Data["allowed_roots"] = JsonWire.Strings(policy.AllowRoots);
                    }
                    if (!json)
                    {
                        Console.WriteLine("AgentClipboard "+Version+" · local diagnostics");
                        Console.WriteLine(reply.Data.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                        Console.WriteLine("Register from the extracted directory in PowerShell:");
                        Console.WriteLine($"codex mcp add agentclipboard -- (Resolve-Path .\\agentclip.exe).Path serve --workspace {policy.Workspace}");
                        if ((bool?)reply.Data["clipboard_available"] != true)
                            Console.WriteLine("Start the executable under the same signed-in Windows desktop as your UI driver.");
                        return (bool?)reply.Data["ok"] == true ? 0 : 1;
                    }
                    break;
                case ["save", var slot]:
                    reply = await service.Call("clip_save",new() { ["slot"]=slot },untilClose.Token);
                    break;
                case ["stage", var reference]:
                    reply = await service.Call("clip_stage",new() { ["ref"]=reference },untilClose.Token);
                    break;
                case ["call", var tool]:
                    var input=new StringBuilder(); var buffer=new char[4096]; int n;
                    while ((n=await Console.In.ReadAsync(buffer.AsMemory(),untilClose.Token))>0)
                    {
                        if (input.Length+n>Policy.MaxEnvelopeBytes) throw ClipError.Argument("The CLI input exceeds the transport limit.");
                        input.Append(buffer,0,n);
                    }
                    string raw = input.ToString();
                    if (Encoding.UTF8.GetByteCount(raw)>Policy.MaxEnvelopeBytes) throw ClipError.Argument("The UTF-8 input exceeds the transport limit.");
                    reply = await service.Call(tool,JsonWire.ParseArguments(raw.TrimStart('\uFEFF')),untilClose.Token);
                    break;
                default: throw ClipError.Argument("Unknown command or extra arguments. Run agentclip --help.");
            }
            if (reply.Image != null)
                Console.WriteLine(JsonSerializer.Serialize(new { structuredContent=reply.Data,
                    content=new[]{new {type="image",mimeType="image/png",data=Convert.ToBase64String(reply.Image)}} }));
            else Console.WriteLine(reply.Data.ToJsonString());
            return (bool?)reply.Data["ok"] == true ? 0 : 1;
        }
        catch (OperationCanceledException) { return 130; }
        catch (Exception e)
        {
            var error=ClipService.Translate(e).ToJson().ToJsonString();
            if (args.Contains("serve")) Console.Error.WriteLine(error); else Console.WriteLine(error);
            return 1;
        }
    }

    private static async Task Serve(ClipService service,CancellationToken ct)
    {
        var options = new McpServerOptions
        {
            ServerInfo = new Implementation { Name="agentclipboard",Version=Version },
            ServerInstructions = ToolCatalog.Instructions,
            ScopeRequests = false,
            Capabilities = new ServerCapabilities { Tools = new ToolsCapability() },
            Handlers = new McpServerHandlers
            {
                ListToolsHandler = (_,_) => ValueTask.FromResult(new ListToolsResult { Tools=ToolCatalog.Tools }),
                CallToolHandler = async (request,cancel) =>
                {
                    var args=new JsonObject();
                    if (request.Params.Arguments is {} fields)
                        foreach (var (k,v) in fields) args[k]=JsonNode.Parse(v.GetRawText());
                    var result=await service.Call(request.Params.Name,args,cancel);
                    var response=new CallToolResult { StructuredContent=JsonWire.Element(result.Data),
                        Content=[new TextContentBlock { Text=result.Data.ToJsonString() }],IsError=(bool?)result.Data["ok"]!=true };
                    if (result.Image!=null) response.Content.Add(ImageContentBlock.FromBytes(result.Image,"image/png"));
                    return response;
                }
            }
        };
        // The SDK owns framing, negotiation, request cancellation and scheduling. Bound the input line
        // before its StreamReader can buffer arbitrarily large input from a malfunctioning client.
        using var input = new BoundedInput(Console.OpenStandardInput(), Policy.MaxEnvelopeBytes);
        await using var transport = new StreamServerTransport(input, Console.OpenStandardOutput(), "agentclipboard");
        await using var server = McpServer.Create(transport,options);
        await server.RunAsync(ct);
    }
}

internal sealed class BoundedInput(Stream input,int limit) : Stream
{
    private int lineBytes;
    private void Count(ReadOnlySpan<byte> bytes)
    {
        foreach (byte b in bytes)
        {
            if (b == 10) lineBytes = 0;
            else if (++lineBytes > limit) throw new InvalidDataException("MCP input line exceeded the configured limit.");
        }
    }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken ct=default)
    {
        int count = await input.ReadAsync(buffer,ct).AsTask().WaitAsync(ct);
        Count(buffer.Span[..count]);
        return count;
    }
    public override Task<int> ReadAsync(byte[] buffer,int offset,int count,CancellationToken ct) =>
        ReadAsync(buffer.AsMemory(offset,count),ct).AsTask();
    public override int Read(byte[] buffer,int offset,int count)
    { int n=input.Read(buffer,offset,count); Count(buffer.AsSpan(offset,n)); return n; }
    public override bool CanRead=>true;
    public override bool CanSeek=>false;
    public override bool CanWrite=>false;
    public override long Length=>throw new NotSupportedException();
    public override long Position { get=>throw new NotSupportedException(); set=>throw new NotSupportedException(); }
    public override long Seek(long value,SeekOrigin origin)=>throw new NotSupportedException();
    public override void SetLength(long value)=>throw new NotSupportedException();
    public override void Write(byte[] data,int offset,int count)=>throw new NotSupportedException();
    public override void Flush() { }
    protected override void Dispose(bool disposing) { if (disposing) input.Dispose(); base.Dispose(disposing); }
}

