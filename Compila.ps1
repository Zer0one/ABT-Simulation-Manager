# Richiede .NET 8 SDK x64. Eseguire senza sessioni gestite attive.
$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = '1'
$env:DOTNET_NOLOGO = '1'
$source = Join-Path $PSScriptRoot 'src'
$project = Join-Path $source 'AbtSim.csproj'
$settings = Join-Path $source 'NuGet.Config'
$binary = Join-Path $source 'bin\Release\net8.0-windows\win-x64\publish\ABTSimHelper.exe'
$helper = Join-Path $PSScriptRoot 'ABTSimHelper.exe'
$gui = Join-Path $PSScriptRoot 'ABTSimGui.exe'

if (Get-Process -Name 'ABTSimHelper','ABTSimGui' -ErrorAction SilentlyContinue) {
    throw 'Chiudere le simulazioni gestite, Helper e WebApp prima di sostituire gli eseguibili.'
}
dotnet restore $project --configfile $settings --nologo
if ($LASTEXITCODE -ne 0) { throw 'Ripristino offline non riuscito. Verificare SDK e runtime x64.' }
dotnet publish $project -c Release --no-restore --nologo
if ($LASTEXITCODE -ne 0) { throw 'Pubblicazione non riuscita.' }
# I due avvii usano lo stesso pacchetto con punti di ingresso distinti per nome.
Copy-Item -LiteralPath $binary -Destination $helper
Copy-Item -LiteralPath $binary -Destination $gui
if ((Get-FileHash -LiteralPath $helper).Hash -ne (Get-FileHash -LiteralPath $gui).Hash) {
    throw 'Le due copie differiscono. Ricompilare prima di avviare.'
}
Get-Item -LiteralPath $helper,$gui | Select-Object Name,Length,LastWriteTime
