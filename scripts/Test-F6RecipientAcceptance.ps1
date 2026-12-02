param(
    [Parameter(Mandatory)][string]$FullZip,
    [Parameter(Mandatory)][string]$FullSha256,
    [Parameter(Mandatory)][string]$OverlayZip,
    [Parameter(Mandatory)][string]$ReceiptDirectory,
    [string]$Dotnet = 'D:\CODE\F6-release-1.4.9-20261118\build\tools\dotnet-10.0.404\dotnet.exe',
    [switch]$Legacy
)
$ErrorActionPreference = 'Stop'
$lib = (Resolve-Path -LiteralPath 'D:\CODE\DLSS5_NEXT-workers\f6-rewrite\lib').Path.TrimEnd('\')
$libItem = Get-Item -LiteralPath $lib
if (($libItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Lib root is not a real directory' }
$FullZip = (Resolve-Path -LiteralPath $FullZip).Path
$OverlayZip = (Resolve-Path -LiteralPath $OverlayZip).Path
$ReceiptDirectory = [IO.Path]::GetFullPath($ReceiptDirectory)
if ((Get-FileHash -LiteralPath $FullZip -Algorithm SHA256).Hash -ne $FullSha256) { throw 'Full ZIP SHA-256 differs' }
if (Test-Path -LiteralPath $ReceiptDirectory) { throw "Receipt directory already exists: $ReceiptDirectory" }
[void][IO.Directory]::CreateDirectory($ReceiptDirectory)
$hostBuild = Join-Path $ReceiptDirectory 'host'
$hostObj = Join-Path $ReceiptDirectory 'obj'
$fullPrefix = 'app-1.5.0/'
$runId = [Guid]::NewGuid().ToString('N').Substring(0, 7)
$names = if ($Legacy) { @('legacy') } else { @('接收端甲', 'receiver-B') }
foreach ($name in $names) {
    $root = Join-Path $lib "accept-$runId-$name"
    if (Test-Path -LiteralPath $root) { throw "Receiver already exists: $root" }
    [void][IO.Directory]::CreateDirectory($root)
    try {
        $archive = [IO.Compression.ZipFile]::OpenRead($FullZip)
        try {
            $entries = $archive.Entries.Where({ $_.FullName.StartsWith($fullPrefix, [StringComparison]::Ordinal) -or $_.FullName -in 'F6Launcher.exe','.portable' })
            foreach ($entry in $entries) {
                if (-not $entry.Name) { continue }
                $destination = [IO.Path]::GetFullPath((Join-Path $root $entry.FullName))
                if (-not $destination.StartsWith("$root\", [StringComparison]::OrdinalIgnoreCase)) { throw "Unsafe archive entry: $($entry.FullName)" }
                [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $destination)
            }
        } finally { $archive.Dispose() }
        $app = Join-Path $root $fullPrefix.TrimEnd('/')
        $assemblyReadback = [ordered]@{}
        foreach ($file in @('F6Launcher.dll','HoYoShadeHub.Core.dll','HoYoShadeHub.Extensions.dll')) {
            $assemblyReadback[$file] = (Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $app $file)).Hash
        }
        if (!(Test-Path -LiteralPath $hostBuild)) {
            & $Dotnet build (Join-Path $PSScriptRoot 'F6RecipientAcceptance.csproj') --nologo -v:q -c Release `
                -o $hostBuild "-p:FullApp=$app" "-p:BaseIntermediateOutputPath=$hostObj\" -p:Platform=x64
            if ($LASTEXITCODE -ne 0) { throw "Acceptance host build failed: $LASTEXITCODE" }
        }
        $hostDll = Join-Path $app 'F6RecipientAcceptance.dll'
        Copy-Item -LiteralPath (Join-Path $hostBuild 'F6RecipientAcceptance.dll') -Destination $hostDll
        $receipt = Join-Path $ReceiptDirectory "$name.json"
        $log = Join-Path $ReceiptDirectory "$name.log"
        Push-Location -LiteralPath $root
        try {
            & $Dotnet exec --depsfile (Join-Path $app 'F6Launcher.deps.json') --runtimeconfig (Join-Path $app 'F6Launcher.runtimeconfig.json') `
                $hostDll $root $OverlayZip $receipt $name 2>&1 | Tee-Object -FilePath $log
            if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $receipt)) { throw "Acceptance host failed: $LASTEXITCODE; see $log" }
        } finally { Pop-Location }
        [ordered]@{ fullZip = $FullZip; fullSha256 = $FullSha256; assemblies = $assemblyReadback; receipt = $receipt } |
            ConvertTo-Json | Set-Content -LiteralPath (Join-Path $ReceiptDirectory "$name.full.json")
    } finally {
        $resolved = (Resolve-Path -LiteralPath $root).Path
        $rootItem = Get-Item -LiteralPath $resolved
        if ($resolved -ne $root -or -not $resolved.StartsWith("$lib\accept-$runId-", [StringComparison]::OrdinalIgnoreCase) `
            -or ($rootItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw "Unsafe cleanup root: $resolved" }
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
