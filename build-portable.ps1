$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'WIFIAnalyst.Windows.csproj'
$out = Join-Path $PSScriptRoot 'publish-win-x64'

Write-Host 'Publishing WIFI Analyst as a self-contained Windows x64 single-file EXE...' -ForegroundColor Cyan
dotnet publish $project -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true `
  -p:DebugType=None `
  -p:DebugSymbols=false `
  -o $out

Write-Host "`nBuild output: $out" -ForegroundColor Green
Write-Host 'The EXE requires Microsoft Edge WebView2 Runtime to be installed on the target PC.' -ForegroundColor Yellow
