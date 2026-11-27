# Virtual Memory Layout

SharpOS uses 4-level x86-64 paging with a 47-bit lower-half user canonical space (`UserLow .. UserTop`). Kernel identity mappings occupy PML4 slot `0` (supervisor-only), leaving slots `1..511` per process.

## Process Virtual Address Map

```text
0x0000_0000_0000_0000 .. 0x0000_007F_FFFF_FFFF   [PML4 Slot 0] Kernel identity map (Supervisor)

0x0000_0080_0000_0000  UserLow (1 << 39)         [PML4 Slot 1+] ELF PT_LOAD segments
        ...            ImageHigh                 (TlsVa - 0x1000)
                       [Guard Page]              Unmapped (4 KiB)
0x0000_00FF_FEFDE_000  TlsVa                     PT_TLS block (16 pages, RW + NX)
0x0000_00FF_FEFEE_000  TlsTop                    [Guard Page] Unmapped (4 KiB)
0x0000_00FF_FEFEF_000  StackLow                  User stack (16 pages / 64 KiB, RW + NX)
0x0000_00FF_FEFFF_000  StackTop                  (SystemVa - 0x1000)
                       StartBlockVa              StackTop - 8 (holds initial userSp)

0x0000_0100_0000_0000  SystemVa (PML4 Slot 2)    Kernel-mapped shared ABI pages
  +0x0000              StubVa                    Syscall & barrier stubs (RX, 1 page)
  +0x1000              RingVa                    CQ + header (+0x100), SQ (+0x1000) (RW, 2 pages)
  +0x3000              InfoVa                    SharedSystemInfo seqlock page (RO, 1 page)
  +0x1000000           Surfaces.BaseVirtualAddress  Per-slot surfaces (stride 16 MiB)

0x0000_0200_0000_0000  MapRangeStart (1 << 41)   Valid region for RingOperation.MapMemory
        ...
0x0000_8000_0000_0000  MapRangeEnd / UserTop (1 << 47)
```

*(Note: `PageTables.CreateAddressSpace` also stashes the process's PCID in non-present slot `511` of the PML4 when CR4.PCIDE is enabled.)*

## ELF Image, TLS, and Initial Stack

`ElfLoader` enforces strict bounds before starting a process:

* **Loadable segments (`PT_LOAD`):** Must lie within `[ImageLow, ImageHigh)` (`1 << 39` up to `TlsVa - 4096`), must not overlap or share a 4 KiB page, and must obey **W^X** (`(flags & 3) != 3`—no page may be both writable and executable).
* **Thread-Local Storage (`PT_TLS`):** Mapped at `TlsVa` (`16` pages RW + NX) with unmapped 4 KiB guard pages above and below. Uses x86-64 Variant II layout: the thread pointer (`FS_BASE`) sits at `TlsVa + 15 * 4096`, with the first word pointing to itself and initialized TLS data placed immediately below it.
* **Initial Stack (`StackLow .. StackTop`):** Allocated as `16` pages (64 KiB) RW + NX. The top page contains:
  * `StartBlockVa` (`StackTop - 8`): Pointer to `userSp`.
  * `userSp`: `argc`, `argv[0..argc-1]`, `NULL` (`argv` terminator), `NULL` (`envp` empty), and auxiliary vector pairs:
    * `AT_PAGESZ` (`6`) = `4096`
    * `AuxVectorHandles` (`0x100`) = inherited `HandleCount`
    * Terminator (`0`, `0`)
  * `entryRsp` (`userSp - 8`): Zeroed return address slot for entry alignment.

## Dynamic Mapping Range (`MapRangeStart .. MapRangeEnd`)

`RingOperation.MapMemory` accepts only page-aligned virtual addresses where `[va, va + byteLength)` falls entirely inside `[1 << 41, 1 << 47)` and does not collide with existing mappings.

By convention, `SharpOS` libraries and daemons partition this range using powers of two:

| Base Virtual Address | Consumer | Purpose |
| :--- | :--- | :--- |
| `MapRangeStart` (`1 << 41`) | `Nvme`, `Xhcid`, `DevProbe` | Device MMIO BAR0 mapping. |
| `MapRangeStart + (1 << 32)` | `DmaBuffer` | Contiguous DMA buffer allocations (incremented sequentially). |
| `MapRangeStart + (1 << 35)` | `blkd`, `fatd` | Daemon state slabs (4 pages). |
| `MapRangeStart + (1 << 36)` | `BlockClient` | Shared I/O buffer (`DefaultBufferVa`). |
| `MapRangeStart + (1 << 37)` | `FileSystemClient` | Shared FS transfer buffer (`DefaultBufferVa`). |
| `MapRangeStart + (1 << 38)` | `fatd` | Per-client attached shared buffers (`16 MiB` stride per client). |

## Surfaces Window

Graphics surfaces created via `RingOperation.CreateSurface` are automatically mapped into the creator's address space at `SystemVa + 0x1000000 + slot * 0x1000000` (16 MiB virtual stride per handle slot, maximum `4096` pages / 16 MiB pixel buffer).
