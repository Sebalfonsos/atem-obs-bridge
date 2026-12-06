using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using BMDSwitcherAPI;

namespace AtemObsBridge;

public enum AtemEventKind { Connected, Disconnected, State }

/// <summary>Evento del ATEM. Inputs/ProductName solo en Connected; State solo en State.</summary>
public sealed record AtemEvent(AtemEventKind Kind, string? ProductName = null,
    IReadOnlyDictionary<long, string>? Inputs = null, AtemSnapshot? State = null);

/// <summary>
/// Conecta con el ATEM (USB si la dirección está vacía) a través de la API COM BMDSwitcherAPI y
/// sondea el estado de todo lo que controlan los botones del panel (Mix Effect block 1, upstream key,
/// fade to black, transición y mezclador de audio). Emite una <see cref="AtemSnapshot"/> cada vez que algo cambia.
/// Todo el trabajo COM ocurre en un único hilo propio (MTA: la clase COM está registrada como
/// ThreadingModel=Both, así que no hace falta bucle de mensajes y el aviso de desconexión llega directo).
/// </summary>
public sealed class AtemMonitor
{
    private readonly string _address;
    private readonly int _intervalMs;
    private readonly Action<AtemEvent> _emit;
    private Thread? _thread;

    public AtemMonitor(string address, int intervalMs, Action<AtemEvent> emit)
    {
        _address = address ?? "";
        _intervalMs = Math.Clamp(intervalMs, 10, 1000);
        _emit = emit;
    }

    public void Start(CancellationToken ct)
    {
        _thread = new Thread(() => Run(ct)) { IsBackground = true, Name = "ATEM" };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    public void Join(TimeSpan timeout) => _thread?.Join(timeout);

    // Órdenes hacia el ATEM: se ejecutan en el hilo del ATEM, en el siguiente ciclo de sondeo.
    private readonly System.Collections.Concurrent.ConcurrentQueue<Action<Session>> _commands = new();

    /// <summary>Enciende/apaga el upstream key (botones KEY / PIP ON-OFF) desde el programa.</summary>
    public void SetKeyOnAir(bool onAir) => _commands.Enqueue(s => s.Key?.SetOnAir(onAir ? 1 : 0));

    /// <summary>Recibe el aviso de desconexión del SDK (llega en un hilo del SDK).</summary>
    private sealed class SwitcherCallback : IBMDSwitcherCallback
    {
        public volatile bool Disconnected;
        public void Notify(_BMDSwitcherEventType eventType, _BMDSwitcherVideoMode coreVideoMode)
        {
            if (eventType == _BMDSwitcherEventType.bmdSwitcherEventTypeDisconnected) Disconnected = true;
        }
    }

    /// <summary>Objetos COM de una sesión de conexión.</summary>
    private sealed class Session
    {
        public required IBMDSwitcher Switcher;
        public required IBMDSwitcherMixEffectBlock Me;
        public IBMDSwitcherTransitionParameters? Transition;
        public IBMDSwitcherKey? Key;
        public List<(long Id, IBMDSwitcherFairlightAudioSource Src)> Fairlight = new();
        public List<(long Id, IBMDSwitcherAudioInput Input)> ClassicAudio = new();
        public readonly List<object> ToRelease = new();
    }

    private void Run(CancellationToken ct)
    {
        string where = _address.Length == 0 ? "USB" : _address;
        bool warnedOnce = false;
        int quickDrops = 0;

        while (!ct.IsCancellationRequested)
        {
            IBMDSwitcher? switcher = null;
            Session? s = null;
            var callback = new SwitcherCallback();
            bool callbackAdded = false;
            DateTime? connectedAt = null;
            // El objeto discovery debe vivir mientras dure la conexión.
            IBMDSwitcherDiscovery? discovery = null;

            try
            {
                // ---- Conectar ----
                discovery = new CBMDSwitcherDiscovery();
                _BMDSwitcherConnectToFailure fail = 0;
                try
                {
                    discovery.ConnectTo(_address, out switcher, out fail);
                }
                catch (COMException)
                {
                    if (!warnedOnce)
                    {
                        Log.Warn($"ATEM: no se pudo conectar por {where} ({DescribeFailure(fail)}). Reintentando cada 2 s...");
                        warnedOnce = true;
                    }
                    Wait(ct, 2000);
                    continue;
                }
                warnedOnce = false;

                switcher.GetProductName(out string productName);
                var inputs = ReadInputs(switcher);
                s = OpenSession(switcher);

                switcher.AddCallback(callback);
                callbackAdded = true;

                _emit(new AtemEvent(AtemEventKind.Connected, productName, inputs));
                connectedAt = DateTime.UtcNow;

                // ---- Sondeo ----
                string lastKey = "";
                _commands.Clear(); // órdenes de una conexión anterior ya no valen
                while (!ct.IsCancellationRequested && !callback.Disconnected)
                {
                    while (_commands.TryDequeue(out var cmd))
                    {
                        try { cmd(s); }
                        catch (COMException ex) { Log.Warn($"ATEM: no se pudo aplicar una orden (0x{ex.HResult:X8})"); }
                    }
                    var snap = Read(s);
                    var key = snap.Key();
                    if (key != lastKey)
                    {
                        lastKey = key;
                        _emit(new AtemEvent(AtemEventKind.State, State: snap));
                    }
                    Wait(ct, _intervalMs);
                }
            }
            catch (COMException ex)
            {
                Log.Warn($"ATEM: error de comunicación (0x{ex.HResult:X8}).");
            }
            catch (Exception ex)
            {
                Log.Error($"ATEM: {ex.Message}");
            }
            finally
            {
                if (callbackAdded) { try { switcher!.RemoveCallback(callback); } catch { } }
                if (s is not null) foreach (var o in s.ToRelease) { try { Marshal.ReleaseComObject(o); } catch { } }
                if (switcher is not null) { try { Marshal.ReleaseComObject(switcher); } catch { } }
                if (discovery is not null) { try { Marshal.ReleaseComObject(discovery); } catch { } }
            }

            if (ct.IsCancellationRequested) break;
            _emit(new AtemEvent(AtemEventKind.Disconnected));
            if (connectedAt is DateTime t && DateTime.UtcNow - t < TimeSpan.FromSeconds(5))
            {
                if (++quickDrops == 2)
                    Log.Warn("ATEM: se desconecta nada más conectar. Por USB el ATEM solo admite un programa a la vez: " +
                             "cierra ATEM Software Control (y cualquier otro programa que lo controle).");
            }
            else quickDrops = 0;
            Wait(ct, 2000);
        }
    }

    private static Session OpenSession(IBMDSwitcher switcher)
    {
        var me = First<IBMDSwitcherMixEffectBlockIterator, IBMDSwitcherMixEffectBlock>(
                     (ref Guid g, out IntPtr p) => switcher.CreateIterator(ref g, out p),
                     (IBMDSwitcherMixEffectBlockIterator it, out IBMDSwitcherMixEffectBlock x) => it.Next(out x))
                 ?? throw new InvalidOperationException("El ATEM no tiene Mix Effect block");

        var s = new Session { Switcher = switcher, Me = me };
        s.ToRelease.Add(me);

        // Las interfaces de transición se obtienen del propio Mix Effect block (QueryInterface).
        s.Transition = me as IBMDSwitcherTransitionParameters;

        s.Key = First<IBMDSwitcherKeyIterator, IBMDSwitcherKey>(
            (ref Guid g, out IntPtr p) => me.CreateIterator(ref g, out p),
            (IBMDSwitcherKeyIterator it, out IBMDSwitcherKey x) => it.Next(out x));
        if (s.Key is not null) s.ToRelease.Add(s.Key);

        // Audio: el ATEM Mini puede tener mezclador Fairlight (firmware reciente) o clásico.
        if (switcher is IBMDSwitcherFairlightAudioMixer fl)
        {
            foreach (var input in All<IBMDSwitcherFairlightAudioInputIterator, IBMDSwitcherFairlightAudioInput>(
                         (ref Guid g, out IntPtr p) => fl.CreateIterator(ref g, out p),
                         (IBMDSwitcherFairlightAudioInputIterator it, out IBMDSwitcherFairlightAudioInput x) => it.Next(out x)))
            {
                s.ToRelease.Add(input);
                input.GetId(out long id);
                var src = First<IBMDSwitcherFairlightAudioSourceIterator, IBMDSwitcherFairlightAudioSource>(
                    (ref Guid g, out IntPtr p) => input.CreateIterator(ref g, out p),
                    (IBMDSwitcherFairlightAudioSourceIterator it, out IBMDSwitcherFairlightAudioSource x) => it.Next(out x));
                if (src is not null) { s.ToRelease.Add(src); s.Fairlight.Add((id, src)); }
            }
        }
        else if (switcher is IBMDSwitcherAudioMixer am)
        {
            foreach (var input in All<IBMDSwitcherAudioInputIterator, IBMDSwitcherAudioInput>(
                         (ref Guid g, out IntPtr p) => am.CreateIterator(ref g, out p),
                         (IBMDSwitcherAudioInputIterator it, out IBMDSwitcherAudioInput x) => it.Next(out x)))
            {
                s.ToRelease.Add(input);
                input.GetAudioInputId(out long id);
                s.ClassicAudio.Add((id, input));
            }
        }
        return s;
    }

    private static AtemSnapshot Read(Session s)
    {
        var me = s.Me;
        me.GetProgramInput(out long program);
        me.GetPreviewInput(out long preview);
        me.GetInTransition(out int inTr);
        me.GetInFadeToBlack(out int inFtb);
        me.GetFadeToBlackFullyBlack(out int fully);
        me.GetFadeToBlackInTransition(out int ftbTr);
        me.GetFadeToBlackRate(out uint ftbRate);

        string effect = "mix";
        uint rate = 0;
        if (s.Transition is not null)
        {
            s.Transition.GetNextTransitionStyle(out var style);
            effect = style switch
            {
                _BMDSwitcherTransitionStyle.bmdSwitcherTransitionStyleDip => "dip",
                _BMDSwitcherTransitionStyle.bmdSwitcherTransitionStyleWipe => "wipe",
                _BMDSwitcherTransitionStyle.bmdSwitcherTransitionStyleDVE => "dve",
                _BMDSwitcherTransitionStyle.bmdSwitcherTransitionStyleStinger => "stinger",
                _ => "mix",
            };
            rate = TryRate(me, effect);
        }

        bool onAir = false; string keyType = ""; long fill = -1; double px = 0, py = 0, size = 0;
        if (s.Key is not null)
        {
            s.Key.GetOnAir(out int oa);
            onAir = oa != 0;
            s.Key.GetType(out _BMDSwitcherKeyType kt);
            keyType = kt switch
            {
                _BMDSwitcherKeyType.bmdSwitcherKeyTypeDVE => "dve",
                _BMDSwitcherKeyType.bmdSwitcherKeyTypeLuma => "luma",
                _BMDSwitcherKeyType.bmdSwitcherKeyTypeChroma => "chroma",
                _BMDSwitcherKeyType.bmdSwitcherKeyTypePattern => "pattern",
                _ => kt.ToString(),
            };
            s.Key.GetInputFill(out fill);
            if (s.Key is IBMDSwitcherKeyFlyParameters fly)
            {
                fly.GetPositionX(out px);
                fly.GetPositionY(out py);
                fly.GetSizeX(out size);
            }
        }

        var audio = new Dictionary<long, AudioState>();
        foreach (var (id, src) in s.Fairlight)
        {
            src.GetMixOption(out var mo);
            // Nivel real = ganancia de entrada + fader (▲▼ / RESET pueden mover cualquiera de los dos según el firmware).
            src.GetFaderGain(out double fader);
            try { src.GetInputGain(out double inGain); fader += inGain; } catch (COMException) { }
            audio[id] = new AudioState(mo switch
            {
                _BMDSwitcherFairlightAudioMixOption.bmdSwitcherFairlightAudioMixOptionOn => "on",
                _BMDSwitcherFairlightAudioMixOption.bmdSwitcherFairlightAudioMixOptionAudioFollowVideo => "afv",
                _ => "off",
            }, Math.Round(fader, 1));
        }
        foreach (var (id, input) in s.ClassicAudio)
        {
            input.GetMixOption(out var mo);
            input.GetGain(out double gain);
            audio[id] = new AudioState(mo switch
            {
                _BMDSwitcherAudioMixOption.bmdSwitcherAudioMixOptionOn => "on",
                _BMDSwitcherAudioMixOption.bmdSwitcherAudioMixOptionAudioFollowVideo => "afv",
                _ => "off",
            }, Math.Round(gain, 1));
        }

        s.Switcher.GetVideoMode(out var vm);

        return new AtemSnapshot
        {
            Program = program, Preview = preview, InTransition = inTr != 0,
            InFadeToBlack = inFtb != 0, FtbFullyBlack = fully != 0, FtbInTransition = ftbTr != 0, FtbRateFrames = ftbRate,
            Effect = effect, EffectRateFrames = rate,
            HasKey = s.Key is not null, KeyOnAir = onAir, KeyType = keyType, KeyFill = fill,
            PipX = px, PipY = py, PipSize = size,
            Audio = audio,
            FrameRate = FrameRateOf(vm),
        };
    }

    /// <summary>Duración (frames) de la transición seleccionada (botones DURATION).</summary>
    private static uint TryRate(IBMDSwitcherMixEffectBlock me, string effect)
    {
        uint r = 0;
        try
        {
            switch (effect)
            {
                case "dip" when me is IBMDSwitcherTransitionDipParameters d: d.GetRate(out r); break;
                case "wipe" when me is IBMDSwitcherTransitionWipeParameters w: w.GetRate(out r); break;
                case "dve" when me is IBMDSwitcherTransitionDVEParameters v: v.GetRate(out r); break;
                default:
                    if (me is IBMDSwitcherTransitionMixParameters m) m.GetRate(out r);
                    break;
            }
        }
        catch (COMException) { }
        return r;
    }

    /// <summary>Frames por segundo a partir del nombre del modo de vídeo (p. ej. bmdSwitcherVideoMode1080p2997).</summary>
    private static double FrameRateOf(_BMDSwitcherVideoMode vm)
    {
        var m = Regex.Match(vm.ToString(), @"\d+([pi])(\d+)");
        if (!m.Success) return 30;
        double v = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        if (v > 100) v /= 100;               // 2997 -> 29.97, 5994 -> 59.94, 2398 -> 23.98
        if (m.Groups[1].Value == "i") v /= 2; // entrelazado: campos -> cuadros
        return v > 0 ? v : 30;
    }

    /// <summary>Espera interrumpible por Ctrl+C.</summary>
    private static void Wait(CancellationToken ct, int ms) => ct.WaitHandle.WaitOne(ms);

    // ---------- Iteradores COM del SDK ----------

    private delegate void CreateIteratorFn(ref Guid iid, out IntPtr ptr);
    private delegate void NextFn<TIt, T>(TIt it, out T item);

    private static T? First<TIt, T>(CreateIteratorFn create, NextFn<TIt, T> next) where T : class
        => All(create, next).FirstOrDefault();

    private static List<T> All<TIt, T>(CreateIteratorFn create, NextFn<TIt, T> next) where T : class
    {
        var list = new List<T>();
        Guid iid = typeof(TIt).GUID;
        IntPtr ptr;
        try { create(ref iid, out ptr); } catch (COMException) { return list; }
        if (ptr == IntPtr.Zero) return list;
        var it = (TIt)Marshal.GetObjectForIUnknown(ptr);
        Marshal.Release(ptr);
        try
        {
            while (true)
            {
                next(it, out T item);
                if (item is null) break;
                list.Add(item);
            }
        }
        catch (COMException) { /* fin del iterador en algunas versiones */ }
        finally { Marshal.ReleaseComObject(it!); }
        return list;
    }

    private static Dictionary<long, string> ReadInputs(IBMDSwitcher switcher)
    {
        var result = new Dictionary<long, string>();
        foreach (var input in All<IBMDSwitcherInputIterator, IBMDSwitcherInput>(
                     (ref Guid g, out IntPtr p) => switcher.CreateIterator(ref g, out p),
                     (IBMDSwitcherInputIterator it, out IBMDSwitcherInput x) => it.Next(out x)))
        {
            input.GetInputId(out long id);
            input.GetLongName(out string name);
            result[id] = name;
            Marshal.ReleaseComObject(input);
        }
        return result;
    }

    private static string DescribeFailure(_BMDSwitcherConnectToFailure f) => f switch
    {
        _BMDSwitcherConnectToFailure.bmdSwitcherConnectToFailureNoResponse => "sin respuesta: ¿está encendido y conectado?",
        _BMDSwitcherConnectToFailure.bmdSwitcherConnectToFailureIncompatibleFirmware => "firmware incompatible con la versión de ATEM Switchers instalada",
        _BMDSwitcherConnectToFailure.bmdSwitcherConnectToFailureCorruptData => "datos corruptos",
        _BMDSwitcherConnectToFailure.bmdSwitcherConnectToFailureStateSync => "fallo al sincronizar estado",
        _BMDSwitcherConnectToFailure.bmdSwitcherConnectToFailureStateSyncTimedOut => "tiempo agotado al sincronizar estado",
        0 => "sin respuesta",
        _ => f.ToString(),
    };
}
