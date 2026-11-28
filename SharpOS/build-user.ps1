param(
    [string]$Out,
    [string]$Config = "Debug",
    [string]$Img = "",
    [string]$Mount = "Z:"
)
$ErrorActionPreference = "Stop"
$root = $PSScriptRoot

if (-not [System.IO.Path]::IsPathRooted($Out)) {
    $Out = Join-Path (Get-Location).Path $Out
}
$Out = [System.IO.Path]::GetFullPath($Out)

function ToWsl([string]$p) { (& wsl wslpath -u ($p -replace '\\','/')).Trim() }

$bflatCmd = Get-Command bflat -ErrorAction SilentlyContinue
if (-not $bflatCmd) { throw "bflat not found on PATH" }
$bflat = $bflatCmd.Source

$bflatDir = Split-Path $bflat
$lld = Join-Path $bflatDir "bin\lld.exe"
if (-not (Test-Path $lld)) { $lld = Join-Path $bflatDir "lld.exe" }
if (-not (Test-Path $lld)) {
    $lldCmd = Get-Command lld -ErrorAction SilentlyContinue
    if ($lldCmd) { $lld = $lldCmd.Source }
}
if (-not $lld -or -not (Test-Path $lld)) { throw "lld.exe not found next to bflat or on PATH" }

$obj = Join-Path $Out "obj"
New-Item -ItemType Directory -Force $Out | Out-Null
New-Item -ItemType Directory -Force $obj | Out-Null

$abiDir = Join-Path (Split-Path $root -Parent) "Shared"
$sharedFiles = @(
    @(Get-ChildItem $abiDir                    -Filter *.cs | ForEach-Object { $_.FullName }) +
    @(Get-ChildItem (Join-Path $root "Shared") -Filter *.cs | ForEach-Object { $_.FullName }) +
    @(Get-ChildItem (Join-Path $root "Lib")    -Filter *.cs | ForEach-Object { $_.FullName })
)

foreach ($dir in Get-ChildItem "$root\Programs" -Directory) {
    $name = $dir.Name.ToLower()
    $csFiles = @(Get-ChildItem $dir.FullName -Filter *.cs -Recurse | ForEach-Object { $_.FullName })
    if ($csFiles.Count -eq 0) { continue }

    $o = Join-Path $obj "$name.o"
    $elf = Join-Path $Out "$name.elf"
    Remove-Item $o, $elf -ErrorAction SilentlyContinue

    Write-Host "bflat: $($dir.Name)" -ForegroundColor Cyan
    $compileArgs = @("build", "-c", "--os:linux", "--arch:x64", "--stdlib:zero", "--no-pie", "-Os", "-o", $o) + $sharedFiles + $csFiles
    & $bflat @compileArgs
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $o)) { throw "bflat failed for $($dir.Name)" }

    Write-Host "link: $name.elf" -ForegroundColor Cyan
    $linkArgs = @(
        "-flavor", "ld",
        "-static",
        "--gc-sections",
        "--image-base=0x8000400000",
        "-z", "max-page-size=4096",
        "-z", "norelro",
        "-z", "noexecstack",
        "--build-id=none",
        "-e", "__managed__Main",
        "-o", $elf,
        $o
    )
    & $lld @linkArgs
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $elf)) { throw "link failed for $name" }
    Write-Host "   ok: pure C# static ET_EXEC" -ForegroundColor Green
}

function Get-FatPartitionOffset([string]$ImagePath) {
    $fs = [System.IO.File]::OpenRead($ImagePath)
    try {
        $hdr = New-Object byte[] 1024
        $read = $fs.Read($hdr, 0, 1024)
        if ($read -lt 512) { return [uint64]0 }

        if ($read -ge 1024 -and [System.Text.Encoding]::ASCII.GetString($hdr, 512, 8) -eq "EFI PART") {
            $entriesLba = [BitConverter]::ToUInt64($hdr, 512 + 72)
            $numEntries = [BitConverter]::ToUInt32($hdr, 512 + 80)
            $entrySize  = [BitConverter]::ToUInt32($hdr, 512 + 84)
            $fs.Position = [int64]($entriesLba * [uint64]512)
            $buf = New-Object byte[] $entrySize
            for ($i = 0; $i -lt $numEntries; $i++) {
                if ($fs.Read($buf, 0, $entrySize) -lt $entrySize) { break }
                if ([BitConverter]::ToUInt64($buf, 0) -ne 0 -or [BitConverter]::ToUInt64($buf, 8) -ne 0) {
                    return [BitConverter]::ToUInt64($buf, 32) * [uint64]512
                }
            }
        }
        if ([System.Text.Encoding]::ASCII.GetString($hdr, 82, 5) -eq "FAT32") { return [uint64]0 }
        if ($hdr[510] -eq 0x55 -and $hdr[511] -eq 0xAA) {
            $lba = [BitConverter]::ToUInt32($hdr, 446 + 8)
            if ($lba -ne 0) { return [uint64]$lba * [uint64]512 }
        }
        return [uint64]0
    }
    finally { $fs.Dispose() }
}

if ($Img -ne "") {
    $Img = [System.IO.Path]::GetFullPath($Img)
    $imgDir = Split-Path $Img -Parent
    New-Item -ItemType Directory -Force $imgDir | Out-Null

    if (-not (Test-Path $Img)) {
        Write-Host "Creating 64MB disk image at $Img..." -ForegroundColor Yellow
        $wslPath = ToWsl $Img
        
        & wsl dd if=/dev/zero of="$wslPath" bs=1M count=64 status=none
        if ($LASTEXITCODE -ne 0) { throw "Failed to create disk image using WSL dd" }

        & wsl mkfs.vfat -F 32 "$wslPath" *> $null
        if ($LASTEXITCODE -ne 0) { throw "Failed to format disk image using WSL mkfs.vfat (ensure dosfstools is installed in WSL)" }

        Write-Host "disk.img created and formatted as FAT32." -ForegroundColor Green
    }

    & wsl which mcopy *> $null
    if ($LASTEXITCODE -ne 0) { throw "mtools is not installed in WSL. Run: wsl sudo apt install -y mtools" }

    $offset = Get-FatPartitionOffset $Img
    $wslImg = ToWsl $Img
    $imgSpec = if ($offset -gt 0) { "${wslImg}@@${offset}" } else { $wslImg }
    $elfs = @(Get-ChildItem $Out -Filter *.elf | ForEach-Object { ToWsl $_.FullName })

    if ($elfs.Count -gt 0) {
        & wsl env MTOOLS_SKIP_CHECK=1 mcopy -o -i $imgSpec @elfs "::"
        if ($LASTEXITCODE -ne 0) { throw "mcopy failed (exit $LASTEXITCODE) writing to $imgSpec" }
        Write-Host "copied $($elfs.Count) files to $Img (offset $offset)"
    }
}

# Build SKRD initrd.bin into SharpKernel's esp\ directory (read by Initrd.Load() before ExitBootServices)
$elfFiles = @(Get-ChildItem $Out -Filter *.elf | Sort-Object Name)
if ($elfFiles.Count -gt 0 -and $elfFiles.Count -le 64) {
    $espDir = if ($Img -ne "") {
        Join-Path (Split-Path ([System.IO.Path]::GetFullPath($Img)) -Parent) "esp"
    } else {
        Join-Path $root "..\SharpKernel\bin\$Config\net10.0\esp"
    }
    New-Item -ItemType Directory -Force $espDir | Out-Null
    $initrdOut = Join-Path $espDir "initrd.bin"

    $count = $elfFiles.Count
    $hdrBytes = 16 + $count * 64
    $totalBytes = $hdrBytes
    foreach ($ef in $elfFiles) { $totalBytes += [int]$ef.Length }

    $buf = New-Object byte[] $totalBytes
    [System.BitConverter]::GetBytes([uint32]0x44524B53).CopyTo($buf, 0)   # "SKRD"
    [System.BitConverter]::GetBytes([uint32]$count).CopyTo($buf, 4)

    $dataOff = $hdrBytes
    for ($i = 0; $i -lt $count; $i++) {
        $ef = $elfFiles[$i]
        $entryOff = 16 + $i * 64
        $nameBytes = [System.Text.Encoding]::ASCII.GetBytes($ef.Name)
        if ($nameBytes.Length -gt 55) { throw "ELF name too long for initrd: $($ef.Name)" }
        [Array]::Copy($nameBytes, 0, $buf, $entryOff, $nameBytes.Length)
        [System.BitConverter]::GetBytes([uint32]$dataOff).CopyTo($buf, $entryOff + 56)
        [System.BitConverter]::GetBytes([uint32]$ef.Length).CopyTo($buf, $entryOff + 60)
        $raw = [System.IO.File]::ReadAllBytes($ef.FullName)
        [Array]::Copy($raw, 0, $buf, $dataOff, $raw.Length)
        $dataOff += $raw.Length
    }
    [System.IO.File]::WriteAllBytes($initrdOut, $buf)
    Write-Host "packed $count files into $initrdOut ($totalBytes bytes)" -ForegroundColor Green
}