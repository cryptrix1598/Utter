# Builds dist\Utter.exe: one self-installing file with whisper.cpp and the VC++ runtime embedded.
# Needs only Visual Studio's Roslyn compiler and the .NET Framework 4.8 reference assemblies.
$ErrorActionPreference = 'Stop'
$root   = $PSScriptRoot
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$csc    = if (Test-Path $vswhere) { & $vswhere -latest -prerelease -products * -find 'MSBuild\**\Bin\Roslyn\csc.exe' | Select-Object -First 1 }
if (-not $csc) { throw 'C# compiler not found. Install Visual Studio 2022 or later with the .NET desktop workload.' }
$ref    = "${env:ProgramFiles(x86)}\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.8"
if (-not (Test-Path "$ref\mscorlib.dll")) { throw '.NET Framework 4.8 targeting pack not found. Add it in the Visual Studio Installer.' }
$vendor = Join-Path $root '..\vendor\whisper-b5907'
$whisper = Join-Path $vendor 'bin\Release'
$build  = Join-Path $root 'build'
$dist   = Join-Path $root 'dist'

# whisper.cpp binaries ship zipped in the repo; unpack them on first build.
if (-not (Test-Path (Join-Path $whisper 'whisper.dll'))) {
  Expand-Archive (Join-Path $vendor 'whisper-bin-x64.zip') (Join-Path $vendor 'bin') -Force
}

New-Item -ItemType Directory -Force $build, $dist | Out-Null
$refs = 'mscorlib','System','System.Core','System.Xaml','WindowsBase','PresentationCore','PresentationFramework',
        'System.Windows.Forms','System.Drawing','System.IO.Compression','System.IO.Compression.FileSystem','System.Web.Extensions','UIAutomationClient','UIAutomationTypes','Microsoft.CSharp' | ForEach-Object { "-r:$ref\$_.dll" }
$common = @('-noconfig','-nostdlib','-nologo','-langversion:latest','-platform:x64','-optimize','-warnaserror-','-nowarn:649,169,414,1701') + $refs

# 1. Native payload
$stage = Join-Path $build 'natives'
Remove-Item -Recurse -Force $stage -ErrorAction SilentlyContinue
New-Item -ItemType Directory $stage | Out-Null
Copy-Item (Join-Path $whisper 'whisper.dll'), (Join-Path $whisper 'ggml.dll'), (Join-Path $whisper 'ggml-base.dll') $stage
Copy-Item (Join-Path $whisper 'ggml-cpu-*.dll') $stage
foreach ($dll in 'msvcp140.dll','vcruntime140.dll','vcruntime140_1.dll','vcomp140.dll') { Copy-Item "$env:WINDIR\System32\$dll" $stage }
$zip = Join-Path $build 'natives.zip'
Remove-Item $zip -ErrorAction SilentlyContinue
Compress-Archive -Path "$stage\*" -DestinationPath $zip -CompressionLevel Optimal

# 2. Icons
$iconExe = Join-Path $build 'IconTool.exe'
& $csc @common -target:exe "-out:$iconExe" (Join-Path $root 'tools\IconTool.cs') (Join-Path $root 'src\AppIcon.cs') (Join-Path $root 'src\Theme.cs')
if ($LASTEXITCODE) { throw 'IconTool build failed' }
& $iconExe (Join-Path $build 'icons') | Out-Null

# 3. App
$src = Get-ChildItem (Join-Path $root 'src') -Filter *.cs | ForEach-Object FullName
$out = Join-Path $dist 'Utter.exe'
& $csc @common -target:winexe "-out:$out" "-win32icon:$build\icons\utter.ico" "-win32manifest:$root\app.manifest" `
  "-resource:$zip,Utter.natives.zip" "-resource:$root\ui\Main.xaml,Utter.Main.xaml" "-resource:$root\ui\Styles.xaml,Utter.Styles.xaml" @src
if ($LASTEXITCODE) { throw 'App build failed' }

$size = (Get-Item $out).Length / 1MB
"Built {0} ({1:N1} MB)" -f $out, $size

# 4. Publish into the website's download folder
$site = Join-Path $root '..\website\downloads'
if (Test-Path $site) { Copy-Item $out (Join-Path $site 'Utter.exe') -Force; "Copied to website\downloads\Utter.exe" }
