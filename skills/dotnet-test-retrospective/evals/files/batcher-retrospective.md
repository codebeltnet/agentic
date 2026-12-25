# .NET Test Retrospective: Batcher

## Summary

- **Scope:** commit `22bd8c4` compared with its parent `05b5267`
- **Environment:** .NET 10, Windows x64, Release
- **Confirmed:** 1. **Not reproduced:** 0

## Evidence matrix

| Case | Original tests | Regression on original | Regression on corrected | Conclusion |
| --- | --- | --- | --- | --- |
| Batcher loses elements | PASSED (1/1) | FAILED (1/2) | PASSED (2/2) | Confirmed |

## What went wrong?

`Batcher<T>.Next()` re-enumerated the source with `Skip(_read).Take(_size)` for every batch. For a sequence that is consumed by reading, elements were lost: of 0 to 9, the batches contained only 0, 1, 2, 3, 8 and 9.

## Why did the tests pass?

- **Primary gap:** unrepresentative data. The historical test used `Enumerable.Range(0, 10)` and asserted counts.

## Before and after

- **Original (`05b5267`):** `Next_YieldsEveryElementOnce_WhenSourceIsConsumedByReading` failed with `Collections differ`.
- **Corrected (`22bd8c4`):** 2 of 2 passed.

## How was it corrected?

`Batcher<T>` keeps a single `IEnumerator<T>` and implements `IDisposable`.

## Engineering lesson

Test with representative data.

## Reproduce it

- Reduced test: [`BatcherTest.reduced.cs`](../reproductions/BatcherTest.reduced.cs)
- Run `dotnet run --project /tmp/retro/o/test/Acme.Tools.Tests --no-build -- -class Acme.Tools.BatcherTest`
