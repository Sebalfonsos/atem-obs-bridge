using System.Globalization;
using System.Text;

namespace AtemObsBridge;

/// <summary>Estado de un canal de audio del ATEM (botones ON/OFF/AFV y ▲▼/RESET).</summary>
public readonly record struct AudioState(string Mix, double GainDb);

/// <summary>Foto del estado del ATEM que refleja todos los botones del panel.</summary>
public sealed class AtemSnapshot
{
    // Botones 1-4, BLACK (0), STILL (3010), CUT, AUTO
    public long Program { get; init; } = -1;
    public long Preview { get; init; } = -1;
    public bool InTransition { get; init; }

    // FTB
    public bool InFadeToBlack { get; init; }
    public bool FtbFullyBlack { get; init; }
    public bool FtbInTransition { get; init; }
    public uint FtbRateFrames { get; init; }

    // EFFECT (mix/dip/wipe/dve/stinger) y DURATION
    public string Effect { get; init; } = "mix";
    public uint EffectRateFrames { get; init; }

    // KEY ON/OFF y PICTURE IN PICTURE (usan el mismo upstream key)
    public bool HasKey { get; init; }
    public bool KeyOnAir { get; init; }
    public string KeyType { get; init; } = "";
    public long KeyFill { get; init; } = -1;
    public double PipX { get; init; }
    public double PipY { get; init; }
    public double PipSize { get; init; }

    // Audio: id de audio del ATEM (1-4 = HDMI, 1301/1302 = MIC 1/2) -> estado
    public IReadOnlyDictionary<long, AudioState> Audio { get; init; } = new Dictionary<long, AudioState>();

    public double FrameRate { get; init; } = 30;

    public int FramesToMs(uint frames) => (int)Math.Round(frames / FrameRate * 1000);

    /// <summary>Clave para detectar cambios.</summary>
    public string Key()
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture,
            $"{Program}|{Preview}|{InTransition}|{InFadeToBlack}|{FtbFullyBlack}|{FtbInTransition}|{FtbRateFrames}|" +
            $"{Effect}|{EffectRateFrames}|{KeyOnAir}|{KeyType}|{KeyFill}|{PipX:F2}|{PipY:F2}|{PipSize:F2}|{FrameRate}");
        foreach (var kv in Audio.OrderBy(k => k.Key))
            sb.Append(CultureInfo.InvariantCulture, $"|a{kv.Key}:{kv.Value.Mix}:{kv.Value.GainDb:F1}");
        return sb.ToString();
    }

    /// <summary>"arriba-izquierda", etc. según el signo de la posición del PIP en el ATEM.</summary>
    public string PipCorner => (PipY >= 0 ? "arriba" : "abajo") + "-" + (PipX >= 0 ? "derecha" : "izquierda");

    public static string AudioName(long id) => id switch
    {
        1301 => "MIC 1",
        1302 => "MIC 2",
        _ => $"HDMI {id}",
    };
}
