using System.Text.Json;
using System.Threading.Channels;
using AtemObsBridge;

Console.OutputEncoding = System.Text.Encoding.UTF8;
Console.Title = "ATEM -> OBS";

// ---------- Configuración ----------
string configPath = Path.Combine(AppContext.BaseDirectory, "config.json");
string? ipOverride = null;
bool diagnostico = false;
for (int i = 0; i < args.Length; i++)
{
    if ((args[i] == "--ip" || args[i] == "--atem") && i + 1 < args.Length) ipOverride = args[++i];
    else if (args[i] == "--config" && i + 1 < args.Length) configPath = Path.GetFullPath(args[++i]);
    else if (args[i] == "--diagnostico") diagnostico = true;
}

AppConfig cfg;
try { cfg = AppConfig.Load(configPath); }
catch (Exception ex)
{
    Log.Error($"No se pudo leer {configPath}: {ex.Message}");
    return 1;
}
if (ipOverride is not null) cfg.Atem.Direccion = ipOverride;

Log.Info($"Configuración: {configPath}");
Log.Info($"ATEM por {(cfg.Atem.Direccion.Length == 0 ? "USB" : cfg.Atem.Direccion)} | OBS en ws://{cfg.Obs.Host}:{cfg.Obs.Puerto}");
foreach (var kv in cfg.Escenas.Where(kv => !string.IsNullOrWhiteSpace(kv.Value))) Log.Info($"  input {kv.Key} -> \"{kv.Value}\"");
Log.Info("Ctrl+C para salir.");

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

// Todos los eventos (ATEM y OBS) pasan por un único canal: un solo consumidor, sin carreras.
var channel = Channel.CreateUnbounded<object>(new UnboundedChannelOptions { SingleReader = true });

var atem = new AtemMonitor(cfg.Atem.Direccion, cfg.Atem.IntervaloSondeoMs, e => channel.Writer.TryWrite(e));
atem.Start(cts.Token);

var obsLoop = Task.Run(async () =>
{
    bool warned = false;
    while (!cts.IsCancellationRequested)
    {
        var client = new ObsClient();
        try
        {
            await client.ConnectAsync(cfg.Obs.Host, cfg.Obs.Puerto, cfg.Obs.Contrasena, cts.Token);
            warned = false;
            client.EventReceived += (type, data) => channel.Writer.TryWrite(new ObsEvent(type, data));
            channel.Writer.TryWrite(new ObsConnected(client));
            // Esperar a que se cierre la conexión o a Ctrl+C.
            await Task.WhenAny(client.Completion, Task.Delay(Timeout.Infinite, cts.Token));
            if (!cts.IsCancellationRequested) channel.Writer.TryWrite(new ObsDisconnected());
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!warned) { Log.Warn($"OBS: no se pudo conectar a ws://{cfg.Obs.Host}:{cfg.Obs.Puerto} ({ex.Message}). Reintentando cada 3 s..."); warned = true; }
        }
        finally { await client.DisposeAsync(); }
        try { await Task.Delay(3000, cts.Token); } catch (OperationCanceledException) { }
    }
});

var bridge = new Bridge(cfg, diagnostico, atem.SetKeyOnAir);

// ---------- Bucle principal ----------
try
{
    await foreach (var ev in channel.Reader.ReadAllAsync(cts.Token))
    {
        try
        {
            switch (ev)
            {
                case AtemEvent { Kind: AtemEventKind.Connected } a: bridge.OnAtemConnected(a.ProductName!, a.Inputs!); break;
                case AtemEvent { Kind: AtemEventKind.Disconnected }: bridge.OnAtemDisconnected(); break;
                case AtemEvent { Kind: AtemEventKind.State } a: await bridge.OnAtemStateAsync(a.State!); break;
                case ObsConnected c: await bridge.OnObsConnectedAsync(c.Client); break;
                case ObsDisconnected: bridge.OnObsDisconnected(); break;
                case ObsEvent e: await bridge.OnObsEventAsync(e.Type, e.Data); break;
            }
        }
        catch (ObsRequestException ex) { Log.Warn($"OBS: {ex.Message}"); }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException && !cts.IsCancellationRequested)
        {
            Log.Warn($"OBS: {ex.Message}");
        }
    }
}
catch (OperationCanceledException) { }

Log.Info("Cerrando...");
await obsLoop;
atem.Join(TimeSpan.FromSeconds(2));
return 0;

sealed record ObsConnected(ObsClient Client);
sealed record ObsDisconnected;
sealed record ObsEvent(string Type, JsonElement Data);
