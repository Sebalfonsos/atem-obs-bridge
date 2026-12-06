using System.Text.Json;

namespace AtemObsBridge;

public sealed class AppConfig
{
    public AtemConfig Atem { get; set; } = new();
    public ObsConfig Obs { get; set; } = new();
    public Dictionary<string, string> Escenas { get; set; } = new();
    public bool PreviewAObs { get; set; } = true;
    public bool CrearEscenasQueFalten { get; set; } = false;
    public TransicionesConfig Transiciones { get; set; } = new();
    public FtbConfig Ftb { get; set; } = new();
    public FuenteConfig Key { get; set; } = new();
    public MonitorizacionConfig Monitorizacion { get; set; } = new();
    public PipConfig Pip { get; set; } = new();
    public AudioConfig Audio { get; set; } = new();

    public string? SceneFor(long input) =>
        Escenas.TryGetValue(input.ToString(), out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static AppConfig Load(string path)
    {
        var json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<AppConfig>(json, Options)
               ?? throw new InvalidDataException("config.json vacío");
    }
}

public sealed class AtemConfig
{
    public string Direccion { get; set; } = "";
    public int IntervaloSondeoMs { get; set; } = 50;
}

public sealed class ObsConfig
{
    public string Host { get; set; } = "127.0.0.1";
    public int Puerto { get; set; } = 4455;
    public string Contrasena { get; set; } = "";
}

public sealed class TransicionesConfig
{
    public string Cut { get; set; } = "";
    public string Auto { get; set; } = "";
    /// <summary>Botones EFFECT del ATEM (mix/dip/wipe/dve/stinger) -> transición de OBS para AUTO.</summary>
    public Dictionary<string, string> PorEfecto { get; set; } = new();
    /// <summary>Botones DURATION: usar la duración del ATEM en las transiciones AUTO/FTB de OBS.</summary>
    public bool UsarDuracionDelAtem { get; set; } = true;
    public int DuracionAutoMs { get; set; } = 0;

    public string AutoFor(string effect) =>
        PorEfecto.TryGetValue(effect, out var t) && !string.IsNullOrWhiteSpace(t) ? t : Auto;
}

public sealed class FtbConfig
{
    /// <summary>Escena de OBS para el fundido a negro (FTB). Vacío = FTB no hace nada en OBS.</summary>
    public string Escena { get; set; } = "";
}

public class FuenteConfig
{
    /// <summary>Nombre de la fuente de OBS que se muestra/oculta. Vacío = no hacer nada.</summary>
    public string Fuente { get; set; } = "";
}

public sealed class MonitorizacionConfig
{
    /// <summary>Canal de audio del ATEM cuyo ON/OFF activa/desactiva la monitorización ("mic1", "mic2", "1"-"4"). "" = desactivado.</summary>
    public string Canal { get; set; } = "";
    /// <summary>"monitorYSalida" (se oye en el PC y va a la emisión) o "soloMonitor" (solo se oye en el PC).</summary>
    public string TipoMonitor { get; set; } = "monitorYSalida";

    public long? AtemId => Canal.ToLowerInvariant() switch
    {
        "" => null,
        "mic1" => 1301,
        "mic2" => 1302,
        var k => long.TryParse(k, out var n) ? n : null,
    };

    public string ObsMonitorType => TipoMonitor.Equals("soloMonitor", StringComparison.OrdinalIgnoreCase)
        ? "OBS_MONITORING_TYPE_MONITOR_ONLY"
        : "OBS_MONITORING_TYPE_MONITOR_AND_OUTPUT";
}

public sealed class PipConfig : FuenteConfig
{
    /// <summary>
    /// Un elemento de OBS por cada botón de esquina del PIP ("arriba-izquierda", "arriba-derecha",
    /// "abajo-izquierda", "abajo-derecha"). Si hay alguno, tiene prioridad sobre "fuente".
    /// </summary>
    public Dictionary<string, string> PorEsquina { get; set; } = new();

    public bool UsaEsquinas => PorEsquina.Values.Any(v => !string.IsNullOrWhiteSpace(v));

    /// <summary>
    /// En Modo Estudio: al pulsar OFF, llevar el cambio al aire con una transición (la de AUTO del ATEM),
    /// dejando Program y vista previa de OBS como estaban.
    /// </summary>
    public bool TransicionAlQuitar { get; set; } = true;
    public bool TransicionAlPoner { get; set; } = false;

    public string? ElementoPara(string corner) =>
        PorEsquina.TryGetValue(corner, out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;

    /// <summary>Mover la fuente a la esquina que elijas con los botones PICTURE IN PICTURE.</summary>
    public bool MoverAEsquina { get; set; } = true;
    public int MargenPx { get; set; } = 40;
}

public sealed class AudioConfig
{
    /// <summary>Canal del ATEM ("1"-"4", "mic1", "mic2") -> nombre de la fuente de audio en OBS.</summary>
    public Dictionary<string, string> Canales { get; set; } = new();
    /// <summary>Copiar también el volumen (botones ▲▼ y RESET) además de ON/OFF/AFV.</summary>
    public bool CopiarVolumen { get; set; } = true;

    public IEnumerable<(long AtemId, string ObsInput)> Mapped()
    {
        foreach (var (k, v) in Canales)
        {
            if (string.IsNullOrWhiteSpace(v)) continue;
            long id = k.ToLowerInvariant() switch
            {
                "mic1" => 1301,
                "mic2" => 1302,
                _ => long.TryParse(k, out var n) ? n : -1,
            };
            if (id >= 0) yield return (id, v);
        }
    }
}
