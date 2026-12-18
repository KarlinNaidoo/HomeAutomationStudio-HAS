using System.Net.WebSockets;
using System.Text.Json;
using HomeAutomation.Core.Engine;
using HomeAutomation.Core.Events;

namespace HomeAutomation.Gateway.Services;

/// <summary>Live feed for the UI: a full snapshot on connect, then every event as it happens.</summary>
public static class WebSocketHandler
{
    public static async Task HandleAsync(HttpContext http, DeviceRegistry registry, IEventBus bus)
    {
        if (!http.WebSockets.IsWebSocketRequest)
        {
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        using var socket = await http.WebSockets.AcceptWebSocketAsync();
        var ct = http.RequestAborted;

        // Subscribe before taking the snapshot so no event can fall between the two.
        using var sub = bus.Subscribe($"ws-{http.Connection.Id}", async evt =>
        {
            if (socket.State != WebSocketState.Open) return;
            var bytes = JsonSerializer.SerializeToUtf8Bytes<HomeEvent>(evt, Json.Options);
            await socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
        }, capacity: 2048);

        var snapshot = JsonSerializer.SerializeToUtf8Bytes(new { type = "snapshot", devices = registry.All() }, Json.Options);
        await socket.SendAsync(snapshot, WebSocketMessageType.Text, true, ct);

        var buffer = new byte[1024];
        try
        {
            while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var result = await socket.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                    break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
    }
}
