using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LibraryRmm.Agent;

/// <summary>
/// <c>LibraryRmm.Agent --write-config</c>: run by the Linux install.sh (as root) to create or check agent.json, the same
/// rules as Install-Agent.ps1. An existing enrollment for the same server is preserved untouched; a different server is
/// refused. A new computer gets a tokenless join request (approved in the console) unless an enrollment token is
/// piped on stdin (<c>--enrollment-token-stdin</c>), which is never put on a command line. The file is written
/// atomically with mode 0600 inside the 0700 data directory. Credentials are never printed.
/// Exit codes: 0 written or preserved, 2 bad arguments, 3 existing config conflicts, 4 enrollment failed.
/// </summary>
internal static class LinuxInstallConfig
{
    internal static int Run(string[] args)
    {
        try { return RunAsync(args).GetAwaiter().GetResult(); }
        catch (Exception error) when (error is InvalidDataException or ArgumentException)
        {
            Console.Error.WriteLine(error.Message);
            return 2;
        }
    }

    private static string? Value(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    private static async Task<int> RunAsync(string[] args)
    {
        var dataDirectory = Path.GetFullPath(Value(args, "--data-dir") ?? AgentPlatform.LinuxDataDirectory);
        var serverText = Value(args, "--server-url") ?? throw new ArgumentException("--server-url is required.");
        var insecure = args.Contains("--allow-insecure-localhost");
        var pollSeconds = int.TryParse(Value(args, "--poll-seconds"), out var poll) ? poll : 10;
        var inventoryMinutes = int.TryParse(Value(args, "--inventory-minutes"), out var inventory) ? inventory : 15;
        if (!Uri.TryCreate(serverText, UriKind.Absolute, out var server) || !string.IsNullOrEmpty(server.UserInfo) ||
            !string.IsNullOrEmpty(server.Query) || !string.IsNullOrEmpty(server.Fragment) || server.AbsolutePath != "/")
            throw new ArgumentException("The server URL must be an origin such as https://rmm.example.org, without a path or credentials.");
        if (server.Scheme != Uri.UriSchemeHttps && !(insecure && server.Scheme == Uri.UriSchemeHttp && server.IsLoopback))
            throw new ArgumentException("HTTPS is required. HTTP can only be enabled explicitly for a localhost test.");
        var origin = server.GetLeftPart(UriPartial.Authority);
        Directory.CreateDirectory(dataDirectory);
        File.SetUnixFileMode(dataDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var path = Path.Combine(dataDirectory, "agent.json");

        if (File.Exists(path))
        {
            AgentConfiguration existing;
            try
            {
                existing = JsonSerializer.Deserialize<AgentConfiguration>(File.ReadAllText(path), AgentConfiguration.Json)
                    ?? throw new InvalidDataException("empty");
                existing.Validate();
            }
            catch (Exception)
            {
                Console.Error.WriteLine("The existing agent.json is incomplete or invalid; refusing to overwrite it. Uninstall with --remove-enrollment first.");
                return 3;
            }
            if (!string.Equals(existing.ServerUrl.TrimEnd('/'), origin, StringComparison.OrdinalIgnoreCase))
            {
                Console.Error.WriteLine("The existing enrollment points to another server. Uninstall with --remove-enrollment before changing servers.");
                return 3;
            }
            // Never widen what an existing file allows: keep its settings, only tighten permissions.
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Console.WriteLine(existing.AwaitingApproval
                ? "This computer is still waiting for approval in the console; its join request is preserved."
                : "The existing endpoint enrollment is preserved.");
            return 0;
        }

        var deviceId = Guid.NewGuid().ToString("D");
        var config = new JsonObject
        {
            ["serverUrl"] = origin, ["deviceId"] = deviceId, ["pollSeconds"] = pollSeconds,
            ["inventoryMinutes"] = inventoryMinutes, ["allowInsecureLocalhost"] = insecure,
        };
        if (args.Contains("--enrollment-token-stdin"))
        {
            var token = (Console.In.ReadLine() ?? "").Trim();
            if (token.Length is < 16 or > 400) throw new ArgumentException("The enrollment token is missing or malformed.");
            using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
                { Timeout = TimeSpan.FromSeconds(30) };
            JsonElement enrollment;
            try
            {
                using var response = await http.PostAsJsonAsync(origin + "/api/agent/enroll",
                    new { enrollmentToken = token, deviceId, hostname = Environment.MachineName });
                if (!response.IsSuccessStatusCode) throw new HttpRequestException(((int)response.StatusCode).ToString());
                enrollment = await response.Content.ReadFromJsonAsync<JsonElement>();
            }
            catch (Exception)
            {
                Console.Error.WriteLine("Enrollment failed. Check the server URL and use a fresh, valid token. Nothing was installed; the token was not logged.");
                return 4;
            }
            if (!enrollment.TryGetProperty("endpointId", out var endpointId) || !enrollment.TryGetProperty("agentToken", out var agentToken) ||
                string.IsNullOrEmpty(endpointId.GetString()) || string.IsNullOrEmpty(agentToken.GetString()))
            {
                Console.Error.WriteLine("The enrollment response was incomplete. Create a new token and check the server before retrying.");
                return 4;
            }
            config["endpointId"] = endpointId.GetString();
            config["agentToken"] = agentToken.GetString();
        }
        else
        {
            // Default: a device-generated join secret; an operator approves the computer under Add endpoints.
            config["joinSecret"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        var check = JsonSerializer.Deserialize<AgentConfiguration>(config.ToJsonString(), AgentConfiguration.Json)!;
        check.Validate();
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var stream = new FileStream(temporary, new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        }))
        {
            stream.Write(Encoding.UTF8.GetBytes(config.ToJsonString()));
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, path);
        Console.WriteLine(config.ContainsKey("agentToken")
            ? "Enrolled with the token; the endpoint appears in the console as soon as the service starts."
            : "Created a join request. Approve this computer in the console under Add endpoints → Waiting for approval.");
        return 0;
    }
}
