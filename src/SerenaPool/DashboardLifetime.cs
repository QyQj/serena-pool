using System.Diagnostics;
using System.IO.Pipes;

namespace SerenaPool;

internal sealed class DashboardLifetime(Uri address, bool launch, IHostApplicationLifetime lifetime,
    ILogger<DashboardLifetime> log) : BackgroundService
{
    private const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
    private static string PipeName(Uri address) => new LocalPipeAddress(address.Port).Name + "-web-host";

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var manual = new NamedPipeClientStream(".", PipeName(address), PipeDirection.InOut, Options);
        if (!launch)
            await manual.ConnectAsync(stop);
        else if (!TryConnect(manual))
        {
            using var dashboard = Process.Start(ProcessLauncher.Self("--background-dashboard",
                Environment.ProcessId.ToString(), "--urls", address.GetLeftPart(UriPartial.Authority)))
                ?? throw new IOException(LocalText("DashboardStartFailed", address));
            log.LogInformation("Launched dashboard process {Pid}", dashboard.Id);
            await dashboard.WaitForExitAsync(stop);
            log.LogInformation("Dashboard exited with code {ExitCode}", dashboard.ExitCode);

            // A concurrently started manual dashboard may have bound the port first.
            if (dashboard.ExitCode != 0) TryConnect(manual);
        }

        if (manual.IsConnected)
        {
            log.LogInformation("Connected to the manually started dashboard at {Address}", address);
            await manual.CopyToAsync(Stream.Null, 1, stop);
            log.LogInformation("Dashboard disconnected");
        }
        lifetime.StopApplication();
    }

    private static bool TryConnect(NamedPipeClientStream pipe)
    {
        try { pipe.Connect(0); return true; }
        catch (TimeoutException) { return false; }
    }

    // A manually started dashboard has no parent process. Keep a separate connection open
    // for its lifetime so closing a management request never stops the core.
    public static async Task AcceptCoreAsync(Uri address, CancellationToken stop)
    {
        using var pipe = new NamedPipeServerStream(PipeName(address), PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, Options);
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await pipe.WaitForConnectionAsync(stop);
                await pipe.CopyToAsync(Stream.Null, 1, stop);
                pipe.Disconnect();
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }
}
