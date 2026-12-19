---
name: "printfarmer-ios-toolchain"
description: "Diagnose PrintFarmer iOS builds, simulator selection, snapshots, and Xcode-host routing. Use for iOS CI or local simulator failures."
---

## Pinned evidence

- PR, live-sensor, snapshot, catalog and App Store captures require Xcode
  **27.2 (27B52)** and the standard iOS **27.2** runtime
  (`com.apple.CoreSimulator.SimRuntime.iOS-27-2`, build **24B8117**) on macOS
  **27.x**. CI uses the explicit `xcode-27` runner, verifies the Xcode version
  and build, and requires the preinstalled runtime; it never downloads one.
- Identify the runtime by identifier and build, not display version. The image
  also carries `iOS-27-2-iPhone19-4` (24B91016s), an iPhone Duo runtime with
  the same name and version. Xcode 27.3 release candidates, iOS 27.0/27.1,
  Xcode 26.6 and iOS 26.5 are not approved test toolchains.
- Never use `--local-exploratory-udid` for acceptance evidence.
- Distribution is separate: TestFlight, PR and canonical unsigned Release device
  archives use hosted **xcode-27**, Xcode **27.2 (27B52)**, with iPhoneOS SDK
  **27+**. The guard validates the selected SDK and actual app/Scan Widgets
  plist and binary SDKs before export/upload. iOS **17.0** remains supported.
  Qualify without publishing via manual `ios-pr-ci.yml` dispatch; retain
  its source SHA (also the guard revision) and SDK evidence. Canonical CI
  separately records selected-source and workflow-tooling SHAs for historical
  source qualification. See [release eligibility](../../../docs/CI.md#release-eligibility).

## Procedure

1. Route `needs:xcode` work only to a host whose declared capabilities include
   `xcode`; iOS simulator builds require macOS, so do not attempt them on the
   Windows development host. See the [Ralph host rules](../../../.squad/ralph-instructions.md).
2. Record the actual host and toolchain before testing:

   ```bash
   cd mobile
   sw_vers -productVersion
   xcodebuild -version
   ```

   For pinned local test evidence, use macOS 27.x with Xcode 27.2 (27B52).
3. Use the shared resolver rather than a name-only simulator destination:

   ```bash
   ../scripts/ci/resolve-ios-simulator.sh --udid
   xcrun simctl list runtimes -j
   xcrun simctl list devices available -j
   ```

   If no destination resolves, inspect the installed runtime and available
   devices; install iOS 27.2 (24B8117) and create an available matching simulator.
   Device/runtime preferences only order candidates; they cannot approve a
   different build. Do not erase or terminate another user's busy simulator.
   Keep Xcode/simulator work serialized on a host.
4. Keep evidence with the test result: Xcode version, commit SHA, resolver
   output, runtime/device lists, test log, `.xcresult`, `.events.jsonl`, and
   `.timing.json`. Follow [mobile test guidance](../../../mobile/AGENTS.md#simulator-testing).
5. Regenerate snapshot baselines only for an intentional, reviewed visual
   change, using the pinned toolchain and the
   [snapshot policy](../../../mobile/PrintFarmerTests/Views/__Snapshots__/README.md).
   Never re-record to hide runtime drift, a flaky test, or a failing assertion.

## References

- [iOS README and exploratory Xcode workflow](../../../mobile/README.md)
- [CI toolchain and runtime policy](../../../docs/CI.md#ios-toolchain)
- [XCUI retry and timeout policy](../../../mobile/docs/xcui-timeout-diagnosis.md)
