[CmdletBinding()]
param([string] $OutputRoot = 'artifacts/publish')

$ErrorActionPreference = 'Stop'
Push-Location -LiteralPath $PSScriptRoot
try {
    $target = Join-Path $OutputRoot 'win-x64'
    dotnet publish src/currente-calamo.csproj -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true -p:DebugSymbols=false -p:DebugType=None `
        -o $target
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }
    $exe = Join-Path $target 'currente-calamo.exe'
    $readme = Join-Path $target 'README.md'
    $license = Join-Path $target 'LICENSE'
    $zip = Join-Path $OutputRoot 'currente-calamo-win-x64.zip'
    Compress-Archive -LiteralPath @($exe, $readme, $license) -DestinationPath $zip -CompressionLevel Fastest -Force
    Get-FileHash -LiteralPath $exe, $zip -Algorithm SHA256 | Format-List Path, Hash
}
finally {
    Pop-Location
}
