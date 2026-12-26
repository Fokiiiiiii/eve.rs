using System.Runtime.InteropServices;
using Eve.Host;
using Eve.Host.PublicGateway;

var pipeName = HostConfiguration.Env("EVE_OPS_PIPE", "");
if (args is ["--ops", .. var command])
    return await OperatorConsole.RunAsync(pipeName, command);

using var sentry = HostLogging.StartSentry();
var settings = HostConfiguration.Read();
var runtime = await HostComposition.BuildAsync(settings);
try
{
    using var listener = HostListener.Listen(settings.Endpoint);
    var gatewayListen = HostConfiguration.PublicGatewayListen();
    using var gatewayCertificate = gatewayListen is null ? null : HostConfiguration.PublicGatewayCertificate();
    int? cdnPort = gatewayCertificate is null ? null : HostConfiguration.PublicGatewayCdnPort();
    await using var gateway = gatewayListen is { } address
        ? await PublicGatewayServer.StartAsync(address.Address, address.Port, runtime.PublicGateway, certificate: gatewayCertificate, cdnPort: cdnPort)
        : null;
    if (gateway is not null)
        Console.Error.WriteLine($"eve-host: public gateway listening on port {gateway.Port} ({(gatewayCertificate is null ? "h2c" : "HTTP/2 TLS")})");
    using var cancel = new CancellationTokenSource();
    using var terminate = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(
        PosixSignal.SIGTERM,
        context =>
        {
            context.Cancel = true;
            cancel.Cancel();
        });
    Console.CancelKeyPress += (_, args) =>
    {
        args.Cancel = true;
        cancel.Cancel();
    };
    Console.Error.WriteLine($"eve-host: listening on {settings.Endpoint}; {runtime.Registry.Count} services");
    if (runtime.Operators is not { } operators)
    {
        await runtime.Server.ServeAsync(listener, cancel.Token);
        return 0;
    }
    var webEndpoint = HostConfiguration.OperatorListen(HostConfiguration.Env("EVE_OPS_WEB_PORT", ""),
        HostConfiguration.Env("EVE_OPS_WEB_ADDRESS", ""));
    await using var web = webEndpoint is null ? null : await OperatorWeb.StartAsync(webEndpoint, operators, cancel.Token);
    var serving = runtime.Server.ServeAsync(listener, cancel.Token);
    var console = pipeName.Length == 0 ? Task.Delay(Timeout.Infinite, cancel.Token)
        : OperatorConsole.ListenAsync(pipeName, operators, cancel.Token);
    var exit = operators.Lifecycle.Exit;
    var finished = await Task.WhenAny(serving, console, exit);
    if (finished == exit) await operators.Lifecycle.DrainAsync();
    await cancel.CancelAsync();
    if (web is not null) await web.StopAsync();
    await serving;
    try { await console; }
    catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
    return finished == exit ? await exit : 0;
}
finally
{
    await runtime.ShutdownAsync();
}
