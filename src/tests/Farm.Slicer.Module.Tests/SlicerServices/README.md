## Slicer Services Test Strategy (archival)

Docker-backed slicer worker tests were moved to the dedicated integration test project to keep the fast-running API test project Docker-free. This folder is retained for historical context. Active Docker-backed tests are now under `src/tests/Farm.Web.IntegrationTests/SlicerServices/`.

### Shared Docker Testing Pattern
Earlier each worker had its own copy of Docker command + polling logic. These were consolidated into:

`Util/DockerTestHelpers.cs` – central helper providing:
- `RunDockerCommandAsync` / `RunDockerComposeCommandAsync`
- Adaptive HTTP health polling: `WaitForServiceAsync`
- Adaptive exec polling (binary existence / readiness): `WaitForExecSuccessAsync`
- Simple health probe: `CheckServiceHealthAsync`

### Per-Worker Tests
Worker-specific / cross-stack behavior has been moved to the dedicated integration test project. See the integration project for all Docker-backed slicer worker tests:

- `src/tests/Farm.Web.IntegrationTests/SlicerServices/PrusaSlicerDockerIntegrationTests.cs`
- `src/tests/Farm.Web.IntegrationTests/SlicerServices/OrcaSlicerDockerIntegrationTests.cs`

Note: The tests were intentionally moved out of `Farm.Web.Api.Tests` to keep the fast-running API test project free of Docker dependencies. Use the integration project when you need to run Docker-backed tests.

Removed / skipped tests: Redundant Prusa-only binary & version tests were removed after consolidation.

### Adding Another Slicer Worker
1. Ensure docker-compose service name, port, and binary path are defined.
2. Add worker-specific tests to a new `XYZSlicerDockerIntegrationTests` file.

### Rationale for Adaptive Polling
Hard-coded long `Task.Delay` sequences caused slow / flaky builds. Adaptive polling:
- Polls quickly (2–3s) until healthy or timeout
- Captures last failure message for diagnostics
- Fails fast when a service will not become ready

### Running Only Non-Docker Tests
By default the API test project no longer includes Docker-backed tests. To exclude Docker tests in other projects you can use a trait exclusion (example):

```bash
dotnet test --filter "Category!=Docker"
```

### Future Improvements
- Parameterize health/startup test across workers
- Add G-code generation smoke test (currently skipped due to runtime cost)
- Extend matrix to cover additional slicer variants or configuration permutations (e.g., GPU-enabled images)

---
Last updated: 2025-09-12
