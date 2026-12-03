using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Server;

namespace AVAFHIRExplorer.Mcp;

/// <summary>
/// <c>AVAFHIRExplorer --mcp</c>: the MCP server on stdio, with no window. Headless, it reads the working folder's files;
/// with <c>--attach</c> it is a bridge to the running program instead (see <see cref="LiveBridge"/>). Nothing but the
/// MCP stream goes to stdout; notes go to stderr.
/// </summary>
public static class McpCommandLine
{
    public const string Usage = """
        AVAFHIRExplorer --mcp [--attach] [--root FOLDER] [--real | --deidentify] [--server URL [--server-token TOKEN]]
                         [--http [ADDRESS:]PORT [--token TOKEN] [--cert FILE --key FILE]]

          --mcp          Serve the Model Context Protocol on stdin and stdout for an AI agent, with no window.
          --attach       Work through the AVAFHIRExplorer that's open on this desktop (with AI › Allow AI Agents on):
                         its window shows what the agent shows, and its settings decide what agents see.
          --root FOLDER  The working folder files are read from, and new files written in (default: the current
                         folder). Nothing outside it is read; nothing in it is written over.
          --real         Let agents see real values. Without it every file is de-identified as it is read
                         (names, identifiers, addresses, phone numbers, dates). Headless only.
          --deidentify   De-identify everything agents read (the default; it overrides --real).
          --server URL   A FHIR server agents may read (GET only) with server_info and server_search. Headless only;
                         attached, agents use the server the window has connected to.
          --server-token TOKEN
                         A bearer token to send to that server.
          --http [ADDRESS:]PORT
                         Serve over the network instead of stdio (MCP Streamable HTTP at /mcp), headless, until
                         stopped with Ctrl+C. ADDRESS is 0.0.0.0 (every network; the default), localhost or one of
                         this computer's addresses; the port is 8781 unless given.
          --token TOKEN  The access token agents must send ("Authorization: Bearer TOKEN"), 16 characters or
                         more; else the AVAFHIREXPLORER_MCP_TOKEN environment variable; else a new one, printed.
          --cert FILE --key FILE
                         Serve HTTPS with this certificate and private key (PEM files).

        AVAFHIRExplorer --deidentify INPUT OUTPUT   writes de-identified copies of a file or a folder, and exits.
        """;

    /// <summary>The network door's port unless another is given.</summary>
    public const int NetworkPort = 8781;

    /// <summary>The environment variable that can give the network door's token.</summary>
    public const string TokenVariable = "AVAFHIREXPLORER_MCP_TOKEN";

    /// <summary>Whether the command line asks for the MCP server.</summary>
    public static bool Wanted(IReadOnlyList<string> args) => args.Contains("--mcp", StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Runs the server until the client closes the stream. <paramref name="painter"/> draws the view, and
    /// <paramref name="ui"/> the thread they run on. Returns the process's exit code.
    /// </summary>
    public static async Task<int> RunAsync(IReadOnlyList<string> args, Func<IViewPainter> painter, IUiThread ui, Stream input, Stream output, TextWriter log, CancellationToken cancel = default)
    {
        var attach = false;
        var real = false;
        var deidentify = false;
        var root = Environment.CurrentDirectory;
        string? http = null, token = null, cert = null, key = null, serverUrl = null, serverToken = null;
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--mcp": break;
                case "--attach": attach = true; break;
                case "--real": real = true; break;
                case "--deidentify": deidentify = true; break;
                case "--root" when i + 1 < args.Count: root = args[++i]; break;
                case "--http" when i + 1 < args.Count: http = args[++i]; break;
                case "--token" when i + 1 < args.Count: token = args[++i]; break;
                case "--cert" when i + 1 < args.Count: cert = args[++i]; break;
                case "--key" when i + 1 < args.Count: key = args[++i]; break;
                case "--server" when i + 1 < args.Count: serverUrl = args[++i]; break;
                case "--server-token" when i + 1 < args.Count: serverToken = args[++i]; break;
                case "--help" or "-h":
                    await log.WriteLineAsync(Usage).ConfigureAwait(false);
                    return 0;
                default:
                    await log.WriteLineAsync($"Unknown option {args[i]}.\n\n{Usage}").ConfigureAwait(false);
                    return 2;
            }
        }
        root = Path.GetFullPath(root);
        if (!Directory.Exists(root))
        {
            await log.WriteLineAsync($"The working folder {root} doesn't exist.").ConfigureAwait(false);
            return 2;
        }
        if (http != null)
        {
            if (attach)
            {
                await log.WriteLineAsync("--http serves headless; to let other computers work with the open program, turn its network door on in AI › Connect an Agent.").ConfigureAwait(false);
                return 2;
            }
            return await ServeHttpAsync(http, token, cert, key, root, painter(), real && !deidentify, ui, log, Server(serverUrl, serverToken), cancel).ConfigureAwait(false);
        }
        var transport = new StreamServerTransport(input, output, ExplorerServer.Name);
        if (attach)
        {
            await log.WriteLineAsync($"AVAFHIRExplorer MCP bridge to the open program (pipe {LiveProtocol.PipeName}), working folder {root}.").ConfigureAwait(false);
            await using var bridge = new LiveBridge(LiveProtocol.PipeName, root);
            await using var server = McpServer.Create(transport, bridge.Options());
            await server.RunAsync(cancel).ConfigureAwait(false);
        }
        else
        {
            var see = real && !deidentify;
            await log.WriteLineAsync($"AVAFHIRExplorer MCP server (headless), working folder {root}, {(see ? "real values" : "de-identified")}.").ConfigureAwait(false);
            using var fhir = Server(serverUrl, serverToken);
            await ExplorerServer.RunAsync(transport, new ExplorerHost(ui, new HeadlessDesk(null, see, fhir), painter(), root), cancel).ConfigureAwait(false);
        }
        return 0;
    }

    /// <summary>The FHIR server --server names, or null.</summary>
    private static Core.Server.FhirClient? Server(string? url, string? token) =>
        url is { Length: > 0 } ? new Core.Server.FhirClient(url, token is { Length: > 0 } ? new Core.Server.ServerAuth("bearer", token) : null) : null;

    /// <summary>Splits <c>[ADDRESS:]PORT</c> (an IPv6 address in brackets): the address is every network unless given.</summary>
    public static bool TryParseEndpoint(string text, int defaultPort, out string address, out int port)
    {
        address = "0.0.0.0";
        port = defaultPort;
        text = text.Trim();
        int colon = text.LastIndexOf(':');
        string portText = text;
        if (colon >= 0 && !(text.StartsWith('[') && text.EndsWith(']')))
        {
            address = text[..colon];
            portText = text[(colon + 1)..];
        }
        else if (!text.All(char.IsAsciiDigit))
        {
            address = text;
            return NetworkListener.ParseAddress(address) != null;
        }
        return int.TryParse(portText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out port) && port is >= 1 and <= 65535
            && NetworkListener.ParseAddress(address) != null;
    }

    /// <summary>The headless server over the network, one document for every agent, until <paramref name="cancel"/> (Ctrl+C).</summary>
    private static async Task<int> ServeHttpAsync(string endpoint, string? token, string? cert, string? key, string root, IViewPainter painter, bool real, IUiThread ui, TextWriter log, Core.Server.FhirClient? fhir, CancellationToken cancel)
    {
        if (!TryParseEndpoint(endpoint, NetworkPort, out var address, out var port))
        {
            await log.WriteLineAsync($"\"{endpoint}\" isn't [ADDRESS:]PORT (for example 8781 or 0.0.0.0:8781).").ConfigureAwait(false);
            return 2;
        }
        bool made = false;
        token ??= Environment.GetEnvironmentVariable(TokenVariable) is { Length: > 0 } fromEnvironment ? fromEnvironment : null;
        if (token == null)
        {
            token = NetworkListener.NewToken();
            made = true;
        }
        var settings = new NetworkSettings(address, port, token, cert, key);
        var host = new ExplorerHost(ui, new HeadlessDesk(null, real, fhir), painter, root);
        await using var listener = new NetworkListener(settings, ExplorerServer.Name, o => ExplorerServer.Configure(o, host));
        try
        {
            await listener.StartAsync(cancel).ConfigureAwait(false);
        }
        catch (IOException e)
        {
            await log.WriteLineAsync(e.Message).ConfigureAwait(false);
            return 1;
        }
        await log.WriteLineAsync($"AVAFHIRExplorer MCP server (headless) on the network, working folder {root}. Agents connect to:").ConfigureAwait(false);
        foreach (var url in listener.Urls) await log.WriteLineAsync("  " + url).ConfigureAwait(false);
        await log.WriteLineAsync(made
            ? $"with the header \"Authorization: Bearer {token}\" (a new token: give --token or {TokenVariable} to keep one)."
            : "with the header \"Authorization: Bearer <your token>\".").ConfigureAwait(false);
        if (!settings.Secure) await log.WriteLineAsync("Plain HTTP: the token and the work cross the network unencrypted. Use --cert and --key on a network you don't trust.").ConfigureAwait(false);
        await log.WriteLineAsync("Ctrl+C stops it.").ConfigureAwait(false);
        try
        {
            await Task.Delay(Timeout.Infinite, cancel).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        return 0;
    }
}
