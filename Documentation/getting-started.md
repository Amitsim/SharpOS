# Getting Started

This page covers the toolchain prerequisites, boot volume layout, QEMU launch configuration, and the `init.elf` shell commands.

---

## Prerequisites

* **bflat** — Ahead-of-time C# compiler used with `--stdlib:zero` to compile `SharpKernel` (UEFI x64 PE/COFF) and `SharpOS/Programs/*` (static x86-64 ELF64 executables).
* **QEMU (`qemu-system-x86_64`)** — Emulates x86-64 hardware with SMP cores, PCI/ECAM, NVMe, and xHCI USB.
* **OVMF** — UEFI firmware (`OVMF_CODE.fd`) required to initialize GOP graphics and load the kernel from a FAT boot volume.

---

## Build Artifacts and Boot Layout

Run your repository build script to compile the kernel and user-space programs. A bootable UEFI volume needs two artifacts:

1. **Kernel EFI binary** — Loaded by UEFI firmware (typically at `\EFI\BOOT\BOOTX64.EFI`).
2. **`\initrd.bin`** — A read-only `SKRD` archive placed in the root of the boot volume, containing the compiled `.elf` binaries.

Every user-space program must be a static little-endian ELF64 `ET_EXEC` binary for `EM_X86_64` with no `PT_DYNAMIC` or `PT_INTERP` segments. At the end of kernel initialization, `InitLauncher` looks for `init.elf` inside `\initrd.bin`. If `\initrd.bin` or `init.elf` is missing, the kernel falls back to its built-in kernel shell.

---

## Booting in QEMU

Launch QEMU with OVMF firmware and a FAT directory or disk image holding the EFI binary and `\initrd.bin`. Adding `+pcid` and `+tsc-deadline` exercises PCID address-space tagging and the tickless TSC-deadline timer, while `qemu-xhci` and `nvme` provide hardware for the Ring 3 drivers:

```bash
qemu-system-x86_64 \
  -machine q35 \
  -cpu qemu64,+pcid,+tsc-deadline \
  -smp 4 \
  -m 512M \
  -drive if=pflash,format=raw,readonly=on,file=/path/to/OVMF_CODE.fd \
  -drive format=raw,file=fat:rw:./esp \
  -device qemu-xhci,id=xhci \
  -device usb-kbd,bus=xhci.0 \
  -drive file=nvme.img,if=none,id=nvm \
  -device nvme,serial=SHARPOS01,drive=nvm
```

Adjust the OVMF path, `./esp` directory, and `nvme.img` path to match your local build output.

### Boot Handoff Prompt

Before leaving UEFI, `SharpKernel` initializes the GOP framebuffer console, physical memory allocator, kernel heap, ACPI tables, PCI bus scan, and `\initrd.bin`, then pauses:

```
Press any key to ExitBootServices (Esc = shell instead)...
```

* Press **Esc** to stay in the pre-exit UEFI diagnostic shell.
* Press **any other key** to exit UEFI boot services, install the GDT/IDT/PIC/PIT, switch to kernel page tables and the boot stack, bring up the Local APIC and secondary CPUs, and spawn `init.elf`.

---

## Using the Init Shell

When `init.elf` starts, it opens an `InputSink` handle and scans up to four PCI xHCI controllers (`0x0C0330`), spawning `xhcid.elf` for USB keyboard input alongside PS/2 i8042 input. It then displays the `# ` prompt.

If you launch a child program with `run`, pressing **Ctrl+C** terminates that focused process. `init.elf` itself is marked trusted (`IsTrusted`), so **Ctrl+C** is passed through as a normal key while you are at the shell prompt.

### General and Initrd Commands

| Command | Description |
| :--- | :--- |
| `help` | Print the built-in command list. |
| `ls [path]` | List files inside `\initrd.bin`. |
| `cat <path>` | Print the contents of a file from `\initrd.bin`. |
| `run <path> [args...]` | Spawn an `.elf` binary from `\initrd.bin` (passing a read-only root directory handle in slot `0` and an input channel in slot `1`) and wait for it to exit. |
| `clear` | Clear the framebuffer console. |
| `selftest` | Run process lifecycle tests: verifies `child.elf` exits with `42`, kills `spin.elf` with `KillProcess`, and checks `PageQuota` bounds. |
| `exit` | Exit `init.elf` and return to the kernel shell. |

### PCI, Block, and Filesystem Commands

| Command | Description |
| :--- | :--- |
| `devs` / `lsdev` | List all PCI endpoint devices with their bus address, class code, vendor/device ID, and state (`free`, `claimed`, `kernel`, or `poisoned`). |
| `devprobe <n>` | Open PCI device index `<n>` and run `devprobe.elf` to inspect BAR addresses, sizes, and MMIO registers. |
| `parts <dev>` | Spawn a temporary `blkd.elf` on PCI device `<dev>` and print GPT partitions `1..16`. |
| `stack <n> <part> [w]` | Launch supervised `blkd.elf` on PCI device `<n>`, open GPT partition `<part>` (`0` selects the whole disk), and mount it with `fatd.elf`. Append `w` to enable writes. |
| `stackdown` | Shut down `fatd.elf` and `blkd.elf`. |
| `blkcat <lba> <cnt>` | Create a read-only slice on the running `blkd.elf` and run `blkcat.elf` to dump blocks and test bounds checking. |
| `blkbench <lba> <cnt>` | Create a read-only slice on the running `blkd.elf` and run `blkbench.elf` (sequential 4 KiB and 32 KiB reads at queue depths 1 and 8). |
| `fs <cmd>` | Connect to the running `fatd.elf` server and run `fstool.elf <cmd>`. Supported subcommands: `ls`, `cat`, `write`, `fill`, `mkdir`, `rm`, `rmdir`, `sync`. |

### Storage Stack Walkthrough

Assuming device `0` is an NVMe drive with a FAT32 partition in GPT slot `1`:

```
# devs
# parts 0
# stack 0 1 w
# fs ls /
# fs write /note.txt hello from sharpos
# fs cat /note.txt
# fs sync
# stackdown
```

While `stack` is active, `init.elf` monitors both `blkd.elf` and `fatd.elf` via `WaitAny` and restarts the stack (up to 3 attempts) if either daemon exits unexpectedly.

---

## Included User-Space Programs

| Binary | Purpose |
| :--- | :--- |
| `init.elf` | Root shell, USB driver launcher, and `blkd` / `fatd` supervisor. |
| `blkd.elf` | NVMe block server supporting MSI-X or polled completions and LBA slices. |
| `fatd.elf` | FAT32 filesystem server supporting LFN names, cluster caching, writes, and `sync`. |
| `xhcid.elf` | USB 3.0 xHCI host controller and HID boot keyboard driver. |
| `fstool.elf` | Client CLI for `fatd.elf` (`ls`, `cat`, `write`, `fill`, `mkdir`, `rm`, `rmdir`, `sync`). |
| `blkcat.elf` | Block slice reader and bounds/rights verification tool. |
| `blkbench.elf` | 128 MiB sequential block read benchmark across 4 KiB / 32 KiB and QD1 / QD8. |
| `devprobe.elf` | PCI BAR and MMIO register inspection tool. |
| `nvmeqd.elf` | Standalone async NVMe queue-depth and MSI-X completion test. |
| `waitany.elf` | Validation suite for `WaitAny` across channels and child processes (`run waitany.elf`). |
| `spike.elf` | Verification test for `bflat --stdlib:zero` language features and 64-slot handle tables (`run spike.elf`). |
| `hello.elf` | Minimal console write and exit test (exits with code `7`). |
| `child.elf` / `spin.elf` | Child process targets used by `selftest`. |

---

Next: [Ring & Syscalls](abi/ring-and-syscalls.md) or [Memory Management](kernel/memory.md).