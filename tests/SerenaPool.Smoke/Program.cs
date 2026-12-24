using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

if (args is not [var scratchRoot] || !Path.IsPathFullyQualified(scratchRoot) || !Directory.Exists(scratchRoot))
    throw new ArgumentException("请传入一个已存在的临时目录绝对路径。");
var sandbox = Directory.CreateDirectory(Path.Combine(scratchRoot, $"serena-pool-test-{Guid.NewGuid():N}")).FullName;
const string agentSession = "smoke-agent-session";
var primary = Path.Combine(sandbox, "主工作区");
var secondary = Path.Combine(sandbox, "worktree");
var app = Path.GetFullPath("src/SerenaPool");
var binary = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "SerenaPool.exe" : "SerenaPool");
var url = new Uri($"http://127.0.0.1:{ReservePort()}");
var start = new ProcessStartInfo(binary)
{
    UseShellExecute = false, CreateNoWindow = true,
    WorkingDirectory = app, ArgumentList = { "--core", "--urls", url.GetLeftPart(UriPartial.Authority) }
};
start.Environment["SERENA_POOL_LANGUAGE"] = "zh-CN";
start.Environment["SERENA_HOME"] = Path.Combine(sandbox, "serena-home");
start.Environment["Pool__IdleTimeout"] = "00:00:04";
start.Environment["Pool__WebDashboard"] = "true";
start.Environment["Pool__WebDashboardOpenOnLaunch"] = "false";
start.Environment.Remove("Pool__SerenaWebDashboard");
using var host = new Process { StartInfo = start };
bool hostStarted = false;
Process? web = null;
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
var ct = deadline.Token;
try
{
    await CheckCodexSetup(binary, sandbox, ct);
    Directory.CreateDirectory(primary);
    await Git("init", "-q", primary);
    await File.WriteAllTextAsync(Path.Combine(primary, "sample.py"), "class Marker:\r\n    branch = 'primary'\r\n", ct);
    await Git("-C", primary, "add", "sample.py");
    await Git("-C", primary, "-c", "user.name=Pool Smoke", "-c", "user.email=smoke@localhost",
        "-c", "commit.gpgsign=false", "commit", "-qm", "fixture");
    await Git("-C", primary, "worktree", "add", "--quiet", "--detach", secondary);
    await File.WriteAllTextAsync(Path.Combine(secondary, "sample.py"), "class Marker:\r\n    branch = 'secondary'\r\n", ct);

    hostStarted = host.Start();
    using var dashboard = new HttpClient { BaseAddress = url };
    Process StartDashboard()
    {
        var webStart = new ProcessStartInfo(binary)
        {
            UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { "dashboard", "--urls", url.GetLeftPart(UriPartial.Authority) }
        };
        webStart.Environment["Pool__WebDashboard"] = "true";
        webStart.Environment["Pool__WebDashboardOpenOnLaunch"] = "false";
        return Process.Start(webStart)!;
    }
    web = StartDashboard();
    await WaitForDashboard(dashboard, ct);
    var initial = await Task.WhenAll(dashboard.GetStringAsync("/api/workers", ct), dashboard.GetStringAsync("/api/calls", ct));
    Check(JsonNode.Parse(initial[0]) is JsonArray { Count: 0 }, "dashboard status is available without a token");
    Check(JsonNode.Parse(initial[1])?["calls"] is JsonArray { Count: 0 }, "call history starts empty");
    using var foreign = new HttpRequestMessage(HttpMethod.Get, "/api/workers");
    foreign.Headers.Add("Origin", "http://example.org");
    using var blocked = await dashboard.SendAsync(foreign, ct);
    Check(blocked.StatusCode == HttpStatusCode.Forbidden, "foreign origin rejected");
    using var foreignHistory = new HttpRequestMessage(HttpMethod.Get, "/api/calls");
    foreignHistory.Headers.Add("Origin", "http://example.org");
    using var blockedHistory = await dashboard.SendAsync(foreignHistory, ct);
    Check(blockedHistory.StatusCode == HttpStatusCode.Forbidden, "foreign origin cannot read call history");
    foreach (var path in new[] { "/", "/app.js", "/table.js", "/app.css", "/icon.svg" })
        Check((await dashboard.GetStringAsync(path, ct)).Length > 0, $"embedded asset {path}");

    await CheckDashboardLocale(dashboard, "en-US", null, "en", "Worker pool", "Idle", ct);
    await CheckDashboardLocale(dashboard, "fr-FR, zh-HK;q=0.7", null, "zh-CN", "实例池", "空闲", ct);
    await CheckDashboardLocale(dashboard, "zh-CN", "en", "en", "Worker pool", "Idle", ct);

    using var favicon = await dashboard.GetAsync("/favicon.ico", ct);
    favicon.EnsureSuccessStatusCode();
    var icon = await favicon.Content.ReadAsByteArrayAsync(ct);
    Check(favicon.Content.Headers.ContentType?.MediaType == "image/x-icon" &&
        icon.AsSpan().StartsWith(new byte[] { 0, 0, 1, 0 }), "dashboard favicon");

    using var removed = await dashboard.PostAsync("/mcp", null, ct);
    Check(removed.StatusCode == HttpStatusCode.NotFound, "HTTP MCP endpoint removed");
    Task<McpClient> Connect() => McpClient.CreateAsync(new StdioClientTransport(new()
    {
        Command = binary, Arguments = ["mcp", "--urls", url.GetLeftPart(UriPartial.Authority)],
        WorkingDirectory = sandbox
    }), cancellationToken: ct);
    await using var client = await Connect();
    await using var pipeClient = await Connect();
    var tools = await client.ListToolsAsync(cancellationToken: ct);
    Check(tools.Select(t => t.Name).Order().SequenceEqual(new[] { "acquire", "call", "list" }), "MCP tools");
    var acquireTool = tools.Single(t => t.Name == "acquire").ProtocolTool;
    Check(acquireTool.Description?.Contains("领用") == true, "MCP descriptions follow the pool language");
    Check(acquireTool.InputSchema.GetProperty("required").EnumerateArray().Any(p => p.GetString() == "session_id") &&
        acquireTool.InputSchema.GetProperty("properties").GetProperty("session_id").GetProperty("description")
            .GetString()?.Contains("会话") == true, "acquire requires and describes the agent session ID");
    string[] titles = ["SerenaPool Acquire", "SerenaPool Call", "SerenaPool List"];
    Check(tools.Select(t => t.ProtocolTool.Title).Order().SequenceEqual(titles), "stdio tool titles");

    async Task<CallToolResult> Tool(string name, params (string, object?)[] arguments) =>
        await client.CallToolAsync(name, arguments.ToDictionary(pair => pair.Item1, pair => pair.Item2), cancellationToken: ct);
    Task<CallToolResult> Call(string id, string code) => Tool("call", ("instance_id", id), ("code", code));
    async Task<JsonArray> Snapshot() => JsonNode.Parse(await dashboard.GetStringAsync("/api/workers", ct))!.AsArray();
    async Task WaitUntil(Func<Task<bool>> predicate)
    {
        var watch = Stopwatch.StartNew();
        while (!await predicate())
        {
            Check(watch.Elapsed < TimeSpan.FromSeconds(12), "instance state transition");
            await Task.Delay(50, ct);
        }
    }

    Check((await Tool("acquire", ("workdir", primary))).IsError == true &&
        (await Tool("acquire", ("workdir", primary), ("session_id", " "))).IsError == true &&
        (await Tool("acquire", ("workdir", "relative"), ("session_id", agentSession))).IsError == true &&
        (await Snapshot()).Count == 0, "invalid acquisitions fail before creating a worker");
    var acquired = await Task.WhenAll(Acquire(client, primary, agentSession, ct),
        Acquire(client, primary, agentSession, ct), Acquire(pipeClient, secondary, agentSession, ct));
    var ids = acquired.Select(a => a.Id).ToArray();
    Check(acquired.Count(a => a.HasInstructions) == 1 && ids.Distinct().Count() == ids.Length,
        "one successful acquire sends instructions across concurrent clients and worktrees, with distinct leases");
    const string dashboardUrl = "s.get_enabled_methods()[0].get_implementation_().__self__._agent.get_dashboard_url()";
    Check(Text(await Call(ids[0], $"str({dashboardUrl} is None)")) == "True", "Serena dashboard is off by default");
    var third = ids[2];
    var all = await Snapshot();
    Check(all.Count == 2 && all.Select(w => (int)w!["pid"]!).Distinct().Count() == 2, "one process per worktree");
    var main = all.Single(w => w!["leases"]!.AsArray().Count == 2)!;
    using var busyRecycle = await dashboard.DeleteAsync("/api/workers/" + (long)main["number"]!, ct);
    Check(busyRecycle.StatusCode == HttpStatusCode.Conflict, "dashboard cannot recycle a worker with active leases");
    primary = (string)main["workdir"]!;
    secondary = (string)all.Single(w => w != main)!["workdir"]!;
    var listed = Text(await Tool("list"));
    Check(main["leases"]!.AsArray().Count == 2 && !listed.Contains(ids[0]) &&
        !listed.Contains(agentSession) && !all.ToJsonString().Contains(agentSession), "shared process, private IDs");
    var fromStdio = await pipeClient.CallToolAsync("call", new Dictionary<string, object?>
        { ["instance_id"] = ids[0], ["code"] = "marker = 731\nmarker" }, cancellationToken: ct);
    Check(fromStdio.IsError != true && Text(fromStdio).Contains("731"), "a second stdio client can use the same lease");
    Check(Text(await Call(ids[1], "'independent' if 'marker' not in globals() else 'contaminated'")).Contains("independent"), "independent namespace");
    // Serena's default registry evicts the oldest of 100 sessions, including live leases.
    for (var i = 0; i < 100; i++)
        Check(!(await Acquire(client, primary, agentSession, ct)).HasInstructions, "repeat acquisitions omit the instructions field");
    Check(Text(await Call(ids[0], "marker")) == "731", "long lease retains its namespace across 100 additional leases");
    var duringRestart = Call(ids[0], "import time\ntime.sleep(2)\nmarker");
    await WaitUntil(async () => (await Snapshot()).Any(w => (bool)w!["running"]!));
    web.Kill();
    await web.WaitForExitAsync(ct);
    web.Dispose();
    web = null;
    Check(Text(await duringRestart) == "731" && Text(await Call(ids[0], "marker")) == "731",
        "dashboard exit leaves in-flight work and its lease intact");
    web = StartDashboard();
    await WaitForDashboard(dashboard, ct);
    Check((await Snapshot()).Any(w => (int)w!["pid"]! == (int)main["pid"]!), "restarted dashboard sees the original worker");
    Console.WriteLine("Passed: dashboard restarts independently and preserves worker and lease state.");

    var observedCall = await Call(ids[0], """
        ignored = "s.fs.read_file('dashboard-private-source')"
        inspect_api = getattr(s, "info")
        for _ in range(2):
            inspect_api("lsp.get_symbols_overview")
        "dashboard-private-result"
        """);
    Check(observedCall.IsError != true && Text(observedCall) == "dashboard-private-result" &&
        !(observedCall.StructuredContent?.GetRawText().Contains("serena-pool-usage-") ?? false),
        "instrumented calls retain the original MCP response");
    var pythonError = await Call(ids[1], "s.vars()\nraise ValueError('dashboard-private-error')");
    Check(Text(pythonError).StartsWith("ValueError: dashboard-private-error"), "REPL error keeps its original output");
    async Task<JsonNode> ReadCallResponse(JsonNode entry)
    {
        using var response = await dashboard.GetAsync("/api/calls/" + (string?)entry["responseId"], ct);
        response.EnsureSuccessStatusCode();
        Check(response.Headers.CacheControl?.NoStore == true, "call responses are not cached");
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))!;
    }

    var historyJson = await dashboard.GetStringAsync("/api/calls", ct);
    var historyDocument = JsonNode.Parse(historyJson)!;
    var history = historyDocument["calls"]!.AsArray();
    Check((string?)history[0]!["status"] == "failed" && (int?)history[0]!["tools"]?["s.vars"] == 1 &&
        (string?)history[1]!["status"] == "succeeded" && (int?)history[1]!["tools"]?["s.info"] == 2 &&
        history[1]!["tools"]?["fs.read_file"] is null && (string?)history[1]!["workdir"] == primary,
        "history counts actual REPL invocations including those in failed calls");
    Check(!historyJson.Contains("dashboard-private-") && !historyJson.Contains(ids[0]), "history lists call metadata only");
    var errorResponse = await ReadCallResponse(history[0]!);
    var successResponse = await ReadCallResponse(history[1]!);
    Check((string?)errorResponse["text"] == Text(pythonError) && (bool?)errorResponse["truncated"] == false &&
        (string?)successResponse["text"] == Text(observedCall) && (bool?)successResponse["truncated"] == false,
        "details contain the original error and success text without internal telemetry");

    var longResult = await Call(ids[0], "'a' * 16383 + chr(0x1F642) + 'tail'");
    Check(Text(longResult) == new string('a', 16383) + "🙂tail", "the client still receives the full result");
    var afterLongCall = JsonNode.Parse(await dashboard.GetStringAsync("/api/calls", ct))!;
    var longCall = afterLongCall["calls"]![0]!;
    var longResponse = await ReadCallResponse(longCall);
    Check((bool?)longResponse["truncated"] == true && (string?)longResponse["text"] == new string('a', 16383),
        "the UTF-8 byte limit does not split a Unicode character");
    Check((int?)longCall["replCalls"] == 1 && longCall["tools"] is JsonObject { Count: 0 } &&
        (int?)afterLongCall["replCalls"] == (int?)historyDocument["replCalls"] + 1, "plain Python counts as one REPL call");

    using var crossOriginResponse = new HttpRequestMessage(HttpMethod.Get, "/api/calls/" + (string?)longCall["responseId"]);
    crossOriginResponse.Headers.Add("Origin", "https://example.com");
    using var blockedResponse = await dashboard.SendAsync(crossOriginResponse, ct);
    Check(blockedResponse.StatusCode == HttpStatusCode.Forbidden, "cross-origin requests cannot read call responses");
    using var missingResponse = await dashboard.GetAsync("/api/calls/" + Guid.Empty, ct);
    Check(missingResponse.StatusCode == HttpStatusCode.NotFound, "unknown call response IDs return 404");

    const string symbol = "s.lsp.find_symbol('Marker', relative_path='sample.py', include_body=True)";
    var symbols = await Task.WhenAll(Call(ids[0], symbol), Call(third, symbol));
    for (var i = 0; i < symbols.Length; i++)
    {
        var result = Text(symbols[i]);
        Check(result.Contains(i == 0 ? "primary" : "secondary"), "worktree symbol lookup: " + result);
    }
    var symbolHistory = JsonNode.Parse(await dashboard.GetStringAsync("/api/calls", ct))!["calls"]!.AsArray();
    Check(symbolHistory.Take(2).All(entry => (int?)entry!["tools"]?["lsp.find_symbol"] == 1),
        "facade calls are observed in both worktrees");
    Console.WriteLine("Passed: MCP access, process reuse, private sessions, both worktree symbol lookups.");

    const string otherSession = "smoke-other-agent";
    var (dashboardLease, receivedInstructions) = await Acquire(client, primary, otherSession, ct);
    Check(receivedInstructions, "a different agent receives instructions on a warm worker");
    var leases = (await Snapshot()).Single(w => (string?)w!["workdir"] == primary)!["leases"]!.AsArray();
    var releasePath = "/api/leases/" + leases.Max(lease => (long)lease!["number"]!);
    using var foreignRelease = new HttpRequestMessage(HttpMethod.Delete, releasePath);
    foreignRelease.Headers.Add("Origin", "http://example.org");
    using var blockedRelease = await dashboard.SendAsync(foreignRelease, ct);
    Check(blockedRelease.StatusCode == HttpStatusCode.Forbidden, "foreign origin cannot release leases");

    var running = Call(dashboardLease, "import time\ntime.sleep(2)\n'finished'");
    await WaitUntil(async () => (await Snapshot()).Any(w => (string?)w!["workdir"] == primary && (bool)w["running"]!));
    var queued = Call(dashboardLease, "'should not execute'");
    await WaitUntil(async () => (await Snapshot()).Any(w => (string?)w!["workdir"] == primary && (int)w["queued"]! == 1));
    using var released = await dashboard.DeleteAsync(releasePath, ct);
    var canceledCall = await queued.WaitAsync(TimeSpan.FromSeconds(10), ct);
    Check(released.StatusCode == HttpStatusCode.NoContent && canceledCall.IsError == true && Text(await running) == "finished",
        "dashboard release cancels queued work and lets a running call complete");
    var canceledHistory = JsonNode.Parse(await dashboard.GetStringAsync("/api/calls", ct))!["calls"]!.AsArray();
    var canceled = canceledHistory.Take(2).Single(entry => (string?)entry!["status"] == "canceled")!;
    var canceledMessage = (string?)(await ReadCallResponse(canceled))["text"];
    Check(canceled["tools"] is null && (int?)canceled["replCalls"] == 0 &&
        canceledMessage is { Length: > 0 } && Text(canceledCall).EndsWith(canceledMessage, StringComparison.Ordinal),
        "dashboard release records the queued call error without counting a REPL call");
    Check((await Call(dashboardLease, "1")).IsError == true && Text(await Call(ids[0], "marker")) == "731",
        "dashboard release invalidates only the selected lease");

    var (doomed, repeatedInstructions) = await Acquire(client, primary, otherSession, ct);
    Check(!repeatedInstructions, "releasing a lease does not reset the agent's instructions");
    var interrupted = Call(doomed, "import time\ntime.sleep(30)\n'finished'");
    await WaitUntil(async () => (await Snapshot()).Any(w => (string?)w!["workdir"] == primary && (bool)w["running"]!));
    var worker = (await Snapshot()).Single(w => (string?)w!["workdir"] == primary)!;
    using (var process = Process.GetProcessById((int)worker["pid"]!))
        process.Kill();
    var unknown = await interrupted.WaitAsync(TimeSpan.FromSeconds(10), ct);
    Check(unknown.IsError == true && Text(unknown).Contains("执行结果未知"), "backend loss reports unknown outcome: " + Text(unknown));
    var failedHistory = JsonNode.Parse(await dashboard.GetStringAsync("/api/calls", ct))!["calls"]!.AsArray();
    var unknownMessage = (string?)(await ReadCallResponse(failedHistory[0]!))["text"];
    Check((string?)failedHistory[0]!["status"] == "unknown" && (int?)failedHistory[0]!["replCalls"] == 1 &&
        unknownMessage is { Length: > 0 } && Text(unknown).EndsWith(unknownMessage, StringComparison.Ordinal),
        "worker loss records the returned message and the attempted REPL call");
    Check((await Call(doomed, "1")).IsError == true && Text(await Call(third, "17")).Contains("17"), "failed worker isolated");
    using var recycled = await dashboard.DeleteAsync("/api/workers/" + (long)worker["number"]!, ct);
    Check(recycled.StatusCode == HttpStatusCode.NoContent && (await Snapshot()).Count == 1, "dashboard can recycle a failed worker");
    Console.WriteLine("Passed: dashboard releases leases and recycles workers, with worktree isolation.");

    var backendPid = (int)(await Snapshot()).Single(w => (string?)w!["workdir"] == secondary)!["pid"]!;
    using var backend = Process.GetProcessById(backendPid);
    var descendants = Text(await Call(third, "import os, psutil\n[os.getpid()] + [p.pid for p in psutil.Process().children(recursive=True)]"));
    var tracked = System.Text.RegularExpressions.Regex.Matches(descendants, @"\b\d+\b")
        .Select(m => Process.GetProcessById(int.Parse(m.Value))).ToArray();
    Check(tracked.Length > 0, "tracked real Serena processes");
    try
    {
        host.Kill();
        await host.WaitForExitAsync(ct);
        await Task.WhenAll(tracked.Append(backend).Select(p => p.WaitForExitAsync(ct))).WaitAsync(TimeSpan.FromSeconds(10), ct);
    }
    finally { foreach (var p in tracked) p.Dispose(); }
    Console.WriteLine($"Passed: forced manager exit cleaned up Serena and {tracked.Length} observed runtime processes.");
    using var offline = await dashboard.GetAsync("/api/workers", ct);
    Check(offline.StatusCode == HttpStatusCode.ServiceUnavailable && !web.HasExited, "standalone dashboard reports an unavailable core");
    web.Kill();
    await web.WaitForExitAsync(ct);
    await CheckColdStdio(binary, sandbox, primary, dashboardUrl, ct);
    await CheckSupervised(binary, sandbox, dashboard: true, ct);
    await CheckSupervised(binary, sandbox, dashboard: false, ct);
}
finally
{
    if (web is not null)
    {
        if (!web.HasExited) { web.Kill(); await web.WaitForExitAsync(); }
        web.Dispose();
    }
    if (hostStarted && !host.HasExited) { host.Kill(); await host.WaitForExitAsync(); }
    // Windows can keep Serena log handles open briefly after the manager's job is closed.
    for (var attempt = 0; ; attempt++)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(sandbox, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(sandbox, true);
            break;
        }
        catch (IOException ex) when (OperatingSystem.IsWindows() && (ex.HResult & 0xffff) == 32 && attempt < 20)
        {
            await Task.Delay(100);
        }
    }
}

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static string Text(CallToolResult result) => string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text));

static async Task<(string Id, bool HasInstructions)> Acquire(McpClient client, string dir, string sessionId, CancellationToken ct)
{
    var result = await client.CallToolAsync("acquire", new Dictionary<string, object?>
        { ["workdir"] = dir, ["session_id"] = sessionId }, cancellationToken: ct);
    var text = Text(result);
    Check(result.IsError != true, text);
    var acquisition = JsonNode.Parse(text)!.AsObject();
    Check(!text.Contains(sessionId) && !string.IsNullOrWhiteSpace((string?)acquisition["workdir"]),
        "acquire returns the workdir without echoing the agent session ID");
    var included = acquisition.TryGetPropertyValue("instructions", out var value);
    if (included)
    {
        var instructions = (string?)value;
        Check(!string.IsNullOrWhiteSpace(instructions) && !instructions.Contains("<session>"),
            "instructions are nonempty and omit the backend session tag");
    }
    return (acquisition["instance_id"]!.GetValue<string>(), included);
}

static async Task CheckDashboardLocale(HttpClient http, string acceptLanguage, string? requested, string language,
    string heading, string idle, CancellationToken ct)
{
    using var request = new HttpRequestMessage(HttpMethod.Get, requested is null ? "/" : $"/?lang={requested}");
    request.Headers.AcceptLanguage.ParseAdd(acceptLanguage);
    using var response = await http.SendAsync(request, ct);
    response.EnsureSuccessStatusCode();
    var page = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(ct));
    Check(response.Content.Headers.ContentLanguage.Single() == language && page.Contains($"lang=\"{language}\"") &&
        page.Contains(heading) && page.Contains($"/app.js?lang={language}"), "dashboard language " + language);

    var script = await http.GetStringAsync($"/app.js?lang={language}", ct);
    const string prefix = "const messages = ";
    var json = script.Split('\n').Single(line => line.StartsWith(prefix, StringComparison.Ordinal))[prefix.Length..].Trim();
    Check(JsonNode.Parse(json.TrimEnd(';'))?["DashboardIdle"]?.GetValue<string>() == idle, "dashboard script language");
}

static async Task CheckCodexSetup(string binary, string sandbox, CancellationToken ct)
{
    var home = Directory.CreateDirectory(Path.Combine(sandbox, "setup")).FullName;
    var config = Path.Combine(home, "config.toml");
    await File.WriteAllTextAsync(config, $$"""
        [mcp_servers.serena-pool]
        command = {{JsonValue.Create(binary)!.ToJsonString()}}
        args = ["stdio", "--urls", "http://127.0.0.1:30741", "--serena-web-dashboard", "true"]
        env = { Pool__WebDashboard = "false", OTHER = "private-setting" } # dashboard setting
        """.ReplaceLineEndings("\r\n") + "\r\n", ct);

    var original = await File.ReadAllBytesAsync(config, ct);
    var priorBackup = config + ".SerenaPool";
    await File.WriteAllTextAsync(priorBackup, "existing backup", ct);

    var start = new ProcessStartInfo(binary)
    {
        UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = home,
        RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8
    };
    foreach (var name in new[] { "HOME", "USERPROFILE", "CODEX_HOME", "COPILOT_HOME", "XDG_CONFIG_HOME", "GEMINI_CLI_HOME" })
        start.Environment[name] = home;
    start.Environment.Remove("OPENCODE_CONFIG");
    start.Environment["SERENA_HOME"] = Path.Combine(home, ".serena");
    start.Environment["SERENA_POOL_LANGUAGE"] = "en";
    Task<string> RunSetup(params string[] arguments) => InvokeSetup(0, arguments);
    async Task<string> InvokeSetup(int expectedExit, params string[] arguments)
    {
        start.ArgumentList.Clear();
        start.ArgumentList.Add("setup");
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var setup = Process.Start(start)!;
        var output = setup.StandardOutput.ReadToEndAsync(ct);
        var errors = setup.StandardError.ReadToEndAsync(ct);
        await setup.WaitForExitAsync(ct);
        var error = await errors;
        var result = await output;
        Check(setup.ExitCode == expectedExit, $"setup returned {setup.ExitCode}: {error}");
        return expectedExit == 0 ? result : error;
    }

    var json = JsonNode.Parse(await RunSetup("--mcp-json"))!["mcpServers"]!["serena-pool"]!;
    var launchArgs = json["args"]!.AsArray().Select(arg => arg!.GetValue<string>()).ToArray();
    Check(json["type"]!.GetValue<string>() == "stdio" && Path.IsPathFullyQualified(json["command"]!.GetValue<string>()) &&
        launchArgs is ["tool", "exec", var package, .., "--", "mcp"] && package.StartsWith("SerenaPool@", StringComparison.Ordinal) &&
        Path.IsPathFullyQualified(json["env"]!["Pool__Executable"]!.GetValue<string>()), "setup prints importable stdio JSON");
    Check(!Directory.Exists(Path.Combine(home, ".agents")) && !Directory.Exists(Path.Combine(home, ".serena-pool")) &&
        (await File.ReadAllBytesAsync(config, ct)).SequenceEqual(original),
        "JSON export does not write skill, setup state, or MCP files");

    var summary = await RunSetup("codex");
    var backup = config + ".1.SerenaPool";
    Check((await File.ReadAllBytesAsync(backup, ct)).SequenceEqual(original) &&
        await File.ReadAllTextAsync(priorBackup, ct) == "existing backup", "setup preserves both backups");
    Check(summary.Contains("Settings written by Serena Pool") &&
        summary.Contains(backup) && summary.Contains("[mcp_servers.serena-pool]") &&
        summary.Contains("Pool__Executable") && !summary.Contains("private-setting"), "setup shows only its managed configuration");
    var updated = await File.ReadAllTextAsync(config, ct);
    Check(updated.Contains("SerenaPool@") && updated.Contains("30741") && updated.Contains("Pool__Executable") &&
        updated.Contains("--serena-web-dashboard") &&
        updated.Contains("Pool__WebDashboard = \"false\"") && updated.Contains("# dashboard setting"),
        "setup preserves inline Codex configuration");

    var existingParent = """
        [mcp_servers] # keep the existing header
        [mcp_servers.existing]
        command = "example"
        """.ReplaceLineEndings("\r\n") + "\r\n";
    await File.WriteAllTextAsync(config, existingParent, ct);
    var skillPath = Path.Combine(home, ".agents", "skills", "serena-pool", "SKILL.md");
    var skill = await File.ReadAllTextAsync(skillPath, ct);
    Check(skill.Contains("acquire(workdir, session_id)"), "setup installs the session-aware skill");
    await File.WriteAllTextAsync(skillPath, "locally edited skill", ct);
    var mcpOnly = await RunSetup("--mcp-only", "codex");
    var appended = await File.ReadAllTextAsync(config, ct);
    Check(appended.StartsWith(existingParent, StringComparison.Ordinal) &&
        appended.Split('\n').Count(line => line.StartsWith("[mcp_servers]", StringComparison.Ordinal)) == 1 &&
        appended.Contains("[mcp_servers.serena-pool]"), "setup adds only the Codex child table");
    Check(await File.ReadAllTextAsync(skillPath, ct) == "locally edited skill" && !mcpOnly.Contains(skillPath),
        "MCP-only setup leaves the skill alone");

    var record = Path.Combine(home, ".serena-pool", "setup.json");
    var before = await File.ReadAllTextAsync(record, ct);
    var conflict = await InvokeSetup(1, "--skill-only", "codex");
    Check(conflict.Contains("--keep-skill") && conflict.Contains("--overwrite-skill") &&
        await File.ReadAllTextAsync(skillPath, ct) == "locally edited skill", "redirected setup requires a skill decision");
    var kept = await RunSetup("--lang", "zh-CN", "--skill-only", "--keep-skill", "codex");
    Check(kept.Contains("已保留") && await File.ReadAllTextAsync(skillPath, ct) == "locally edited skill" &&
        await File.ReadAllTextAsync(record, ct) == before, "keeping a skill preserves its record and honors --lang");
    var replaced = await RunSetup("--skill-only", "--overwrite-skill", "codex", "cursor");
    Check(replaced.Contains("Skill backup") && await File.ReadAllTextAsync(skillPath, ct) == skill &&
        await File.ReadAllTextAsync(skillPath + ".SerenaPool", ct) == "locally edited skill" &&
        !File.Exists(skillPath + ".1.SerenaPool"), "shared skill is backed up and replaced once");
    await RunSetup("--skill-only", "codex");

    File.Delete(skillPath);
    const string invalidConfig = "invalid = [";
    await File.WriteAllTextAsync(config, invalidConfig, ct);
    start.Environment["Pool__Executable"] = Path.Combine(home, "missing-serena");
    var skillOnly = await RunSetup("--skill-only", "codex", "cursor");
    Check(await File.ReadAllTextAsync(skillPath, ct) == skill && await File.ReadAllTextAsync(config, ct) == invalidConfig &&
        !File.Exists(Path.Combine(home, ".cursor", "mcp.json")) && !skillOnly.Contains(config),
        "skill-only setup installs the shared skill without reading or creating MCP configs or running Serena");
}

static async Task CheckColdStdio(string binary, string sandbox, string project, string dashboardUrl, CancellationToken ct)
{
    var port = ReservePort();
    var url = $"http://127.0.0.1:{port}";
    var serenaHome = Directory.CreateDirectory(Path.Combine(sandbox, "serena-dashboard-home")).FullName;
    await File.WriteAllTextAsync(Path.Combine(serenaHome, "serena_config.yml"), "web_dashboard_interface: browser\r\nprojects: []\r\n", ct);
    Task<McpClient> Connect(bool dashboard) => McpClient.CreateAsync(new StdioClientTransport(new()
    {
        Command = binary, WorkingDirectory = sandbox,
        Arguments = dashboard ? ["mcp", "--urls", url, "--serena-web-dashboard", "true"] : ["mcp", "--urls", url],
        EnvironmentVariables = new Dictionary<string, string?>
        {
            ["SERENA_HOME"] = serenaHome,
            ["Pool__SerenaWebDashboard"] = "false",
            ["Pool__IdleTimeout"] = "00:00:01",
            ["Pool__LeaseTimeout"] = "00:00:05",
            ["Pool__WebDashboard"] = dashboard.ToString(),
            ["Pool__WebDashboardOpenOnLaunch"] = "false"
        }
    }), cancellationToken: ct);

    var clients = await Task.WhenAll(Connect(true), Connect(true));
    using var http = new HttpClient { BaseAddress = new Uri(url) };
    await using (var second = clients[1])
    {
        string id;
        await using (var first = clients[0])
        {
            await WaitForDashboard(http, ct);
            using var conflictingCore = Process.Start(SupervisedStart(binary, sandbox, url, "--supervised"))!;
            await conflictingCore.WaitForExitAsync(ct);
            Check(conflictingCore.ExitCode != 0 && (await conflictingCore.StandardError.ReadToEndAsync(ct)).Contains("migrate a standalone core"),
                "supervision protects an existing standalone core and explains migration");
            await CheckConnectOnlyUnavailable(binary, sandbox, url, ct);
            var lease = await Acquire(first, project, agentSession, ct);
            Check(lease.HasInstructions, "a new pool core sends instructions again");
            id = lease.Id;
            var result = await first.CallToolAsync("call", new Dictionary<string, object?>
            {
                ["instance_id"] = id,
                ["code"] = $$"""
                    from time import monotonic, sleep
                    from urllib.error import URLError
                    from urllib.request import urlopen

                    address = {{dashboardUrl}}
                    if address is not None:
                        # Python's server bind can wait on hostname resolution on macOS CI (actions/runner-images#14409).
                        deadline = monotonic() + 60
                        while True:
                            try:
                                with urlopen(address, timeout=1) as response:
                                    assert 200 <= response.status < 300
                                break
                            except (TimeoutError, URLError):
                                if monotonic() >= deadline:
                                    raise
                                sleep(0.1)
                    address
                    """
            }, cancellationToken: ct);
            var address = result.Content.OfType<TextContentBlock>().Single().Text;
            Check(result.IsError != true && Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.IsLoopback,
                "the CLI starts a working Serena dashboard even when the environment setting is false: " + address);
        }

        var request = new Dictionary<string, object?> { ["instance_id"] = id, ["code"] = "import time\ntime.sleep(6)\n'finished'" };
        var call = await second.CallToolAsync("call", request, cancellationToken: ct);
        Check(call.IsError != true && call.Content.OfType<TextContentBlock>().Single().Text == "finished",
            "a lease survives disconnect and stays valid during a call longer than the inactivity timeout");

        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idle.CancelAfter(TimeSpan.FromSeconds(15));
        while (JsonNode.Parse(await http.GetStringAsync("/api/workers", idle.Token)) is not JsonArray { Count: 0 })
            await Task.Delay(100, idle.Token);
        request["code"] = "1";
        var expired = await second.CallToolAsync("call", request, cancellationToken: ct);
        Check(expired.IsError == true, "idle lease and worker are recycled while a stdio client is connected");
        var replacement = await Acquire(second, project, agentSession, ct);
        Check(!replacement.HasInstructions && replacement.Id != id,
            "a recycled worker issues a fresh lease without resending the agent's instructions");
    }

    using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
    wait.CancelAfter(TimeSpan.FromSeconds(35));
    while (true)
    {
        using var probe = new TcpClient();
        try { await probe.ConnectAsync(IPAddress.Loopback, port, wait.Token); }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused) { break; }
        await Task.Delay(200, wait.Token);
    }
    Console.WriteLine("Passed: shared stdio startup, idle lease expiry and worker recycling, and dashboard shutdown.");

    port = ReservePort();
    url = $"http://127.0.0.1:{port}";
    await using var disabled = await Connect(false);
    Check((await disabled.ListToolsAsync(cancellationToken: ct)).Count == 3, "stdio works with dashboard disabled");
    using var reservation = new TcpListener(IPAddress.Loopback, port);
    reservation.Start();
    Console.WriteLine("Passed: stdio-only core leaves the TCP port free.");
}

static ProcessStartInfo SupervisedStart(string binary, string sandbox, string url, params string[] arguments)
{
    var start = new ProcessStartInfo(binary)
    {
        WorkingDirectory = sandbox, UseShellExecute = false, CreateNoWindow = true,
        RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
    };
    foreach (var argument in arguments) start.ArgumentList.Add(argument);
    start.Environment["urls"] = url;
    start.Environment["SERENA_POOL_LANGUAGE"] = "en";
    start.Environment["Pool__WebDashboardOpenOnLaunch"] = "false";
    return start;
}

static async Task CheckConnectOnlyUnavailable(string binary, string sandbox, string url, CancellationToken ct)
{
    using var bridge = Process.Start(SupervisedStart(binary, sandbox, url, "mcp", "--connect-only"))!;
    await bridge.WaitForExitAsync(ct);
    Check(bridge.ExitCode != 0 && (await bridge.StandardOutput.ReadToEndAsync(ct)).Length == 0 &&
        (await bridge.StandardError.ReadToEndAsync(ct)).Contains("Start SerenaPool in DotHerd"),
        "connect-only exits with a stderr diagnostic while the managed core is unavailable");
}

static async Task CheckSupervised(string binary, string sandbox, bool dashboard, CancellationToken ct)
{
    var port = ReservePort();
    var url = $"http://127.0.0.1:{port}";
    var instance = Guid.NewGuid().ToString("N");
    var pipeName = $"sp-{instance}";
    using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    var start = SupervisedStart(binary, sandbox, url, "--supervised");
    start.Environment["DOTHERD_CONTROL_PIPE"] = pipeName;
    start.Environment["DOTHERD_CONTROL_TOKEN"] = "test-token";
    start.Environment["DOTHERD_INSTANCE"] = instance;
    start.Environment["Pool__WebDashboard"] = dashboard.ToString();
    using var core = Process.Start(start)!;
    var errors = core.StandardError.ReadToEndAsync(ct);
    try
    {
        using var readyTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readyTimeout.CancelAfter(TimeSpan.FromSeconds(20));
        await pipe.WaitForConnectionAsync(readyTimeout.Token);
        using var reader = new StreamReader(pipe, leaveOpen: true);
        using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
        async Task<JsonNode> Receive() => JsonNode.Parse(await reader.ReadLineAsync(readyTimeout.Token)
            ?? throw new IOException("Supervised control disconnected: " + await errors))!;

        var hello = await Receive();
        Check((string?)hello["type"] == "hello" && (int?)hello["version"] == 1 &&
            (string?)hello["instance"] == instance && (string?)hello["token"] == "test-token", "DotHerd hello");
        var tray = await Receive();
        Check((string?)tray["type"] == "tray.update" && (bool?)tray["enabled"]?["open"] == dashboard,
            "dashboard tray action follows the dashboard setting");
        Check((string?)(await Receive())["type"] == "ready", "supervised core sends ready");

        using var http = new HttpClient { BaseAddress = new Uri(url) };
        if (dashboard)
        {
            Check((await http.GetStringAsync("/api/workers", ct)).Contains("[]"), "dashboard management is ready");
            await Task.Delay(TimeSpan.FromSeconds(16), ct);
            Check(!core.HasExited, "supervised core survives a standalone idle check interval");
        }

        await using (var client = await McpClient.CreateAsync(new StdioClientTransport(new()
        {
            Command = binary, WorkingDirectory = sandbox, Arguments = ["mcp", "--connect-only"],
            EnvironmentVariables = new Dictionary<string, string?> { ["urls"] = url }
        }), cancellationToken: ct))
            Check((await client.ListToolsAsync(cancellationToken: ct)).Count == 3, "connect-only lists tools from the managed core");

        await writer.WriteLineAsync("{\"type\":\"shutdown\"}".AsMemory(), ct);
        await core.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
        Check(core.ExitCode == 0, await errors);
        await CheckConnectOnlyUnavailable(binary, sandbox, url, ct);
        using var reservation = new TcpListener(IPAddress.Loopback, port);
        reservation.Start();
        Console.WriteLine($"Passed: supervised ready, MCP, shutdown, and connect-only failure with dashboard={dashboard}.");
    }
    finally
    {
        if (!core.HasExited) { core.Kill(entireProcessTree: true); await core.WaitForExitAsync(); }
    }
}

static async Task WaitForDashboard(HttpClient http, CancellationToken ct)
{
    using var ready = CancellationTokenSource.CreateLinkedTokenSource(ct);
    ready.CancelAfter(TimeSpan.FromSeconds(15));
    while (true)
    {
        try
        {
            using var response = await http.GetAsync("/", ready.Token);
            response.EnsureSuccessStatusCode();
            return;
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.ConnectionError)
        {
            await Task.Delay(50, ready.Token);
        }
    }
}

static int ReservePort()
{
    using var reservation = new TcpListener(IPAddress.Loopback, 0);
    reservation.Start();
    return ((IPEndPoint)reservation.LocalEndpoint).Port;
}

static async Task Git(params string[] args)
{
    var start = new ProcessStartInfo("git") { UseShellExecute = false, CreateNoWindow = true };
    foreach (var arg in args) start.ArgumentList.Add(arg);
    using var git = Process.Start(start)!;
    await git.WaitForExitAsync();
    Check(git.ExitCode == 0, "git fixture setup");
}
