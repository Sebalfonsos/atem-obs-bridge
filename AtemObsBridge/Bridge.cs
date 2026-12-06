using System.Globalization;
using System.Text.Json;

namespace AtemObsBridge;

/// <summary>
/// Traduce los cambios de estado del ATEM (cada botón del panel) a acciones de OBS.
/// Se usa desde un único consumidor: no es thread-safe a propósito.
/// </summary>
public sealed class Bridge(AppConfig cfg, bool diagnostico, Action<bool> setAtemKeyOnAir)
{
    // PIP por esquina: esquina seleccionada y cambios de ON/OFF que hace el propio programa en el ATEM
    private string? _pipSelected;
    private bool? _expectOnAir;
    private DateTime _expectUntil, _cornerChangedAt, _transitionEndedAt;
    private bool? _sentMonitoring;

    private ObsClient? _obs;
    private Dictionary<long, string> _inputNames = new();
    private AtemSnapshot? _atem;

    // Lo último enviado a OBS (para no repetir peticiones)
    private string? _sentProgram, _sentPreview;
    private readonly Dictionary<string, bool> _sentVisible = new();
    private string? _sentPipCorner;
    private readonly Dictionary<string, bool> _sentMute = new();
    private readonly Dictionary<string, double> _sentVolume = new();

    // Información de OBS
    private bool _studioMode;
    private HashSet<string> _scenes = new();
    private HashSet<string> _inputs = new();
    private int _canvasW = 1920, _canvasH = 1080;
    private readonly Dictionary<(string Scene, string Source), int?> _itemIds = new();

    private bool ObsReady => _obs is { IsConnected: true };
    private string Label(long id) => _inputNames.TryGetValue(id, out var n) ? $"input {id} ({n})" : $"input {id}";

    // ===================== Eventos =====================

    public void OnAtemConnected(string product, IReadOnlyDictionary<long, string> inputs)
    {
        _inputNames = new Dictionary<long, string>(inputs);
        _atem = null;
        Log.Ok($"ATEM conectado: {product}");
        Log.Info("Inputs: " + string.Join(", ", _inputNames.Where(kv => kv.Key < 10000).Select(kv => $"{kv.Key}={kv.Value}")));
    }

    public void OnAtemDisconnected()
    {
        _atem = null;
        Log.Error("ATEM desconectado. Reintentando...");
    }

    public async Task OnAtemStateAsync(AtemSnapshot now)
    {
        var prev = _atem;
        _atem = now;
        if (diagnostico) Log.Info($"[diag] {now.Key()}");
        if (prev is null) LogSummary(now);
        await ApplyAsync(prev, now);
    }

    public async Task OnObsConnectedAsync(ObsClient client)
    {
        _obs = client;
        _sentProgram = _sentPreview = _sentPipCorner = null;
        _sentVisible.Clear(); _sentMute.Clear(); _sentVolume.Clear(); _itemIds.Clear();
        _sentMonitoring = null;
        Log.Ok("OBS conectado");

        _studioMode = (await client.RequestAsync("GetStudioModeEnabled")).GetProperty("studioModeEnabled").GetBoolean();
        var video = await client.RequestAsync("GetVideoSettings");
        _canvasW = video.GetProperty("baseWidth").GetInt32();
        _canvasH = video.GetProperty("baseHeight").GetInt32();

        _scenes = (await client.RequestAsync("GetSceneList")).GetProperty("scenes")
            .EnumerateArray().Select(s => s.GetProperty("sceneName").GetString()!).ToHashSet();
        _inputs = (await client.RequestAsync("GetInputList")).GetProperty("inputs")
            .EnumerateArray().Select(s => s.GetProperty("inputName").GetString()!).ToHashSet();

        await ValidateAsync();

        // Sincronizar OBS con el estado actual del ATEM.
        if (_atem is not null) await ApplyAsync(null, _atem);
    }

    public void OnObsDisconnected()
    {
        _obs = null;
        Log.Error("OBS desconectado. Reintentando...");
    }

    public async Task OnObsEventAsync(string type, JsonElement data)
    {
        if (type == "StudioModeStateChanged")
        {
            _studioMode = data.GetProperty("studioModeEnabled").GetBoolean();
            _sentPreview = null;
            Log.Info($"OBS Modo Estudio: {(_studioMode ? "activado" : "desactivado")}");
            if (_studioMode && _atem is not null) await SendPreviewAsync(_atem.Preview);
        }
    }

    // ===================== Lógica de botones =====================

    private async Task ApplyAsync(AtemSnapshot? prev, AtemSnapshot now)
    {
        bool first = prev is null;
        if (prev is not null && prev.InTransition && !now.InTransition) _transitionEndedAt = DateTime.UtcNow;

        // --- EFFECT y DURATION (solo informativo: se aplican al pulsar AUTO/FTB) ---
        if (!first && (prev!.Effect != now.Effect || prev.EffectRateFrames != now.EffectRateFrames))
            Log.Info($"ATEM efecto {now.Effect.ToUpperInvariant()} {Secs(now, now.EffectRateFrames)} -> transición OBS \"{cfg.Transiciones.AutoFor(now.Effect)}\"");

        // --- FTB ---
        bool ftbWas = prev?.InFadeToBlack ?? false;
        if (now.InFadeToBlack && (first || !ftbWas))
        {
            if (!string.IsNullOrWhiteSpace(cfg.Ftb.Escena))
            {
                Log.Switch($"ATEM FTB -> fundido a \"{cfg.Ftb.Escena}\"");
                await SendSceneAsync(cfg.Ftb.Escena, cfg.Transiciones.AutoFor("mix"), AutoDuration(now, now.FtbRateFrames));
            }
            else Log.Info("ATEM FTB (sin escena configurada en ftb.escena)");
        }
        else if (!now.InFadeToBlack && ftbWas)
        {
            Log.Switch("ATEM FTB desactivado -> vuelta a Program");
            var scene = cfg.SceneFor(now.Program);
            if (scene is not null && !string.IsNullOrWhiteSpace(cfg.Ftb.Escena))
                await SendSceneAsync(scene, cfg.Transiciones.AutoFor("mix"), AutoDuration(now, now.FtbRateFrames));
        }
        bool ftbActive = now.InFadeToBlack && !string.IsNullOrWhiteSpace(cfg.Ftb.Escena);

        // --- AUTO: empieza la transición; el destino es lo que estaba en Preview ---
        if (!first && now.InTransition && !prev!.InTransition)
        {
            long target = prev.Preview;
            var scene = cfg.SceneFor(target);
            if (scene is null) Log.Warn($"ATEM AUTO -> {Label(target)} sin escena asignada en config.json");
            else if (!ftbActive)
            {
                var tr = cfg.Transiciones.AutoFor(now.Effect);
                await SendSceneAsync(scene, tr, AutoDuration(now, now.EffectRateFrames));
                Log.Switch($"ATEM AUTO {Label(target)} -> escena \"{scene}\" ({tr}, {Secs(now, now.EffectRateFrames)})");
            }
        }

        // --- 1-4 / BLACK / STILL / CUT: cambio de Program ---
        if (first || prev!.Program != now.Program)
        {
            var scene = cfg.SceneFor(now.Program);
            if (scene is null) Log.Warn($"ATEM {Label(now.Program)} -> sin escena asignada en config.json");
            else if (ftbActive) Log.Info($"ATEM {Label(now.Program)} (en FTB: OBS sigue en negro)");
            else if (scene != _sentProgram)
            {
                await SendSceneAsync(scene, cfg.Transiciones.Cut, 0);
                if (ObsReady) Log.Switch($"ATEM {Label(now.Program)} -> escena \"{scene}\"");
            }
        }

        // --- Preview ---
        if (first || prev!.Preview != now.Preview) await SendPreviewAsync(now.Preview);

        // --- KEY ON/OFF y PICTURE IN PICTURE (mismo upstream key: DVE = PIP) ---
        if (now.HasKey)
        {
            bool pipOn = now.KeyOnAir && now.KeyType == "dve";
            bool keyOn = now.KeyOnAir && now.KeyType != "dve";
            if (first || prev!.KeyOnAir != now.KeyOnAir || prev.KeyType != now.KeyType)
                Log.Info($"ATEM KEY {(now.KeyOnAir ? "ON" : "OFF")} (tipo {now.KeyType}{(pipOn ? $", PIP {now.PipCorner}, {Label(now.KeyFill)}" : "")})");
            await SetVisibleAsync(cfg.Key.Fuente, keyOn);

            if (cfg.Pip.UsaEsquinas)
            {
                await HandlePipCornersAsync(prev, now);
            }
            else
            {
                await SetVisibleAsync(cfg.Pip.Fuente, pipOn);
                if (pipOn && cfg.Pip.MoverAEsquina && (first || prev!.PipCorner != now.PipCorner || _sentPipCorner is null))
                {
                    if (!first && prev!.PipCorner != now.PipCorner) Log.Info($"ATEM PIP -> esquina {now.PipCorner}");
                    await MovePipAsync(now.PipCorner);
                }
            }
        }

        // --- Monitorización: ON/OFF de un canal (MIC 2) ---
        if (cfg.Monitorizacion.AtemId is long monId && now.Audio.TryGetValue(monId, out var mon))
        {
            bool on = mon.Mix == "on";
            bool wasOn = prev is not null && prev.Audio.TryGetValue(monId, out var pm) && pm.Mix == "on";
            if (first || on != wasOn || _sentMonitoring is null) await SetMonitoringAsync(on, AtemSnapshot.AudioName(monId));
        }

        // --- Audio: ON / OFF / AFV, ▲▼ y RESET ---
        foreach (var (id, obsInput) in cfg.Audio.Mapped())
        {
            if (!now.Audio.TryGetValue(id, out var a)) continue;
            AudioState? before = prev is not null && prev.Audio.TryGetValue(id, out var b) ? b : null;

            bool muted = a.Mix == "off" || (a.Mix == "afv" && now.Program != id);
            if (before is null || before.Value.Mix != a.Mix)
                Log.Info($"ATEM audio {AtemSnapshot.AudioName(id)}: {a.Mix.ToUpperInvariant()}");
            await SetMuteAsync(obsInput, muted);

            if (cfg.Audio.CopiarVolumen)
            {
                if (before is not null && before.Value.GainDb != a.GainDb)
                    Log.Info($"ATEM audio {AtemSnapshot.AudioName(id)}: {a.GainDb.ToString("+0.0;-0.0", CultureInfo.InvariantCulture)} dB");
                await SetVolumeAsync(obsInput, a.GainDb);
            }
        }
    }

    // ===================== Acciones OBS =====================

    private int AutoDuration(AtemSnapshot s, uint frames) =>
        cfg.Transiciones.UsarDuracionDelAtem && frames > 0 ? s.FramesToMs(frames) : cfg.Transiciones.DuracionAutoMs;

    private static string Secs(AtemSnapshot s, uint frames) =>
        (s.FramesToMs(frames) / 1000.0).ToString("0.0#", CultureInfo.InvariantCulture) + " s";

    private async Task SendSceneAsync(string scene, string transition, int durationMs)
    {
        if (scene == _sentProgram) return;
        if (!ObsReady) { Log.Warn($"OBS desconectado: escena \"{scene}\" se enviará al reconectar"); return; }
        if (!string.IsNullOrWhiteSpace(transition))
        {
            await _obs!.RequestAsync("SetCurrentSceneTransition", new { transitionName = transition });
            if (durationMs >= 50)
                await _obs.RequestAsync("SetCurrentSceneTransitionDuration", new { transitionDuration = durationMs });
        }
        await _obs!.RequestAsync("SetCurrentProgramScene", new { sceneName = scene });
        _sentProgram = scene;
    }

    private async Task SendPreviewAsync(long input)
    {
        if (!cfg.PreviewAObs || !_studioMode || !ObsReady) return;
        var scene = cfg.SceneFor(input);
        if (scene is null || scene == _sentPreview) return;
        await _obs!.RequestAsync("SetCurrentPreviewScene", new { sceneName = scene });
        _sentPreview = scene;
        Log.Info($"ATEM preview {Label(input)} -> vista previa \"{scene}\"");
    }

    /// <summary>
    /// PIP con un elemento por esquina, independientes entre sí:
    ///  - Pulsar una esquina SELECCIONA su elemento y pone el ON/OFF del ATEM según esté visible u oculto en OBS.
    ///  - Pulsar ON / OFF muestra / oculta el elemento seleccionado.
    /// Al arrancar no se toca nada: se respeta lo que haya visible en OBS.
    /// </summary>
    private async Task HandlePipCornersAsync(AtemSnapshot? prev, AtemSnapshot now)
    {
        if (prev is null) { _pipSelected = now.PipCorner; return; }

        bool cornerPressed = now.KeyType == "dve" && (prev.PipCorner != now.PipCorner || prev.KeyType != "dve");
        if (cornerPressed)
        {
            // El ATEM enciende el PIP al pulsar una esquina: corregirlo según el estado del elemento.
            _pipSelected = now.PipCorner;
            _cornerChangedAt = DateTime.UtcNow;
            var src = cfg.Pip.ElementoPara(now.PipCorner);
            bool? visible = src is null ? false : await IsVisibleAsync(src);
            Log.Info($"ATEM PIP {now.PipCorner} seleccionado: " +
                     (src is null ? "sin elemento asignado en pip.porEsquina" : $"\"{src}\" {(visible == true ? "visible -> ON" : "oculto -> OFF")}"));
            if (visible is bool v) EnforceOnAir(now, v);
            return;
        }

        if (prev.KeyOnAir == now.KeyOnAir) return;

        // ¿Es el cambio que acabamos de pedir nosotros?
        if (_expectOnAir == now.KeyOnAir && DateTime.UtcNow < _expectUntil) { _expectOnAir = null; return; }

        string corner = _pipSelected ?? now.PipCorner;
        var selected = cfg.Pip.ElementoPara(corner);

        // No es una pulsación de ON/OFF si:
        //  - el ATEM aplicó la esquina y el ON en dos pasos (justo después de pulsar una esquina), o
        //  - el key cambió por una transición AUTO/CUT que lo incluía (botón "KEY" de la siguiente transición).
        // En ambos casos se vuelve a poner el ON/OFF del ATEM según el estado real del elemento.
        if (KeyChangedByTransition(prev, now) || DateTime.UtcNow - _cornerChangedAt < TimeSpan.FromMilliseconds(500))
        {
            if ((selected is null ? false : await IsVisibleAsync(selected)) is bool v) EnforceOnAir(now, v);
            return;
        }

        if (now.KeyType != "dve") return; // KEY ON/OFF con otro tipo de key (chroma, luma…): no es el PIP
        await SetPipElementAsync(corner, now.KeyOnAir, AutoDuration(now, now.EffectRateFrames));   // botón ON / OFF
    }

    /// <summary>¿El key cambió por una transición AUTO/CUT que lo incluía (y no por pulsar KEY/PIP)?</summary>
    private bool KeyChangedByTransition(AtemSnapshot prev, AtemSnapshot now) =>
        prev.InTransition || now.InTransition || prev.Program != now.Program ||
        DateTime.UtcNow - _transitionEndedAt < TimeSpan.FromMilliseconds(500);

    /// <summary>Activa/desactiva la monitorización de todas las fuentes de OBS que tienen audio.</summary>
    private async Task SetMonitoringAsync(bool on, string atemChannel)
    {
        if (!ObsReady) return;
        _sentMonitoring = on;
        var type = on ? cfg.Monitorizacion.ObsMonitorType : "OBS_MONITORING_TYPE_NONE";
        var names = (await _obs!.RequestAsync("GetInputList")).GetProperty("inputs")
            .EnumerateArray().Select(i => i.GetProperty("inputName").GetString()!).ToList();
        var changed = new List<string>();
        foreach (var name in names)
        {
            try
            {
                // Falla en fuentes sin audio (imágenes, etc.): se saltan.
                await _obs.RequestAsync("SetInputAudioMonitorType", new { inputName = name, monitorType = type });
                changed.Add(name);
            }
            catch (ObsRequestException) { }
        }
        Log.Switch($"ATEM {atemChannel} {(on ? "ON" : "OFF")} -> monitorización {(on ? "activada" : "desactivada")} en: {string.Join(", ", changed.Select(n => $"\"{n}\""))}");
    }

    private void EnforceOnAir(AtemSnapshot now, bool desired)
    {
        if (now.KeyOnAir == desired) return;
        _expectOnAir = desired;
        _expectUntil = DateTime.UtcNow.AddSeconds(1);
        setAtemKeyOnAir(desired);
    }

    /// <summary>¿Está visible la fuente? Mira la escena al aire si la contiene; si no, la primera que la tenga.</summary>
    private async Task<bool?> IsVisibleAsync(string source)
    {
        if (!ObsReady) return null;
        var items = await ItemsOfAsync(source);
        if (items.Count == 0) return false;
        var (scene, id) = items.FirstOrDefault(i => i.Scene == _sentProgram);
        if (scene is null) (scene, id) = items[0];
        return (await _obs!.RequestAsync("GetSceneItemEnabled", new { sceneName = scene, sceneItemId = id }))
            .GetProperty("sceneItemEnabled").GetBoolean();
    }

    private async Task SetPipElementAsync(string corner, bool visible, int durationMs)
    {
        var src = cfg.Pip.ElementoPara(corner);
        if (src is null) { Log.Warn($"ATEM PIP {corner} {(visible ? "ON" : "OFF")}: sin elemento asignado en pip.porEsquina"); return; }
        Log.Info($"ATEM PIP {corner} {(visible ? "ON" : "OFF")}");
        // force: el elemento puede haberse cambiado a mano en OBS, así que no se usa la caché.
        await SetVisibleAsync(src, visible, force: true);
        if (visible ? cfg.Pip.TransicionAlPoner : cfg.Pip.TransicionAlQuitar)
            await PushChangeToProgramAsync(durationMs);
    }

    /// <summary>
    /// Modo Estudio: lleva al aire los cambios hechos en la escena de Program con una transición,
    /// dejando Program y vista previa de OBS como estaban (y sin tocar el ATEM).
    /// </summary>
    private async Task PushChangeToProgramAsync(int durationMs)
    {
        if (!ObsReady || !_studioMode) return;
        // Referencia: lo que marca el ATEM (Program/Preview); si no hay, lo que tenga OBS ahora.
        var obsProgram = await GetProgramSceneAsync();
        var program = _sentProgram ?? obsProgram;
        var preview = _sentPreview ?? await GetPreviewSceneAsync();
        if (obsProgram != program)
            Log.Warn($"OBS tenía \"{obsProgram}\" al aire pero el ATEM marca \"{program}\": se corrige");

        // OBS aplica el cambio de vista previa de forma diferida: hay que esperar a que se confirme
        // antes de lanzar la transición, o se llevaría al aire la vista previa anterior.
        if (await GetPreviewSceneAsync() != program)
        {
            await _obs!.RequestAsync("SetCurrentPreviewScene", new { sceneName = program });
            if (!await WaitUntilAsync(async () => await GetPreviewSceneAsync() == program))
            {
                Log.Warn("OBS no cambió la vista previa a tiempo: no se lanza la transición");
                await _obs.RequestAsync("SetCurrentPreviewScene", new { sceneName = preview });
                return;
            }
        }

        var transition = cfg.Transiciones.AutoFor("mix");
        if (!string.IsNullOrWhiteSpace(transition))
        {
            await _obs!.RequestAsync("SetCurrentSceneTransition", new { transitionName = transition });
            if (durationMs >= 50)
                await _obs.RequestAsync("SetCurrentSceneTransitionDuration", new { transitionDuration = durationMs });
        }
        await _obs!.RequestAsync("TriggerStudioModeTransition");

        // Esperar a que termine la transición y devolver la vista previa a donde estaba.
        var current = (await _obs.RequestAsync("GetCurrentSceneTransition"));
        int wait = current.TryGetProperty("transitionDuration", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetInt32() : durationMs;
        await Task.Delay(Math.Max(wait, 0) + 150);

        // Seguridad: Program tiene que seguir siendo la misma escena.
        var after = await GetProgramSceneAsync();
        if (after != program)
        {
            Log.Warn($"OBS cambió Program a \"{after}\" sin querer: se devuelve a \"{program}\"");
            await _obs.RequestAsync("SetCurrentPreviewScene", new { sceneName = program });
            await WaitUntilAsync(async () => await GetPreviewSceneAsync() == program);
            await _obs.RequestAsync("TriggerStudioModeTransition");
            await Task.Delay(Math.Max(wait, 0) + 150);
        }

        if (await GetPreviewSceneAsync() != preview)
        {
            await _obs.RequestAsync("SetCurrentPreviewScene", new { sceneName = preview });
            await WaitUntilAsync(async () => await GetPreviewSceneAsync() == preview);
        }
        _sentPreview = preview;
        Log.Switch($"OBS: cambio llevado al aire con \"{transition}\" ({wait} ms); Program \"{program}\", vista previa \"{preview}\"");
    }

    private async Task<string> GetProgramSceneAsync() =>
        (await _obs!.RequestAsync("GetCurrentProgramScene")).GetProperty("currentProgramSceneName").GetString()!;

    private async Task<string> GetPreviewSceneAsync() =>
        (await _obs!.RequestAsync("GetCurrentPreviewScene")).GetProperty("currentPreviewSceneName").GetString()!;

    /// <summary>Reintenta cada 20 ms hasta que se cumpla la condición (máx. 1 s).</summary>
    private static async Task<bool> WaitUntilAsync(Func<Task<bool>> condition)
    {
        for (int i = 0; i < 50; i++)
        {
            if (await condition()) return true;
            await Task.Delay(20);
        }
        return false;
    }

    /// <summary>Muestra/oculta una fuente en todas las escenas de OBS que la contienen.</summary>
    private async Task SetVisibleAsync(string source, bool visible, bool force = false)
    {
        if (string.IsNullOrWhiteSpace(source) || !ObsReady) return;
        if (!force && _sentVisible.TryGetValue(source, out var v) && v == visible) return;
        int count = 0;
        foreach (var (scene, id) in await ItemsOfAsync(source))
        {
            await _obs!.RequestAsync("SetSceneItemEnabled", new { sceneName = scene, sceneItemId = id, sceneItemEnabled = visible });
            count++;
        }
        _sentVisible[source] = visible;
        if (count > 0) Log.Switch($"OBS fuente \"{source}\" {(visible ? "visible" : "oculta")}");
    }

    private async Task MovePipAsync(string corner)
    {
        if (string.IsNullOrWhiteSpace(cfg.Pip.Fuente) || !ObsReady) return;
        int m = cfg.Pip.MargenPx;
        foreach (var (scene, id) in await ItemsOfAsync(cfg.Pip.Fuente))
        {
            var t = (await _obs!.RequestAsync("GetSceneItemTransform", new { sceneName = scene, sceneItemId = id }))
                .GetProperty("sceneItemTransform");
            double w = t.GetProperty("width").GetDouble(), h = t.GetProperty("height").GetDouble();
            double x = corner.EndsWith("izquierda") ? m : _canvasW - w - m;
            double y = corner.StartsWith("arriba") ? m : _canvasH - h - m;
            await _obs.RequestAsync("SetSceneItemTransform", new
            {
                sceneName = scene,
                sceneItemId = id,
                sceneItemTransform = new { alignment = 5, positionX = x, positionY = y }, // 5 = arriba-izquierda
            });
        }
        _sentPipCorner = corner;
    }

    private async Task SetMuteAsync(string input, bool muted)
    {
        if (!ObsReady || !_inputs.Contains(input)) return;
        if (_sentMute.TryGetValue(input, out var m) && m == muted) return;
        await _obs!.RequestAsync("SetInputMute", new { inputName = input, inputMuted = muted });
        _sentMute[input] = muted;
        Log.Switch($"OBS audio \"{input}\" {(muted ? "silenciado" : "activo")}");
    }

    private async Task SetVolumeAsync(string input, double db)
    {
        if (!ObsReady || !_inputs.Contains(input)) return;
        db = Math.Clamp(db, -100, 26);
        if (_sentVolume.TryGetValue(input, out var v) && Math.Abs(v - db) < 0.05) return;
        await _obs!.RequestAsync("SetInputVolume", new { inputName = input, inputVolumeDb = db });
        _sentVolume[input] = db;
    }

    /// <summary>(escena, sceneItemId) de todas las escenas de OBS que contienen la fuente.</summary>
    private async Task<List<(string Scene, int Id)>> ItemsOfAsync(string source)
    {
        var list = new List<(string, int)>();
        foreach (var scene in _scenes)
        {
            if (!_itemIds.TryGetValue((scene, source), out var id))
            {
                try
                {
                    id = (await _obs!.RequestAsync("GetSceneItemId", new { sceneName = scene, sourceName = source }))
                        .GetProperty("sceneItemId").GetInt32();
                }
                catch (ObsRequestException) { id = null; } // no está en esa escena
                _itemIds[(scene, source)] = id;
            }
            if (id is int i) list.Add((scene, i));
        }
        return list;
    }

    // ===================== Validación y resumen =====================

    private async Task ValidateAsync()
    {
        var wanted = cfg.Escenas.Values.Append(cfg.Ftb.Escena)
            .Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToList();
        foreach (var scene in wanted.Where(s => !_scenes.Contains(s)))
        {
            if (cfg.CrearEscenasQueFalten)
            {
                await _obs!.RequestAsync("CreateScene", new { sceneName = scene });
                _scenes.Add(scene);
                Log.Ok($"Escena \"{scene}\" creada en OBS (vacía = negro)");
            }
            else Log.Warn($"La escena \"{scene}\" no existe en OBS. Escenas: {string.Join(", ", _scenes.Select(s => $"\"{s}\""))}");
        }

        var transitions = (await _obs!.RequestAsync("GetSceneTransitionList")).GetProperty("transitions")
            .EnumerateArray().Select(t => t.GetProperty("transitionName").GetString()!).ToList();
        var tWanted = cfg.Transiciones.PorEfecto.Values.Append(cfg.Transiciones.Cut).Append(cfg.Transiciones.Auto);
        foreach (var t in tWanted.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct().Where(t => !transitions.Contains(t)))
            Log.Warn($"La transición \"{t}\" no existe en OBS.");

        foreach (var src in new[] { cfg.Key.Fuente, cfg.Pip.Fuente }.Concat(cfg.Pip.PorEsquina.Values)
                     .Where(s => !string.IsNullOrWhiteSpace(s)).Distinct())
            if ((await ItemsOfAsync(src)).Count == 0)
                Log.Warn($"La fuente \"{src}\" no está en ninguna escena de OBS.");

        foreach (var (id, input) in cfg.Audio.Mapped().Where(m => !_inputs.Contains(m.ObsInput)))
            Log.Warn($"Audio {AtemSnapshot.AudioName(id)}: la fuente \"{input}\" no existe en OBS. Fuentes: {string.Join(", ", _inputs.Select(s => $"\"{s}\""))}");

        Log.Info($"Transiciones de OBS: {string.Join(", ", transitions.Select(t => $"\"{t}\""))}  |  Modo Estudio: {(_studioMode ? "sí" : "no")}  |  Lienzo {_canvasW}x{_canvasH}");
    }

    private void LogSummary(AtemSnapshot s)
    {
        Log.Info($"ATEM estado: Program {Label(s.Program)}, Preview {Label(s.Preview)}, efecto {s.Effect.ToUpperInvariant()} {Secs(s, s.EffectRateFrames)}, " +
                 $"FTB {(s.InFadeToBlack ? "ON" : "OFF")}, KEY {(s.HasKey ? (s.KeyOnAir ? "ON" : "OFF") + $" ({s.KeyType})" : "no disponible")}, {s.FrameRate.ToString(CultureInfo.InvariantCulture)} fps");
        if (s.Audio.Count > 0)
            Log.Info("ATEM audio: " + string.Join(", ", s.Audio.OrderBy(a => a.Key)
                .Select(a => $"{AtemSnapshot.AudioName(a.Key)}={a.Value.Mix.ToUpperInvariant()} {a.Value.GainDb.ToString("0.0", CultureInfo.InvariantCulture)} dB")));
        else Log.Warn("ATEM audio: no se encontró mezclador de audio en el SDK");
    }
}
