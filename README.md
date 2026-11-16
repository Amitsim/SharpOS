# SharpKernel

A 64-bit bare-metal x86-64 operating system kernel written in unsafe C# and compiled natively with `bflat` (`--stdlib:zero`). Boots via UEFI into isolated Ring 3 ELF64 processes with capability-based security, asynchronous submission/completion rings, and read-only NVMe storage.

Detailed architecture diagrams and interactive documentation:  
**[https://amitsim.github.io/Portfolio/SharpKernel/](https://amitsim.github.io/Portfolio/SharpKernel/)**

---

## Prerequisites

Before building, verify that these dependencies are installed and available on your system:

1. **.NET 10 SDK**
2. **`bflat`** on your system `PATH` (used by SharpKernel for zero-runtime native compilation)
3. **QEMU x86-64** on your system `PATH` (includes `qemu-system-x86_64.exe` and `edk2-x86_64-code.fd`; default expected location is `C:\Program Files\qemu`)
4. **WSL (Ubuntu / Debian)** with build tools installed (used by the UserSpace build script to cross-compile static ELF64 binaries and manipulate the disk image):

```bash
wsl sudo apt update && wsl sudo apt install -y gcc binutils mtools
```

---

## Building

Build the kernel first, then build the user-space programs so the disk image exists before copying:

```bash
# 1. Build the kernel (creates EFI boot assets and initial disk.img)
dotnet build SharpKernel/SharpKernel.csproj

# 2. Build user-space programs (compiles .c programs in WSL and copies them into disk.img via mtools)
dotnet build UserSpace/UserSpace.csproj
```

* `SharpKernel` compiles the native kernel image and populates `SharpKernel/bin/Debug/net10.0/esp/`.
* `UserSpace` triggers `build-user.ps1`, using WSL `gcc` and `ld` with `-Ttext-segment=0x8000400000 -z max-page-size=4096` to build static `ET_EXEC` binaries (`init.elf`, `child.elf`, `spin.elf`) and injects them into the FAT32 partition of `disk.img` via `mcopy`.

---

Once booted:
* The kernel will locate `init.elf` on the FAT32 partition and start the user-space shell.
* Inside `init.elf`, you can run commands such as `ls`, `cat <file>`, `run <program>`.
* Typing `exit` from `init.elf` drops back to the kernel shell.
