#requires -Version 5.1
# Creare il pacchetto dopo Compila.ps1. In CI si puo' usare il tag vX.Y.Z.
[CmdletBinding()]
param(
    [ValidateNotNullOrEmpty()][string]$OutputDirectory,
    [ValidateNotNullOrEmpty()][string]$ExpectedVersion
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
$root = [System.IO.Path]::GetDirectoryName($PSScriptRoot)
if (!$PSBoundParameters.ContainsKey('OutputDirectory')) { $OutputDirectory = $PSScriptRoot }
$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$output = [System.IO.Path]::Combine($destination, 'ABTSimManager-win-x64.zip')
$names = @('ABTSimGui.exe', 'ABTSimHelper.exe')
$version = $null
$binaryHash = $null

# Includere la coppia del Manager e il comando di aggiornamento.
# dallo stesso file, tenuto aperto in sola lettura fino a copia completata.
$buffer = [System.IO.MemoryStream]::new()
try {
    $zip = [System.IO.Compression.ZipArchive]::new($buffer, 'Create', $true)
    try {
        foreach ($name in $names) {
            $path = [System.IO.Path]::Combine($root, $name)
            $source = [System.IO.File]::OpenRead($path)
            try {
                $info = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($path)
                if ($info.ProductName -cne 'ABT Simulation Manager' -or
                    $info.OriginalFilename -ine 'ABTSimHelper.dll' -or
                    [string]::IsNullOrWhiteSpace($info.ProductVersion)) {
                    throw "Identita' o versione di $name non valida."
                }
                $reader = [System.IO.BinaryReader]::new($source, [System.Text.Encoding]::UTF8, $true)
                try {
                    $source.Position = 0x3c
                    $source.Position = $reader.ReadUInt32()
                    if ($reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne 0x8664) {
                        throw "$name non e' un eseguibile Windows x64."
                    }
                } finally { $reader.Dispose() }

                $source.Position = 0
                $hash = (Get-FileHash -InputStream $source -Algorithm SHA256).Hash
                if ($null -eq $version) {
                    $version = $info.ProductVersion
                    $binaryHash = $hash
                    # L'SDK .NET puo' aggiungere +commit alla versione del prodotto.
                    $tag = $ExpectedVersion -replace '^v', ''
                    if ($ExpectedVersion -and $tag -cne $version -and $tag -cne ($version -split '\+', 2)[0]) {
                        throw "Versione attesa $ExpectedVersion, trovata $version."
                    }
                } elseif ($version -cne $info.ProductVersion -or $binaryHash -ne $hash) {
                    throw 'Le versioni o gli hash dei due eseguibili differiscono. Ricompilare il Manager.'
                }

                $source.Position = 0
                $entry = $zip.CreateEntry($name)
                $entry.LastWriteTime = [DateTimeOffset]::new(1980, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
                $target = $entry.Open()
                try { $source.CopyTo($target) } finally { $target.Dispose() }
            } finally { $source.Dispose() }
        }
        $command = 'Aggiorna da GitHub.cmd'
        $script = [IO.File]::ReadAllBytes([IO.Path]::Combine($root,$command))
        $entry = $zip.CreateEntry($command)
        $entry.LastWriteTime = [DateTimeOffset]::new(1980, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
        $target = $entry.Open()
        try { $target.Write($script,0,$script.Length) } finally { $target.Dispose() }
    } finally { $zip.Dispose() }

    # Verifica i nomi esatti e i dati decompressi prima di scrivere lo ZIP.
    $buffer.Position = 0
    $zip = [System.IO.Compression.ZipArchive]::new($buffer, 'Read', $true)
    try {
        if ($zip.Entries.Count -ne ($names.Count + 1) -or !$zip.GetEntry($command)) { throw 'Contenuto dello ZIP non valido.' }
        foreach ($name in $names) {
            $entry = $zip.GetEntry($name)
            if ($null -eq $entry) { throw "File assente nello ZIP: $name." }
            $data = $entry.Open()
            try {
                if ((Get-FileHash -InputStream $data -Algorithm SHA256).Hash -ne $binaryHash) {
                    throw "Hash non valido nello ZIP per $name."
                }
            } finally { $data.Dispose() }
        }
    } finally { $zip.Dispose() }

    $buffer.Position = 0
    $zipHash = (Get-FileHash -InputStream $buffer -Algorithm SHA256).Hash
    [void][System.IO.Directory]::CreateDirectory($destination)
    [System.IO.File]::WriteAllBytes($output, $buffer.ToArray())
    if ((Get-FileHash -LiteralPath $output -Algorithm SHA256).Hash -ne $zipHash) {
        throw 'Verifica del pacchetto scritto su disco non riuscita.'
    }
} finally { $buffer.Dispose() }

Write-Output "Version=$version"
Write-Output "SHA256=$zipHash"
Write-Output "Path=$output"
