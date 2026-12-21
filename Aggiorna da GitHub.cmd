@echo off
setlocal
set "ASM_UPDATE_ROOT=%~dp0"
set "GH_PROMPT_DISABLED=1"
set "GH_NO_UPDATE_NOTIFIER=1"
powershell.exe -NoProfile -NonInteractive -Command ^
  "$ErrorActionPreference='Stop';" ^
  "$root=$env:ASM_UPDATE_ROOT; $repo='Zer0one/ABT-Simulation-Manager'; $name='ABTSimManager-win-x64.zip';" ^
  "$files=@('ABTSimGui.exe','ABTSimHelper.exe');" ^
  "$gh=Join-Path $env:ProgramFiles 'GitHub CLI\gh.exe';" ^
  "if(!(Test-Path -LiteralPath $gh)){ $gh=(Get-Command gh.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source };" ^
  "if(!$gh){throw 'Installa GitHub CLI e avvia gh auth login.'};" ^
  "Write-Host 'Verifica aggiornamenti su GitHub...';" ^
  "$release=(& $gh api --hostname github.com ('repos/'+$repo+'/releases/latest') | ConvertFrom-Json);" ^
  "if($LASTEXITCODE -ne 0){throw 'Controlla gh auth status e accesso alla release privata.'};" ^
  "if($release.tag_name -cnotmatch '^v(\d+\.\d+\.\d+)$'){throw 'Tag non valido.'}; $version=[version]$Matches[1];" ^
  "$asset=@($release.assets | Where-Object name -CEQ $name);" ^
  "if($asset.Count -ne 1 -or $asset[0].digest -notmatch '^sha256:[0-9a-f]{64}$'){throw 'Pacchetto o impronta GitHub assente.'};" ^
  "function Hash-Of($p){" ^
  "  $stream=[IO.File]::OpenRead($p); $sha=[Security.Cryptography.SHA256]::Create();" ^
  "  try{[BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-','')}finally{$sha.Dispose(); $stream.Dispose()}" ^
  "};" ^
  "function Check-Closed { if(Get-Process -Name ABTSimGui,ABTSimHelper -ErrorAction SilentlyContinue){throw 'Ferma le AS, chiudi GUI e Helper e riprova.'} };" ^
  "function Version-Of($path){ [version](([Diagnostics.FileVersionInfo]::GetVersionInfo($path).ProductVersion -split '\+')[0]) };" ^
  "$installed=@(foreach($f in $files){ $p=Join-Path $root $f; if(Test-Path -LiteralPath $p){Version-Of $p} });" ^
  "if(@($installed | Where-Object {$_ -gt $version}).Count){throw 'La versione locale e piu recente. Nessun downgrade.'};" ^
  "if($installed.Count -eq 2 -and $installed[0] -eq $version -and $installed[1] -eq $version -and (Hash-Of (Join-Path $root $files[0])) -eq (Hash-Of (Join-Path $root $files[1]))){Write-Host ('Manager gia aggiornato alla versione '+$version); exit 0};" ^
  "Check-Closed;" ^
  "$tmp=Join-Path $root ('.abt-update-'+[Guid]::NewGuid().ToString('N'));" ^
  "$download=Join-Path ([IO.Path]::GetTempPath()) ('ABTSim-'+[Guid]::NewGuid().ToString('N'));" ^
  "$zip=Join-Path $download $name;" ^
  "[void][IO.Directory]::CreateDirectory($tmp); $keep=$false;" ^
  "try {" ^
  "  [void][IO.Directory]::CreateDirectory($download);" ^
  "  & $gh release download $release.tag_name --repo ('github.com/'+$repo) --pattern $name --dir $download;" ^
  "  if($LASTEXITCODE -ne 0 -or ('sha256:'+(Hash-Of $zip)) -ne $asset[0].digest){throw 'Download non riuscito o impronta ZIP errata.'};" ^
  "  Add-Type -AssemblyName System.IO.Compression.FileSystem;" ^
  "  $archive=[IO.Compression.ZipFile]::OpenRead($zip); $hash=$null;" ^
  "  try {" ^
  "    foreach($f in $files){" ^
  "      $p=Join-Path $tmp $f; $entry=$archive.GetEntry($f);" ^
  "      if(!$entry -or $entry.Length -gt 67108864){throw 'Contenuto ZIP non valido.'};" ^
  "      [IO.Compression.ZipFileExtensions]::ExtractToFile($entry,$p);" ^
  "      $value=(Hash-Of $p);" ^
  "      if((Version-Of $p) -ne $version -or [Diagnostics.FileVersionInfo]::GetVersionInfo($p).ProductName -ne 'ABT Simulation Manager' -or ($hash -and $value -ne $hash)){throw 'Versione, prodotto o coppia di file non valida.'};" ^
  "      $hash=$value;" ^
  "    }" ^
  "  }finally{$archive.Dispose()};" ^
  "  Check-Closed;" ^
  "  $changed=@();" ^
  "  try {" ^
  "    foreach($f in $files){" ^
  "      $dest=Join-Path $root $f; $backup=Join-Path $tmp ($f+'.old');" ^
  "      if([IO.File]::Exists($dest)){[IO.File]::Move($dest,$backup)};" ^
  "      $changed+=$f;" ^
  "      [IO.File]::Move((Join-Path $tmp $f),$dest);" ^
  "    }" ^
  "  }catch{" ^
  "    $keep=$true;" ^
  "    foreach($f in $changed){ $dest=Join-Path $root $f; $backup=Join-Path $tmp ($f+'.old');" ^
  "      if([IO.File]::Exists($dest)){[IO.File]::Move($dest,(Join-Path $tmp $f))};" ^
  "      if([IO.File]::Exists($backup)){[IO.File]::Move($backup,$dest)}" ^
  "    };" ^
  "    $keep=$false; throw;" ^
  "  };" ^
  "  Write-Host ('ABT Simulation Manager aggiornato alla versione '+$version);" ^
  "}finally{" ^
  "  if([IO.Directory]::Exists($download)){[IO.File]::Delete($zip); [IO.Directory]::Delete($download)};" ^
  "  if($keep){Write-Warning ('Conservati i file per il ripristino in '+$tmp)}" ^
  "  else{foreach($leaf in $files+@('ABTSimHelper.exe.old','ABTSimGui.exe.old')){[IO.File]::Delete((Join-Path $tmp $leaf))}; [IO.Directory]::Delete($tmp)}" ^
  "}"
set "rc=%ERRORLEVEL%"
if /i not "%~1"=="--no-pause" pause
exit /b %rc%
