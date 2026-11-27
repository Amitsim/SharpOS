# Writing Documentation

This guide defines the structure and formatting conventions used across the SharpOS documentation tree so all manuals render consistently under Docsify.

## Page Hierarchy & Sidebar Integration

`index.html` configures Docsify with `loadSidebar: true` and `subMaxLevel: 2`. Because of this:

* Use a single `# Page Title` at the top of every file.
* Use `## Section Headings` for major topics—Docsify automatically expands these under the active link in the left sidebar.
* Use `### Subsection Headings` for details within a topic; they appear in the document body without cluttering the sidebar.
* Keep `_sidebar.md` and `README.md` synchronized whenever adding or renaming a page.

## Standard Reference Blocks

### Ring Operations

When documenting operations in `RingOperation`, include a summary table or block specifying:

* **Opcode:** Enum member name and numeric value from `SharpKernel.Abi.RingOperation`.
* **Arguments (`Arg0`–`Arg5`):** Expected register/SQE field meaning and units.
* **Required Rights:** Capability kind and `HandleRights` bitmask checked by `HandleTable.TryGet`.
* **Returns:** Positive/zero success value or `KernelResult` status codes.

### Binary Structures & ABI Layouts

When documenting `Shared/` or kernel binary structs:

* Specify `[StructLayout(LayoutKind.Sequential)]` size in bytes and alignment assumptions.
* List fields in order with byte offset, C# unmanaged type, and semantics.
* Note any hardware or synchronization invariants (such as seqlock ordering in `SharedSystemInfo` or `PerCpu` assembly stub offsets).

### Locking & Execution Context

Every `SharpKernel` subsystem manual must explicitly state:

* **Execution Context:** Whether functions run in thread context, interrupt context (`IrqDepth > 0`), or early pre-scheduler boot.
* **Locks Acquired:** Which `Locks` global mutexes/spinlocks or per-object locks (`Channel`, `ProcessReference`, `InterruptObject`, `PerCpu.RunQueueLock`) are taken.
* **Lock Ordering:** Any parent-to-child ordering constraints required to prevent deadlocks.

## Terminology & Naming

* Refer to the kernel binary/project as **`SharpKernel`**, the userspace programs and library as **`SharpOS`**, and the shared contract namespace as **`SharpKernel.Abi`**.
* Use exact C# symbol names in backticks (for example, `RingDispatcher.RingDoorbell`, `HandleRights.Transfer`, `MemoryLayout.InfoVa`).