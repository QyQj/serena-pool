using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace SerenaPool;

internal sealed class DotHerdControl
{
    internal const string DashboardReady = "ready";
    private readonly string pipeName = ReadEnvironment("DOTHERD_CONTROL_PIPE");
    private readonly string instance = ReadEnvironment("DOTHERD_INSTANCE");
    private readonly string token = ReadEnvironment("DOTHERD_CONTROL_TOKEN");

    private static string ReadEnvironment(string key)
    {
        if (Environment.GetEnvironmentVariable(key) is not { Length: > 0 } value)
            throw new InvalidOperationException(LocalText("DotHerdEnvironmentRequired", key));
        Environment.SetEnvironmentVariable(key, null);
        return value;
    }

    public async Task RunAsync(IHost core, Uri address, bool webDashboard, ILogger log)
    {
        var lifetime = core.Services.GetRequiredService<IHostApplicationLifetime>();
        var stop = lifetime.ApplicationStopping;
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(10000, stop);
        await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(pipe, Encoding.UTF8, false, leaveOpen: true);
        Task Send(object message) => writer.WriteLineAsync(JsonSerializer.Serialize(message).AsMemory(), stop);

        await Send(new { type = "hello", version = 1, instance, token });
        Process? dashboard = null;
        try
        {
            await core.StartAsync(stop);
            if (webDashboard)
            {
                var start = ProcessLauncher.Self("--supervised-dashboard", Environment.ProcessId.ToString(),
                    "--urls", address.GetLeftPart(UriPartial.Authority));
                start.RedirectStandardInput = start.RedirectStandardOutput = true;
                dashboard = Process.Start(start) ?? throw new IOException(LocalText("DashboardStartFailed", address));
                if (await dashboard.StandardOutput.ReadLineAsync(stop).AsTask().WaitAsync(TimeSpan.FromSeconds(10), stop) != DashboardReady)
                    throw new IOException(LocalText("DashboardStartFailed", address));
                log.LogInformation("Launched supervised dashboard process {Pid}", dashboard.Id);
            }
            await Send(new { type = "tray.update", enabled = new { open = webDashboard } });
            await Send(new { type = "ready" });
            var dashboardExit = dashboard?.WaitForExitAsync(stop);
            var read = reader.ReadLineAsync(stop).AsTask();
            while (true)
            {
                if (dashboardExit is not null && await Task.WhenAny(read, dashboardExit) == dashboardExit)
                {
                    await dashboardExit;
                    dashboardExit = null;
                    log.LogWarning("{Message}", LocalText("SupervisedDashboardExited", dashboard!.ExitCode));
                    await Send(new { type = "tray.update", enabled = new { open = false } });
                    continue;
                }
                var line = await read ?? throw new IOException(LocalText("DotHerdControlDisconnected"));
                using var message = JsonDocument.Parse(line);
                var payload = message.RootElement;
                switch (payload.GetProperty("type").GetString())
                {
                    case "shutdown":
                        return;
                    case "action" when payload.GetProperty("id").GetString() == "open" && dashboard is { HasExited: false }:
                        WebDashboard.OpenBrowser(address, log);
                        break;
                }
                read = reader.ReadLineAsync(stop).AsTask();
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            lifetime.StopApplication();
            await Task.WhenAll(core.StopAsync(), StopDashboardAsync(dashboard, log));
        }
    }

    private static async Task StopDashboardAsync(Process? dashboard, ILogger log)
    {
        if (dashboard is null) return;
        using (dashboard)
        {
            dashboard.StandardInput.Close();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await dashboard.WaitForExitAsync(deadline.Token); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                if (dashboard.HasExited) return;
                log.LogWarning("Dashboard did not exit after shutdown; terminating process {Pid}", dashboard.Id);
                dashboard.Kill();
                await dashboard.WaitForExitAsync();
            }
        }
    }
}
