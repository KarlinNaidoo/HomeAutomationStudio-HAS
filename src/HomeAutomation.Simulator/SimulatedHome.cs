namespace HomeAutomation.Simulator;

/// <summary>A ready-made set of virtual devices matching the user's first planned hardware.</summary>
public sealed class SimulatedHome : IAsyncDisposable
{
    public EsphomeLedStrip LedStrip { get; } = new();
    public EsphomeSensorNode HallwaySensor { get; } = new();
    public TasmotaSonoff KitchenLight { get; } = new("sonoff_kitchen", "DC4F22A1B2C3", SonoffModel.BasicR2);
    public TasmotaSonoff Geyser { get; } = new("sonoff_geyser", "DC4F22D4E5F6", SonoffModel.PowR2);
    public TasmotaSonoff Garden { get; } = new("sonoff_garden", "DC4F22778899", SonoffModel.Dual);
    public TasmotaSonoff LoungeBulb { get; } = new("sonoff_lounge", "DC4F22112233", SonoffModel.RgbBulb);

    public IReadOnlyList<SimulatedDevice> All => [LedStrip, HallwaySensor, KitchenLight, Geyser, Garden, LoungeBulb];

    public async Task ConnectAllAsync(string host, int port, CancellationToken ct = default)
    {
        foreach (var d in All) await d.ConnectAsync(host, port, ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var d in All) await d.DisposeAsync().ConfigureAwait(false);
    }
}
