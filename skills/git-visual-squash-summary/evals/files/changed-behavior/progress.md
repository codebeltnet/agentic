# Progress record

Request: squash summary of the full branch `v2.4.0/cleanup` against `main`.

Not finished until every row is read and validate-commit summary accepts the lines; otherwise run the next read.

- Base: `227071a16b6d11fe0a52a51238a27384e952ca60`
- HEAD: `dc58cb67cf2645836f549b258955ed25c4f0ad6d`
- Paths: 7, read 7, outstanding 0

- [x] M config/codecs.json - codecs -> brotli-6, lz4-2
- [x] M src/ArchiveGate.cs - lease check, recently-read blocker removed, partial replica only blocks when the copy is unproven
- [x] M src/BucketPlanner.cs - create condition now `existing is null` only (possible behavior change)
- [x] M src/UploadEndpoint.cs - token check simplified
- [x] M src/WorkerHost.cs - TeardownGrace 400 ms
- [x] A tests/DigestTest.cs - digest tests (known values, missing file)
- [x] D tools/check-digests.sh - removed
