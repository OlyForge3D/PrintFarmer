#!/usr/bin/env bash
# Temporary #3685 qualification phases. Run from mobile/ after provenance.sh.
# fail: integrity or missing evidence; stop immediately.
# reject: an acceptance criterion failed; keep collecting evidence, fail at the end.
set -uo pipefail

out=build/Qualification
mkdir -p "$out"
SELECTOR_ID='PrinterDetailControlsSnapshotTests/test_essentialSelectorRendersBothFullTitlesForEitherSelectionAtAccessibilitySizes()'
DIAG_ID='PrinterDetailControlsSnapshotTests/test_qualify3685_selectorGeometryDiagnostics()'
GOLDEN_ID='PrinterDetailControlsSnapshotTests/test_snapshot_printerDetailBorderedDestructiveControls_darkMode()'
TEST_FILE=mobile/PrintFarmerTests/Views/PrinterDetailControlsSnapshotTests.swift
PREHEAT_FILE=mobile/PrintFarmer/Views/PrinterControls/PreheatSubgroup.swift
HOST_FILE=mobile/PrintFarmer/Views/Printers/PrinterDetailPanelsHost.swift
GOLDEN_PATH="mobile/$SNAPSHOT_DIR/$GOLDEN_FILE"
XCUI_SELECTORS=(
  -only-testing:PrintFarmerUITests/PrinterDetailPanelsUITests/testAccessibilityTextKeepsReadingColumnAndLabeledEmergencyOnBothPages
  -only-testing:PrintFarmerUITests/PrinterDetailHeaderUITests
  -only-testing:PrintFarmerUITests/Issue3259ControlIdleAccessibilityUITests
)
rejections=0
outcome="INCOMPLETE (stopped before a verdict)"
xcui_inconclusive=""

# The step summary is written on every exit path, including integrity failures.
write_summary() {
  {
    echo "## #3685 selector fix qualification ($IOS_SIMULATOR_DEVICE_FAMILY): $outcome"
    echo
    echo '```'
    cat "$out/phases.txt" 2>/dev/null
    echo '```'
    echo
    if [ -n "$xcui_inconclusive" ]; then
      echo "- $xcui_inconclusive"
    fi
    echo "- A recorded reference (if any) still needs a human previous-versus-recorded comparison and design review before any commit."
    echo "- XCUI coverage is limited to the E0/E1 selection; landing remains gated on PR CI XCUI for the new head."
  } >> "${GITHUB_STEP_SUMMARY:-/dev/null}"
}
trap write_summary EXIT

fail() {
  echo "::error::$*"
  printf 'FAIL %s\n' "$*" >> "$out/phases.txt"
  outcome="FAILED: $*"
  cat "$out/phases.txt"
  exit 1
}
reject() {
  echo "::error::$*"
  printf 'REJECT %s\n' "$*" >> "$out/phases.txt"
  rejections=$((rejections + 1))
}
note() { printf '%s\n' "$*" | tee -a "$out/phases.txt"; }

xcode() {
  xcodebuild \
    -project PrintFarmer.xcodeproj \
    -scheme PrintFarmer \
    -configuration Debug \
    -destination "platform=iOS Simulator,id=$SIMULATOR_UDID" \
    -destination-timeout 90 \
    -derivedDataPath build \
    -clonedSourcePackagesDirPath build/SourcePackages \
    CODE_SIGN_IDENTITY="-" \
    CODE_SIGNING_REQUIRED=NO \
    SWIFT_STRICT_CONCURRENCY=minimal \
    "$@"
}

# Returns non-zero only when a phase yields no usable per-test results; test
# outcomes are judged from the structured xcresult by the gates below.
run_phase() {
  local phase="$1" timeout="$2"
  shift 2
  if ! xcode build-for-testing > "$out/$phase.build.log" 2>&1; then
    tail -80 "$out/$phase.build.log"
    note "$phase build=failed test=not-run"
    return 1
  fi
  python3 scripts/run-tests.py --invocation-timeout "$timeout" -- \
    -project PrintFarmer.xcodeproj \
    -scheme PrintFarmer \
    -configuration Debug \
    -destination "platform=iOS Simulator,id=$SIMULATOR_UDID" \
    -destination-timeout 90 \
    -derivedDataPath build \
    -clonedSourcePackagesDirPath build/SourcePackages \
    -parallel-testing-enabled NO \
    -disable-concurrent-destination-testing \
    CODE_SIGN_IDENTITY="-" \
    CODE_SIGNING_REQUIRED=NO \
    test-without-building \
    "$@" \
    -resultBundlePath "build/$phase.xcresult" \
    > "$out/$phase.test.log" 2>&1
  local status=$?
  printf '%s\n' "$status" > "$out/$phase.exit"
  grep -E "error:|Test Case .*(passed|failed|skipped)|Executed [0-9]+ test|IOS_RUNNER" "$out/$phase.test.log" | tail -60
  xcrun xcresulttool get test-results summary --path "build/$phase.xcresult" > "$out/$phase.summary.json" || return 1
  xcrun xcresulttool get test-results tests --path "build/$phase.xcresult" > "$out/$phase.tests.json" || return 1
  jq -r '.. | objects | select(.nodeType? == "Test Case") | "\(.result)\t\(.nodeIdentifier)"' \
    "$out/$phase.tests.json" | sort > "$out/$phase.results.tsv" || return 1
  jq -r '.. | objects | select(.nodeType? == "Test Case" and .result != "Passed")
      | "\(.nodeIdentifier)\t\(([.children[]? | select(.nodeType? == "Failure Message") | .name] | first // "")
        | gsub("[\t\n\r]"; " ") | .[0:240])"' \
    "$out/$phase.tests.json" | LC_ALL=C sort > "$out/$phase.failures.tsv" || return 1
  note "$phase build=0 test=$status timeout=${timeout}s summary=$(jq -c '{result, totalTestCount, passedTests, failedTests, skippedTests, expectedFailures}' "$out/$phase.summary.json")"
  test -s "$out/$phase.results.tsv"
}

result() { awk -F'\t' -v id="$2" '$2 == id { print $1 }' "$out/$1.results.tsv"; }
ids() { cut -f2 "$out/$1.results.tsv" | LC_ALL=C sort; }
by_id() { LC_ALL=C sort -t "$(printf '\t')" -k2,2 "$out/$1.results.tsv"; }

# Test cases that did not pass, excluding the given identifiers.
not_passed() {
  local phase="$1"
  shift
  awk -F'\t' -v allowed="$*" '
    BEGIN { n = split(allowed, list, " "); for (i = 1; i <= n; i++) ok[list[i]] = 1 }
    $1 != "Passed" && !($2 in ok)' "$out/$phase.results.tsv"
}

# Non-passing test cases, except Skipped results of the given identifiers.
not_passed_except_skips() {
  local phase="$1"
  shift
  awk -F'\t' -v allowed="$*" '
    BEGIN { n = split(allowed, list, " "); for (i = 1; i <= n; i++) ok[list[i]] = 1 }
    $1 != "Passed" && !($1 == "Skipped" && ($2 in ok))' "$out/$phase.results.tsv"
}

export_attachments() {
  local phase="$1" test_id="$2" name="$3"
  mkdir -p "$out/$phase-attachments/$name"
  xcrun xcresulttool export attachments --test-id "$test_id" \
    --path "build/$phase.xcresult" --output-path "$out/$phase-attachments/$name" > /dev/null 2>&1 \
    && test -s "$out/$phase-attachments/$name/manifest.json"
}

# Erase and reboot before each XCUI phase so E0 and E1 start from the same simulator state.
reset_simulator() {
  xcrun simctl shutdown "$SIMULATOR_UDID" > /dev/null 2>&1 || true
  xcrun simctl erase "$SIMULATOR_UDID" || fail "Could not erase the simulator before $1"
  ../scripts/ci/boot-ios-simulator.sh "$SIMULATOR_UDID" > "$out/$1.boot.log" 2>&1 \
    || fail "Could not boot the simulator before $1; see $out/$1.boot.log"
  note "$1 simulator reset: shutdown, erase, boot"
}

failure_render_sha() {
  local dir="$out/$1-attachments/golden" file
  file="$(jq -r '[.[].attachments[] | select(.suggestedHumanReadableName | startswith("failure_")) | .exportedFileName]
    | if length == 1 then .[0] else empty end' "$dir/manifest.json")" || return 1
  test -n "$file" && shasum -a 256 "$dir/$file" | cut -d' ' -f1
}

# Every tracked or untracked change in the repository, PNG or otherwise.
tree_changes() { git -C .. status --porcelain=v1 --untracked-files=all | sort; }
png_changes() { tree_changes | grep -E '\.png"?$' || true; }
expect_tree() {
  local label="$1" expected actual
  shift
  expected="$(printf '%s\n' "$@" | sort)"
  actual="$(tree_changes)"
  test "$actual" = "$expected" || fail "Unexpected repository changes $label: $(printf '%s' "$actual" | tr '\n' ';')"
}

apply() {
  local report
  report="$(git -C .. apply --check -v "$@" 2>&1)" || { printf '%s\n' "$report"; return 1; }
  if grep -Eq 'succeeded at|offset|fuzz' <<<"$report"; then
    printf '%s\n' "$report"
    return 1
  fi
  git -C .. apply "$@"
}

test -z "$(tree_changes)" || fail "Repository is not clean before qualification: $(tree_changes | tr '\n' ';')"
apply "$PATCH_DIR/tests.patch" || fail "tests.patch did not apply exactly"
apply "$PATCH_DIR/diag.patch" || fail "diag.patch did not apply exactly"
expect_tree "before A" " M $TEST_FILE"

# A: the unmodified product must fail the strengthened selector contract; only the
# selector, the diagnostics and the strict golden may fail.
run_phase A 1440 "-only-testing:$SNAPSHOT_CLASS" || fail "Phase A produced no per-test results"
note "A selector=$(result A "$SELECTOR_ID") diagnostics=$(result A "$DIAG_ID") golden=$(result A "$GOLDEN_ID")"
test "$(result A "$SELECTOR_ID")" = Failed \
  || reject "Phase A: defect not reproduced; selector contract '$(result A "$SELECTOR_ID")' on the unmodified product"
test -n "$(result A "$DIAG_ID")" || reject "Phase A: diagnostics did not execute"
bad="$(not_passed A "$SELECTOR_ID" "$DIAG_ID" "$GOLDEN_ID")"
test -z "$bad" || reject "Phase A: unexpected non-passing tests: $(tr '\n' ';' <<<"$bad")"
expect_tree "after A" " M $TEST_FILE"
export_attachments A "$SELECTOR_ID" selector || reject "Phase A selector attachments missing"
export_attachments A "$DIAG_ID" diagnostics || reject "Phase A diagnostic attachments missing"

# E0: largest-text XCUI on the unmodified product, the comparison baseline for E1.
reset_simulator E0
run_phase E0 2700 "${XCUI_SELECTORS[@]}" || fail "Phase E0 produced no per-test results"
expect_tree "after E0" " M $TEST_FILE"

# B: the corrected product must pass the selector contract and the page
# usability diagnostics; only the strict golden may fail, and only if it renders
# byte-identically to phase A.
apply "$PATCH_DIR/product.patch" || fail "product.patch did not apply exactly"
expect_tree "before B" " M $TEST_FILE" " M $PREHEAT_FILE" " M $HOST_FILE"
run_phase B 1440 "-only-testing:$SNAPSHOT_CLASS" || fail "Phase B produced no per-test results"
golden_a="$(result A "$GOLDEN_ID")"
golden_b="$(result B "$GOLDEN_ID")"
note "B selector=$(result B "$SELECTOR_ID") diagnostics=$(result B "$DIAG_ID") golden=$golden_b (A golden=$golden_a)"
test "$(result B "$SELECTOR_ID")" = Passed \
  || reject "Phase B: selector contract '$(result B "$SELECTOR_ID")', expected Passed"
test "$(result B "$DIAG_ID")" = Passed \
  || reject "Phase B: page usability diagnostics '$(result B "$DIAG_ID")', expected Passed"
bad="$(not_passed B "$GOLDEN_ID")"
test -z "$bad" || reject "Phase B: unexpected non-passing tests: $(tr '\n' ';' <<<"$bad")"
jq -e '.skippedTests == 0 and .expectedFailures == 0' "$out/B.summary.json" > /dev/null \
  || reject "Phase B has skipped tests or expected failures"
expect_tree "after B" " M $TEST_FILE" " M $PREHEAT_FILE" " M $HOST_FILE"
export_attachments B "$SELECTOR_ID" selector || reject "Phase B selector attachments missing"
export_attachments B "$DIAG_ID" diagnostics || reject "Phase B diagnostic attachments missing"
case "$golden_b" in
  Passed | Failed) ;;
  *) fail "Phase B: strict golden result '$golden_b'" ;;
esac
test "$golden_a" = "$golden_b" || fail "The product correction changed the strict golden result ($golden_a -> $golden_b)"
if [ "$golden_b" = Failed ]; then
  export_attachments A "$GOLDEN_ID" golden || fail "Phase A golden attachments missing"
  export_attachments B "$GOLDEN_ID" golden || fail "Phase B golden attachments missing"
  render_a="$(failure_render_sha A)" || fail "Phase A golden render attachment missing"
  render_b="$(failure_render_sha B)" || fail "Phase B golden render attachment missing"
  note "golden render A=$render_a B=$render_b"
  test "$render_a" = "$render_b" || fail "The product correction changed the strict golden render"
fi

# C: record only this family's golden, then revert the record flag.
landing=(" M $TEST_FILE" " M $PREHEAT_FILE" " M $HOST_FILE")
if [ "$golden_b" = Failed ]; then
  apply "$PATCH_DIR/record.patch" || fail "record.patch did not apply exactly"
  run_phase C 1440 "-only-testing:$GOLDEN_TEST" || fail "Phase C produced no per-test results"
  test "$(cut -f2 "$out/C.results.tsv")" = "$GOLDEN_ID" || fail "Phase C ran tests other than the strict golden"
  note "C golden=$(result C "$GOLDEN_ID") exit=$(cat "$out/C.exit") (record mode reports a failure by design)"
  git -C .. apply -R "$PATCH_DIR/record.patch" || fail "record.patch did not revert"
  mkdir -p "$out/recorded"
  png_changes | tee "$out/recorded/status.txt"
  test "$(png_changes)" = " M $GOLDEN_PATH" || fail "Recording changed PNG files other than $GOLDEN_PATH"
  landing+=(" M $GOLDEN_PATH")
  expect_tree "after C" "${landing[@]}"
  cp "../$GOLDEN_PATH" "$out/recorded/$GOLDEN_FILE"
  git -C .. show "HEAD:$GOLDEN_PATH" > "$out/recorded/previous-$GOLDEN_FILE"
  shasum -a 256 "$out/recorded/"*.png | tee -a "$out/recorded/status.txt"
fi

# D: the landing-shaped tree (diagnostics removed, recording off), strictly green.
git -C .. apply -R "$PATCH_DIR/diag.patch" || fail "diag.patch did not revert"
! grep -q qualify3685 "../$TEST_FILE" || fail "Diagnostics remain in the landing-shaped test file"
expect_tree "before D" "${landing[@]}"
git -C .. diff -- "$TEST_FILE" "$PREHEAT_FILE" "$HOST_FILE" > "$out/landing-candidate.diff"
# shellcheck disable=SC2086
run_phase D 1440 $VALIDATION_SELECTORS || fail "Phase D produced no per-test results"
test "$(cat "$out/D.exit")" = 0 || reject "Phase D test command exited $(cat "$out/D.exit")"
jq -e --argjson min "$MIN_TESTS" '.result == "Passed" and .failedTests == 0 and .expectedFailures == 0
    and .totalTestCount >= $min and .passedTests + .skippedTests == .totalTestCount' \
  "$out/D.summary.json" > /dev/null || reject "Phase D summary is not green with at least $MIN_TESTS tests"
# shellcheck disable=SC2086
bad="$(not_passed_except_skips D $ALLOWED_SKIPS)"
test -z "$bad" || reject "Phase D: non-passing tests: $(tr '\n' ';' <<<"$bad")"
skips="$(awk -F'\t' '$1 == "Skipped" { print $2 }' "$out/D.results.tsv")"
note "D skipped (allowed: ${ALLOWED_SKIPS:-none}): ${skips:-none}"
snapshot_bad="$(awk -F'\t' '$2 ~ /^PrinterDetailControlsSnapshotTests\// && $1 != "Passed"' "$out/D.results.tsv")"
test -z "$snapshot_bad" || reject "Phase D: snapshot tests not passing: $(tr '\n' ';' <<<"$snapshot_bad")"
for id in "$SELECTOR_ID" "$GOLDEN_ID"; do
  test "$(result D "$id")" = Passed || reject "Phase D: $id result '$(result D "$id")'"
done
test -z "$(result D "$DIAG_ID")" || reject "Phase D executed the qualification-only diagnostics"
expect_tree "after D" "${landing[@]}"
export_attachments D "$GOLDEN_ID" golden || true

# E1: the same XCUI on the landing-shaped tree; no regression against E0.
reset_simulator E1
run_phase E1 2700 "${XCUI_SELECTORS[@]}" || fail "Phase E1 produced no per-test results"
expect_tree "after E1" "${landing[@]}"
test "$(ids E0)" = "$(ids E1)" \
  || reject "Phases E0 and E1 executed different XCUI tests"
regressions="$(LC_ALL=C join -t "$(printf '\t')" -1 2 -2 2 <(by_id E0) <(by_id E1) \
  | awk -F'\t' '$2 == "Passed" && $3 != "Passed" { print $1 }')"
test -z "$regressions" || reject "Phase E1 regressed XCUI tests that passed in E0: $(tr '\n' ';' <<<"$regressions")"
e1_bad="$(not_passed E1)"
if [ -n "$e1_bad" ]; then
  echo "::warning::XCUI tests not passing on the landing-shaped tree (pre-existing when not listed as regressions): $(tr '\n' ';' <<<"$e1_bad")"
  note "E1 not passing: $(tr '\n' ';' <<<"$e1_bad")"
fi
e0_bad="$(not_passed E0)"
if [ -n "$e0_bad" ]; then
  # A test failing in both phases may fail differently after the change; this
  # run cannot show that it did not regress, so it is labelled, not cleared.
  xcui_inconclusive="E0 was not green: XCUI regression evidence is inconclusive for $(cut -f2 <<<"$e0_bad" | tr '\n' ';')"
  echo "::warning::$xcui_inconclusive"
  note "$xcui_inconclusive"
  LC_ALL=C join -t "$(printf '\t')" "$out/E0.failures.tsv" "$out/E1.failures.tsv" \
    | awk -F'\t' '{ print "both not passing " $1 ": " ($2 == $3 ? "same first failure" : "DIFFERENT first failure") " | E0: " $2 " | E1: " $3 }' \
    | tee -a "$out/phases.txt"
fi

cat "$out/phases.txt"
test "$rejections" -eq 0 || fail "$rejections acceptance check(s) rejected"
outcome="PASSED (recorded reference, if any, awaits human comparison and design review)"
