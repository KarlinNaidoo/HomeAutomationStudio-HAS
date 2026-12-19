using System.Net.WebSockets;
using System.Text.Json;
using HomeAutomation.Core.Engine;
using HomeAutomation.Core.Events;

namespace HomeAutomation.Gateway.Services;

/// <summary>Live feed for the UI: a full snapshot on connect, then every event as it happens.</summary>
public static class WebSocketHandler
{
    public static async Task HandleAsync(HttpContext http, DeviceRegistry registry, IEventBus bus, IReadOnlyCollection<string>? allowedOrigins = null)
    {
        if (!http.WebSockets.IsWebSocketRequest)
        {
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        // Browsers always send Origin on WebSocket upgrades and CORS does not apply to them, so without this
        // check any web page the user visits could open the live feed (cross-site WebSocket hijacking).
        if (!IsOriginAllowed(http.Request, allowedOrigins))
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        using var socket = await http.WebSockets.AcceptWebSocketAsync();
        var ct = http.RequestAborted;
        var snapshotSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Subscribe before taking the snapshot so no event can fall between the two. Events wait in the
        // subscription's queue until the snapshot has gone out, so the client never sees them before it.
        using var sub = bus.Subscribe($"ws-{http.Connection.Id}", async evt =>
        {
            try
            {
                await snapshotSent.Task;
                if (socket.State != WebSocketState.Open) return;
                var bytes = JsonSerializer.SerializeToUtf8Bytes<HomeEvent>(evt, Json.Options);
                await socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException) { }
        }, capacity: 2048);

        var buffer = new byte[1024];
        try
        {
            var snapshot = JsonSerializer.SerializeToUtf8Bytes(new { type = "snapshot", devices = registry.All() }, Json.Options);
            await socket.SendAsync(snapshot, WebSocketMessageType.Text, true, ct);
            snapshotSent.TrySetResult();

            while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var result = await socket.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                    break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        finally
        {
            snapshotSent.TrySetCanceled(); // releases a subscriber still waiting if we never got the snapshot out
        }
    }

    /// <summary>No Origin (non-browser clients) or same host is fine; anything else must be listed in Gateway:AllowedOrigins.</summary>
    public static bool IsOriginAllowed(HttpRequest request, IReadOnlyCollection<string>? allowedOrigins)
    {
        var origin = request.Headers.Origin.ToString();
        if (string.IsNullOrEmpty(origin)) return true;
        if (allowedOrigins?.Any(o => string.Equals(o.TrimEnd('/'), origin.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) == true) return true;
        return Uri.TryCreate(origin, UriKind.Absolute, out var uri)
               && string.Equals(uri.Authority, request.Host.Value, StringComparison.OrdinalIgnoreCase);
    }
}
