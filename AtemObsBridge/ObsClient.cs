using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AtemObsBridge;

public sealed class ObsRequestException(string requestType, int code, string? comment)
    : Exception($"{requestType} falló (código {code}){(string.IsNullOrEmpty(comment) ? "" : ": " + comment)}")
{
    public int Code { get; } = code;
}

/// <summary>Cliente mínimo de obs-websocket v5 (RPC versión 1).</summary>
public sealed class ObsClient : IAsyncDisposable
{
    private const int EventSubscriptionUi = 1 << 10; // StudioModeStateChanged

    private readonly ClientWebSocket _ws = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly CancellationTokenSource _cts = new();
    private Task _receiveLoop = Task.CompletedTask;

    /// <summary>Evento de OBS: (eventType, eventData).</summary>
    public event Action<string, JsonElement>? EventReceived;

    public bool IsConnected => _ws.State == WebSocketState.Open;

    /// <summary>Termina cuando se cierra la conexión.</summary>
    public Task Completion => _receiveLoop;

    public async Task ConnectAsync(string host, int port, string password, CancellationToken ct)
    {
        _ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(10);
        await _ws.ConnectAsync(new Uri($"ws://{host}:{port}"), ct);

        // 1) Hello (op 0)
        var hello = await ReceiveMessageAsync(ct) ?? throw new IOException("OBS cerró la conexión antes del Hello");
        if (hello["op"]!.GetValue<int>() != 0) throw new IOException("Respuesta inesperada de OBS (se esperaba Hello)");
        var d = hello["d"]!;

        var identify = new JsonObject
        {
            ["rpcVersion"] = 1,
            ["eventSubscriptions"] = EventSubscriptionUi,
        };
        if (d["authentication"] is JsonObject auth)
        {
            if (string.IsNullOrEmpty(password))
                throw new IOException("OBS pide contraseña y config.json no tiene ninguna (obs.contrasena)");
            identify["authentication"] = MakeAuth(password, auth["salt"]!.GetValue<string>(), auth["challenge"]!.GetValue<string>());
        }

        // 2) Identify (op 1)
        await SendAsync(new JsonObject { ["op"] = 1, ["d"] = identify }, ct);

        // 3) Identified (op 2)
        var identified = await ReceiveMessageAsync(ct);
        if (identified is null)
        {
            if ((int?)_ws.CloseStatus == 4009)
                throw new IOException("Contraseña de OBS incorrecta (revisa obs.contrasena en config.json)");
            throw new IOException($"OBS cerró la conexión: {_ws.CloseStatusDescription ?? _ws.CloseStatus?.ToString()}");
        }
        if (identified["op"]!.GetValue<int>() != 2) throw new IOException("Respuesta inesperada de OBS (se esperaba Identified)");

        _receiveLoop = Task.Run(() => ReceiveLoopAsync(_cts.Token));
    }

    private static string MakeAuth(string password, string salt, string challenge)
    {
        var secret = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(password + salt)));
        return Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(secret + challenge)));
    }

    public async Task<JsonElement> RequestAsync(string requestType, object? requestData = null, CancellationToken ct = default)
    {
        var id = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            var d = new JsonObject { ["requestType"] = requestType, ["requestId"] = id };
            if (requestData is not null) d["requestData"] = JsonSerializer.SerializeToNode(requestData);
            await SendAsync(new JsonObject { ["op"] = 6, ["d"] = d }, ct);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var resp = await tcs.Task.WaitAsync(timeout.Token);

            var status = resp.GetProperty("requestStatus");
            if (!status.GetProperty("result").GetBoolean())
            {
                var comment = status.TryGetProperty("comment", out var c) ? c.GetString() : null;
                throw new ObsRequestException(requestType, status.GetProperty("code").GetInt32(), comment);
            }
            return resp.TryGetProperty("responseData", out var data) ? data : default;
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task SendAsync(JsonNode msg, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(msg.ToJsonString());
        await _sendLock.WaitAsync(ct);
        try { await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct); }
        finally { _sendLock.Release(); }
    }

    private async Task<JsonNode?> ReceiveMessageAsync(CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            var r = await _ws.ReceiveAsync(buffer, ct);
            if (r.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buffer, 0, r.Count);
            if (r.EndOfMessage) break;
        }
        return JsonNode.Parse(ms.ToArray());
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                var msg = await ReceiveMessageAsync(ct);
                if (msg is null) break;
                var op = msg["op"]!.GetValue<int>();
                var d = JsonSerializer.Deserialize<JsonElement>(msg["d"]!.ToJsonString());

                if (op == 7) // RequestResponse
                {
                    var id = d.GetProperty("requestId").GetString()!;
                    if (_pending.TryGetValue(id, out var tcs)) tcs.TrySetResult(d);
                }
                else if (op == 5) // Event
                {
                    var type = d.GetProperty("eventType").GetString()!;
                    var data = d.TryGetProperty("eventData", out var ed) ? ed : default;
                    try { EventReceived?.Invoke(type, data); } catch { /* no romper el bucle */ }
                }
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Conexión perdida: Completion termina y el llamador reconecta.
        }
        catch (OperationCanceledException) { }
        finally
        {
            foreach (var p in _pending.Values) p.TrySetException(new IOException("Conexión con OBS perdida"));
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try
        {
            if (_ws.State == WebSocketState.Open)
            {
                using var t = new CancellationTokenSource(1000);
                await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", t.Token);
            }
        }
        catch { }
        try { await _receiveLoop; } catch { }
        _ws.Dispose();
        _cts.Dispose();
    }
}
