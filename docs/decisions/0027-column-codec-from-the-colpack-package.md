# ADR-0027: The column coders and the table batch codec come from the ColPack package

**Status:** Accepted
**Date:** 2026-12-05
**Supersedes:** —

---

## Context

The codec of sealed history (ADR-0020) and of table batches (ADR-0021, #1850) was written in HSM: the integer, double
and string column coders, presence, the raw bits of persisted primitives, the byte sink and reader, the chunk format
exception (`src/database/HSMDatabase.SealedHistory/Format/`), the table batch and its codec, and the column types and
null map bit order of the table block format (`src/api/HSMTableBlocks/`).

The owner extracted that code into his own library, **ColPack** (Apache-2.0, `github.com/lotgon/ColPack`, NuGet package
`ColPack`, netstandard2.0 and net8.0), so that other projects compress tables with it. ColPack's copy was identical to
HSM's except for the namespace and the shims netstandard2.0 needs, and it went further: batch format 2 (string columns,
larger batches) and a file container, which HSM does not use. Two copies of one codec would drift; the owner's rule is
one copy, taken by every project from ColPack.

What HSM stores is compatibility-sensitive: sealed chunks and table batches written by every released server must keep
decoding, and the server must keep writing exactly the bytes its golden sets pin.

## Decision

1. **HSM takes the shared codec from the ColPack package and keeps no copy of it.** From ColPack: `ColPack.Format`
   (`ByteSink`, `ByteReader`, `IntColumn`, `DoubleColumn`, `StringColumn`, `Presence`, `RawBits`, `Crc32C`,
   `ChunkFormatException`/`ChunkFormatError`, `Corrupt`, `PayloadTooLargeException`, and `ZstdFrame` with its results
   `ZstdFrameInfo`, `ZstdFrameHeaderStatus`, `ZstdDecompressResult`, `ZstdDecompressStatus`) and `ColPack.Batches`
   (`TableBatch`, `TableBatchColumn`, `TableBatchHeader`, `TableBatchCodec`, `TableBatchFormatException`/`Error`,
   `TableBatchEncodeStats`, `TableColumnType`, `TableNullMap`).
2. **What is HSM's stays in HSM:** the sealed chunk (`ChunkCodec`: header, checksum, zstd, chunking; `PayloadWriter`,
   `PayloadReader`, `RowValidator`, `RowFidelity`, `HistoryRow`, `ChunkEncodeResult`), the table block format
   (`HSMTableBlocks`), and `HsmTableBatchCodec`, which holds ColPack's batch codec to **format 1**: HSM writes format 1
   by naming it, not by a default of the package, and refuses a stored batch of any other version as
   `UnknownVersion`, before the rest of the header, as its own codec did. Format 2 and its `String` column type are not
   HSM's: the block format and format 1 refuse type 4 where they refuse an unknown type. The check that stored bytes
   are exactly one zstd frame and the decompression into a buffer of the declared length are ColPack's `ZstdFrame`,
   which reports what it found and throws nothing; `ChunkCodec`, `TableBlockReader` and the server's check of a large
   file's pieces (`FilePiece`: zstd's reading of the frame header, the window a piece asks for, the decompression with
   a window limit) keep their own refusals on top of it (which frames they accept, in what order, with which exception,
   error and message), so a chunk, a block or a piece is refused exactly as before.
3. **HSM pins the package version** (`ColPack` 0.1.0 in every project that references it; NuGet resolves the lowest
   version a reference allows, so the build uses exactly that one). **Upgrading it is a deliberate pull request**
   whose guard is HSM's own golden sets: the golden chunks (`Golden/`) and the golden table batches
   (`GoldenTableBatches/`) must decode and must be written byte for byte. A package that writes other bytes for HSM's
   input must have bumped its encoder revision or format version (ADR-0020 point 12); HSM then adds a golden set, it
   never edits one.
4. **The tests of the shared codec live in ColPack.** HSM keeps the tests of what it owns and of how it uses the codec:
   the golden sets, the chunk tests (template strings inside chunks among them) and the format-1 hold of
   `HsmTableBatchCodec`.
5. **The collector package depends on ColPack.** `HSMTableBlocks.dll`, bundled into the HSMDataCollector package,
   now uses ColPack's `TableColumnType`, `TableNullMap` and `ZstdFrame`, so the collector references the `ColPack` package directly,
   as it does the other packages of the bundled assembly; the package lists it for every target framework.

## Consequences

- One copy of the codec; a fix or an improvement made in ColPack reaches HSM with a version bump of the package, after
  the golden sets pass.
- No stored format changes: the same bytes are written and read (the golden sets pass unchanged), and a rollback to a
  previous server is safe.
- The server and the collector build only when the package restores: until `ColPack` 0.1.0 is on nuget.org, a build
  needs a local package source.
- `HSMTableBlocks.TableColumnType` and `HSMTableBlocks.TableNullMap` are gone; the same types (same names, same values,
  same bit order) are in `ColPack.Batches`. A consumer of the collector package that named them directly (they were
  public in the bundled assembly, though not part of the collector's API) changes its `using`. The collector's own
  API is unchanged: `TableColumn` uses the wire type of `HSMSensorDataObjects`.
- Collector users get one more package (Apache-2.0, pure managed, its only dependency the zstd port the collector
  already had).
- A test of a coder's internals (mode choice, tokenizer caps) cannot be written in HSM any more: ColPack keeps those
  internal. HSM's tests read the stored bytes instead (the mode is the first byte of a string column).

## Alternatives Considered

- **Keep HSM's copy next to ColPack's**: two copies drift, against the owner's rule; HSM would gain nothing from
  ColPack's fixes.
- **Reference ColPack as a git submodule or linked source files**: no versioning, and the collector package would
  still need to bundle or depend on something; a package with a pinned version and golden guards is simpler.
- **Let HSM use ColPack's default encoder overload**: works today (format 1 is the default), but a package upgrade
  could change the default silently; naming the format costs one line.

## References

- ADR-0020 (sealed history, versioning point 12), ADR-0021 (table sensors, batches)
- `aicontext/features/storage/sealed-history/feature.md`, `aicontext/features/storage/table-batches/feature.md`,
  `aicontext/features/api/table-block/feature.md`
- ColPack: `github.com/lotgon/ColPack`
