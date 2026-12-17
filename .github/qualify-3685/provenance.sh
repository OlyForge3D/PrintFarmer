#!/usr/bin/env bash
# Temporary #3685 qualification provenance gate. Run from the repository root.
# Proves the commit is exactly the reviewed landing head plus the qualification
# files, that each file is the reviewed byte content, and that the patches apply
# to the landing tree in order with no offset or fuzz.
set -euo pipefail

test "$(git rev-parse HEAD^)" = "$LANDING_HEAD_SHA" \
  || { echo "::error::Parent $(git rev-parse HEAD^) is not the reviewed landing head $LANDING_HEAD_SHA"; exit 1; }
test "$(git rev-list --count HEAD^..HEAD)" = 1 \
  || { echo "::error::The qualification branch must add exactly one commit"; exit 1; }
changed="$(git diff --name-only "$LANDING_HEAD_SHA" HEAD | sort)"
expected="$(printf '%s\n' \
  "$PATCH_DIR/diag.patch" \
  "$PATCH_DIR/emulator_startup_probe.py" \
  "$PATCH_DIR/phases.sh" \
  "$PATCH_DIR/product.patch" \
  "$PATCH_DIR/provenance.sh" \
  "$PATCH_DIR/record.patch" \
  "$PATCH_DIR/tests.patch" \
  .github/workflows/ios-qualify-3685-selector-fix.yml | sort)"
printf 'changed vs landing head:\n%s\n' "$changed"
test "$changed" = "$expected" || { echo "::error::Unexpected file set vs landing head"; exit 1; }

verify() {
  local got
  got="$(shasum -a 256 "$PATCH_DIR/$1" | cut -d' ' -f1)"
  test "$got" = "$2" || { echo "::error::$1 digest $got, expected $2"; exit 1; }
}
verify tests.patch "$TESTS_PATCH_SHA256"
verify diag.patch "$DIAG_PATCH_SHA256"
verify product.patch "$PRODUCT_PATCH_SHA256"
verify record.patch "$RECORD_PATCH_SHA256"
verify emulator_startup_probe.py "$PROBE_SHA256"
verify phases.sh "$PHASES_SHA256"

scratch="$(mktemp -d)/landing"
git worktree add -q --detach "$scratch" "$LANDING_HEAD_SHA"
trap 'git worktree remove --force "$scratch"' EXIT
for patch in tests diag product record; do
  report="$(git -C "$scratch" apply --check -v "$PWD/$PATCH_DIR/$patch.patch" 2>&1)" \
    || { printf '%s\n' "$report"; echo "::error::$patch.patch does not apply to the landing tree"; exit 1; }
  if grep -Eq 'succeeded at|offset|fuzz' <<<"$report"; then
    printf '%s\n' "$report"
    echo "::error::$patch.patch applies only with an offset"
    exit 1
  fi
  git -C "$scratch" apply "$PWD/$PATCH_DIR/$patch.patch"
done
echo "All patches apply exactly, in order, to $LANDING_HEAD_SHA."
