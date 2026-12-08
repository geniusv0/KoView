param(
    [string]$Wix = (Join-Path $PSScriptRoot '../obj/wix314'),
    [switch]$SkipIceValidation,
    [string]$StagePath = 'obj/installer-payload',
    [string]$Dotnet = 'dotnet',
    [string]$MsiName = 'KoView-x64.msi',
    [ValidatePattern('^[0-9A-Fa-f]{40}$')]
    [string]$TestSigningThumbprint,
    [string]$SignTool = 'signtool.exe'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$stage = Join-Path $root $StagePath
$dist = Join-Path $root 'dist'
$output = Join-Path $dist $MsiName

function Add-TestSignature([string]$Path) {
    & $SignTool sign /sha1 $TestSigningThumbprint /fd SHA256 $Path
    if ($LASTEXITCODE) { throw "Test signing failed for $Path." }
    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    if ($signature.SignerCertificate.Thumbprint -ne $TestSigningThumbprint -or
        $signature.Status -in 'NotSigned','HashMismatch','NotSupportedFileFormat','Incompatible') {
        throw "Unexpected Authenticode signature for $Path."
    }
}

New-Item -ItemType Directory -Force $stage,$dist | Out-Null
& $Dotnet publish (Join-Path $root 'KoVideo.csproj') -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=embedded -o $stage
if ($LASTEXITCODE) { throw 'Publish failed.' }
if ($TestSigningThumbprint) { Add-TestSignature (Join-Path $stage 'KoView.exe') }
$sdkRoot = Split-Path (Get-Command $Dotnet -CommandType Application).Source
Copy-Item (Join-Path $sdkRoot 'LICENSE.txt') (Join-Path $stage 'DotNet-LICENSE.txt')
Copy-Item (Join-Path $sdkRoot 'ThirdPartyNotices.txt') (Join-Path $stage 'DotNet-ThirdPartyNotices.txt')
Copy-Item (Join-Path $root 'engine/notices/*.txt') $stage

$patterns = [regex]::Match((Get-Content (Join-Path $root 'PlayerWindow.cs') -Raw), 'VideoPatterns = "([^"]+)"').Groups[1].Value
if (!$patterns) { throw 'Video extensions were not found.' }
$associations = foreach ($pattern in $patterns.Split(';')) {
    $extension = $pattern.Substring(1)
    '<RegistryValue Root="HKCU" Key="Software\KoView\Capabilities\FileAssociations" Name="{0}" Value="KoVideo.Video" Type="string" />' -f $extension
    '<RegistryValue Root="HKCU" Key="Software\Classes\{0}\OpenWithProgids" Name="KoVideo.Video" Value="" Type="string" />' -f $extension
}
$source = Join-Path $stage 'KoVideo.wxs'
(Get-Content (Join-Path $PSScriptRoot 'KoVideo.wxs') -Raw).Replace('<!-- File associations -->', ($associations -join "`n")) | Set-Content $source -Encoding utf8
$object = Join-Path $stage 'KoVideo.wixobj'
& (Join-Path $Wix 'candle.exe') -nologo -arch x64 "-dPayload=$stage" "-dIcon=$(Join-Path $root 'Assets/KoVideo.ico')" -out $object $source
if ($LASTEXITCODE) { throw 'MSI compilation failed.' }
[string[]]$validation = if ($SkipIceValidation) { '-sval' }
& (Join-Path $Wix 'light.exe') -nologo @validation -out $output $object
if ($LASTEXITCODE) { throw 'MSI linking failed.' }
if ($TestSigningThumbprint) { Add-TestSignature $output }
