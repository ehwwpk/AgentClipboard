using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using ModelContextProtocol.Protocol;

namespace AgentClip;

internal static class Program
{
    public static readonly string Version = typeof(Program).Assembly.GetName().Version!.ToString(3);
    private static readonly string Help = $"""
        AgentClipboard {Version} · portable named clipboard for Windows
        agentclip serve                    MCP over standard input and output
        agentclip doctor [--json]          Inspect the vault and desktop
        agentclip watch                    Record allowed clipboard changes until Ctrl+C
        agentclip save <slot>              Save after Copy
        agentclip stage <slot-or-id>       Stage before Paste
        agentclip call <tool>              Read a UTF-8 JSON object from stdin
        agentclip roots list               List this workspace's named folder permissions
        agentclip roots allow import|deliver NAME FOLDER   Ask for Windows confirmation
        agentclip roots remove import|deliver NAME         Revoke a folder permission
        agentclip version-check PUBLISHED [LIVE]           Compare the launcher and observed host
        agentclip --version | --help
        Options: --workspace NAME   --allow-root LOCAL_PATH (repeatable)   --profile full|lite (serve)
                 --deliver-root LOCAL_PATH (repeatable)   --data-dir LOCAL_PATH   --diagnostics (doctor only)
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
            var words = new List<string>(); var roots = new List<string>(); var deliverRoots = new List<string>();
            string? workspace = null, root = null, profile = null; bool diagnostic = false, json = false;
            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (arg is "--workspace" or "--allow-root" or "--deliver-root" or "--data-dir" or "--profile")
                {
                    if (++i == args.Length || args[i].StartsWith("--",StringComparison.Ordinal))
                        throw ClipError.Argument($"{arg} requires a value.", arg);
                    if (arg == "--workspace" && workspace == null) workspace = args[i];
                    else if (arg == "--allow-root") roots.Add(args[i]);
                    else if (arg == "--deliver-root") deliverRoots.Add(args[i]);
                    else if (arg == "--data-dir" && root == null) root = args[i];
                    else if (arg == "--profile" && profile == null) profile = args[i];
                    else throw ClipError.Argument($"{arg} was supplied twice.", arg);
                }
                else if (arg == "--diagnostics" && !diagnostic) diagnostic = true;
                else if (arg == "--json" && !json) json = true;
                else if (arg.StartsWith('-')) throw ClipError.Argument("Unknown or repeated launch option. Run agentclip --help.");
                else words.Add(arg);
            }
            string[] command = [..words];
            if (profile != null && (command is not ["serve"] || profile is not ("full" or "lite")))
                throw ClipError.Argument("--profile requires serve and accepts full or lite.", "--profile");
            if (diagnostic && command is not ["doctor"]) throw ClipError.Argument("Use --diagnostics only with doctor.");
            if (command is ["version-check", ..])
            {
                if (command.Length is not (2 or 3)) throw ClipError.Argument("Use version-check PUBLISHED [LIVE].");
                Console.WriteLine(CheckVersions(command[1],command.Length == 3 ? command[2] : null).ToJsonString());
                return 0;
            }
            var policy = Policy.Load(root,workspace,roots,deliverRoots);
            using var service = new ClipService(policy);
            if (command is ["serve"])
            {
                await Serve(service,untilClose.Token,profile == "lite");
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
                case ["roots", ..]:
                    reply = new(service.ManageFolders(command,untilClose.Token));
                    break;
                case ["doctor"]:
                    reply = await service.Call("clip_status",new(),untilClose.Token);
                    if (diagnostic)
                    {
                        reply.Data["vault_path"] = policy.DataDir;
                        reply.Data["allowed_roots"] = JsonWire.Strings(policy.AllowRoots);
                        reply.Data["delivery_roots"] = JsonWire.Strings(policy.DeliverRoots);
                    }
                    if (!json)
                    {
                        Console.WriteLine("AgentClipboard "+Version+" · local diagnostics");
                        Console.WriteLine(reply.Data.ToJsonString(new JsonSerializerOptions { WriteIndented = true, TypeInfoResolver = ClipJson.Default }));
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
                Console.WriteLine(new JsonObject { ["structuredContent"] = reply.Data,
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "image", ["mimeType"] = "image/png",
                        ["data"] = Convert.ToBase64String(reply.Image) }) }.ToJsonString());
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

    private static JsonObject CheckVersions(string published, string? live)
    {
        static System.Version Parse(string value, string field)
        {
            if (!System.Version.TryParse(value, out var parsed) || parsed.Build < 0 || parsed.Revision >= 0 ||
                parsed.ToString(3) != value) throw ClipError.Argument("Use an exact release version, for example 2.1.0.",field);
            return parsed;
        }
        int order = Parse(Version,"installed").CompareTo(Parse(published,"published"));
        if (live != null) Parse(live,"live");
        return new() { ["ok"]=true, ["published_version"]=published, ["installed_version"]=Version, ["live_version"]=live,
            ["install_state"]=order<0 ? "update_available" : order>0 ? "ahead_of_release" : "current",
            ["connection_state"]=live==null ? "unverified" : live==Version ? "current" : "reconnect_required" };
    }

    private static async Task Serve(ClipService service,CancellationToken ct,bool lite)
    {
        var options = new McpServerOptions
        {
            ServerInfo = new Implementation { Name="agentclipboard",Version=Version },
            ServerInstructions = lite ? ToolCatalog.LiteInstructions : ToolCatalog.Instructions,
            ScopeRequests = false,
            Capabilities = new ServerCapabilities { Tools = new ToolsCapability() },
            Handlers = new McpServerHandlers
            {
                ListToolsHandler = (_,_) => ValueTask.FromResult(new ListToolsResult { Tools=lite ? ToolCatalog.LiteTools : ToolCatalog.Tools }),
                CallToolHandler = async (request,cancel) =>
                {
                    var args=new JsonObject();
                    if (request.Params.Arguments is {} fields)
                        foreach (var (k,v) in fields) args[k]=JsonNode.Parse(v.GetRawText());
                    var result=await service.Call(request.Params.Name,args,cancel,lite);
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

