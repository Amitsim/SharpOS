# SharpKernel: NVMe, GPT and FAT32 (step 8, read-only)

This step lets the kernel read the internal NVMe drive: the controller driver, the GPT partition
table, and a FAT32 reader for the EFI System Partition. **It cannot write to the disk.**

> Status: written against the NVMe 1.4 spec and the existing kernel code.

## 1. Files

| File | Goes in | What it does |
|---|---|---|
| `Nvme.cs` | project root | Controller init, admin/I/O queues, Identify, `ReadBytes`. Holds the read-only gate. |
| `Gpt.cs` | project root | Reads the primary GPT header and entry table, prints the partitions. |
| `Fat.cs` | project root | Mounts a FAT32 partition, `Lookup`, `List`, `ReadFile`. Decodes long file names. |
| `NvmeShell.cs` | project root | Shell commands `nvme`, `nvmeread`, `parts`, `fatls`, `fatcat`. |
| `Locks.cs` | `Cpu\` (replaces the old one) | Adds `NvmeMutex()` at page offset `0x180`. |

## 2. Integration (two small edits to `Shell.cs`)

1. Copy the new files in and replace `Cpu\Locks.cs`.
2. In `Shell.Execute`, add one branch before the final `else`:

```csharp
        else if (Eq(cmd, n, "scan")) { Scan(); }
        else if (NvmeShell.Handle(cmd, n)) { }        // <-- new
        else
        {
            Efi.Print("  unknown command (try 'help')\n");
        }
```

3. In the `help` list, add:

```csharp
            Efi.Print("  nvme [n]  init + identify NVMe controller n (default 0)\n");
            Efi.Print("  nvmeread <lba>  hex-dump one block (read-only)\n");
            Efi.Print("  parts     GPT partition list\n");
            Efi.Print("  fatls <part#> [path]   list a FAT32 directory\n");
            Efi.Print("  fatcat <part#> <path>  print the first 8 KiB of a file\n");
```

Nothing changes at boot. The controller is touched only when you type `nvme`.

## 3. Why it cannot hurt your partitions

- **Command whitelist.** `Nvme.Cmd()` is the only code that places a command on a queue. It calls
  `Allowed(qid, opcode)` first and `Sched.Panic`s on anything else:
  - admin queue: Identify (`06`), Set Features (`09`), Create IO CQ (`05`), Create IO SQ (`01`)
  - I/O queue: Read (`02`)
- There is no Write, Write Zeroes, Write Uncorrectable, Dataset Management (TRIM), Flush,
  Format NVM, Sanitize, Firmware Commit or Delete-queue path. Adding one means editing `Allowed()` on purpose.
- Every read goes through one bounce page. Callers never hand the controller a pointer, so a
  bug in the FAT/GPT code cannot make the drive DMA over arbitrary memory.
- `Init()` resets the controller (`CC.EN = 0`, then `1`). That clears queue state only. Stored data is untouched.
  The firmware's own driver is gone after `ExitBootServices`, so nothing else is using the queues.
- BAR0 sizing writes all-ones to the BAR and restores it, exactly as `Xhci.Init` already does on this laptop.
- BitLocker: a BitLocker'd Windows partition will show up in `parts` and read as ciphertext. That is expected.

## 4. Shell commands

```
> nvme            # init controller 0, print model/serial/namespace
> nvmeread 0      # LBA 0: protective MBR, ends with 55 AA
> nvmeread 1      # LBA 1: starts with "EFI PART"
> parts           # GPT list: number, type, size, first LBA, name
> fatls 1         # root of partition 1 (usually the ESP)
> fatls 1 /EFI/Microsoft/Boot
> fatcat 1 /EFI/BOOT/something.txt
```

Partition numbers are GPT slot + 1 as printed by `parts`. Numbers accept decimal or `0x` hex.

If `nvme` reports **0 controllers**, `pci` will show why. Typical causes on a Legion 5:

- BIOS storage mode is RAID/RST (PCI class `01:04`): switch it to **AHCI** (the command prints this hint).
  Do this only if you understand that changing the mode can stop Windows booting unless it is prepared first.
- Intel VMD hides the drive behind a virtual bus. AMD Legion 5 models do not have this.

## 5. API summary

```csharp
Nvme.Init(uint index)                          // false -> Nvme.ErrText(), Nvme.LastStatus
Nvme.ReadBytes(ulong diskOffset, ulong len, byte* dst)   // any alignment, thread context
Nvme.LbaSize, Nvme.NsLbas, Nvme.Model, Nvme.Serial

Gpt.Load()   Gpt.Entry(slot)   Gpt.First(e)   Gpt.Last(e)   Gpt.IsUsed(e)

Fat.Mount(partNo)   Fat.Lookup(char* path, int len, FatEnt* res)
Fat.List(cluster)   Fat.ReadFile(FatEnt* f, byte* dst, uint max, uint* got)
```

`Fat.ReadFile` plus `Fat.Lookup` is all an ELF loader needs, which is the natural next step.

## 6. Testing in QEMU first

Build a throw-away image with a fake GPT and a FAT32 partition (Linux or WSL, `gdisk` and `mtools` installed):

```sh
truncate -s 256M disk.img
sgdisk -n1:2048:+100M -t1:ef00 -c1:"EFI test" -n2:0:0 -c2:"data" disk.img
mformat -F -i disk.img@@1M ::
echo "hello from fat32" > hello.txt
mcopy -i disk.img@@1M hello.txt ::/HELLO.TXT
mmd   -i disk.img@@1M ::/EFI
```

Add to your QEMU command line (`snapshot=on` discards any writes, belt and braces):

```
-drive if=none,id=nvm,file=disk.img,format=raw,snapshot=on -device nvme,drive=nvm,serial=SK0001
```

Expected: `nvme` shows `QEMU NVMe Ctrl`, `parts` lists 2 partitions, `fatls 1` shows `HELLO.TXT` and `EFI`,
`fatcat 1 hello.txt` prints the line. Only then try the Legion.

## 7. How the driver works (for debugging)

1. Find PCI class `01:08:02`, size and map BAR0, read `CAP` (MQES, DSTRD, TO, CSS, MPSMIN).
2. `CC.EN = 0`, wait `CSTS.RDY = 0`. Allocate admin SQ/CQ (64 entries, one page each) from `Pmm`.
3. Program `AQA/ASQ/ACQ`, mask all pin/MSI interrupts (`INTMS`), set `CC = EN | IOSQES 6 | IOCQES 4`
   (64-byte SQEs, 16-byte CQEs, 4 KiB pages), wait `RDY = 1`.
4. Identify Controller (CNS 1), Identify active namespace list (CNS 2, falls back to NSID 1), Identify Namespace (CNS 0).
   LBA size comes from `LBAF[FLBAS]`. Namespaces with per-block metadata are rejected.
5. Set Features (queue count), Create IO CQ (QID 1), Create IO SQ (QID 1).
6. A read is one SQE: opcode `02`, `PRP1` = the bounce page (identity-mapped RAM, so phys = virt),
   `CDW10/11` = starting LBA, `CDW12` = block count - 1. Completion is found by the **phase bit** of the CQ entry.
7. Doorbells are at `0x1000 + (2*qid [+1]) * (4 << CAP.DSTRD)`.

Status codes print as `SCT<<8 | SC` (for example `0x002` = Invalid Field in Command).

### Error codes (`Nvme.Err`)

| Err | Meaning |
|---|---|
| 1 | own page tables not active (booted via Esc shell) |
| 2 | no such controller index |
| 3-6 | BAR problems (I/O BAR, unassigned, odd size, map failed) |
| 7-10 | registers read as all ones, no NVM command set, MPSMIN > 4 KiB, doorbells outside BAR |
| 11, 13, 14 | controller never stopped / never became ready / fatal status |
| 12, 15 | out of pages, queue size limit too small |
| 16-18 | odd LBA size, namespace with metadata, empty namespace |
| 19-22 | not running, **timeout** (driver disables itself until `nvme` is run again), command failed, id mismatch |
| 23, 24 | not initialised, LBA out of range |

## 8. Concurrency rules (add to `KERNEL_CPU_RULES.md`)

- **Section 4 table:** `Nvme` queues, bounce page, counters: `Locks.NvmeMutex()`, threads only.
  `Fat` state has no lock: single caller (the shell thread). Its disk reads are serialised by the NVMe mutex.
- **R5 lock order:** the NVMe mutex is outermost: `Nvme` mutex, then `Paging`, then `Pmm`, then `Heap` as needed.
  (`Nvme.Init` calls `MapMmio` and `Pmm.AllocPage` while holding it.) No code takes the NVMe mutex while holding any of those.
- **R3/R4:** the driver is polled and uses no interrupts. Never call it from an interrupt handler.
- **Section 6 checklist:** the mutex lives in `Locks.cs` slot `0x180`, as required.

## 9. Limitations

- One command in flight, 4 KiB per command, so roughly the speed of a slow SATA drive. Fine for a boot-time FS.
  Next speedups: a PRP list for 128 KiB reads, then several commands in flight, then MSI-X.
- FAT32 only. NTFS and ext4 need their own readers. exFAT and FAT12/16 are reported as "not FAT32".
- Long file names are ASCII only (other characters appear as `?`).
- Only the primary GPT is read. The backup header is not used for recovery.
- Only the first namespace is used. Only the first 8 KiB of a file is shown by `fatcat`.
- If a command times out, the driver disables itself. Run `nvme` again to reset the controller.

## 10. Next steps

1. Build, fix compile errors, run the QEMU recipe.
2. Try `nvme`, `nvmeread 1`, `parts` on the Legion. Compare `parts` against Windows Disk Management.
3. `fatls 1` on the ESP, then read `/EFI/Boot/...` files.
4. Then: a small VFS layer (`Open/Read/Close`) on top of `Fat`, an ELF loader, user mode.
