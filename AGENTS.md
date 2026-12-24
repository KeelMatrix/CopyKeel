# CopyKeel development

CopyKeel is a .NET 10 WPF application for manual Original → Backup synchronization. App owns the desktop UI, Core owns session and planning rules, and Infrastructure owns storage, Windows handles, and execution. Tests and benchmarks must use isolated fixtures.

- Build with `dotnet build CopyKeel.slnx`.
- Test with `dotnet test CopyKeel.slnx`.
- Benchmark with `dotnet run -c Release --project tools/CopyKeel.Benchmarks -- --count 10000`.
- Publish with `dotnet publish src/CopyKeel.App -c Release -r win-x64 --self-contained true`.
- Use RTK best-effort for noisy Windows commands. Use installed Caveman skills where relevant.
- Git author and committer name must be KeelMatrix. Retain the configured email. Commit coherent milestones. After completing and validating changes, push the finished commits to origin and verify the remote commit unless the user requests otherwise. Never force-push. Keep remote CI disabled.

## Safety invariants

- Comparison and verification are read-only. Execution writes into the approved backup and optional version directories only.
- Incomplete and inaccessible are explicit states. Only discovered, eligible, selected operations enter an immutable plan. Execution requires explicit approval.
- Pin volume, root, and approved parent identities, including directories created by the plan. Skip reparse points and reject unsafe names and overlapping roots. Treat a changed identity or failed validation as a reason to recompare.
- Stage and verify before installing a file. Keep access to the old backup through the commit boundary. Compare prepared evidence before recovery removes a rollback. Track installation separately from cleanup and never retry an installed copy against its old expectations.
- Keep only configuration and bounded active recovery records between sessions. Recovery reconciles identified artifacts and never resumes a plan. Confirm manual moves, record their intent before changing names, and retire a recovery record only after the files are accounted for.

## Performance

Use streaming directory enumeration, iterative traversal, bounded work, pooled buffers, compact comparison records, and paged/virtualized UI. A count or ETA must never trigger a hidden recursive scan. Measure large-dataset behavior using generated fixtures and report hardware-dependent results with their scope.

Use the controlled copy benchmark with '--real --copy' to profile phase costs. Report worker durations separately from wall time. Never weaken a recovery write, sharing restriction, identity check, or flush to meet a throughput target.
