using HomeAutomation.Simulator;

// Virtual devices for development without hardware.
// Usage: dotnet run -- [host] [port]   (or env MQTT_HOST / MQTT_PORT)
var host = args.ElementAtOrDefault(0) ?? Environment.GetEnvironmentVariable("MQTT_HOST") ?? "localhost";
var port = int.Parse(args.ElementAtOrDefault(1) ?? Environment.GetEnvironmentVariable("MQTT_PORT") ?? "1883");

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
AppDomain.CurrentDomain.ProcessExit += (_, _) => cts.Cancel();

await using var home = new SimulatedHome();
foreach (var d in home.All) d.AutoReconnect = true;
while (true)
{
    try
    {
        await home.ConnectAllAsync(host, port, cts.Token);
        break;
    }
    catch (Exception ex) when (!cts.IsCancellationRequested)
    {
        Console.WriteLine($"Broker {host}:{port} not reachable ({ex.Message}), retrying in 2 s");
        await Task.Delay(2000, cts.Token);
    }
}
Console.WriteLine($"Simulating {home.All.Count} devices on {host}:{port}. Ctrl+C to stop.");

var rng = new Random();
var temp = 21.5;
try
{
    while (!cts.IsCancellationRequested)
    {
        await Task.Delay(TimeSpan.FromSeconds(10), cts.Token);
        temp = Math.Round(Math.Clamp(temp + (rng.NextDouble() - 0.5), 15, 32), 1);
        await home.HallwaySensor.SetTemperatureAsync(temp);
        await home.HallwaySensor.SetMotionAsync(rng.NextDouble() < 0.2);
        await home.LedStrip.SetWifiSignalAsync(-50 - rng.Next(20));
        foreach (var s in new[] { home.KitchenLight, home.Geyser, home.Garden, home.LoungeBulb })
            await s.SendTelemetryAsync();
    }
}
catch (OperationCanceledException) { }
Console.WriteLine("Simulator stopped.");
