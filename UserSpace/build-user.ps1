param(
    [string]$Out,
    [string]$Config = "Debug",
    [string]$Img = "",
    [string]$Mount = "Z:"
)
$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$opt = if ($Config -eq "Release") { "-O2" } else { "-O0" }

if (-not [System.IO.Path]::IsPathRooted($Out)) {
    $Out = Join-Path (Get-Location).Path $Out
}
$Out = [System.IO.Path]::GetFullPath($Out)

function ToWsl([string]$p) { (& wsl wslpath -u ($p -replace '\\','/')).Trim() }

function Run-Native([scriptblock]$cmd) {
    $old = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        & $cmd 2>&1 | ForEach-Object { Write-Host "   $_" }
        return $LASTEXITCODE
    }
    finally { $ErrorActionPreference = $old }
}

$obj = Join-Path $Out "obj"
New-Item -ItemType Directory -Force $Out | Out-Null
New-Item -ItemType Directory -Force $obj | Out-Null

foreach ($t in @("gcc", "ld")) {
    & wsl which $t *> $null
    if ($LASTEXITCODE -ne 0) { throw "'$t' is missing in WSL. Run: wsl sudo apt update && wsl sudo apt install -y gcc binutils mtools" }
}

$inc = ToWsl "$root\Lib"
$cflags = @("-c", $opt, "-g0", "-ffreestanding", "-fno-builtin", "-nostdlib", "-fPIE",
            "-fno-stack-protector", "-fcf-protection=none", "-fno-asynchronous-unwind-tables",
            "-fno-unwind-tables", "-fno-tree-loop-distribute-patterns", "-mno-red-zone",
            "-Wall", "-Wno-unused-function", "-I", $inc)

foreach ($dir in Get-ChildItem "$root\Programs" -Directory) {
    $name = $dir.Name.ToLower()
    $o = Join-Path $obj "$name.o"
    $elf = Join-Path $Out "$name.elf"
    Remove-Item $o, $elf -ErrorAction SilentlyContinue

    $srcs = @(Get-ChildItem $dir.FullName -Filter *.c -Recurse | ForEach-Object { ToWsl $_.FullName })
    if ($srcs.Count -eq 0) { continue }
    if ($srcs.Count -gt 1) { throw "$($dir.Name): one .c file per program (ulib.h is header-only)" }

    Write-Host "gcc: $($dir.Name)" -ForegroundColor Cyan
    $wo = ToWsl $o; $we = ToWsl $elf
    $rc = Run-Native { & wsl gcc @cflags $srcs[0] -o $wo }
    if ($rc -ne 0 -or -not (Test-Path $o)) { throw "gcc failed for $($dir.Name)" }

    Write-Host "link: $name.elf" -ForegroundColor Cyan
    $rc = Run-Native { & wsl ld -static -nostdlib -Ttext-segment=0x8000400000 -z max-page-size=4096 -z separate-code -z norelro -z noexecstack --build-id=none -e _start -o $we $wo }
    if ($rc -ne 0 -or -not (Test-Path $elf)) { throw "link failed for $name" }

    $info = (& wsl readelf -hlW $we 2>&1) -join "`n"
    if ($info -match "INTERP" -or $info -match "DYNAMIC") { throw "$name.elf is dynamic" }
    if ($info -notmatch "EXEC \(Executable file\)") { throw "$name.elf is not ET_EXEC" }
    Write-Host "   ok: static ET_EXEC" -ForegroundColor Green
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
    if (-not (Test-Path $Img)) {
        Write-Host "Disk image not found at $Img; built .elf files are in $Out" -ForegroundColor Yellow
        exit 0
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