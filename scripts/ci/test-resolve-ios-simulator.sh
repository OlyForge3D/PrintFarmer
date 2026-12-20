#!/bin/bash
# Deterministic tests for resolve-ios-simulator.sh family and preference rules.

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
readonly SCRIPT_DIR
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
readonly REPO_ROOT
# shellcheck source=scripts/common-utils.sh
source "$REPO_ROOT/scripts/common-utils.sh"

readonly RESOLVER="$SCRIPT_DIR/resolve-ios-simulator.sh"
TEMP_DIR="$(mktemp -d)"
readonly TEMP_DIR
readonly MOCK_BIN="$TEMP_DIR/bin"
readonly FIXTURE_MIXED="$TEMP_DIR/mixed.json"
readonly FIXTURE_IPHONE_ONLY="$TEMP_DIR/iphone-only.json"

cleanup() {
  rm -rf "$TEMP_DIR"
}
trap cleanup EXIT

fail() {
  log_error "$1" >&2
  exit 1
}

assert_env_line() {
  local env_file="$1"
  local expected="$2"
  grep -Fqx "$expected" "$env_file" \
    || fail "Expected '$expected' in $env_file"
}

assert_contains() {
  local value="$1"
  local expected="$2"
  [[ "$value" == *"$expected"* ]] \
    || fail "Expected output to contain '$expected'; got: $value"
}

mkdir -p "$MOCK_BIN"
cat > "$MOCK_BIN/xcrun" <<'MOCK'
#!/bin/bash
set -euo pipefail
if [[ -n "${SIMCTL_CALL_MARKER:-}" ]]; then
  touch "$SIMCTL_CALL_MARKER"
fi
case "$*" in
  "simctl list devices available -j") cat "$SIMCTL_FIXTURE" ;;
  "simctl list runtimes -j") cat "$SIMCTL_RUNTIME_FIXTURE" ;;
  *) echo "Unexpected xcrun arguments: $*" >&2; exit 64 ;;
esac
MOCK
chmod +x "$MOCK_BIN/xcrun"

cat > "$MOCK_BIN/xcodebuild" <<'MOCK'
#!/bin/bash
set -euo pipefail
printf 'Xcode %s\nBuild version %s\n' \
  "${XCODE_VERSION_FIXTURE:-27.2}" \
  "${XCODE_BUILD_FIXTURE:-27B52}"
MOCK
chmod +x "$MOCK_BIN/xcodebuild"

cat > "$MOCK_BIN/sw_vers" <<'MOCK'
#!/bin/bash
set -euo pipefail
[[ "$*" == "-productVersion" ]] || { echo "Unexpected sw_vers arguments: $*" >&2; exit 64; }
if [[ "${MACOS_VERSION_FAIL:-0}" == "1" ]]; then
  echo "sw_vers failed" >&2
  exit 1
fi
printf '%s\n' "${MACOS_VERSION_FIXTURE-27.0.1}"
MOCK
chmod +x "$MOCK_BIN/sw_vers"

export SIMCTL_RUNTIME_FIXTURE="$TEMP_DIR/runtimes.json"
cat > "$SIMCTL_RUNTIME_FIXTURE" <<'JSON'
{
  "runtimes": [
    {"identifier": "com.apple.CoreSimulator.SimRuntime.iOS-27-2", "name": "iOS 27.2", "version": "27.2", "buildversion": "24B8117", "isAvailable": true},
    {"identifier": "com.apple.CoreSimulator.SimRuntime.iOS-27-2-iPhone19-4", "name": "iOS 27.2", "version": "27.2", "buildversion": "24B91016s", "isAvailable": true},
    {"identifier": "com.apple.CoreSimulator.SimRuntime.iOS-26-5", "name": "iOS 26.5", "version": "26.5", "buildversion": "23F77", "isAvailable": true},
    {"identifier": "com.apple.CoreSimulator.SimRuntime.iOS-27-0", "name": "iOS 27.0", "version": "27.0", "buildversion": "24A434", "isAvailable": true}
  ]
}
JSON

cat > "$FIXTURE_MIXED" <<'JSON'
{
  "devices": {
    "com.apple.CoreSimulator.SimRuntime.iOS-27-2": [
      {
        "name": "iPhone 15",
        "udid": "PHONE-15-UDID",
        "isAvailable": true
      },
      {
        "name": "iPhone 17 Pro",
        "udid": "PHONE-17-PRO-UDID",
        "isAvailable": true
      },
      {
        "name": "iPad Pro 13-inch (M5)",
        "udid": "IPAD-PRO-13-UDID",
        "isAvailable": true
      },
      {
        "name": "iPad mini (A17 Pro)",
        "udid": "IPAD-MINI-UDID",
        "isAvailable": true
      }
    ]
  }
}
JSON

cat > "$FIXTURE_IPHONE_ONLY" <<'JSON'
{
  "devices": {
    "com.apple.CoreSimulator.SimRuntime.iOS-27-2": [
      {
        "name": "iPhone 17",
        "udid": "PHONE-ONLY-UDID",
        "isAvailable": true
      }
    ]
  }
}
JSON

test_default_iphone() {
  local github_env="$TEMP_DIR/default.env"
  local output
  output="$(
    env \
      -u IOS_SIMULATOR_DEVICE_FAMILY \
      -u IOS_SIMULATOR_DEVICE_PREFIX \
      -u IOS_SIMULATOR_DEVICE_PREFERENCE \
      -u IOS_SIMULATOR_RUNTIME_PREFERENCE \
      PATH="$MOCK_BIN:$PATH" \
      GITHUB_ENV="$github_env" \
      SIMCTL_FIXTURE="$FIXTURE_MIXED" \
      "$RESOLVER" 2>&1
  )"

  assert_env_line "$github_env" "SIMULATOR_UDID=PHONE-15-UDID"
  assert_env_line "$github_env" "SIMULATOR_NAME=iPhone 15"
  assert_env_line "$github_env" "SIMULATOR_FAMILY=iPhone"
  assert_env_line "$github_env" "SIMULATOR_RUNTIME=iOS 27.2"
  [[ "$(wc -l < "$github_env" | tr -d ' ')" == 4 ]] \
    || fail "CI contract must contain exactly four environment lines"
  assert_contains "$output" "Using iOS simulator: iPhone 15"
}

test_xcode_version_policy() {
  local output
  if output="$(
    env \
      PATH="$MOCK_BIN:$PATH" \
      XCODE_VERSION_FIXTURE="27.0" \
      XCODE_BUILD_FIXTURE="27A266a" \
      SIMCTL_FIXTURE="$FIXTURE_MIXED" \
      "$RESOLVER" 2>&1
  )"; then
    fail "Expected an unsupported Xcode version to fail"
  fi
  assert_contains "$output" "Xcode 27.2 build 27B52 is required to resolve iOS simulator destinations"
  assert_contains "$output" "found 'Xcode 27.0"
}

test_xcode_build_policy() {
  local output
  if output="$(
    env \
      PATH="$MOCK_BIN:$PATH" \
      XCODE_VERSION_FIXTURE="27.2" \
      XCODE_BUILD_FIXTURE="27B52a" \
      SIMCTL_FIXTURE="$FIXTURE_MIXED" \
      "$RESOLVER" 2>&1
  )"; then
    fail "Expected an unsupported Xcode build to fail"
  fi
  assert_contains "$output" "Xcode 27.2 build 27B52 is required"
  assert_contains "$output" "Build version 27B52a"
}

test_toolchain_policy() {
  local marker="$TEMP_DIR/verify.simctl" output version build mode status
  output="$(env PATH="$MOCK_BIN:$PATH" SIMCTL_CALL_MARKER="$marker" \
    "$RESOLVER" --verify-toolchain 2>"$TEMP_DIR/verify.log")"
  [[ -z "$output" && ! -e "$marker" ]] || fail "Toolchain preflight attempted simulator selection"
  assert_contains "$(cat "$TEMP_DIR/verify.log")" "Xcode 27.2 (Build version 27B52)"
  if env PATH="$MOCK_BIN:$PATH" XCODE_BUILD_FIXTURE=27B53 \
    "$RESOLVER" --verify-toolchain 2>"$TEMP_DIR/verify.log"; then
    fail "Toolchain preflight accepted an unapproved build"
  fi
  assert_contains "$(cat "$TEMP_DIR/verify.log")" "Xcode 27.2 build 27B52 is required"


  # Former capture and release toolchains, the image default and the 27.3
  # release candidate are rejected before simulator discovery in every mode.
  while read -r version build; do
    for mode in --udid --verify-toolchain --local-exploratory-udid; do
      rm -f "$marker"
      if output="$(env -u CI -u GITHUB_ACTIONS -u GITHUB_ENV PATH="$MOCK_BIN:$PATH" \
        SIMCTL_CALL_MARKER="$marker" SIMCTL_FIXTURE="$FIXTURE_MIXED" \
        XCODE_VERSION_FIXTURE="$version" XCODE_BUILD_FIXTURE="$build" \
        "$RESOLVER" "$mode" 2>"$TEMP_DIR/verify.log")"; then
        fail "$mode accepted Xcode $version ($build)"
      fi
      [[ -z "$output" && ! -e "$marker" ]] || fail "Rejected Xcode $version reached simulator discovery"
      assert_contains "$(cat "$TEMP_DIR/verify.log")" "Xcode 27.2 build 27B52 is required"
    done
  done <<'CASES'
26.6 17F113
27.1 27A9275
27.3 27C47
CASES

  rm -f "$marker"
  status=0
  env PATH="$MOCK_BIN:$PATH" SIMCTL_CALL_MARKER="$marker" XCODE_VERSION_FIXTURE=26.6 \
    XCODE_BUILD_FIXTURE=17F113 MACOS_VERSION_FIXTURE=26.2 SIMCTL_FIXTURE="$FIXTURE_MIXED" \
    "$RESOLVER" --xcode-26-udid >"$TEMP_DIR/retired.out" 2>"$TEMP_DIR/retired.log" || status=$?
  [[ "$status" == 2 && ! -s "$TEMP_DIR/retired.out" && ! -e "$marker" ]] \
    || fail "Retired --xcode-26-udid mode was not rejected as usage (status $status)"
  assert_contains "$(cat "$TEMP_DIR/retired.log")" "Usage:"
}

test_macos_version_policy() {
  local version mode output github_env marker log_file
  for version in 27.0.1 27.2; do
    output="$(
      env -u GITHUB_ENV -u IOS_SIMULATOR_DEVICE_FAMILY -u IOS_SIMULATOR_DEVICE_PREFIX \
        -u IOS_SIMULATOR_DEVICE_PREFERENCE -u IOS_SIMULATOR_RUNTIME_PREFERENCE \
        PATH="$MOCK_BIN:$PATH" MACOS_VERSION_FIXTURE="$version" \
        SIMCTL_FIXTURE="$FIXTURE_MIXED" "$RESOLVER" --udid 2>"$TEMP_DIR/macos-supported.log"
    )"
    [[ "$output" == PHONE-15-UDID ]] || fail "Supported macOS $version selected '$output'"
  done

  for version in 25.7 26.0 26.1 26.6.2 28.0; do
    for mode in local ci; do
      github_env="$TEMP_DIR/macos-$version-$mode.env"
      marker="$TEMP_DIR/macos-$version-$mode.simctl"
      log_file="$TEMP_DIR/macos-$version-$mode.log"
      printf '%s\n' "EXISTING=value" > "$github_env"
      if [[ "$mode" == local ]]; then
        if output="$(
          env PATH="$MOCK_BIN:$PATH" MACOS_VERSION_FIXTURE="$version" \
            SIMCTL_FIXTURE="$FIXTURE_MIXED" SIMCTL_CALL_MARKER="$marker" \
            GITHUB_ENV="$github_env" "$RESOLVER" --udid 2>"$log_file"
        )"; then
          fail "Expected macOS $version to fail in local mode"
        fi
      else
        if output="$(
          env PATH="$MOCK_BIN:$PATH" MACOS_VERSION_FIXTURE="$version" \
            SIMCTL_FIXTURE="$FIXTURE_MIXED" SIMCTL_CALL_MARKER="$marker" \
            GITHUB_ENV="$github_env" "$RESOLVER" 2>"$log_file"
        )"; then
          fail "Expected macOS $version to fail in CI mode"
        fi
      fi
      [[ -z "$output" ]] || fail "Rejected macOS emitted stdout: $output"
      [[ ! -e "$marker" ]] || fail "Rejected macOS called xcrun"
      [[ "$(cat "$github_env")" == "EXISTING=value" ]] || fail "Rejected macOS modified CI environment"
      assert_contains "$(cat "$log_file")" "not supported on macOS $version"
      assert_contains "$(cat "$log_file")" "requires macOS 27.x"
    done
  done

  for version in malformed empty failed; do
    marker="$TEMP_DIR/macos-$version.simctl"
    github_env="$TEMP_DIR/macos-$version.env"
    printf '%s\n' "EXISTING=value" > "$github_env"
    case "$version" in
      malformed) export MACOS_VERSION_FIXTURE="27beta" MACOS_VERSION_FAIL=0 ;;
      empty) export MACOS_VERSION_FIXTURE="" MACOS_VERSION_FAIL=0 ;;
      failed) export MACOS_VERSION_FIXTURE="26.6" MACOS_VERSION_FAIL=1 ;;
    esac
    if output="$(
      env PATH="$MOCK_BIN:$PATH" SIMCTL_FIXTURE="$FIXTURE_MIXED" \
        SIMCTL_CALL_MARKER="$marker" GITHUB_ENV="$github_env" \
        "$RESOLVER" --udid 2>"$TEMP_DIR/macos-$version.log"
    )"; then
      fail "Expected $version macOS detection to fail"
    fi
    [[ -z "$output" ]] || fail "Invalid macOS detection emitted stdout: $output"
    [[ ! -e "$marker" ]] || fail "Invalid macOS detection called xcrun"
    [[ "$(cat "$github_env")" == "EXISTING=value" ]] || fail "Invalid macOS detection modified CI environment"
    assert_contains "$(cat "$TEMP_DIR/macos-$version.log")" "cannot check Xcode 27.2 compatibility"
  done
  unset MACOS_VERSION_FIXTURE MACOS_VERSION_FAIL
}

test_app_store_caller_reports_unsupported_host() {
  local output version build host expected
  local marker="$TEMP_DIR/app-store.simctl"
  while IFS='|' read -r version build host expected; do
    rm -f "$marker"
    if output="$(
      env -u APP_STORE_IPHONE_SIMULATOR -u APP_STORE_IPAD_SIMULATOR \
        XCODE_VERSION_FIXTURE="$version" XCODE_BUILD_FIXTURE="$build" \
        PATH="$MOCK_BIN:$PATH" MACOS_VERSION_FIXTURE="$host" \
        SIMCTL_FIXTURE="$FIXTURE_MIXED" SIMCTL_CALL_MARKER="$marker" \
        python3 -B "$REPO_ROOT/mobile/scripts/app-store-screenshots.py" \
        2>"$TEMP_DIR/app-store.log"
    )"; then
      fail "Expected App Store capture to reject Xcode $version on macOS $host"
    fi
    [[ -z "$output" ]] || fail "App Store rejection emitted stdout: $output"
    [[ ! -e "$marker" ]] || fail "App Store capture called xcrun on the unsupported host"
    assert_contains "$(cat "$TEMP_DIR/app-store.log")" "$expected"
  done <<'CASES'
26.6|17F113|26.2|Xcode 27.2 build 27B52 is required
27.2|27B52|26.6|not supported on macOS 26.6
CASES
}

test_app_store_requires_exact_display_class() {
  # Resolution only, no capture: the exact iPhone 17 Pro Max and iPad Pro
  # 13-inch (M5) types on the approved runtime, never a smaller substitute.
  local case output
  python3 - "$TEMP_DIR" <<'FIXTURES'
import json
import pathlib
import sys

root = pathlib.Path(sys.argv[1])
stable = 'com.apple.CoreSimulator.SimRuntime.iOS-27-2'


def device(name, udid, kind):
    return {'name': name, 'udid': udid, 'isAvailable': True,
            'deviceTypeIdentifier': f'com.apple.CoreSimulator.SimDeviceType.{kind}'}


phone = device('iPhone 17 Pro Max', 'STORE-PHONE', 'iPhone-17-Pro-Max')
tablet = device('iPad Pro 13-inch (M5)', 'STORE-IPAD', 'iPad-Pro-13-inch-M5-12GB')
smaller = device('iPhone 17', 'SMALLER', 'iPhone-17')
cases = {
    'exact': {stable: [smaller, phone, tablet]},
    'smaller-only': {stable: [smaller, tablet]},
    'legacy-runtime': {'com.apple.CoreSimulator.SimRuntime.iOS-26-5': [phone], stable: [tablet]},
    'variant-runtime': {stable + '-iPhone19-4': [phone], stable: [tablet]},
    'wrong-type': {stable: [device('iPhone 17 Pro Max', 'MISLABELED', 'iPhone-17'), tablet]},
}
for name, devices in cases.items():
    (root / f'store-{name}.json').write_text(json.dumps({'devices': devices}))
FIXTURES

  for case in exact smaller-only legacy-runtime variant-runtime wrong-type; do
    output="$(
      env -u GITHUB_ENV -u APP_STORE_IPHONE_SIMULATOR -u APP_STORE_IPAD_SIMULATOR \
        PATH="$MOCK_BIN:$PATH" SIMCTL_FIXTURE="$TEMP_DIR/store-$case.json" \
        APP_STORE_SCRIPT="$REPO_ROOT/mobile/scripts/app-store-screenshots.py" \
        python3 -B - 2>"$TEMP_DIR/store-$case.log" <<'RESOLVE'
import importlib.util
import os
import subprocess

spec = importlib.util.spec_from_file_location('store', os.environ['APP_STORE_SCRIPT'])
store = importlib.util.module_from_spec(spec)
spec.loader.exec_module(store)
try:
    print(store.resolve('iPhone')['udid'], store.resolve('iPad')['udid'])
except RuntimeError as error:
    print(f'REJECTED: {error}')
except subprocess.CalledProcessError as error:
    print(f'REJECTED: resolver exit {error.returncode}')
RESOLVE
    )"
    if [[ "$case" == exact ]]; then
      [[ "$output" == "STORE-PHONE STORE-IPAD" ]] || fail "Exact store classes resolved '$output'"
    elif [[ "$case" == wrong-type ]]; then
      [[ "$output" == *"required display class"* ]] || fail "Mislabeled store device accepted: $output"
    else
      [[ "$output" == REJECTED:* ]] || fail "Store capture accepted $case: $output"
    fi
  done
  assert_contains "$(cat "$TEMP_DIR/store-smaller-only.log")" "No available iPhone simulator found"
  assert_contains "$(cat "$TEMP_DIR/store-legacy-runtime.log")" "Approved runtime: iOS 27.2 (24B8117"
  assert_contains "$(cat "$TEMP_DIR/store-variant-runtime.log")" "Approved runtime: iOS 27.2 (24B8117"
}

test_explicit_ipad_with_quoted_names() {
  local github_env="$TEMP_DIR/ipad.env"
  local output
  output="$(
    env \
      PATH="$MOCK_BIN:$PATH" \
      GITHUB_ENV="$github_env" \
      SIMCTL_FIXTURE="$FIXTURE_MIXED" \
      IOS_SIMULATOR_DEVICE_FAMILY="iPad" \
      IOS_SIMULATOR_DEVICE_PREFIX="iPad Pro " \
      IOS_SIMULATOR_DEVICE_PREFERENCE="iPad Pro 13-inch (M5),iPad Pro 11-inch (M5)" \
      IOS_SIMULATOR_RUNTIME_PREFERENCE="iOS 27.2" \
      "$RESOLVER" 2>&1
  )"

  assert_env_line "$github_env" "SIMULATOR_UDID=IPAD-PRO-13-UDID"
  assert_env_line "$github_env" "SIMULATOR_NAME=iPad Pro 13-inch (M5)"
  assert_env_line "$github_env" "SIMULATOR_FAMILY=iPad"
  assert_contains "$output" "Using iOS simulator: iPad Pro 13-inch (M5)"
}

test_no_matching_family() {
  local github_env="$TEMP_DIR/no-match.env"
  local output
  if output="$(
    env \
      PATH="$MOCK_BIN:$PATH" \
      GITHUB_ENV="$github_env" \
      SIMCTL_FIXTURE="$FIXTURE_IPHONE_ONLY" \
      IOS_SIMULATOR_DEVICE_FAMILY="iPad" \
      IOS_SIMULATOR_RUNTIME_PREFERENCE="iOS 27.2" \
      "$RESOLVER" 2>&1
  )"; then
    fail "Expected iPad resolution to reject an iPhone-only fixture"
  fi
  assert_contains "$output" "No available iPad simulator found on an approved runtime."
}

test_invalid_family_and_prefix() {
  local github_env="$TEMP_DIR/invalid.env"
  local output
  if output="$(
    env \
      PATH="$MOCK_BIN:$PATH" \
      GITHUB_ENV="$github_env" \
      SIMCTL_FIXTURE="$FIXTURE_MIXED" \
      IOS_SIMULATOR_DEVICE_FAMILY="AppleTV" \
      "$RESOLVER" 2>&1
  )"; then
    fail "Expected invalid simulator family to fail"
  fi
  assert_contains "$output" "must be iPhone or iPad"

  if output="$(
    env \
      PATH="$MOCK_BIN:$PATH" \
      GITHUB_ENV="$github_env" \
      SIMCTL_FIXTURE="$FIXTURE_MIXED" \
      IOS_SIMULATOR_DEVICE_FAMILY="iPad" \
      IOS_SIMULATOR_DEVICE_PREFIX="iPhone " \
      "$RESOLVER" 2>&1
  )"; then
    fail "Expected wrong-family device prefix to fail"
  fi
  assert_contains "$output" "does not match family 'iPad'"
}

test_runtime_policy() {
  # Clone the same device names onto every other runtime: none may be chosen,
  # including the iPhone19-4 variant that shares the iOS 27.2 name and version.
  python3 - "$TEMP_DIR" "$FIXTURE_MIXED" "$SIMCTL_RUNTIME_FIXTURE" <<'PY'
import copy
import json
import pathlib
import sys

root = pathlib.Path(sys.argv[1])
base = json.loads(pathlib.Path(sys.argv[2]).read_text())
runtimes = json.loads(pathlib.Path(sys.argv[3]).read_text())
stable = 'com.apple.CoreSimulator.SimRuntime.iOS-27-2'
variant = stable + '-iPhone19-4'
legacy = 'com.apple.CoreSimulator.SimRuntime.iOS-26-5'
beta = 'com.apple.CoreSimulator.SimRuntime.iOS-27-0'


def runtime(metadata, identifier):
    return next(item for item in metadata['runtimes'] if item['identifier'] == identifier)


for case in ['mixed', 'variant-only', 'variant-approved-build', 'legacy-only', 'beta-only',
             'unavailable', 'unknown-availability', 'runtime-unavailable', 'runtime-missing',
             'same-version-beta', 'variant-build', 'wrong-version', 'fallback', 'ipad-fallback']:
    data = copy.deepcopy(base)
    metadata = copy.deepcopy(runtimes)
    for other, tag in ((variant, 'VARIANT-'), (legacy, 'LEGACY-'), (beta, 'BETA-')):
        data['devices'][other] = [dict(device, udid=tag + device['udid'])
                                  for device in base['devices'][stable]]
    if case in ['variant-only', 'variant-approved-build', 'legacy-only', 'beta-only']:
        del data['devices'][stable]
        kept = {'variant-only': variant, 'variant-approved-build': variant,
                'legacy-only': legacy, 'beta-only': beta}[case]
        metadata['runtimes'] = [runtime(metadata, kept)]
        if case == 'variant-approved-build':
            metadata['runtimes'][0]['buildversion'] = '24B8117'
    elif case in ['unavailable', 'unknown-availability']:
        for device in data['devices'][stable]:
            device['isAvailable'] = False if case == 'unavailable' else None
    elif case == 'runtime-unavailable':
        runtime(metadata, stable)['isAvailable'] = False
    elif case == 'runtime-missing':
        metadata['runtimes'].remove(runtime(metadata, stable))
    elif case == 'same-version-beta':
        runtime(metadata, stable)['buildversion'] = '24B5043g'
    elif case == 'variant-build':
        runtime(metadata, stable)['buildversion'] = '24B91016s'
    elif case == 'wrong-version':
        runtime(metadata, stable)['version'] = '27.1'
    elif case in ['fallback', 'ipad-fallback']:
        family = 'iPad' if case == 'ipad-fallback' else 'iPhone'
        data['devices'][stable] = [
            {'name': f'{family} 13', 'udid': 'OLDER-MODEL', 'isAvailable': True},
            {'name': f'{family} 14', 'udid': 'FALLBACK-MODEL', 'isAvailable': True},
        ]
    (root / f'{case}-devices.json').write_text(json.dumps(data))
    (root / f'{case}-runtimes.json').write_text(json.dumps(metadata))
PY

  local case preference output github_env family
  for case in mixed fallback ipad-fallback; do
    family="iPhone"
    [[ "$case" != "ipad-fallback" ]] || family="iPad"
    # An unapproved preference exercises the preferred-device fallback too.
    for preference in "iOS 27.2" "iOS 26.5"; do
      github_env="$TEMP_DIR/$case-$preference.env"
      output="$(
        env -u IOS_SIMULATOR_DEVICE_PREFIX -u IOS_SIMULATOR_DEVICE_PREFERENCE \
          PATH="$MOCK_BIN:$PATH" GITHUB_ENV="$github_env" \
          SIMCTL_FIXTURE="$TEMP_DIR/$case-devices.json" \
          SIMCTL_RUNTIME_FIXTURE="$TEMP_DIR/$case-runtimes.json" \
          IOS_SIMULATOR_DEVICE_FAMILY="$family" \
          IOS_SIMULATOR_RUNTIME_PREFERENCE="$preference" \
          "$RESOLVER" --udid 2>"$TEMP_DIR/selection.log"
      )"
      if [[ "$case" == mixed ]]; then
        [[ "$output" == PHONE-15-UDID ]] || fail "Mixed runtimes selected '$output'"
      else
        [[ "$output" == FALLBACK-MODEL ]] || fail "Fallback selected '$output'"
      fi
      assert_env_line "$github_env" "SIMULATOR_RUNTIME=iOS 27.2"
      assert_env_line "$github_env" "SIMULATOR_FAMILY=$family"
      assert_contains "$(cat "$TEMP_DIR/selection.log")" "iOS 27.2, 24B8117"
    done
  done

  for case in variant-only variant-approved-build legacy-only beta-only unavailable \
    unknown-availability runtime-unavailable runtime-missing same-version-beta \
    variant-build wrong-version; do
    for preference in "iOS 27.2" "iOS 26.5"; do
      github_env="$TEMP_DIR/$case-$preference.env"
      printf '%s\n' "EXISTING=value" > "$github_env"
      if output="$(
        env -u IOS_SIMULATOR_DEVICE_PREFIX -u IOS_SIMULATOR_DEVICE_PREFERENCE \
          PATH="$MOCK_BIN:$PATH" GITHUB_ENV="$github_env" \
          SIMCTL_FIXTURE="$TEMP_DIR/$case-devices.json" \
          SIMCTL_RUNTIME_FIXTURE="$TEMP_DIR/$case-runtimes.json" \
          IOS_SIMULATOR_DEVICE_FAMILY="iPhone" \
          IOS_SIMULATOR_RUNTIME_PREFERENCE="$preference" \
          RESOLVER="$RESOLVER" \
          bash -c 'udid="$("$RESOLVER" --udid)" || exit; echo "TESTS-LAUNCHED:$udid"' \
          2>"$TEMP_DIR/rejection.log"
      )"; then
        fail "Expected $case ($preference) to fail before tests"
      fi
      [[ -z "$output" ]] || fail "Failure emitted a destination or launched tests: $output"
      [[ "$(cat "$github_env")" == "EXISTING=value" ]] || fail "Failure modified CI environment"
      assert_contains "$(cat "$TEMP_DIR/rejection.log")" \
        "Approved runtime: iOS 27.2 (24B8117, com.apple.CoreSimulator.SimRuntime.iOS-27-2)"
      assert_contains "$(cat "$TEMP_DIR/rejection.log")" "Xcode Settings > Components"
    done
  done

  # No GitHub Actions state, stdout is one UDID; diagnostics stay on stderr.
  output="$(
    env -u GITHUB_ENV -u IOS_SIMULATOR_DEVICE_PREFIX -u IOS_SIMULATOR_DEVICE_PREFERENCE \
      -u IOS_SIMULATOR_RUNTIME_PREFERENCE -u IOS_SIMULATOR_DEVICE_FAMILY \
      PATH="$MOCK_BIN:$PATH" SIMCTL_FIXTURE="$TEMP_DIR/mixed-devices.json" \
      "$RESOLVER" --udid 2>"$TEMP_DIR/local.log"
  )"
  [[ "$output" == PHONE-15-UDID ]] || fail "Local destination polluted: $output"
  assert_contains "$(cat "$TEMP_DIR/local.log")" "24B8117"
}

test_hosted_inventory_selection() {
  # Mirrors the xcode-27 image inventory (job 153471466188): preinstalled 27.2
  # devices, the iPhone Duo variant, and an iPhone 15 created on legacy 26.5.
  cat > "$TEMP_DIR/hosted-devices.json" <<'JSON'
{
  "devices": {
    "com.apple.CoreSimulator.SimRuntime.iOS-26-5": [
      {"name": "iPhone 15", "udid": "LEGACY-IPHONE-15", "isAvailable": true}
    ],
    "com.apple.CoreSimulator.SimRuntime.iOS-27-2-iPhone19-4": [
      {"name": "iPhone Duo", "udid": "VARIANT-DUO", "isAvailable": true}
    ],
    "com.apple.CoreSimulator.SimRuntime.iOS-27-0": [
      {"name": "iPhone 17", "udid": "BETA-IPHONE-17", "isAvailable": true},
      {"name": "iPad Pro 13-inch (M5)", "udid": "BETA-IPAD", "isAvailable": true}
    ],
    "com.apple.CoreSimulator.SimRuntime.iOS-27-2": [
      {"name": "iPhone 18 Pro Max", "udid": "STABLE-18-PRO-MAX", "isAvailable": true},
      {"name": "iPhone 17e", "udid": "STABLE-17E", "isAvailable": true},
      {"name": "iPhone Air", "udid": "STABLE-AIR", "isAvailable": true},
      {"name": "iPhone 17", "udid": "STABLE-IPHONE-17", "isAvailable": true},
      {"name": "iPad Pro 13-inch (M5)", "udid": "STABLE-IPAD-PRO-13", "isAvailable": true},
      {"name": "iPad Pro 11-inch (M5)", "udid": "STABLE-IPAD-PRO-11", "isAvailable": true},
      {"name": "iPad mini (A20 Pro)", "udid": "STABLE-IPAD-MINI", "isAvailable": true}
    ]
  }
}
JSON
  local family expected output
  for family in iPhone iPad; do
    expected=STABLE-IPHONE-17
    [[ "$family" == iPhone ]] || expected=STABLE-IPAD-PRO-13
    output="$(
      env -u GITHUB_ENV -u IOS_SIMULATOR_DEVICE_PREFIX -u IOS_SIMULATOR_DEVICE_PREFERENCE \
        -u IOS_SIMULATOR_RUNTIME_PREFERENCE PATH="$MOCK_BIN:$PATH" \
        IOS_SIMULATOR_DEVICE_FAMILY="$family" SIMCTL_FIXTURE="$TEMP_DIR/hosted-devices.json" \
        "$RESOLVER" --udid 2>"$TEMP_DIR/hosted.log"
    )"
    [[ "$output" == "$expected" ]] || fail "Hosted $family inventory selected '$output'"
    assert_contains "$(cat "$TEMP_DIR/hosted.log")" "(iOS 27.2, 24B8117; $family)"
  done
}

test_local_exploratory_policy() {
  local output marker log_file indicator value version build host
  log_file="$TEMP_DIR/exploratory.log"
  output="$(
    env -u CI -u GITHUB_ACTIONS -u GITHUB_ENV -u IOS_SIMULATOR_DEVICE_FAMILY \
      -u IOS_SIMULATOR_DEVICE_PREFIX -u IOS_SIMULATOR_DEVICE_PREFERENCE \
      -u IOS_SIMULATOR_RUNTIME_PREFERENCE \
      PATH="$MOCK_BIN:$PATH" XCODE_VERSION_FIXTURE="27.2" \
      XCODE_BUILD_FIXTURE="27B52" MACOS_VERSION_FIXTURE="27.2" \
      SIMCTL_FIXTURE="$FIXTURE_MIXED" "$RESOLVER" --local-exploratory-udid \
      2>"$log_file"
  )"
  [[ "$output" == PHONE-15-UDID ]] || fail "Exploratory destination polluted: $output"
  assert_contains "$(cat "$log_file")" "LOCAL EXPLORATORY ONLY"
  assert_contains "$(cat "$log_file")" "not pinned CI, release, or snapshot-acceptance evidence"
  assert_contains "$(cat "$log_file")" "iOS 27.2, 24B8117"

  for indicator in CI GITHUB_ACTIONS GITHUB_ENV; do
    marker="$TEMP_DIR/exploratory-$indicator.simctl"
    value=true
    if [[ "$indicator" == GITHUB_ENV ]]; then
      value="$TEMP_DIR/exploratory-github.env"
      printf '%s\n' "EXISTING=value" > "$value"
    fi
    if output="$(
      env -u CI -u GITHUB_ACTIONS -u GITHUB_ENV \
        PATH="$MOCK_BIN:$PATH" XCODE_VERSION_FIXTURE="27.2" \
        XCODE_BUILD_FIXTURE="27B52" MACOS_VERSION_FIXTURE="27.2" \
        SIMCTL_FIXTURE="$FIXTURE_MIXED" SIMCTL_CALL_MARKER="$marker" \
        "$indicator=$value" "$RESOLVER" --local-exploratory-udid 2>"$log_file"
    )"; then
      fail "Exploratory mode accepted $indicator"
    fi
    [[ -z "$output" && ! -e "$marker" ]] || fail "CI rejection selected a simulator"
    assert_contains "$(cat "$log_file")" "cannot be used in CI or with GITHUB_ENV"
    if [[ "$indicator" == GITHUB_ENV ]]; then
      [[ "$(cat "$value")" == "EXISTING=value" ]] || fail "Exploratory mode modified GITHUB_ENV"
    fi
  done

  while read -r version build host; do
    marker="$TEMP_DIR/exploratory-$version-$build-$host.simctl"
    if output="$(
      env -u CI -u GITHUB_ACTIONS -u GITHUB_ENV \
        PATH="$MOCK_BIN:$PATH" XCODE_VERSION_FIXTURE="$version" \
        XCODE_BUILD_FIXTURE="$build" MACOS_VERSION_FIXTURE="$host" \
        SIMCTL_FIXTURE="$FIXTURE_MIXED" SIMCTL_CALL_MARKER="$marker" \
        "$RESOLVER" --local-exploratory-udid 2>"$log_file"
    )"; then
      fail "Exploratory mode accepted Xcode $version ($build) on macOS $host"
    fi
    [[ -z "$output" && ! -e "$marker" ]] || fail "Unapproved host selected a simulator"
    if [[ "$version" != 27.2 || "$build" != 27B52 ]]; then
      assert_contains "$(cat "$log_file")" "Xcode 27.2 build 27B52 is required"
    else
      assert_contains "$(cat "$log_file")" "requires macOS 27.x"
    fi
  done <<'CASES'
27.0 27A266a 27.2
27.2 27B53 27.2
27.2 27B52 26.6
27.2 27B52 28.0
CASES

  if output="$(
    env -u CI -u GITHUB_ACTIONS -u GITHUB_ENV \
      PATH="$MOCK_BIN:$PATH" XCODE_VERSION_FIXTURE="27.2" \
      XCODE_BUILD_FIXTURE="27B52" MACOS_VERSION_FIXTURE="27.2" \
      SIMCTL_FIXTURE="$TEMP_DIR/same-version-beta-devices.json" \
      SIMCTL_RUNTIME_FIXTURE="$TEMP_DIR/same-version-beta-runtimes.json" \
      "$RESOLVER" --local-exploratory-udid 2>"$log_file"
  )"; then
    fail "Exploratory mode accepted an unapproved runtime build"
  fi
  [[ -z "$output" ]] || fail "Unapproved exploratory runtime emitted a destination"
  assert_contains "$(cat "$log_file")" "Approved runtime: iOS 27.2 (24B8117"
}

test_shared_workflow_policy() {
  python3 - "$REPO_ROOT" <<'PY'
import pathlib
import re
import sys

root = pathlib.Path(sys.argv[1])
retired = ('--local-exploratory-udid', '--xcode-26-udid', '-downloadPlatform', '23F77',
           'iOS-26-5', 'iOS 26.5', 'Xcode_26', 'macos-26')
for workflow in (root / '.github/workflows').glob('*.y*ml'):
    text = workflow.read_text()
    for token in retired:
        assert token not in text, (workflow.name, token)

simulator_jobs = {'ios-pr-ci': 2, 'ios-live-sensor-e2e': 1, 'ios-ui-coverage': 1}
for name, count in simulator_jobs.items():
    text = (root / f'.github/workflows/{name}.yml').read_text()
    if name == 'ios-pr-ci':
        text = text.split('  test:\n', 1)[1]
    assert len(re.findall(r'^    runs-on: xcode-27$', text, re.MULTILINE)) == count, name
    assert text.count('sudo xcode-select -s /Applications/Xcode_27.2.app/Contents/Developer') == count, name
    assert text.count('scripts/ci/resolve-ios-simulator.sh --verify-toolchain') == count, name
    assert text.count('SimRuntime.iOS-27-2"') + text.count('SimRuntime.iOS-27-2\n') == count, name
    assert text.count(
        'select(.identifier == $') == count, name
    assert text.count('.version == "27.2" and .buildversion == "24B8117" and .isAvailable == true') == count, name
    assert text.count('no download or fallback is attempted') == count, name
    assert 'IOS_SIMULATOR_RUNTIME_PREFERENCE: iOS 27.2\n' in text or name == 'ios-pr-ci', name

pr = (root / '.github/workflows/ios-pr-ci.yml').read_text()
assert pr.split('jobs:\n', 1)[0].count('IOS_SIMULATOR_RUNTIME_PREFERENCE: iOS 27.2\n') == 1
catalog = (root / '.github/workflows/ios-ui-coverage.yml').read_text()
assert 'resolve-ios-simulator.sh --udid > /dev/null' in catalog
assert 'test "$(head -n 1 build/ui-coverage/xcode.txt)" = "Xcode 27.2"' in catalog
assert '= "27B52"' in catalog

for name in ('ci', 'testflight-beta', 'ios-pr-ci'):
    text = (root / f'.github/workflows/{name}.yml').read_text()
    if name == 'ios-pr-ci':
        text = text.split('  test:\n', 1)[0]
    # The PR build falls back to xcode-27 unless its selector explicitly said
    # `false`; scripts/ci/tests/test-ios-pr-ci-routing.mjs evaluates that expression.
    runner = (r"^    runs-on: \$\{\{ .* \|\| 'xcode-27' \}\}$" if name == 'ios-pr-ci'
              else r"^    runs-on: xcode-27$")
    assert len(re.findall(runner, text, re.MULTILINE)) == 1, name
    assert text.count('XCODE_PATH="/Applications/Xcode_27.2.app"') == 1, name
    assert text.count('!= "Xcode 27.2"') == 1, name
    assert text.count('!= "27B52"') == 1, name
    assert 'verify-distribution-sdk.py selected' in text, name
    assert 'verify-distribution-sdk.py archive' in text, name

text = (root / '.github/workflows/ios-pr-ci.yml').read_text()
unit = text.split('  test:\n', 1)[1].split('  xcui-shards:\n', 1)[0]
assert 'name: Unit Tests (iOS)' in unit
assert 'family: iPhone' in unit and 'selector: PrintFarmerTests\n' in unit
assert 'artifact: ios-test-results\n' in unit
assert 'name: Filament accessibility (iPad)' in unit
assert 'family: iPad' in unit
assert 'selector: PrintFarmerTests/PrinterFilamentSectionTests\n' in unit
assert 'artifact: ios-filament-ipad-results\n' in unit
assert 'IOS_SIMULATOR_DEVICE_FAMILY: ${{ matrix.family }}' in unit
assert 'IOS_SIMULATOR_DEVICE_PREFERENCE: ${{ matrix.device_preference }}' in unit
assert '"-only-testing:$UNIT_TEST_SELECTOR"' in unit
assert "if: matrix.family == 'iPad'" in unit
assert "--test-id 'PrinterFilamentSectionTests/testFilamentCardKeepsWholeWordsAndControlsAtEveryAccessibilitySize()'" in unit
assert "wc -l | tr -d ' ')\" = 10" in unit
assert 'mobile/build/FilamentAttachments/' in unit
assert 'name: ${{ matrix.artifact }}' in unit

profile = __import__('json').loads((root / 'mobile/ui-coverage/catalog.json').read_text())['renderProfile']
assert (profile['xcode'], profile['xcodeBuild'], profile['runtime'], profile['runtimeBuild']) == (
    '27.2', '27B52', '27.2', '24B8117'), profile
store = (root / 'mobile/scripts/app-store-screenshots.py').read_text()
assert '"--udid"' in store and '--xcode-26-udid' not in store
assert '("iPhone 17 Pro Max", "iPhone-17-Pro-Max", (1320, 2868))' in store
assert '("iPad Pro 13-inch (M5)", "iPad-Pro-13-inch-M5-12GB", (2064, 2752))' in store
PY
}

# The workflow policy needs only python3 and the checkout, so the required
# ubuntu `CI tooling tests` job runs it alone; macOS runs the full suite (#4232).
if [[ "${1:-}" == "--workflow-policy-only" ]]; then
  test_shared_workflow_policy
  log_success "resolve-ios-simulator.sh workflow policy tests passed"
  exit 0
elif [[ $# -gt 0 ]]; then
  fail "Usage: $0 [--workflow-policy-only]"
fi

test_default_iphone
test_xcode_version_policy
test_xcode_build_policy
test_toolchain_policy
test_macos_version_policy
test_app_store_caller_reports_unsupported_host
test_app_store_requires_exact_display_class
test_explicit_ipad_with_quoted_names
test_no_matching_family
test_invalid_family_and_prefix
test_runtime_policy
test_hosted_inventory_selection
test_local_exploratory_policy
test_shared_workflow_policy

log_success "resolve-ios-simulator.sh tests passed"
