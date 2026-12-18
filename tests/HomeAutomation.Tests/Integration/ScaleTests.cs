using System.Diagnostics;
using HomeAutomation.Simulator;
using HomeAutomation.Tests.Infrastructure;
using Xunit.Abstractions;

namespace HomeAutomation.Tests.Integration;

public class ScaleTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Handles_a_large_home_of_200_devices()
    {
        await using var h = await EngineHarness.StartAsync();
        var devices = new List<SimulatedDevice>();
        for (var i = 0; i < 100; i++)
        {
            devices.Add(new TasmotaSonoff($"plug_{i}", $"AABBCC{i:X6}", SonoffModel.BasicR2));
            devices.Add(new EsphomeSensorNode($"sensor-{i}", $"C6{i:X10}"));
        }
        var sw = Stopwatch.StartNew();
        await Task.WhenAll(devices.Select(d => d.ConnectAsync("127.0.0.1", h.Broker.Port)));
        await Wait.UntilAsync(() => h.Registry.Count == 200, TimeSpan.FromSeconds(30));
        output.WriteLine($"200 devices connected and discovered in {sw.ElapsedMilliseconds} ms");

        // Burst of 2,000 sensor updates.
        var sensors = devices.OfType<EsphomeSensorNode>().ToList();
        sw.Restart();
        for (var round = 0; round < 20; round++)
            await Task.WhenAll(sensors.Select(s => s.SetTemperatureAsync(30 + round)));
        await Wait.UntilAsync(() => h.Registry.All().Where(d => d.Descriptor.AdapterId == "mqtt")
            .All(d => d.State.GetValueOrDefault("temperature:measurement") is 49.0), TimeSpan.FromSeconds(30));
        output.WriteLine($"2,000 state updates processed in {sw.ElapsedMilliseconds} ms ({2000 / sw.Elapsed.TotalSeconds:F0}/s)");

        // Everything still controllable.
        var plug = devices.OfType<TasmotaSonoff>().Last();
        Assert.True((await h.SendAsync("tasmota:AABBCC000063", "relay:on_off", true)).Success);
        await Wait.UntilAsync(() => plug.Power());

        foreach (var d in devices) await d.DisposeAsync();
    }
}
