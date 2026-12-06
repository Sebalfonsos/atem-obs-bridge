<#
.SYNOPSIS
  Genera lib\Interop.BMDSwitcherAPI.dll a partir de la type library de la API COM
  BMDSwitcherAPI que instala el paquete "ATEM Switchers" de Blackmagic.

  No necesita tlbimp.exe ni el Windows SDK: usa System.Runtime.InteropServices.TypeLibConverter
  de .NET Framework (disponible en Windows PowerShell 5.1, el que trae Windows).

.PARAMETER TypeLibPath
  Opcional. Ruta al archivo con la type library (p. ej. BMDSwitcherAPI64.dll o un .tlb).
  Si se omite, se busca automáticamente en el registro.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File tools\Generar-InteropATEM.ps1
#>
param(
    [string]$TypeLibPath
)

$ErrorActionPreference = 'Stop'

# TypeLibConverter solo existe en .NET Framework -> hay que ejecutar en Windows PowerShell 5.1 (64 bits).
if ($PSVersionTable.PSEdition -ne 'Desktop' -or -not [Environment]::Is64BitProcess) {
    $ps = Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'
    Write-Host "Relanzando con Windows PowerShell 5.1 de 64 bits..."
    $argsList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $PSCommandPath)
    if ($TypeLibPath) { $argsList += @('-TypeLibPath', $TypeLibPath) }
    & $ps @argsList
    exit $LASTEXITCODE
}

$root   = Split-Path -Parent $PSScriptRoot
$libDir = Join-Path $root 'AtemObsBridge\lib'
$outDll = Join-Path $libDir 'Interop.BMDSwitcherAPI.dll'

function Find-BmdTypeLib {
    # Recorre HKCR\TypeLib buscando la librería BMDSwitcherAPI (ruta win64).
    $candidates = @()
    foreach ($lib in Get-ChildItem 'Registry::HKEY_CLASSES_ROOT\TypeLib' -ErrorAction SilentlyContinue) {
        foreach ($ver in Get-ChildItem $lib.PSPath -ErrorAction SilentlyContinue) {
            $desc = [string]$ver.GetValue('')
            foreach ($lcid in Get-ChildItem $ver.PSPath -ErrorAction SilentlyContinue) {
                foreach ($plat in Get-ChildItem $lcid.PSPath -ErrorAction SilentlyContinue) {
                    $path = [string]$plat.GetValue('')
                    if (-not $path) { continue }
                    if ($path -match 'BMDSwitcherAPI' -or $desc -match 'BMDSwitcherAPI|Switcher API') {
                        $candidates += [pscustomobject]@{ Desc = $desc; Platform = $plat.PSChildName; Path = $path }
                    }
                }
            }
        }
    }
    $c = $candidates | Where-Object { $_.Platform -eq 'win64' -and (Test-Path $_.Path) } | Select-Object -First 1
    if (-not $c) { $c = $candidates | Where-Object { Test-Path $_.Path } | Select-Object -First 1 }
    if ($c) { Write-Host "Type library encontrada: $($c.Desc) [$($c.Platform)]" }
    return $c.Path
}

if (-not $TypeLibPath) { $TypeLibPath = Find-BmdTypeLib }
if (-not $TypeLibPath) {
    # Último recurso: buscar el archivo en las carpetas típicas.
    $TypeLibPath = Get-ChildItem "${env:ProgramFiles(x86)}\Blackmagic Design", "$env:ProgramFiles\Blackmagic Design", "$env:WINDIR\System32" `
        -Recurse -Filter 'BMDSwitcherAPI64.dll' -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty FullName
}
if (-not $TypeLibPath -or -not (Test-Path $TypeLibPath)) {
    Write-Error "No se encontró la API BMDSwitcherAPI. Instala 'ATEM Switchers' de Blackmagic (https://www.blackmagicdesign.com/support/family/atem-live-production-switchers), reinicia y vuelve a ejecutar este script. También puedes indicar la ruta con -TypeLibPath."
}

Write-Host "Usando: $TypeLibPath"
New-Item -ItemType Directory -Force $libDir | Out-Null

Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;

public class BmdTlbGen : ITypeLibImporterNotifySink
{
    [DllImport("oleaut32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void LoadTypeLibEx(string file, int regKind,
        [MarshalAs(UnmanagedType.Interface)] out object typeLib);

    public void ReportEvent(ImporterEventKind eventKind, int eventCode, string eventMsg)
    {
        if (eventKind != ImporterEventKind.NOTIF_TYPECONVERTED)
            Console.WriteLine("  [tlb] " + eventMsg);
    }

    public Assembly ResolveRef(object typeLib) { return null; }

    public static void Run(string tlbPath, string outPath)
    {
        object tlb;
        LoadTypeLibEx(tlbPath, 2 /* REGKIND_NONE */, out tlb);
        var conv = new TypeLibConverter();
        AssemblyBuilder ab = conv.ConvertTypeLibToAssembly(
            tlb, outPath, TypeLibImporterFlags.ImportAsX64,
            new BmdTlbGen(), null, null, "BMDSwitcherAPI", null);
        ab.Save(Path.GetFileName(outPath));
    }
}
'@

if (Test-Path $outDll) { Remove-Item $outDll -Force }
Push-Location $libDir
try { [BmdTlbGen]::Run($TypeLibPath, $outDll) } finally { Pop-Location }

if (Test-Path $outDll) {
    Write-Host "OK -> $outDll" -ForegroundColor Green
} else {
    Write-Error "No se generó $outDll"
}
