# ATEM → OBS (por USB)

Programa de consola para Windows que usa los botones de un **ATEM Mini conectado por USB** para controlar **OBS Studio**.

| Botón del ATEM | Qué hace en OBS | Configuración |
|---|---|---|
| **1-4** | Cambia a la escena asignada (Program; Preview en Modo Estudio) | `escenas` |
| **BLACK** / **STILL** | Escena asignada al input 0 / 3010 | `escenas."0"`, `escenas."3010"` |
| **CUT** | Cambio con la transición `cut` | `transiciones.cut` |
| **AUTO** | Cambio con la transición del efecto elegido | `transiciones.porEfecto` / `auto` |
| **EFFECT** (MIX, DIP, WIPE…) | Elige qué transición de OBS usa AUTO | `transiciones.porEfecto` |
| **DURATION** (0.5-2.0) | Duración de la transición AUTO/FTB en OBS | `transiciones.usarDuracionDelAtem` |
| **FTB** | Funde a la escena de negro y, al volver a pulsarlo, regresa a Program | `ftb.escena` |
| **KEY ON/OFF** | Muestra/oculta una fuente (logo, rótulo…) | `key.fuente` |
| **PICTURE IN PICTURE** 4 esquinas | Selecciona el elemento de esa esquina; el ATEM se pone en ON/OFF según esté visible u oculto | `pip.porEsquina` |
| **PICTURE IN PICTURE** ON/OFF | Muestra/oculta el elemento seleccionado y lo lleva al aire con transición, sin cambiar Program/vista previa | `pip.transicionAlPoner` / `transicionAlQuitar` |
| Audio **ON/OFF/AFV**, **▲▼**, **RESET** (HDMI 1-4, MIC 1) | Silencia/activa y ajusta el volumen de una fuente de audio | `audio.canales` |
| **MIC 2** ON/OFF | Activa/desactiva la monitorización de todas las fuentes de audio | `monitorizacion.canal` |

- Se reconecta solo si se pierde el ATEM o OBS, y al volver se sincroniza con el estado actual.
- Con `crearEscenasQueFalten: true` crea en OBS (vacías = negro) las escenas que falten, p. ej. `NEGRO`.
- `--diagnostico` muestra el estado bruto del ATEM en cada cambio.
- El vídeo del ATEM como webcam no se ve afectado: el programa solo usa el canal de control del SDK.

## Descarga rápida (sin compilar)

1. Instala **ATEM Switchers** de Blackmagic (ver abajo) y el **.NET 8 Desktop Runtime** (x64).
2. Descarga el `.zip` de la última versión en **Releases**, descomprímelo y edita `config.json`.
3. Cierra ATEM Software Control, abre OBS y ejecuta `AtemObsBridge.exe`.

El `Interop.BMDSwitcherAPI.dll` del zip se generó con **ATEM Switchers 11.0.1**. Si tienes otra versión y ves
errores de COM, genera el tuyo con `tools\Generar-InteropATEM.ps1` y compila desde el código fuente.

## Estructura

```
AtemObsBridge\
  AtemObsBridge.csproj
  config.json                    <- configuración editable
  Program.cs                     <- lógica ATEM -> OBS
  AtemMonitor.cs                 <- conexión con el ATEM (BMDSwitcherAPI, sondeo cada 50 ms)
  ObsClient.cs                   <- cliente obs-websocket v5 (sin dependencias NuGet)
  lib\Interop.BMDSwitcherAPI.dll <- generado desde la API instalada
tools\
  Generar-InteropATEM.ps1        <- genera el DLL de interop
```

## 1. Instalar ATEM Switchers

1. Descarga **ATEM Switchers** (la última versión) desde https://www.blackmagicdesign.com/support/family/atem-live-production-switchers
2. Instálalo y reinicia si te lo pide. Instala el driver USB, ATEM Software Control y la API COM `BMDSwitcherAPI64.dll`
   (en `C:\Program Files (x86)\Blackmagic Design\Blackmagic ATEM Switchers\`).
3. Si ATEM Software Control ve el ATEM por USB, la API también lo verá.

> **Importante:** por USB el ATEM admite **un solo programa a la vez**. **Cierra ATEM Software Control** antes de arrancar este programa
> (si no, se expulsan mutuamente y verás "ATEM desconectado" cada 2 segundos).

## 2. Activar el WebSocket de OBS

1. En OBS (28 o posterior): **Herramientas → Ajustes del servidor WebSocket**.
2. Marca **Habilitar servidor WebSocket**. Puerto **4455**.
3. Si activas **Habilitar autenticación**, pulsa **Mostrar información de conexión** y copia la contraseña en `obs.contrasena` de `config.json`.
   Sin autenticación, deja `"contrasena": ""`.

## 3. Configurar `config.json`

```jsonc
{
  "atem": { "direccion": "", "intervaloSondeoMs": 50 },   // "" = USB; o una IP para usar la red
  "obs":  { "host": "127.0.0.1", "puerto": 4455, "contrasena": "" },
  "escenas": { "1": "Cam 1", "2": "Cam 2", "3": "Cam 3", "4": "Cam 4" },
  "previewAObs": true,
  "transiciones": { "cut": "", "auto": "", "duracionAutoMs": 0 }
}
```

- `escenas`: input del ATEM → nombre **exacto** de la escena de OBS (distingue mayúsculas).
  IDs del ATEM Mini: `1`-`4` = HDMI 1-4, `0` = Black, `1000` = Bars, `2001`/`2002` = Color 1/2, `3010` = Media Player 1.
  Un input sin escena asignada solo muestra un aviso.
- `transiciones.cut` / `transiciones.auto`: nombre de la transición de OBS que se usa al pulsar CUT o AUTO en el ATEM.
  Vacío = no se toca la transición actual de OBS. Al conectar, el programa muestra la lista de transiciones disponibles,
  porque el nombre depende del idioma de OBS. `duracionAutoMs` = 0 deja la duración que tenga OBS.
- Al conectar, el programa avisa si alguna escena del `config.json` no existe en OBS y muestra la lista real.

El `config.json` que se usa es el que está **junto al .exe**. Se puede indicar otro con `--config ruta\config.json`.

## 4. Compilar y ejecutar

Requisitos: .NET 8 SDK y ATEM Switchers instalado.

```powershell
cd F:\ATEMOBS

# Solo la primera vez (o después de actualizar ATEM Switchers): generar el interop COM
powershell -ExecutionPolicy Bypass -File tools\Generar-InteropATEM.ps1

# Compilar
dotnet build AtemObsBridge -c Release

# Ejecutar
dotnet run --project AtemObsBridge -c Release
```

Para tener una carpeta lista para usar (no necesita el SDK, solo el runtime de .NET 8):

```powershell
dotnet publish AtemObsBridge -c Release -o publish
.\publish\AtemObsBridge.exe
```

Edita `publish\config.json` y ejecuta `publish\AtemObsBridge.exe`. Opciones:

- `--ip 192.168.10.240`: conectar por red en vez de USB.
- `--config otra\ruta\config.json`: usar otro archivo de configuración.

Ctrl+C para salir.

### Por qué hace falta generar el interop

BMDSwitcherAPI es una API COM. Blackmagic cambia los GUID de sus interfaces entre versiones del SDK, así que el
interop tiene que salir de la **misma versión** instalada en el PC. El script lo genera con `TypeLibConverter` de
.NET Framework (Windows PowerShell 5.1), sin necesitar `tlbimp.exe` ni el Windows SDK. **Si actualizas ATEM
Switchers, vuelve a ejecutar el script y recompila.**

## Cómo funciona

- **ATEM:** `CBMDSwitcherDiscovery.ConnectTo("")` conecta por USB. Un hilo dedicado lee cada 50 ms `GetProgramInput`,
  `GetPreviewInput` y `GetInTransition` del Mix Effect block 1. Un `IBMDSwitcherCallback` detecta la desconexión.
  El proceso es x64, porque la API registrada es de 64 bits.
- **AUTO:** cuando el ATEM entra en transición, el destino es el input que estaba en Preview. En ese momento se manda
  a OBS con la transición `auto`. Cuando el ATEM termina y cambia Program, OBS ya está en esa escena y no se repite.
- **CUT** (o pulsar un botón en modo cut bus): cambio de Program sin transición → transición `cut`.
- **OBS:** cliente obs-websocket v5 propio (Hello → Identify con autenticación SHA-256 → peticiones). Escucha
  `StudioModeStateChanged` para saber si el Modo Estudio está activo.

### ATEM Mini básico: Program/Preview vs. cut bus

Por defecto los botones del ATEM Mini cambian **Program** directamente (modo *cut bus*): cada pulsación cambia la escena en OBS.
Si en ATEM Software Control → Ajustes cambias a modo **Program/Preview**, los botones seleccionan Preview y CUT/AUTO
pasan la toma a Program. Con OBS en Modo Estudio, el Preview de OBS sigue al del ATEM.

## Problemas comunes

| Mensaje | Solución |
|---|---|
| `ATEM desconectado` cada 2 s / "se desconecta nada más conectar" | Cierra ATEM Software Control. |
| `no se pudo conectar por USB (sin respuesta)` | Revisa el cable USB y que el ATEM esté encendido. ¿Lo ve ATEM Software Control? |
| `firmware incompatible` | Actualiza el firmware del ATEM con ATEM Setup (de la misma versión de ATEM Switchers). |
| `Falta lib\Interop.BMDSwitcherAPI.dll` al compilar | Ejecuta `tools\Generar-InteropATEM.ps1`. |
| Errores de COM tras actualizar ATEM Switchers | Vuelve a generar el interop y recompila. |
| `Contraseña de OBS incorrecta` | Revisa `obs.contrasena`. |
| `La escena "X" no existe en OBS` | Corrige el nombre en `escenas` (la lista correcta aparece en el mensaje). |
