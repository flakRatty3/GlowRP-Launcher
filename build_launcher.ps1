param([string]$OutputPath = (Join-Path $PSScriptRoot 'Glow RP.exe'))
$ErrorActionPreference = 'Stop'
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (-not (Test-Path -LiteralPath $vswhere)) { throw 'Install Visual Studio Build Tools with .NET desktop build tools.' }
$compiler = & $vswhere -latest -products * -find 'MSBuild\Current\Bin\Roslyn\csc.exe' | Select-Object -First 1
if (-not $compiler) { throw 'Cannot locate the Visual Studio C# compiler.' }
Add-Type -AssemblyName System.Drawing
$jpeg = [System.Drawing.Imaging.ImageCodecInfo]::GetImageEncoders() |
    Where-Object { $_.MimeType -eq 'image/jpeg' }
$temp = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString()))
$options = [System.Drawing.Imaging.EncoderParameters]::new(1)
$options.Param[0] = [System.Drawing.Imaging.EncoderParameter]::new([System.Drawing.Imaging.Encoder]::Quality, [long]84)
try {
$sceneNames = 'Sunset', 'Skyline', 'Creek', 'Overpass'
$resources = foreach ($name in $sceneNames) {
    $file = Join-Path $PSScriptRoot "installer\Scenes\$name.png"
    if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { throw "Missing launcher scene $name" }
    # Ship the photographs as JPEG. The source PNGs and transparent logo stay lossless.
    $photo = [System.Drawing.Image]::FromFile($file)
    $packed = Join-Path $temp.FullName "$name.jpg"
    try { $photo.Save($packed, $jpeg, $options) } finally { $photo.Dispose() }
    "-resource:$packed,$name.jpg"
}
$target = [IO.Path]::GetFullPath($OutputPath)
Push-Location (Join-Path $PSScriptRoot 'installer')
try {
    & $compiler -nologo -target:winexe "-out:$target" -win32icon:GlowRP.ico -win32manifest:GlowRP.manifest `
        -reference:System.dll -reference:System.Core.dll -reference:System.Drawing.dll `
        -reference:System.Windows.Forms.dll -reference:System.Net.dll `
        -resource:GlowRPLogo.png @resources *.cs
    if ($LASTEXITCODE -ne 0) {throw "Launcher build failed ($LASTEXITCODE)"}
} finally { Pop-Location }
} finally {
    $options.Dispose()
    foreach ($name in $sceneNames) {
        $packed = Join-Path $temp.FullName "$name.jpg"
        if (Test-Path -LiteralPath $packed) { Remove-Item -LiteralPath $packed }
    }
    [IO.Directory]::Delete($temp.FullName)
}
