#!/bin/bash

# PrintFarmer Docker Deployment Script
# Automated setup for Docker-based deployment with user-friendly prompts
#
# FEATURES:
#   - Interactive or non-interactive deployment modes
#   - Multi-architecture support (containerized microservices)
#   - Optional monitoring and telemetry stacks
#   - Automatic initial admin user setup (skips setup wizard)
#   - Database provider selection
#   - Dry-run validation
#
# AUTO-ADMIN SETUP:
#   The --auto-admin flag enables automatic creation of the initial administrator account,
#   which skips the setup wizard UI. This is useful for:
#   - CI/CD pipelines that need fully automated deployments
#   - Infrastructure-as-Code (IaC) scenarios
#   - Containerized deployments that bypass manual setup
#
#   METHODS:
#   1. Command-line flags: ./scripts/deploy-docker.sh --auto-admin --auto-admin-password=SecurePass123!
#   2. Config file: Create ~/.auto-admin-config, ~/.config/printfarmer/auto-admin-config, or ./.auto-admin-config
#      with AUTO_ADMIN=true, AUTO_ADMIN_USERNAME=admin, AUTO_ADMIN_PASSWORD=secret, AUTO_ADMIN_EMAIL=admin@example.com
#      Script auto-detects and loads these files (same pattern as start-all-local.sh)
#   3. Environment variables: export AUTO_ADMIN=true && ./scripts/deploy-docker.sh
#
#   If no password is provided, one is automatically generated and displayed.
#   Config file method keeps credentials separate from main .deploy-config file.

set -euo pipefail

# Internal state for resolve_orcaslicer_container_digest() (see its definition
# below). This is deliberately reset here, unconditionally, rather than left
# to default via "${_ORCASLICER_DIGEST_SOURCE:-}" -- an inherited/exported
# value of "override" from the calling shell would make the function's first
# call skip digest validation entirely (defense-in-depth: closes a residual
# path back to the injection risk B3 fixed, per round-3 review).
_ORCASLICER_DIGEST_SOURCE=""

# Pre-process args to support verify-only mode with optional env/config file overrides.
# Accept both '--flag value' and '--flag=value' forms.
# Source shared utilities
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
source "$SCRIPT_DIR/docker-utils.sh"
source "$SCRIPT_DIR/common-utils.sh"
# shellcheck source=./build-metadata.sh
source "$SCRIPT_DIR/build-metadata.sh"

# Consistently invoke Docker Compose with the active environment and compose files.
# Defining this at script scope keeps verify-only mode equivalent to a full deployment.
dc() {
    docker compose --env-file "${ENV_FILE:-.env}" -f "${COMPOSE_FILE:-docker-compose.yml}" "$@"
}

# Source container versions from single source of truth
VERSIONS_FILE="$SCRIPT_DIR/docker/container-versions.conf"
if [[ -f "$VERSIONS_FILE" ]]; then
    source "$VERSIONS_FILE"
    # Export all sourced variables so they're available to called scripts
    export SDK_TAG ASPNET_TAG NODE_TAG NGINX_TAG UBUNTU_TAG ORCASLICER_VERSION ORCASLICER_SHA256 BUILD_VERBOSITY
fi

# Default flags
DRY_RUN=false
NON_INTERACTIVE=false
TEAR_DOWN=false
SHOW_HELP=false
REDEPLOY=false
PREPULL=false
NO_CACHE=false
# When true (also set by --rebuild-orcaslicer / ORCA_FORCE_REBUILD=1), remove any
# local orcaslicer-binaries:* tags before validation so the build path produces a
# fresh, strictly-labelled cache. Kept off by default: strict attestation is
# preserved, but operators upgrading through PR #1089 no longer see the deploy
# hard-fail on a legacy image that only has `orcaslicer.version`.
#
# Both `"1"` (documented env-var value) and `"true"` (set by --rebuild-orcaslicer)
# are accepted downstream. Callers matching against this variable MUST accept
# both forms; see `is_orca_force_rebuild_enabled` helper below.
ORCA_FORCE_REBUILD="${ORCA_FORCE_REBUILD:-0}"
AUTO_ADMIN=false
AUTO_ADMIN_USERNAME=""
AUTO_ADMIN_PASSWORD=""
AUTO_ADMIN_EMAIL=""
ENABLE_PGADMIN=false
# Build verbosity: quiet (default), minimal, normal, detailed
BUILD_VERBOSITY="${BUILD_VERBOSITY:-quiet}"
# Compose up option to pass --remove-orphans (default true)
COMPOSE_REMOVE_ORPHANS=${COMPOSE_REMOVE_ORPHANS:-true}

# Registry deployment: pull pre-built images from container registry instead of building locally
USE_REGISTRY=false
# Registry host (default: GitHub Container Registry)
REGISTRY_HOST="${REGISTRY_HOST:-ghcr.io/olyforge3d}"
# Image version tag (default: latest, or specify semver like v1.2.3, branch name, or SHA)
REGISTRY_IMAGE_TAG="${REGISTRY_IMAGE_TAG:-latest}"

# Validation flag: check storage permissions without deploying
VALIDATE_STORAGE_ONLY=false

# Generated files are retained by default; allow env override for CI
KEEP_GENERATED=${KEEP_GENERATED:-true}

# Auto-admin config file (separate from main .deploy-config to keep credentials isolated)
# Uses same search pattern as start-all-local.sh for consistency
AUTO_ADMIN_CONFIG_FILE=""

# Auto-detect auto-admin config file if not provided via --auto-admin-config
auto_detect_admin_config() {
    # Check for config in common locations (in order of priority)
    for default_location in ~/.auto-admin-config ~/.config/printfarmer/auto-admin-config ./.auto-admin-config; do
        if [ -f "$default_location" ]; then
            AUTO_ADMIN_CONFIG_FILE="$default_location"
            break
        fi
    done
}

# Load auto-admin config file if found
load_auto_admin_config() {
    if [ -n "$AUTO_ADMIN_CONFIG_FILE" ] && [ -f "$AUTO_ADMIN_CONFIG_FILE" ]; then
        print_info "Loading auto-admin config from $AUTO_ADMIN_CONFIG_FILE"
        # shellcheck disable=SC1090
        source "$AUTO_ADMIN_CONFIG_FILE"
        print_success "Auto-admin config loaded"
        return 0
    fi
    return 1
}

# Offline deployment flags
PREPARE_OFFLINE=false
DEPLOY_OFFLINE=false
PULL_IMAGES=false
SAVE_IMAGES=false
LOAD_IMAGES=false
CACHE_ORCASLICER=false
LOAD_CACHED_ORCASLICER=false
IMAGES_DIR="./docker-images"

# ============================================================================
# PLATFORM DETECTION AND CONFIGURATION
# ============================================================================

# Detect host system architecture and configure Docker build platform
# On macOS with Apple Silicon (arm64), we force x86_64 by default because:
# - Most Docker images are x86_64 (better compatibility)
# - Cross-building to arm64 can cause compatibility issues with some tools
# - This provides a consistent experience across different Mac hardware
# Use --native-arch to build for the host's native architecture instead
SYSTEM_UNAME="$(uname -s 2>/dev/null || echo 'unknown')"
SYSTEM_ARCH="$(uname -m 2>/dev/null || echo 'unknown')"
USE_NATIVE_ARCH=false

# Determine Docker build platform
DOCKER_BUILD_PLATFORM=""
if [[ "$SYSTEM_UNAME" == "Darwin" ]]; then
    # macOS detected: force linux/amd64 (x86_64) for better compatibility
    # unless --native-arch is specified
    case "$SYSTEM_ARCH" in
        arm64|aarch64)
            # Apple Silicon: explicitly set x86_64 for maximum compatibility
            DOCKER_BUILD_PLATFORM="linux/amd64"
            print_info "macOS on Apple Silicon detected: Docker builds will use x86_64 for maximum compatibility"
            ;;
        x86_64|amd64)
            # Intel Mac: use native x86_64
            DOCKER_BUILD_PLATFORM="linux/amd64"
            print_info "macOS on Intel detected: Docker builds will use x86_64"
            ;;
        *)
            print_warning "Unknown macOS architecture: $SYSTEM_ARCH (will use Docker defaults)"
            ;;
    esac
elif [[ "$SYSTEM_UNAME" == "Linux" ]]; then
    # Linux: use native architecture
    case "$SYSTEM_ARCH" in
        arm64|aarch64)
            DOCKER_BUILD_PLATFORM="linux/arm64"
            print_info "Linux ARM64 detected: Docker builds will target arm64"
            ;;
        x86_64|amd64)
            DOCKER_BUILD_PLATFORM="linux/amd64"
            ;;
    esac
fi

# ─── ARM platform capability detection ──────────────────────────────────────
# On ARM (Linux, not macOS Rosetta), disable slicing/model features that lack native binaries
IS_ARM_PLATFORM=false
if [[ "$SYSTEM_UNAME" != "Darwin" ]]; then
    case "$SYSTEM_ARCH" in
        arm*|aarch64)
            IS_ARM_PLATFORM=true
            print_warning "ARM platform detected ($SYSTEM_ARCH) — 3D model and slicing features will be disabled"
            ;;
    esac
fi

# ============================================================================
# CONSOLIDATED IMAGE DEFINITIONS FOR OFFLINE DEPLOYMENT
# ============================================================================
# Single source of truth for all offline deployment images
# Format: "base_image|dockerfile|upgraded_image"
#
# - base_image: Standard upstream image (pulled as fallback)
# - dockerfile: Dockerfile for building pre-upgraded version (in scripts/docker/dockerfiles/)
# - upgraded_image: Pre-upgraded image with apt/apk updates and tools (preferred, built during --prepare-offline)
#
# Note: SDK_TAG and ASPNET_TAG are sourced from container-versions.conf
# Update that file to change .NET versions for future migrations

# A generated .env records resolved tags such as NODE_TAG=22-alpine-upgraded,
# which can come back as input. Name the upstream base without the suffix.
upgraded_source_tag() {
    local tag="$1"
    while [[ "$tag" == *-upgraded ]]; do
        tag=${tag%-upgraded}
    done
    printf '%s' "$tag"
}

# BuildKit Dockerfile frontend parser (required for # syntax=docker/dockerfile:1)
# This image doesn't need upgrading
DOCKER_BUILDKIT_IMAGE="docker/dockerfile:1"

# These are Compose runtime references, independent of upgraded build tags.
POSTGRES_RUNTIME_IMAGE=postgres:16-alpine
NGINX_RUNTIME_IMAGE=nginx:alpine

# Locally-built images for offline deployment (built during --prepare-offline, not pulled from registry)
DOCKER_LOCAL_IMAGES=(
    "orcaslicer-binaries:${ORCASLICER_VERSION}"
)

DOCKER_IMAGES_CONFIG=()
DOCKER_BASE_IMAGES=()
DOCKER_UPGRADED_IMAGES=()

# Initialize derived arrays from consolidated config
_init_image_arrays() {
    # Only the offline inventory needs the upstream SDK tag; keep Compose's selection.
    local SDK_TAG="${SDK_TAG%-upgraded}"
    DOCKER_IMAGES_CONFIG=(
        "mcr.microsoft.com/dotnet/sdk:${SDK_TAG}|Dockerfile.base-sdk|mcr.microsoft.com/dotnet/sdk:${SDK_TAG}-upgraded"
        "mcr.microsoft.com/dotnet/aspnet:${ASPNET_TAG%-upgraded}|Dockerfile.base-aspnet|mcr.microsoft.com/dotnet/aspnet:${ASPNET_TAG%-upgraded}-upgraded"
        "ubuntu:$(upgraded_source_tag "${UBUNTU_TAG:-24.04}")|Dockerfile.base-ubuntu|ubuntu:$(upgraded_source_tag "${UBUNTU_TAG:-24.04}")-upgraded"
        "node:$(upgraded_source_tag "${NODE_TAG:-24-alpine}")|Dockerfile.base-node|node:$(upgraded_source_tag "${NODE_TAG:-24-alpine}")-upgraded"
        "$POSTGRES_RUNTIME_IMAGE|Dockerfile.base-postgres|$POSTGRES_RUNTIME_IMAGE-upgraded"
        "nginx:$(upgraded_source_tag "${NGINX_TAG:-alpine}")|Dockerfile.base-nginx|nginx:$(upgraded_source_tag "${NGINX_TAG:-alpine}")-upgraded"
    )
    DOCKER_BASE_IMAGES=()
    DOCKER_UPGRADED_IMAGES=()

    for image_config in "${DOCKER_IMAGES_CONFIG[@]}"; do
        IFS='|' read -r base_image dockerfile upgraded_image <<< "$image_config"
        DOCKER_BASE_IMAGES+=("$base_image")
        DOCKER_UPGRADED_IMAGES+=("$upgraded_image")
    done

    # The remaining names have no corresponding upgrade.
    DOCKER_BASE_IMAGES+=("$DOCKER_BUILDKIT_IMAGE")
    if [[ "nginx:$(upgraded_source_tag "${NGINX_TAG:-alpine}")" != "$NGINX_RUNTIME_IMAGE" ]]; then
        DOCKER_BASE_IMAGES+=("$NGINX_RUNTIME_IMAGE")
    fi
}

# ============================================================================
# OFFLINE DEPLOYMENT FUNCTIONS
# ============================================================================

# Test if a Docker image exists locally
test_image_exists() {
    local image_name="$1"
    if docker image inspect "$image_name" >/dev/null 2>&1; then
        return 0
    fi
    return 1
}

# Upgraded Ubuntu, Node and nginx bases record the image they were built from
# in printfarmer-base-image. Earlier builds had no label and always used the
# default tags, so an unlabelled image is trusted only under its default name.
upgraded_base_label_matches() {
    local expected=${1%-upgraded} base="$2"
    [[ "$base" == "$expected" ]] && return 0
    [[ -z "$base" || "$base" == "<no value>" ]] || return 1
    case "$expected" in
        ubuntu:24.04|node:24-alpine|nginx:alpine) return 0 ;;
    esac
    return 1
}

upgraded_base_verified() {
    local image="$1" base id
    if [[ "${image%%:*}" == mcr.microsoft.com/dotnet/sdk ]]; then
        id=$(verified_upgraded_base_id "$image") || return 1
        build_base_matches_platform "${image%%:*}" "$id" docker compose
        return
    fi
    case "$image" in
        ubuntu:*-upgraded|node:*-upgraded|nginx:*-upgraded) ;;
        *) return 0 ;;
    esac
    base=$(docker image inspect --format '{{index .Config.Labels "printfarmer-base-image"}}' "$image" 2>/dev/null) || return 1
    upgraded_base_label_matches "$image" "$base"
}

# SDK images have no source label; their checked ID must match BUILDPLATFORM.
verified_upgraded_base_id() {
    local image="$1" record id label
    record=$(docker image inspect --format '{{.Id}}|{{index .Config.Labels "printfarmer-base-image"}}' "$image" 2>/dev/null) || return 1
    id=${record%%|*}
    label=${record#*|}
    [[ "$id" =~ ^sha256:[0-9a-f]{64}$ ]] || return 1
    if [[ "${image%%:*}" != mcr.microsoft.com/dotnet/sdk ]]; then
        upgraded_base_label_matches "$image" "$label" || return 1
    fi
    printf '%s' "$id"
}

build_base_matches_platform() {
    local python_cmd repo=$1 id=$2
    shift 2
    python_cmd=$(resolve_python_cmd) || return 1
    "$python_cmd" "$SCRIPT_DIR/registry/runtime_preflight.py" \
        --check-build-base "$repo" "$id" --platform="${DOCKER_BUILD_PLATFORM:-}" "$@"
}

# Tags a checked image ID as <repo>:upgraded-pinned-<id>, so consumers use that
# image even if the upgraded tag moves. The 80-character tag fits any source
# tag. Sets PINNED_BASE_TAG.
PINNED_BASE_IMAGES=()
pin_checked_base() {
    local repo="$1" id="$2"
    PINNED_BASE_TAG="upgraded-pinned-${id#sha256:}"
    docker tag "$id" "$repo:$PINNED_BASE_TAG" > /dev/null 2>&1 || return 1
    PINNED_BASE_IMAGES+=("$repo:$PINNED_BASE_TAG")
}

# Use the pinned verified upgrade or explicitly override Compose with the standard tag.
pin_base_build_tag() {
    local repo="$1" source upgraded id
    source=$(upgraded_source_tag "$2")
    shift 2
    upgraded="$repo:$source-upgraded"
    if test_image_exists "$upgraded"; then
        if ! id=$(verified_upgraded_base_id "$upgraded"); then
            print_warning "Ignoring $upgraded: it is not verifiably built from $repo:$source. Remove it and rebuild with --prepare-offline." >&2
        elif ! build_base_matches_platform "$repo" "$id" "$@"; then
            print_warning "Ignoring $upgraded: no matching build stage and platform confirmed. Passing the standard tag $source for $repo." >&2
        elif pin_checked_base "$repo" "$id"; then
            return 0
        else
            print_warning "Ignoring $upgraded: could not pin the checked image $id." >&2
        fi
    fi
    PINNED_BASE_TAG="$source"
}

unpin_base_build_tags() {
    local image
    for image in ${PINNED_BASE_IMAGES[@]+"${PINNED_BASE_IMAGES[@]}"}; do
        docker image rm "$image" > /dev/null 2>&1 || print_warning "Could not remove the temporary tag $image"
    done
    PINNED_BASE_IMAGES=()
}

# The frontend runtime installs curl with apk, so only Alpine nginx images work.
nginx_tag_supported() {
    [[ "$(upgraded_source_tag "$1")" == *alpine* ]] && return 0
    print_error "NGINX_TAG=$1 is not an Alpine nginx image. The frontend runtime installs packages with apk; use a tag such as alpine or 1.27-alpine."
    return 1
}

# Match only containerd aliases of the baselines checked in upgraded_bases.py.
canonical_base_platform() {
    local arm='^linux/(arm64|aarch64)(/(8|v8|v8\.0))?$' amd='^linux/(amd64|x86_64|x86-64)(/v1)?$'
    if [[ "$1" =~ $arm ]]; then
        printf '%s' linux/arm64
    elif [[ "$1" =~ $amd ]]; then
        printf '%s' linux/amd64
    else
        return 1
    fi
}

requires_stage_platform() {
    case "${1%%:*}" in
        ubuntu|node|nginx|postgres|mcr.microsoft.com/dotnet/sdk|mcr.microsoft.com/dotnet/aspnet) return 0 ;;
        *) return 1 ;;
    esac
}

# Bundles assume the receiving Docker builder has the same native platform
# as the preparing daemon. BUILDPLATFORM is independent of --platform.
offline_base_platform() {
    local platform
    case "${1%%:*}" in
        ubuntu) platform=linux/amd64 ;;
        node|mcr.microsoft.com/dotnet/sdk)
            platform=$(docker info --format '{{.OSType}}/{{.Architecture}}' 2>/dev/null) || return 1 ;;
        nginx|postgres|mcr.microsoft.com/dotnet/aspnet) platform="${DOCKER_BUILD_PLATFORM:-}" ;;
        *) printf '%s' "${DOCKER_BUILD_PLATFORM:-}"; return 0 ;;
    esac
    canonical_base_platform "$platform"
}

# Our single-platform ASPNET_TAG cannot cover both an arm64 API and amd64 slicer stages.
validate_offline_platforms() (
    [[ "$DOCKER_BUILD_PLATFORM" == linux/arm64 ]] || return 0
    normalize_boolean_value ENABLE_SLICING "${ENABLE_SLICING:-true}" true false || return 1
    [[ "$NORMALIZED_BOOLEAN_VALUE" == true ]] || return 0
    if [[ -n "${ENABLE_ORCA_WORKER:-}${ORCA_WORKER_COUNT:-}" ]]; then
        ENABLE_DISTRIBUTED_SLICING=${ENABLE_DISTRIBUTED_SLICING:-true}
    fi
    normalize_worker_configuration || return 1
    if [[ "$ENABLE_ORCA_WORKER" == yes ]]; then
        print_error "Offline slicing needs linux/amd64 ASP.NET for slicer-host and workers. Use --platform linux/amd64 or disable slicing for an ARM64 bundle."
        return 1
    fi
)

# Load checks all upgraded labels. Export also checks the saved stage
# platform and, for upgraded images, that both names still refer to one image.
check_upgraded_base_archive() {
    local python_cmd platform
    python_cmd=$(resolve_python_cmd) || return 1
    if [ "$#" -ge 2 ]; then
        platform=$(offline_base_platform "$2") || { echo "cannot determine the consuming stage platform"; return 1; }
        "$python_cmd" "$SCRIPT_DIR/registry/upgraded_bases.py" check "$1" --export "$2" "$platform" "${3:-}"
    else
        "$python_cmd" "$SCRIPT_DIR/registry/upgraded_bases.py" check "$1"
    fi
}

# Resolve image tag to use upgraded version if available
# Returns the tag with -upgraded suffix if that image exists and matches its
# base, otherwise returns original tag
resolve_image_tag() {
    local image_prefix="$1"  # e.g., "mcr.microsoft.com/dotnet/sdk"
    local base_tag="$2"      # e.g., "10.0-noble"
    case "$image_prefix" in
        mcr.microsoft.com/dotnet/sdk) base_tag=${base_tag%-upgraded} ;;
        ubuntu|node|nginx) base_tag=$(upgraded_source_tag "$base_tag") ;;
    esac
    local upgraded_tag="${base_tag}-upgraded"

    if test_image_exists "${image_prefix}:${upgraded_tag}"; then
        if upgraded_base_verified "${image_prefix}:${upgraded_tag}"; then
            echo "$upgraded_tag"
            return 0
        fi
        if [[ "$image_prefix" == mcr.microsoft.com/dotnet/sdk ]]; then
            print_warning "Ignoring ${image_prefix}:${upgraded_tag}: cannot confirm the native SDK platform. Using $base_tag." >&2
        else
            print_warning "Ignoring ${image_prefix}:${upgraded_tag}: it is not verifiably built from ${image_prefix}:${base_tag}. Remove it and rebuild with --prepare-offline." >&2
        fi
    fi
    echo "$base_tag"
}

# A foreign upgrade may not even start for the runtime probe. Only skip it
# on positive platform evidence; unknown metadata must not bypass the probe.
aspnet_platform_conflicts() {
    local actual target
    target=$(canonical_base_platform "${DOCKER_BUILD_PLATFORM:-}") || return 1
    actual=$(docker image inspect --format '{{.Os}}/{{.Architecture}}{{with .Variant}}/{{.}}{{end}}' "$1" 2>/dev/null) || return 1
    [[ "$actual" == linux/?* || "$actual" == windows/?* ]] || return 1
    [[ "$(canonical_base_platform "$actual")" != "$target" ]]
}

check_aspnet_base() {
    local python_cmd
    local options=(--image "$1")
    python_cmd=$(resolve_python_cmd) || return 1
    if [[ -n "${DOCKER_BUILD_PLATFORM:-}" ]]; then
        options+=(--platform "$DOCKER_BUILD_PLATFORM")
    fi
    if ! "$python_cmd" "$SCRIPT_DIR/registry/runtime_preflight.py" "${options[@]}"; then
        print_error "Refresh the ASP.NET base on a connected host and regenerate any offline cache before retrying."
        return 1
    fi
}

# Resolve ORCASLICER_CONTAINER_DIGEST from the local OrcaSlicer worker image's
# repository digest, so the worker can attest a pinned build (issue #2164).
# A registry-sourced image -- pulled via pull-from-registry.sh, or pushed via
# build-and-push-registry.sh -- has a resolvable RepoDigests entry that survives
# a local `docker tag` (RepoDigests is a property of the image object itself,
# keyed by image ID, not of the tag name used to reference it). A pure local
# build (build-orcaslicer-optimized.sh, or a plain `docker compose build` with
# no prior pull/push) is never pulled or pushed, so it genuinely has no
# repository digest to resolve, and calibration generation must stay unavailable.
#
# The value written to ORCASLICER_CONTAINER_DIGEST/.env MUST be the bare
# "sha256:<64-hex>" form, not the full "repo@sha256:<hex>" reference that
# `docker image inspect`/docker_image_digest_reference() returns: the API's
# WorkerClaimIdentity.IsContainerDigest() (src/slicer/Farm.Slicer.Module/Domain/
# WorkerClaimIdentity.cs) requires an exact "sha256:" prefix followed by 64 hex
# characters and nothing else, so a repo-qualified reference would silently
# fail attestation while this script still reported calibration as available.
#
# Any accepted value (operator override or resolved) is re-validated against
# that exact bare-digest shape before being trusted, because it is later
# written into the unquoted .env heredoc / via update_kv_file, which
# load_env_file() `source`s with `set -a`: an unvalidated value containing
# shell metacharacters or embedded newlines could inject arbitrary
# configuration or code into that source.
#
# Sets (as globals): ORCASLICER_CONTAINER_DIGEST, ORCASLICER_CALIBRATION_AVAILABLE ("yes"/"no")
#
# This function is called TWICE per deploy: once from generate_env_file()
# (before the worker image is built/pulled) and again from deploy_containers()
# right after the build/pull/dry-run step converges, so the digest reflects
# the image actually being deployed rather than whatever existed beforehand
# (issue #2164). Because both calls share the same ORCASLICER_CONTAINER_DIGEST
# global, the second call cannot simply treat "already non-empty" as "operator
# override" -- that value could just as easily be this function's OWN first-call
# resolution, and treating it as an override would freeze the (possibly stale)
# first-call digest in place forever, defeating the whole point of the second
# call. _ORCASLICER_DIGEST_SOURCE (an internal, non-.env global) records which
# case applied on the first call, so every later call can tell the two apart:
# an operator override is honored on every call, while a self-resolved value is
# always re-resolved from the current image.
resolve_orcaslicer_container_digest() {
    local worker_image="printfarmer-orcaslicer-worker:latest"
    local bare_digest_regex='^sha256:[0-9a-f]{64}$'

    if [ "${_ORCASLICER_DIGEST_SOURCE:-}" = "override" ]; then
        # An operator override was already accepted on an earlier call in this
        # run; keep honoring it rather than re-resolving from the (possibly
        # different) image on a later call.
        return 0
    fi

    if [ -z "${_ORCASLICER_DIGEST_SOURCE:-}" ] && [ -n "${ORCASLICER_CONTAINER_DIGEST:-}" ]; then
        # Operator explicitly supplied a digest override on the FIRST call only.
        # Validate its shape before trusting it -- see the function comment
        # above for why.
        _ORCASLICER_DIGEST_SOURCE="override"
        if [[ "$ORCASLICER_CONTAINER_DIGEST" =~ $bare_digest_regex ]]; then
            ORCASLICER_CALIBRATION_AVAILABLE="yes"
        else
            print_error "ORCASLICER_CONTAINER_DIGEST override is malformed (expected the bare form sha256:<64 lowercase hex characters>); ignoring it."
            ORCASLICER_CONTAINER_DIGEST=""
            ORCASLICER_CALIBRATION_AVAILABLE="no"
        fi
        return 0
    fi

    # No operator override (on this call or an earlier one) -- always
    # re-resolve from the current local image so a later call picks up any
    # image that was built/pulled since the previous call.
    _ORCASLICER_DIGEST_SOURCE="resolved"

    if [ "${ENABLE_ORCA_WORKER:-no}" != "yes" ]; then
        # Worker disabled entirely; nothing to resolve and no need to warn.
        ORCASLICER_CONTAINER_DIGEST=""
        ORCASLICER_CALIBRATION_AVAILABLE="no"
        return 0
    fi

    local repo_digest_reference
    # NOTE: on failure, docker_image_digest_reference() calls print_error, which
    # writes its diagnostic to stdout (not stderr) -- so that text is captured by
    # this command substitution, not silenced by the `2>/dev/null` below (which
    # only suppresses the function's actual stderr, expected to be empty). We
    # rely solely on the function's exit status and never print
    # $repo_digest_reference in the failure branch, so the captured diagnostic
    # text is simply discarded rather than leaking into ORCASLICER_CONTAINER_DIGEST.
    if repo_digest_reference=$(docker_image_digest_reference "$worker_image" 2>/dev/null); then
        # Strip the "repo@" prefix to get the bare "sha256:<hex>" form the API expects.
        local bare_digest="${repo_digest_reference#*@}"
        if [[ "$bare_digest" =~ $bare_digest_regex ]]; then
            ORCASLICER_CONTAINER_DIGEST="$bare_digest"
            ORCASLICER_CALIBRATION_AVAILABLE="yes"
            print_success "Resolved OrcaSlicer worker container digest: $ORCASLICER_CONTAINER_DIGEST"
        else
            # Defensive: docker_image_digest_reference() already validates the
            # repo@sha256:<hex> shape, so this should be unreachable, but never
            # trust a value bound for .env without re-checking it here too.
            ORCASLICER_CONTAINER_DIGEST=""
            ORCASLICER_CALIBRATION_AVAILABLE="no"
            print_warning "Calibration generation will be unavailable: the worker image has no registry digest, so it cannot attest a pinned build. Use pull-from-registry.sh or build-and-push-registry.sh to enable calibration."
        fi
    else
        ORCASLICER_CONTAINER_DIGEST=""
        ORCASLICER_CALIBRATION_AVAILABLE="no"
        print_warning "Calibration generation will be unavailable: the worker image has no registry digest, so it cannot attest a pinned build. Use pull-from-registry.sh or build-and-push-registry.sh to enable calibration."
    fi
}

# Print a single "Calibration generation" status line for the deploy summary,
# based on the outcome of resolve_orcaslicer_container_digest() (issue #2164).
print_calibration_status_line() {
    if [ "${ENABLE_ORCA_WORKER:-no}" != "yes" ]; then
        return 0
    fi
    if [ "${ORCASLICER_CALIBRATION_AVAILABLE:-no}" = "yes" ]; then
        print_success "Calibration generation: available (worker image digest attested)"
    else
        print_warning "Calibration generation: unavailable (worker image has no registry digest)"
    fi
}

# Find cached Docker images in common locations
find_cached_images_dir() {
    local search_paths=(
        "./docker-images"
        "$PWD/docker-images"
        "$HOME/docker-images"
        "/mnt/usb/docker-images"
        "/media/*/docker-images"
    )

    for path in "${search_paths[@]}"; do
        # Handle glob patterns
        if [[ "$path" == *"*"* ]]; then
            for expanded_path in $path; do
                if [ -d "$expanded_path" ] && [ -n "$(find "$expanded_path" -maxdepth 1 -name "*.tar" 2>/dev/null)" ]; then
                    print_info "Found cached images at: $expanded_path" >&2
                    echo "$expanded_path"
                    return 0
                fi
            done
        else
            if [ -d "$path" ] && [ -n "$(find "$path" -maxdepth 1 -name "*.tar" 2>/dev/null)" ]; then
                print_info "Found cached images at: $path" >&2
                echo "$path"
                return 0
            fi
        fi
    done

    return 1
}

# Auto-load cached images if they exist and are not in Docker
# Core function to load Docker images from TAR files
# Intelligently matches platform-tagged files (e.g., image-linux-amd64.tar)
# Usage: _load_tar_images <images_dir> [quiet]
# Returns: 0 on success, 1 on failure
# Arguments:
#   images_dir: Directory containing .tar files (with optional -platform suffix)
#   quiet: If "quiet", minimal output (for auto-load scenarios)
_load_tar_images() {
    local images_dir="$1"
    local quiet="${2:-}"

    if [ ! -d "$images_dir" ]; then
        [ "$quiet" != "quiet" ] && print_error "Images directory not found: $images_dir"
        return 1
    fi

    # Detect current platform for smart matching
    local current_platform="linux-amd64"  # Default
    if [ -n "${DOCKER_BUILD_PLATFORM:-}" ]; then
        # Convert linux/amd64 -> linux-amd64
        current_platform=$(echo "$DOCKER_BUILD_PLATFORM" | sed 's|/|-|g')
    else
        local system_arch
        system_arch=$(uname -m 2>/dev/null || echo "unknown")
        case "$system_arch" in
            arm64|aarch64) current_platform="linux-arm64" ;;
            x86_64|amd64) current_platform="linux-amd64" ;;
        esac
    fi

    # Find TAR files: prefer platform-specific, then fall back to unprefixed
    local tar_files
    local preferred_tar_files
    preferred_tar_files=$(find "$images_dir" -maxdepth 1 -name "*-${current_platform}.tar" 2>/dev/null)
    if [ -n "$preferred_tar_files" ]; then
        tar_files="$preferred_tar_files"
        [ "$quiet" != "quiet" ] && print_info "Found platform-specific images for ${current_platform}"
    else
        # Fall back to any .tar files (legacy support for non-platform-tagged files)
        tar_files=$(find "$images_dir" -maxdepth 1 -name "*.tar" 2>/dev/null)
    fi

    if [ -z "$tar_files" ]; then
        [ "$quiet" != "quiet" ] && print_error "No TAR files found in $images_dir"
        return 1
    fi

    local tar_count
    tar_count=$(echo "$tar_files" | wc -l)
    print_info "Found $tar_count cached image TAR file(s) for current platform. Loading from $images_dir..."

    local success_count=0
    local fail_count=0
    local skipped_count=0

    # Save tar_files to a temporary file to avoid here-string stdin issues with docker load
    local tar_list_file
    tar_list_file=$(mktemp)
    echo "$tar_files" > "$tar_list_file"

    while IFS= read -r tar_file; do
        [ -z "$tar_file" ] && continue
        local basename
        basename=$(basename "$tar_file")
        # Never restore an upgraded base the deployment would reject, whatever
        # export left it here; deployment then uses the standard base.
        local archive_problem
        if ! archive_problem=$(check_upgraded_base_archive "$tar_file"); then
            print_warning "Skipping $basename: ${archive_problem:-it cannot be checked}. Verify Python 3.8+ is available and use a readable archive from --prepare-offline."
            ((++skipped_count)) || true
            continue
        fi
        print_info "Loading $basename..."
        if docker load -i "$tar_file" > /dev/null 2>&1; then
            remove_archive_pinned_tags "$tar_file"
            print_success "Loaded: $basename"
            ((++success_count)) || true  # Avoid set -e exit on ((0++))
        else
            print_warning "Failed to load $basename"
            ((++fail_count)) || true
        fi
    done < "$tar_list_file"
    rm -f "$tar_list_file"

    if [ $fail_count -gt 0 ]; then
        print_warning "Failed to load $fail_count images from cache"
        return 1
    fi

    if [ "$skipped_count" -gt 0 ]; then
        print_warning "Skipped $skipped_count rejected or unreadable image archive(s)"
    fi
    if [ "$success_count" -eq 0 ]; then
        if [ "$quiet" = "quiet" ]; then
            print_warning "No usable cached images; continuing without them"
            return 0
        fi
        print_error "No usable image archives in $images_dir"
        return 1
    fi
    print_success "Successfully loaded $success_count/$tar_count images"
    return 0
}

# Removes an archive this export did not produce, failing if it remains, so a
# reused directory never ships one that was rejected or failed to save.
remove_export_archive() {
    rm -f -- "$1" 2> /dev/null || true
    if [ -e "$1" ] || [ -L "$1" ]; then
        print_error "Cannot remove $1, left by an earlier export. Remove it before shipping or loading this directory."
        return 1
    fi
}

# Export saves each verified base with a tag pinned to its checked ID; the
# intended tag remains after the pinned one is removed.
remove_archive_pinned_tags() {
    local python_cmd tag
    python_cmd=$(resolve_python_cmd) || return 0
    while IFS= read -r tag; do
        [ -n "$tag" ] || continue
        docker image rm "$tag" > /dev/null 2>&1 || true
    done < <("$python_cmd" "$SCRIPT_DIR/registry/upgraded_bases.py" pinned "$1" 2>/dev/null || true)
}

# Auto-load cached images if they exist and are not already in Docker
auto_load_cached_images() {
    local images_dir="${1:-.}"

    # If ImagesDir not specified, search for cached images automatically
    if [ -z "$images_dir" ] || [ "$images_dir" = "." ]; then
        print_info "Searching for cached Docker images..."
        images_dir=$(find_cached_images_dir) || true
        if [ -z "$images_dir" ]; then
            print_info "No cached images found in common locations"
            print_info "Images will be built during docker-compose deployment"
            return 0
        fi
    fi

    if [ ! -d "$images_dir" ]; then
        print_info "Images directory not found: $images_dir"
        print_info "Images will be built during docker-compose deployment"
        return 0
    fi

    # Check if there are any TAR files
    local tar_files
    tar_files=$(find "$images_dir" -maxdepth 1 -name "*.tar" 2>/dev/null)
    if [ -z "$tar_files" ]; then
        print_info "No cached images found in $images_dir"
        print_info "Images will be built during docker-compose deployment"
        return 0
    fi

    # Find images that need to be loaded
    local images_to_load=()
    for image in "${DOCKER_BASE_IMAGES[@]}"; do
        if ! test_image_exists "$image"; then
            images_to_load+=("$image")
        fi
    done

    if [ ${#images_to_load[@]} -eq 0 ]; then
        print_info "All required images are already in Docker"
        return 0
    fi

    # Use the core loading function
    _load_tar_images "$images_dir" "quiet"

    print_info "  Note: Upgraded base images will be used directly by docker-compose if available"

    # After loading, check if orcaslicer-binaries was loaded and set ORCA_ASSET_IMAGE
    # This enables the build system to skip downloading OrcaSlicer from GitHub
    for local_image in "${DOCKER_LOCAL_IMAGES[@]}"; do
        if docker image inspect "$local_image" >/dev/null 2>&1; then
            if [[ "$local_image" == orcaslicer-binaries:* ]]; then
                export ORCA_ASSET_IMAGE="$local_image"
                print_info "Loaded prebuilt OrcaSlicer binaries: $local_image"
            fi
        fi
    done
}

# Find OrcaSlicer AppImage in common cache locations
find_cached_orcaslicer_dir() {
    local search_paths=(
        "./docker-images/orcaslicer"
        "$PWD/docker-images/orcaslicer"
        "$HOME/docker-images/orcaslicer"
        "/mnt/usb/docker-images/orcaslicer"
        "/media/*/docker-images/orcaslicer"
    )

    for path in "${search_paths[@]}"; do
        # Handle glob patterns
        if [[ "$path" == *"*"* ]]; then
            for expanded_path in $path; do
                if [ -d "$expanded_path" ] && [ -n "$(find "$expanded_path" -maxdepth 1 -name "*.AppImage" 2>/dev/null)" ]; then
                    echo "$expanded_path"
                    return 0
                fi
            done
        else
            if [ -d "$path" ] && [ -n "$(find "$path" -maxdepth 1 -name "*.AppImage" 2>/dev/null)" ]; then
                echo "$path"
                return 0
            fi
        fi
    done

    return 1
}

# Auto-load OrcaSlicer AppImage if found in cache
auto_load_orcaslicer() {
    local orca_dir="${1:-.}"

    # If OrcaDir not specified, search for it
    if [ -z "$orca_dir" ] || [ "$orca_dir" = "." ]; then
        orca_dir=$(find_cached_orcaslicer_dir) || {
            print_info "OrcaSlicer AppImage not found in any cache location"
            print_info "Will be downloaded during first Docker build if needed"
            return 0
        }
    fi

    if [ ! -d "$orca_dir" ]; then
        print_info "OrcaSlicer cache directory not found: $orca_dir"
        return 0
    fi

    local appimages
    appimages=$(find "$orca_dir" -maxdepth 1 -name "*.AppImage" 2>/dev/null)
    if [ -z "$appimages" ]; then
        print_info "No OrcaSlicer AppImage found in cache: $orca_dir"
        return 0
    fi

    # Set environment variable for Docker build context
    export ORCA_ASSET_PATH="$orca_dir"

    local count
    count=$(echo "$appimages" | wc -l)
    print_success "Found $count cached OrcaSlicer AppImage(s)"
    while IFS= read -r img; do
        local size
        size=$(($(stat -f%z "$img" 2>/dev/null || stat -c%s "$img" 2>/dev/null) / 1048576))
        print_info "  ✓ $(basename "$img") ($size MB)"
    done <<< "$appimages"

    print_info "OrcaSlicer cache location: $orca_dir"
    print_info "Automatically configured for deployment"

    return 0
}

 # Verify deployment
# Note: verify_deployment() is defined later in this script. The older/duplicate
# implementation that previously appeared here was removed to avoid function
# shadowing. Keep a single canonical implementation (the later one) so behavior
# is deterministic.

# Global guard: disable all slicer-related automatic builds when requested.
# Preserve the environment policy before a stored config is sourced so config
# values cannot re-enable workers later.
SLICER_BUILDS_FORCE_DISABLED=false
if [ "${DISABLE_SLICER_BUILDS:-}" = "true" ] || [ "${DISABLE_SLICER_BUILDS:-}" = "1" ]; then
    SLICER_BUILDS_FORCE_DISABLED=true
    print_warning "DISABLE_SLICER_BUILDS is set; automatic OrcaSlicer worker builds will be disabled."
    # Ensure variables exist so downstream logic respects the disable
    ENABLE_ORCA_WORKER=no
    ORCA_WORKER_COUNT=0
fi

# Defaults for Orca worker flags

# Audit log helper: record removal actions with timestamp and actor
# Note: audit_log function is defined in common-utils.sh
DEPLOY_AUDIT_LOG=${DEPLOY_AUDIT_LOG:-"./.deploy-audit.log"}

# Defensive helper: remove any top-level `version:` keys from YAML files generated by this script.
# Uses awk to filter lines starting with optional whitespace followed by 'version:' (case-insensitive)
# and rewrites the file atomically. This avoids macOS vs Linux sed -i portability issues.
remove_version_keys() {
    local file="$1"
    [ -f "$file" ] || return 0
    # Create a temporary file in the same dir to avoid cross-fs mv issues
    local dir
    dir=$(dirname "$file")
    local tmp
    tmp=$(mktemp "$dir/.tmp.XXXXXX") || tmp="${file}.tmp"
    # Filter out lines that begin with optional whitespace then 'version:' (case-insensitive)
    awk 'BEGIN{IGNORECASE=1} !/^[[:space:]]*version[[:space:]]*:/' "$file" > "$tmp" || true
    # Preserve mode if possible
    if [ -f "$tmp" ]; then
        mv "$tmp" "$file" 2>/dev/null || (cat "$tmp" > "$file" && rm -f "$tmp")
    fi
}

# Generic helper to upsert KEY=value pairs in simple env/config files
update_kv_file() {
    local file="$1"
    local key="$2"
    local value="$3"
    local tmp
    tmp=$(mktemp "${file}.tmp.XXXXXX" 2>/dev/null || mktemp)
    local found=0

    if [ -f "$file" ]; then
        while IFS= read -r line || [ -n "$line" ]; do
            if [[ "$line" == "$key="* ]]; then
                echo "$key=$value" >> "$tmp"
                found=1
            else
                echo "$line" >> "$tmp"
            fi
        done < "$file"
        if [ $found -eq 0 ]; then
            echo "$key=$value" >> "$tmp"
        fi
    else
        echo "$key=$value" > "$tmp"
    fi

    mv "$tmp" "$file"
}

get_kv_from_file() {
    local file="$1"
    local key="$2"
    [ -f "$file" ] || return 1
    grep -E "^${key}=" "$file" 2>/dev/null | tail -1 | sed -E "s/^${key}=//"
}

load_env_file() {
    if [ -f "$ENV_FILE" ]; then
        local obico_ml_image_override="${OBICO_ML_IMAGE:-}"
        set -a
        # shellcheck disable=SC1090
        source "$ENV_FILE"
        set +a
        if [ -n "$obico_ml_image_override" ] && [ "$obico_ml_image_override" != "${OBICO_ML_IMAGE_DEFAULT:-}" ]; then
            OBICO_ML_IMAGE="$obico_ml_image_override"
            export OBICO_ML_IMAGE
        fi
    fi
}

# Helper: ensure the current shell exports a KEY=value pair.
set_exported_env_var() {
    local key="$1"
    local value="$2"
    if [ -z "$key" ]; then
        return 1
    fi
    export "$key=$value"
}

# Helper: resync a specific variable from the env file when it changes on disk.
sync_env_var_with_file() {
    local key="$1"
    [ -n "$key" ] || return 0
    local env_file="${ENV_FILE:-.env}"
    local file_value
    file_value=$(get_kv_from_file "$env_file" "$key" || true)
    if [ -z "$file_value" ]; then
        return 0
    fi
    local current_value
    current_value=$(printenv "$key" 2>/dev/null || true)
    if [ "$current_value" != "$file_value" ]; then
        print_info "Resyncing $key from $ENV_FILE to avoid stale shell overrides"
        set_exported_env_var "$key" "$file_value"
    fi
}

ensure_database_passwords() {
    local provider="$(echo "${DB_PROVIDER:-}" | tr '[:upper:]' '[:lower:]')"
    local env_pw=""
    env_pw=$(get_kv_from_file "$ENV_FILE" "POSTGRES_PASSWORD" || true)

    case "$provider" in
        postgres)
            if [ -n "$env_pw" ]; then
                POSTGRES_PASSWORD="$env_pw"
                return 0
            fi

            print_warning "Detected empty POSTGRES_PASSWORD after loading $ENV_FILE; regenerating secure password."
            local new_pw="${DB_PASSWORD:-}"
            if [ -z "$new_pw" ]; then
                new_pw=$(generate_random_password)
            fi

            POSTGRES_PASSWORD="$new_pw"
            DB_PASSWORD="$new_pw"

            update_kv_file "$ENV_FILE" "POSTGRES_PASSWORD" "$POSTGRES_PASSWORD"
            update_kv_file "$ENV_FILE" "DB_PASSWORD" "$DB_PASSWORD"

            local conn="Host=database;Database=${POSTGRES_DB:-printfarmer};Username=${POSTGRES_USER:-postgres};Password=$POSTGRES_PASSWORD"
            update_kv_file "$ENV_FILE" "ConnectionStrings__Default" "$conn"
            update_kv_file "$ENV_FILE" "CONNECTION_STRING" "$conn"
            set_exported_env_var "ConnectionStrings__Default" "$conn"
            set_exported_env_var "CONNECTION_STRING" "$conn"

            if [ -f "$CONFIG_FILE" ]; then
                local escaped_pg_pw escaped_db_pw escaped_conn
                escaped_pg_pw=$(printf '%q' "$POSTGRES_PASSWORD")
                escaped_db_pw=$(printf '%q' "$DB_PASSWORD")
                escaped_conn=$(printf '%q' "$conn")
                update_kv_file "$CONFIG_FILE" "POSTGRES_PASSWORD" "$escaped_pg_pw"
                update_kv_file "$CONFIG_FILE" "DB_PASSWORD" "$escaped_db_pw"
                update_kv_file "$CONFIG_FILE" "CONNECTION_STRING" "$escaped_conn"
            fi

            print_success "Repaired missing PostgreSQL password (saved to $ENV_FILE)"
            ;;
        sqlserver)
            if [ -n "${SQLSERVER_PASSWORD:-}${MSSQL_SA_PASSWORD:-}" ]; then
                return 0
            fi
            print_error "SQL Server password is empty. Update SQLSERVER_PASSWORD in $ENV_FILE and rerun."
            exit 3
            ;;
    esac
}

mask_secret_short() {
    local s="$1"
    local len=${#s}
    if [ $len -le 4 ]; then
        printf '%s' "$s"
        return
    fi
    printf '%s****%s' "${s:0:2}" "${s: -2}"
}

ensure_connection_string_password() {
    local provider="$(echo "${DB_PROVIDER:-}" | tr '[:upper:]' '[:lower:]')"

    local conn
    conn=$(get_kv_from_file "$ENV_FILE" "ConnectionStrings__Default" || true)
    if [ -z "$conn" ]; then
        print_warning "ConnectionStrings__Default is missing or empty in $ENV_FILE; Docker Compose requires it. Run scripts/deploy-docker.sh --regenerate-config or set it before deployment."
        return 0
    fi

    local current_password
    current_password=$(extract_conn_setting "Password" "$conn")
    if [ -n "$current_password" ]; then
        return 0
    fi
    local fallback_pw=""
    case "$provider" in
        postgres)
            fallback_pw=$(get_kv_from_file "$ENV_FILE" "POSTGRES_PASSWORD" || true)
            ;;
        sqlserver)
            fallback_pw=$(get_kv_from_file "$ENV_FILE" "SQLSERVER_PASSWORD" || true)
            if [ -z "$fallback_pw" ]; then
                fallback_pw=$(get_kv_from_file "$ENV_FILE" "MSSQL_SA_PASSWORD" || true)
            fi
            ;;
    esac

    if [ -z "$fallback_pw" ]; then
        print_error "ConnectionStrings__Default is missing Password= and no provider password could be found in $ENV_FILE."
        print_error "Update the environment file with the correct password and rerun the deployment."
        exit 3
    fi

    local rebuilt=""
    local added_password=false
    IFS=';' read -ra conn_parts <<< "$conn"
    for part in "${conn_parts[@]}"; do
        if [ -z "$part" ]; then
            continue
        fi
        local key="${part%%=*}"
        local value="${part#*=}"
        local key_lower=$(echo "$key" | tr '[:upper:]' '[:lower:]')
        if [ "$key_lower" = "password" ]; then
            value="$fallback_pw"
            added_password=true
        fi
        if [ -n "$rebuilt" ]; then
            rebuilt+=";"
        fi
        rebuilt+="$key=$value"
    done

    if [ "$added_password" = false ]; then
        if [ -n "$rebuilt" ]; then
            rebuilt+=";"
        fi
        rebuilt+="Password=$fallback_pw"
    fi

    update_kv_file "$ENV_FILE" "ConnectionStrings__Default" "$rebuilt"
    set_exported_env_var "ConnectionStrings__Default" "$rebuilt"
    print_info "ConnectionStrings__Default had no password; patched using provider credentials ($(mask_secret_short "$fallback_pw"))."
}

# Migrate legacy PostgreSQL credential storage (issue #1392) so POSTGRES_PASSWORD
# is the single persisted source of truth. Historically .deploy-config could hold
# three independent copies of the password (POSTGRES_PASSWORD, the DB_PASSWORD
# compatibility alias, and the password embedded in CONNECTION_STRING). If those
# drifted, a redeploy could regenerate containers with a credential that no longer
# matches the PostgreSQL role that already exists on disk, crash-looping the API
# with error 28P01.
#
# Call this after sourcing $CONFIG_FILE (and restoring any explicit caller
# overrides) but before save_deployment_config/generate_env_file run, so both
# persist the resolved canonical value. Only applies to managed `postgres`
# deployments; `sqlserver` already has a single canonical key
# (SQLSERVER_PASSWORD/MSSQL_SA_PASSWORD) and `external`/unknown providers keep
# their own connection string untouched, since the script cannot derive their
# connection details from provider-specific settings.
migrate_legacy_db_credentials() {
    local provider
    provider="$(echo "${DB_PROVIDER:-}" | tr '[:upper:]' '[:lower:]')"
    [ "$provider" = "postgres" ] || return 0

    # An EXT_DB_HOST means this deployment points at a user-managed external
    # database server rather than the bundled compose "database" container
    # (DB_PROVIDER can be "postgres" for a Postgres-compatible external server
    # too). Never rewrite those connection details.
    [ -z "${EXT_DB_HOST:-}" ] || return 0

    local cfg_pg_pw="${POSTGRES_PASSWORD:-}"
    local cfg_db_pw="${DB_PASSWORD:-}"
    local cfg_conn_pw=""
    if [ -n "${CONNECTION_STRING:-}" ]; then
        cfg_conn_pw=$(extract_conn_setting "Password" "$CONNECTION_STRING" 2>/dev/null || true)
    fi

    # An existing .env represents the active, already-deployed containers. Its
    # POSTGRES_PASSWORD is the credential PostgreSQL was actually initialized
    # with, so it always wins over whatever .deploy-config says.
    local env_file="${ENV_FILE:-.env}"
    local env_pg_pw=""
    if [ -f "$env_file" ]; then
        env_pg_pw=$(get_kv_from_file "$env_file" "POSTGRES_PASSWORD" || true)
    fi

    local canonical_pw="" canonical_source=""
    if [ -n "$env_pg_pw" ]; then
        canonical_pw="$env_pg_pw"
        canonical_source="the active $env_file"
    elif [ -n "$cfg_pg_pw" ]; then
        canonical_pw="$cfg_pg_pw"
        canonical_source="the stored POSTGRES_PASSWORD"
    elif [ -n "$cfg_db_pw" ]; then
        canonical_pw="$cfg_db_pw"
        canonical_source="the DB_PASSWORD compatibility alias"
    elif [ -n "$cfg_conn_pw" ]; then
        canonical_pw="$cfg_conn_pw"
        canonical_source="the legacy embedded connection-string password"
    fi

    # Nothing persisted anywhere yet; a fresh password will be generated later
    # by ensure_database_passwords/generate_env_file. Nothing to migrate.
    [ -n "$canonical_pw" ] || return 0

    # Detect drift: any of the three legacy fields disagreeing with the
    # canonical value, or a legacy field missing entirely (e.g. POSTGRES_PASSWORD
    # never set while only DB_PASSWORD was), counts as needing migration.
    local needs_migration=false
    if [ "$cfg_pg_pw" != "$canonical_pw" ]; then needs_migration=true; fi
    if [ -n "$cfg_db_pw" ] && [ "$cfg_db_pw" != "$canonical_pw" ]; then needs_migration=true; fi
    if [ -n "$cfg_conn_pw" ] && [ "$cfg_conn_pw" != "$canonical_pw" ]; then needs_migration=true; fi

    if [ "$needs_migration" = "true" ]; then
        print_warning "Detected legacy/divergent PostgreSQL credential storage in $CONFIG_FILE; migrating to $canonical_source as the single source of truth (no secret values logged)."
    fi

    # Resync every in-memory copy so downstream logic (ensure_database_passwords,
    # generate_env_file, save_deployment_config) always sees the canonical value,
    # even on a run where nothing had drifted (idempotent no-op rewrite).
    POSTGRES_PASSWORD="$canonical_pw"
    DB_PASSWORD="$canonical_pw"
    CONNECTION_STRING="Host=database;Database=${POSTGRES_DB:-printfarmer};Username=${POSTGRES_USER:-postgres};Password=${canonical_pw}"
    set_exported_env_var "POSTGRES_PASSWORD" "$POSTGRES_PASSWORD"
    set_exported_env_var "DB_PASSWORD" "$DB_PASSWORD"
    set_exported_env_var "CONNECTION_STRING" "$CONNECTION_STRING"

    if [ "$needs_migration" = "true" ] && [ -f "$CONFIG_FILE" ]; then
        # CONFIG_FILE is sourced as bash elsewhere, so every persisted value must
        # be shell-quoted via printf '%q' to survive a password containing shell
        # metacharacters (generate_random_password's fallback charset includes
        # $, &, *, (, ) — an unescaped write here could corrupt or execute on the
        # next `source "$CONFIG_FILE"`).
        local escaped_pg_pw escaped_db_pw escaped_conn
        escaped_pg_pw=$(printf '%q' "$POSTGRES_PASSWORD")
        escaped_db_pw=$(printf '%q' "$DB_PASSWORD")
        escaped_conn=$(printf '%q' "$CONNECTION_STRING")
        update_kv_file "$CONFIG_FILE" "POSTGRES_PASSWORD" "$escaped_pg_pw"
        update_kv_file "$CONFIG_FILE" "DB_PASSWORD" "$escaped_db_pw"
        update_kv_file "$CONFIG_FILE" "CONNECTION_STRING" "$escaped_conn"
        chmod 600 "$CONFIG_FILE" 2>/dev/null || true
        print_success "Rewrote $CONFIG_FILE with the canonical PostgreSQL credential."
    fi
}

# Helper: generate a random strong password for database SA user
generate_random_password() {
    # Try openssl first for portability
    if command -v openssl >/dev/null 2>&1; then
        pw=$(openssl rand -base64 18 | tr -d '/+' | cut -c1-16)
    else
        pw=$(tr -dc 'A-Za-z0-9!@#$%&*()-_=+' </dev/urandom 2>/dev/null | head -c 16 || echo "Pfarm$(date +%s)")
    fi

    # Ensure basic complexity: at least one upper, one lower, one digit, one symbol
    if ! echo "$pw" | grep -q '[A-Z]'; then
        pw="A$pw"
    fi
    if ! echo "$pw" | grep -q '[a-z]'; then
        pw="${pw}a"
    fi
    if ! echo "$pw" | grep -q '[0-9]'; then
        pw="${pw}1"
    fi
    # Symbol = any non-alphanumeric
    if ! echo "$pw" | grep -q '[^A-Za-z0-9]'; then
        pw="${pw}!"
    fi

    echo "$pw"
}

# Helper: generate a secure bootstrap key for slicer worker registration.
generate_slicer_api_key() {
    local generated_key=""

    if command -v openssl >/dev/null 2>&1; then
        generated_key="$(openssl rand -hex 32)" || return 1
    elif [ -r /dev/urandom ] && command -v base64 >/dev/null 2>&1; then
        generated_key="$(head -c 32 /dev/urandom | base64 | tr -d '\r\n=')" || return 1
    else
        echo "Error: Unable to generate a worker registration key from a cryptographically secure source." >&2
        return 1
    fi

    if [ ${#generated_key} -lt 32 ]; then
        echo "Error: Secure worker registration key generation returned insufficient entropy." >&2
        return 1
    fi

    printf '%s' "$generated_key"
}

# Resolve the bootstrap registration key before any deployment file is rewritten.
resolve_worker_shared_api_key() {
    if [ -n "${WORKER_SHARED_API_KEY:-}" ]; then
        print_info "Using existing worker bootstrap registration key (preserved)"
        export WORKER_SHARED_API_KEY
        return 0
    fi

    local env_file="${ENV_FILE:-.env}"
    if [ -f "${CONFIG_FILE:-}" ]; then
        WORKER_SHARED_API_KEY=$(get_kv_from_file "$CONFIG_FILE" "WORKER_SHARED_API_KEY" || true)
    fi
    if [ -z "${WORKER_SHARED_API_KEY:-}" ] && [ -f "$env_file" ]; then
        WORKER_SHARED_API_KEY=$(get_kv_from_file "$env_file" "WORKER_SHARED_API_KEY" || true)
    fi
    if [ -z "${WORKER_SHARED_API_KEY:-}" ]; then
        WORKER_SHARED_API_KEY=$(generate_slicer_api_key) || return 1
        print_info "Generated a new worker bootstrap registration key"
    else
        print_info "Recovered the existing worker bootstrap registration key"
    fi

    export WORKER_SHARED_API_KEY
}

# Resolve the private API-to-slicer-host promotion key before deployment files are rewritten.
resolve_promotion_shared_api_key() {
    if [ -n "${PROMOTION_SHARED_API_KEY:-}" ]; then
        print_info "Using existing slicer promotion authentication key (preserved)"
        export PROMOTION_SHARED_API_KEY
        return 0
    fi

    local env_file="${ENV_FILE:-.env}"
    if [ -f "${CONFIG_FILE:-}" ]; then
        PROMOTION_SHARED_API_KEY=$(get_kv_from_file "$CONFIG_FILE" "PROMOTION_SHARED_API_KEY" || true)
    fi
    if [ -z "${PROMOTION_SHARED_API_KEY:-}" ] && [ -f "$env_file" ]; then
        PROMOTION_SHARED_API_KEY=$(get_kv_from_file "$env_file" "PROMOTION_SHARED_API_KEY" || true)
    fi
    if [ -z "${PROMOTION_SHARED_API_KEY:-}" ]; then
        PROMOTION_SHARED_API_KEY=$(generate_slicer_api_key) || return 1
        print_info "Generated a new slicer promotion authentication key"
    else
        print_info "Recovered the existing slicer promotion authentication key"
    fi

    export PROMOTION_SHARED_API_KEY
}

resolve_deployment_shared_keys() {
    resolve_worker_shared_api_key || {
        print_error "Unable to resolve a worker bootstrap registration key"
        return 1
    }
    resolve_promotion_shared_api_key || {
        print_error "Unable to resolve a slicer promotion authentication key"
        return 1
    }
}

# Helper: generate a secure JWT signing key
# Returns a Base64-encoded 256-bit (32-byte) key suitable for HMAC-SHA256
generate_jwt_key() {
    if command -v openssl >/dev/null 2>&1; then
        openssl rand -base64 32
    else
        # Fallback: use /dev/urandom with base64; if that fails, abort rather than using a weak, predictable key
        if ! head -c 32 /dev/urandom 2>/dev/null | base64; then
            echo "Error: Failed to generate JWT signing key; no cryptographically secure random source available." >&2
            return 1
        fi
    fi
}

generate_deployment_config() {
    local include_monitoring="${1:-true}"  # Default to true
    local include_telemetry="${2:-true}"   # Default to true
    local include_security="${3:-false}"
    local include_registry="${4:-false}"
    local include_discovery="${5:-false}"
    local output_dir="${6:-$(pwd)}"

    print_info "Generating deployment configuration..."

    # Use the compose generator
    local generator_cmd="$SCRIPT_DIR/docker/compose-generator.sh"
    local generator_args=()

    # Monitoring and telemetry: pass exclude flags if disabled, include flags if enabled
    # Generator defaults to enabled, so we only need to pass exclude when false
    if [ "$include_monitoring" = "false" ]; then
        generator_args+=("--exclude-monitoring")
    fi
    if [ "$include_telemetry" = "false" ]; then
        generator_args+=("--exclude-telemetry")
    fi
    if [ "$include_security" = "true" ]; then
        generator_args+=("--include-security")
    fi
    if [ "$include_registry" = "true" ]; then
        generator_args+=("--include-registry")
    fi
    if [ "$include_discovery" = "true" ]; then
        generator_args+=("--include-discovery")
    fi

    # Add Spoolman container if user chose to deploy it
    if [ "${DEPLOY_SPOOLMAN_CONTAINER:-no}" = "yes" ]; then
        generator_args+=("--include-spoolman")
    fi

    # Add go2rtc sidecar if user chose to deploy it
    if [ "${DEPLOY_GO2RTC:-no}" = "yes" ]; then
        generator_args+=("--include-go2rtc")
    fi

    if [ "${DEPLOY_OBICO_ML:-no}" = "yes" ]; then
        generator_args+=("--include-obico-ml")
    fi
    if [ "${DEPLOY_PRINTGUARD:-no}" = "yes" ]; then
        generator_args+=("--include-printguard")
    fi

    # Add worker configuration. When scaling to more than one worker, pass the
    # count itself so compose-generator.sh renders N distinct
    # orcaslicer-worker-1..N services (each with its own Worker__InstanceId)
    # instead of a single service later scaled with `--scale` (issue #1847:
    # `--scale` gives every replica byte-identical environment, so a shared
    # instance ID/env var cannot distinguish them).
    if [ -n "${ENABLE_ORCA_WORKER:-}" ]; then
        if [ "$ENABLE_ORCA_WORKER" = "yes" ] && [ "${ORCA_WORKER_COUNT:-1}" -gt 1 ]; then
            generator_args+=("--enable-orca-worker" "$ORCA_WORKER_COUNT")
        else
            generator_args+=("--enable-orca-worker" "$ENABLE_ORCA_WORKER")
        fi
    fi


    # Add database provider configuration
    if [ -n "${DB_PROVIDER:-}" ]; then
        generator_args+=("--db-provider" "$DB_PROVIDER")
    fi

    # Add pgAdmin configuration (only for PostgreSQL)
    if [ "$ENABLE_PGADMIN" = "true" ]; then
        db_provider_lower=$(echo "${DB_PROVIDER:-postgres}" | tr '[:upper:]' '[:lower:]')
        if [ "$db_provider_lower" = "postgres" ] || [ "$db_provider_lower" = "postgresql" ]; then
            generator_args+=("--enable-pgadmin")
        else
            print_warning "pgAdmin is only supported with PostgreSQL. Skipping pgAdmin deployment."
            ENABLE_PGADMIN=false
        fi
    fi

    # Set output directory
    generator_args+=("--output-dir" "$output_dir")

    if [ "$DRY_RUN" = "true" ]; then
        generator_args+=("--dry-run")
    fi

    if [ "${KEEP_GENERATED:-true}" = "false" ]; then
        generator_args+=("--cleanup-generated")
    fi

    # Check if the generator exists
    if [ ! -f "$generator_cmd" ]; then
        print_error "Compose generator not found: $generator_cmd"
        print_info "Falling back to legacy compose file generation..."
        return 1
    fi

    # Run the generator
    local elastic_env_value="${ENABLE_ELASTIC_STACK:-false}"

    local stage="${7:-all}"
    if [[ "$stage" == compose && "$DRY_RUN" != true ]]; then
        deferred_config_args=("${generator_args[@]}")
    fi
    if PF_GENERATOR_STAGE="$stage" ENABLE_ELASTIC_STACK="$elastic_env_value" "$generator_cmd" "${generator_args[@]}"; then
        print_success "Deployment configuration generated successfully"

        # Set the compose file path for the rest of the deployment script
        COMPOSE_FILE="docker-compose.yml"

        # Record generated files for cleanup
        GENERATED_FILES=(
            "docker-compose.yml"
            "docker-entrypoint-config.sh"
        )

        # Add Dockerfiles - all deployments use multi-stage builds
        GENERATED_FILES+=("Dockerfile.multistage")

        # Ensure Dockerfile.multistage is available in the output directory. Many compose templates
        # expect this file at the compose context root (docker compose build with context: .).
        # Prefer the repo-local dockerfiles/ copy if present; copy it into the output dir so builds
        # that use context '.' can find it.
        if [ -f "$REPO_ROOT/dockerfiles/Dockerfile.multistage" ]; then
            if [ ! -f "$output_dir/Dockerfile.multistage" ]; then
                print_info "Copying dockerfiles/Dockerfile.multistage -> $output_dir/Dockerfile.multistage"
                cp "$REPO_ROOT/dockerfiles/Dockerfile.multistage" "$output_dir/Dockerfile.multistage" || true
            fi
            # Ensure it's listed for potential cleanup
            case " ${GENERATED_FILES[*]} " in
                *" Dockerfile.multistage "*) : ;;
                *) GENERATED_FILES+=("Dockerfile.multistage");;
            esac
        fi

        # Add optional config files
        [ "$include_monitoring" = "true" ] && GENERATED_FILES+=("prometheus.yml")
        [ "$include_telemetry" = "true" ] && GENERATED_FILES+=("otel-collector-config.yaml")
        [ "$include_security" = "true" ] && GENERATED_FILES+=("security-config.json")
        [ "$include_registry" = "true" ] && GENERATED_FILES+=("registry-config.yml")

        return 0
    else
        print_error "Failed to generate deployment configuration"
        return 1
    fi
}

# Cleanup generated deployment files
cleanup_generated_files() {
    if [ "${KEEP_GENERATED:-true}" = "true" ]; then
        print_info "Keeping generated deployment files (set KEEP_GENERATED=false or use --cleanup-generated to auto-remove)"
        return 0
    fi

    if [ -n "${GENERATED_FILES:-}" ]; then
        print_info "Cleaning up generated deployment files..."
        for file in "${GENERATED_FILES[@]}"; do
            if [ -f "$file" ]; then
                rm -f "$file"
                print_info "  • Removed $file"
            fi
        done
        audit_log "cleanup" "removed generated files: ${GENERATED_FILES[*]}"
    fi
}

# Helper: read a value from generated environment file (if present)
get_env_value() {
    local key="$1"
    [ -f "$ENV_FILE" ] || return 0
    # shellcheck disable=SC2002
    cat "$ENV_FILE" 2>/dev/null | grep -E "^${key}=" | tail -1 | cut -d= -f2- | tr -d '\r'
}

# Helper: extract a key from semicolon-delimited connection string (case-insensitive)
extract_conn_setting() {
    local target_key="$1"
    local conn_string="$2"
    [ -n "$conn_string" ] || return 0
    echo "$conn_string" | tr ';' '\n' | while IFS= read -r segment; do
        local key=$(echo "$segment" | cut -d= -f1 | tr '[:upper:]' '[:lower:]')
        local value=$(echo "$segment" | cut -d= -f2-)
        if [ "$key" = "$(echo "$target_key" | tr '[:upper:]' '[:lower:]')" ]; then
            echo "$value"
            return 0
        fi
    done
}

run_api_diagnostics() {
    local title="${1:-🩺 API Diagnostics}"
    print_header "$title"

    if [ ! -f "$ENV_FILE" ]; then
        print_warning "Environment file $ENV_FILE not found; skipping configuration diagnostics."
    else
        local conn_string
        conn_string=$(get_env_value "ConnectionStrings__Default")
        if [ -n "$conn_string" ]; then
            print_info "ConnectionStrings__Default: $conn_string"

            # Assume bridge networking; warn if connection string points to localhost
            if echo "$conn_string" | grep -qiE 'host=(localhost|127\.0\.0\.1)'; then
                print_warning "Connection string points to localhost while bridge networking is expected; use the service name (e.g., Host=database)."
            fi
        else
            print_warning "ConnectionStrings__Default not found in $ENV_FILE."
        fi
    fi

    print_info "Container status snapshot:"
    dc ps || true

    if [ "$ARCHITECTURE" = "microservices" ]; then
    print_info "Database container status:"
    dc ps database || true
    fi

    local provider=$(echo "${DB_PROVIDER:-postgres}" | tr '[:upper:]' '[:lower:]')

    case "$provider" in
        postgres)
            if dc --format json ps --services 2>/dev/null | grep -q '^database$'; then
                local pg_user pg_db pg_password
                pg_user=$(get_env_value "POSTGRES_USER"); pg_user=${pg_user:-postgres}
                pg_db=$(get_env_value "POSTGRES_DB"); pg_db=${pg_db:-printfarmer}
                pg_password=$(get_env_value "POSTGRES_PASSWORD")

                if [ -n "$pg_password" ]; then
                    print_info "PostgreSQL readiness (pg_isready):"
                    dc exec -T database sh -c "PGPASSWORD=\"$pg_password\" pg_isready -U \"$pg_user\" -d \"$pg_db\"" || true
                    print_info "Sample database tables:"
                    dc exec -T database sh -c "PGPASSWORD=\"$pg_password\" psql -U \"$pg_user\" -d \"$pg_db\" -At -c \"SELECT table_name FROM information_schema.tables WHERE table_schema='public' ORDER BY table_name LIMIT 5;\"" || true
                else
                    print_warning "POSTGRES_PASSWORD not set; skipping Postgres connectivity diagnostics."
                fi
            fi
            ;;
        sqlserver)
            if dc --format json ps --services 2>/dev/null | grep -q '^database$'; then
                local sql_password sql_db
                sql_password=$(get_env_value "SQLSERVER_PASSWORD"); sql_password=${sql_password:-$(get_env_value "DB_PASSWORD")}
                sql_db=$(get_env_value "SQLSERVER_DB"); sql_db=${sql_db:-printfarmer}

                    if [ -n "$sql_password" ]; then
                    print_info "SQL Server ping (sqlcmd):"
                    dc exec -T database /opt/mssql-tools/bin/sqlcmd -S localhost -U sa -P "$sql_password" -Q "SELECT name FROM sys.databases;" || true
                else
                    print_warning "SQLSERVER_PASSWORD not found; skipping SQL Server diagnostics."
                fi
            fi
            ;;
        *)
            if [ "$ARCHITECTURE" = "microservices" ]; then
                print_warning "No diagnostics defined for DB provider '$provider'."
            fi
            ;;
    esac

    local conn_string
    conn_string=$(get_env_value "ConnectionStrings__Default")
    if [ -n "$conn_string" ]; then
        local db_host
        db_host=$(extract_conn_setting "Host" "$conn_string")
        if [ -z "$db_host" ]; then
            db_host=$(extract_conn_setting "Server" "$conn_string")
        fi
        if [ -z "$db_host" ]; then
            db_host=$(extract_conn_setting "Data Source" "$conn_string")
        fi

        if [ -n "$db_host" ]; then
            local api_running
            api_running=$(dc ps --format '{{.Name}} {{.State}}' 2>/dev/null | grep 'api ' || true)
            if echo "$api_running" | grep -qi 'running'; then
                print_info "DNS reachability from API container (ping $db_host):"
                docker compose --env-file "$ENV_FILE" exec -T api sh -c "ping -c 1 -W 1 $db_host" || true
            fi
        fi
    fi

    print_info "Recent API logs (last 40 lines):"
    dc logs api --tail 40 || true
}

# Note: force_remove_matching_containers is now provided by docker-utils.sh
# as docker_force_remove_matching_containers()


# Function to prompt user with default value
prompt_with_default() {
    local prompt="$1"
    local default="$2"
    local var_name="$3"

    # If variable already set (from env or loaded config), use it as default
    if [ -n "${!var_name:-}" ]; then
        default="${!var_name}"
    fi

    if [ "$NON_INTERACTIVE" = "true" ]; then
        # In non-interactive mode, keep existing value or use default
        if [ -z "${!var_name:-}" ]; then
            eval "$var_name=\"$default\""
        fi
    else
        echo -e "${YELLOW}$prompt${NC}"
        echo -e "${BLUE}Default: $default${NC}"
        read -r input || true
        if [ -z "$input" ]; then
            eval "$var_name=\"$default\""
        else
            eval "$var_name=\"$input\""
        fi
    fi
}

# Function to prompt yes/no with default
prompt_yes_no() {
    local prompt="$1"
    local default="$2"
    local var_name="$3"

    # If variable already set (from env or loaded config), use it as default
    if [ -n "${!var_name:-}" ]; then
        default="${!var_name}"
    fi

    local default_text="y/N"
    if [ "$default" = "y" ] || [ "$default" = "yes" ]; then
        default_text="Y/n"
    fi

    if [ "$NON_INTERACTIVE" = "true" ]; then
        # In non-interactive mode, keep existing value or use default
        if [ -z "${!var_name:-}" ]; then
            if [ "$default" = "y" ] || [ "$default" = "yes" ]; then
                eval "$var_name=\"yes\""
            else
                eval "$var_name=\"no\""
            fi
        fi
    else
        echo -e "${YELLOW}$prompt${NC}"
        echo -e "${BLUE}Default: $default_text${NC}"
        read -r input || true
        if [ -z "$input" ]; then
            input="$default"
        fi
        case "$input" in
            [Yy]|[Yy]es) eval "$var_name=\"yes\"" ;;
            *) eval "$var_name=\"no\"" ;;
        esac
    fi
}

# ============================================================================
# IMAGE MANAGEMENT FUNCTIONS
# ============================================================================

# Remove Docker artifacts that are no longer referenced after a redeployment.
# Volumes, active images, tagged offline assets, and most-recent build cache are preserved.
prune_redeploy_build_cache() {
    local prune_mode="$1"

    case "$prune_mode" in
        max-used-space)
            if docker builder prune --all --force --max-used-space 20GB; then
                return 0
            fi

            print_warning "Maximum cache-size pruning failed; retrying the legacy Docker cache limit"
            docker builder prune --all --force --keep-storage 20GB
            ;;
        keep-storage)
            docker builder prune --all --force --keep-storage 20GB
            ;;
        age)
            docker builder prune --all --force --filter "until=24h"
            ;;
        *)
            print_warning "Unknown Docker build-cache prune mode: $prune_mode"
            return 1
            ;;
    esac
}

cleanup_redeploy_docker_artifacts() {
    if [ "${DRY_RUN:-false}" = "true" ]; then
        return 0
    fi

    local cleanup_failed=false
    local builder_prune_help
    local builder_prune_mode

    print_info "Pruning unused Docker build cache and dangling images..."
    if ! builder_prune_help=$(docker builder prune --help 2>&1); then
        print_warning "Unable to detect Docker build-cache pruning capabilities"
        cleanup_failed=true
        builder_prune_mode="age"
    elif grep -q -- "--max-used-space" <<< "$builder_prune_help"; then
        builder_prune_mode="max-used-space"
    elif grep -q -- "--keep-storage" <<< "$builder_prune_help"; then
        builder_prune_mode="keep-storage"
    else
        print_warning "Docker does not support size-bounded cache pruning; removing unused cache older than 24 hours"
        builder_prune_mode="age"
    fi

    if ! prune_redeploy_build_cache "$builder_prune_mode"; then
        print_warning "Unable to prune unused Docker build cache"
        cleanup_failed=true
    fi

    # BuildKit cache can retain old image layers. Prune images only after releasing
    # those references so completed redeploys do not leave generations of dangling images.
    if ! docker image prune --force; then
        print_warning "Unable to prune dangling Docker images"
        cleanup_failed=true
    fi

    # Removing dangling images can make their shared BuildKit layers reclaimable.
    # Repeat the bounded prune so the configured cache ceiling is actually reached.
    if ! prune_redeploy_build_cache "$builder_prune_mode"; then
        print_warning "Unable to finish pruning unused Docker build cache"
        cleanup_failed=true
    fi

    if [ "$cleanup_failed" = "true" ]; then
        return 1
    fi

    print_success "Unused Docker build cache and dangling images pruned"
}

# Pull all base images from registry
pull_base_images() {
    local images=("${DOCKER_BASE_IMAGES[@]}") image
    if [[ "$#" -gt 0 ]]; then images=("$@"); fi
    print_header "📥 Pulling Container Images"
    print_info "Note: Images already present locally will be checked for updates"
    echo

    local success_count=0
    local fail_count=0

    for image in "${images[@]}"; do
        # Check if image already exists locally
        if docker images --quiet "$image" >/dev/null 2>&1; then
            print_info "Image already present locally: $image"
            print_info "Checking for updates..."
        else
            print_info "Pulling $image..."
        fi

        local pull_cmd=(docker pull) platform
        if requires_stage_platform "$image"; then
            if ! platform=$(offline_base_platform "$image"); then
                print_warning "Cannot determine the consuming stage platform for $image"
                fail_count=$((fail_count + 1))
                continue
            fi
            pull_cmd+=(--platform "$platform")
        fi
        if "${pull_cmd[@]}" "$image" 2>&1; then
            print_success "✓ $image"
            ((success_count++))
        else
            print_warning "✗ Failed to pull $image"
            ((fail_count++))
        fi
    done

    echo
    print_header "Pull Summary"
    print_success "Successfully processed: $success_count/${#images[@]}"

    if [ $fail_count -gt 0 ]; then
        print_warning "Failed to pull: $fail_count images"
        print_info "Check your internet connection and try again"
        return 1
    fi

    print_success "All base images processed successfully!"
    return 0
}

# Save images to TAR files
# Filenames include platform information (e.g., image-name-linux-amd64.tar)
save_images_to_tar() {
    local target_dir="${1:-.}"
    local mode="${2:-partial}" incomplete=false archive_problem
    local manifest_path="$target_dir/manifest.txt"

    print_header "💾 Exporting Images to TAR Files"
    nginx_tag_supported "${NGINX_TAG:-alpine}" || return 1

    if [ ! -d "$target_dir" ]; then
        mkdir -p "$target_dir" || return 1
        print_info "Created directory: $target_dir"
    fi
    remove_export_archive "$manifest_path" || return 1

    # Determine platform suffix for filenames
    local platform_suffix=""
    if [ -n "${DOCKER_BUILD_PLATFORM:-}" ]; then
        # Convert linux/amd64 -> linux-amd64
        platform_suffix="-$(echo "$DOCKER_BUILD_PLATFORM" | sed 's|/|-|g')"
    else
        # Try to detect from system
        local system_arch
        system_arch=$(uname -m 2>/dev/null || echo "unknown")
        case "$system_arch" in
            arm64|aarch64) platform_suffix="-linux-arm64" ;;
            x86_64|amd64) platform_suffix="-linux-amd64" ;;
            *) platform_suffix="" ;;
        esac
    fi

    local success_count=0
    local fail_count=0
    local total_size=0
    local exported_images=()
    # Strict attestation refusal takes precedence even for a partial save.
    local orca_attestation_refused=false

    # Export upgraded base images first (preferred)
    print_info "Exporting pre-upgraded base images (with tools pre-installed)..."
    for image in "${DOCKER_UPGRADED_IMAGES[@]}"; do
        # Replace special characters in image name for filename, add platform suffix
        local safe_name
        safe_name=$(echo "$image" | sed 's|[:/ ]|-|g')
        local tar_file="$target_dir/$safe_name${platform_suffix}.tar"
        # Each skip removes this image's archive from an earlier export, so a
        # reused directory ships and loads only what this export checked.
        if ! test_image_exists "$image"; then
            print_info "  Skipping $image (not built)"
            remove_export_archive "$tar_file" || return 1
            continue
        fi
        if [[ "$image" == mcr.microsoft.com/dotnet/aspnet:* ]]; then
            if aspnet_platform_conflicts "$image"; then
                print_warning "Skipping $image: not built for $DOCKER_BUILD_PLATFORM. Checking the standard fallback."
                remove_export_archive "$tar_file" || return 1
                continue
            fi
            if ! check_aspnet_base "$image"; then
                remove_export_archive "$tar_file" || return 1
                return 1
            fi
        fi
        # A stale image left by an earlier build or a failed rebuild falls back
        # to the standard base below. A verified base is saved together with a
        # tag pinned to its checked ID, so the archive proves which image it holds.
        local checked_id="" pinned_image="" save_names=("$image")
        case "$image" in
            ubuntu:*-upgraded|node:*-upgraded|nginx:*-upgraded)
                if ! checked_id=$(verified_upgraded_base_id "$image"); then
                    print_warning "  Skipping $image: it is not verifiably built from ${image%-upgraded}. Remove it and rebuild with --prepare-offline."
                    remove_export_archive "$tar_file" || return 1
                    continue
                fi
                if ! pin_checked_base "${image%%:*}" "$checked_id"; then
                    print_warning "  Skipping $image: could not pin the checked image $checked_id."
                    remove_export_archive "$tar_file" || return 1
                    continue
                fi
                pinned_image="${image%%:*}:$PINNED_BASE_TAG"
                save_names+=("$pinned_image") ;;
        esac

        print_info "Exporting $image to $tar_file..."
        local save_rc=0
        docker save -o "$tar_file" "${save_names[@]}" > /dev/null 2>&1 || save_rc=$?
        if [ -n "$pinned_image" ]; then
            unpin_base_build_tags
        fi
        if [[ "$save_rc" -eq 0 && -f "$tar_file" && -s "$tar_file" ]]; then
            local archive_rc=0
            if requires_stage_platform "$image"; then
                archive_problem=$(check_upgraded_base_archive "$tar_file" "$image" "$pinned_image") || archive_rc=$?
            fi
            if [ "$archive_rc" -ne 0 ]; then
                print_warning "  Skipping $image: ${archive_problem:-the exported archive cannot be checked}. Remove it and rebuild with --prepare-offline."
                remove_export_archive "$tar_file" || return 1
                continue
            fi
            local file_size
            file_size=$(stat -f%z "$tar_file" 2>/dev/null || stat -c%s "$tar_file" 2>/dev/null)
            local file_size_mb=$((file_size / 1048576))
            total_size=$((total_size + file_size))

            print_success "✓ Exported: $image - Size: ${file_size_mb} MB"
            exported_images+=("$image")
            ((success_count++))
        else
            print_warning "✗ Failed to export $image"
            remove_export_archive "$tar_file" || return 1
            ((fail_count++))
        fi
    done

    print_info "Checking runtime images and fallback bases..."
    for i in "${!DOCKER_BASE_IMAGES[@]}"; do
        local base_image="${DOCKER_BASE_IMAGES[$i]}"
        local upgraded_image="${DOCKER_UPGRADED_IMAGES[$i]:-}"
        local safe_name
        safe_name=$(echo "$base_image" | sed 's|[:/ ]|-|g')
        local tar_file="$target_dir/$safe_name${platform_suffix}.tar"

        # Compose starts these two standard names even when the build uses an upgrade.
        if [[ "$base_image" != "$POSTGRES_RUNTIME_IMAGE" && "$base_image" != "$NGINX_RUNTIME_IMAGE" &&
              -n "$upgraded_image" && " ${exported_images[*]+${exported_images[*]}} " == *" $upgraded_image "* ]]; then
            print_info "  Skipping $base_image (using upgraded version)"
            remove_export_archive "$tar_file" || return 1
            continue
        fi

        # Check if base image exists
        if ! test_image_exists "$base_image"; then
            print_warning "  Missing base: $base_image (no upgraded or standard export)"
            remove_export_archive "$tar_file" || return 1
            incomplete=true
            continue
        fi
        if [[ "$base_image" == mcr.microsoft.com/dotnet/aspnet:* ]] && ! check_aspnet_base "$base_image"; then
            remove_export_archive "$tar_file" || return 1
            return 1
        fi

        print_info "Exporting $base_image to $tar_file..."
        if docker save -o "$tar_file" "$base_image" > /dev/null 2>&1 && [[ -f "$tar_file" && -s "$tar_file" ]]; then
            if requires_stage_platform "$base_image" &&
                ! archive_problem=$(check_upgraded_base_archive "$tar_file" "$base_image"); then
                print_warning "  Skipping $base_image: ${archive_problem:-the exported archive cannot be checked}."
                remove_export_archive "$tar_file" || return 1
                incomplete=true
                continue
            fi
            local file_size
            file_size=$(stat -f%z "$tar_file" 2>/dev/null || stat -c%s "$tar_file" 2>/dev/null)
            local file_size_mb=$((file_size / 1048576))
            total_size=$((total_size + file_size))

            print_success "✓ Exported: $base_image - Size: ${file_size_mb} MB"
            exported_images+=("$base_image")
            ((success_count++))
        else
            print_warning "✗ Failed to export $base_image"
            remove_export_archive "$tar_file" || return 1
            incomplete=true
            ((fail_count++))
        fi
    done

    # Export OrcaSlicer binaries image if it exists
    for image in "${DOCKER_LOCAL_IMAGES[@]}"; do
        local safe_name
        safe_name=$(echo "$image" | sed 's|[:/ ]|-|g')
        local tar_file="$target_dir/$safe_name${platform_suffix}.tar"
        remove_export_archive "$tar_file" || return 1
        # Check if image exists locally. `docker images --quiet <ref>` is NOT
        # a reliable presence test: it returns exit status 0 even when the
        # reference is missing (it just prints an empty line). Because
        # `DOCKER_LOCAL_IMAGES` always includes `orcaslicer-binaries:*`, a
        # fresh host with no OrcaSlicer image cached would fall through to
        # the strict-attestation guard below, `validate_orcaslicer_binary_image`
        # would (correctly) fail because the tag does not exist, and this
        # function would return rc 2 — misclassifying "image not present" as
        # "unattested image refused". Use `docker image inspect` instead: it
        # exits non-zero when the reference is not resolvable locally, giving
        # us honest presence detection while preserving the rc 2 refusal for
        # present-but-unattested Orca tags.
        if ! docker image inspect "$image" >/dev/null 2>&1; then
            print_info "Skipping $image (not built locally)"
            incomplete=true
            continue
        fi

        # Defense-in-depth: refuse to export unattested orcaslicer-binaries:*.
        # build_base_images already refuses to complete when the strict-
        # attestation guard trips, and prepare_offline_deployment aborts before
        # calling save_images_to_tar in that case. However, this function is
        # also reachable from the direct --save-images and
        # --pull-images --save-images CLI paths, which do not run
        # build_base_images at all. Enforce the same attestation contract at
        # the export boundary itself so no code path can ship an unattested
        # OrcaSlicer binary layer through DOCKER_LOCAL_IMAGES.
        if [[ "$image" == orcaslicer-binaries:* ]]; then
            if ! validate_orcaslicer_binary_image "$image" "$ORCASLICER_VERSION" "$ORCASLICER_SHA256" >/dev/null 2>&1; then
                print_error "Refusing to export unattested $image (strict OrcaSlicer attestation missing)."
                print_error "The exported tarball would let an offline deployment install an unverifiable OrcaSlicer binary layer."
                print_error "Remediate: rerun with --rebuild-orcaslicer / ORCA_FORCE_REBUILD=1, or remove the stale tag:"
                print_error "  docker rmi $image"
                fail_count=$((fail_count + 1))
                # Distinguish OrcaSlicer strict-attestation refusal from a
                # generic "optional image failed to save" so the outer
                # accounting can propagate a hard non-zero exit. Missing this
                # flag was the exact bug the pre-PR review flagged: without
                # it the summary block still prints "Images exported
                # successfully!" and returns 0.
                orca_attestation_refused=true
                continue
            fi
        fi

        print_info "Exporting $image to $tar_file..."
        if docker save -o "$tar_file" "$image" > /dev/null 2>&1 && [[ -f "$tar_file" && -s "$tar_file" ]]; then
            local file_size
            file_size=$(stat -f%z "$tar_file" 2>/dev/null || stat -c%s "$tar_file" 2>/dev/null)
            local file_size_mb=$((file_size / 1048576))
            total_size=$((total_size + file_size))

            print_success "✓ Exported: $image - Size: ${file_size_mb} MB"
            exported_images+=("$image")
            ((success_count++))
        else
            print_warning "⚠ Failed to export $image"
            remove_export_archive "$tar_file" || return 1
            incomplete=true
            fail_count=$((fail_count + 1))
        fi
    done

    local total_size_mb=$((total_size / 1048576))
    local total_size_gb=$((total_size / 1073741824))

    echo
    print_header "Export Summary"
    print_info "Exported: $success_count images"
    print_info "Total size: ${total_size_gb} GB - ${total_size_mb} MB"

    if [ $fail_count -gt 0 ]; then
        print_warning "Failed to export: $fail_count images"
    fi

    # Keep a record of what was saved, even for an incomplete preparation.
    if (( success_count > 0 )); then
        if ! printf '%s\n' "${exported_images[@]}" > "$manifest_path"; then
            print_error "Cannot write export manifest: $manifest_path"
            if [[ "$orca_attestation_refused" != true ]]; then return 1; fi
        else
            print_info "Created manifest file: $manifest_path"
        fi
    fi
    if [ "$orca_attestation_refused" = "true" ]; then
        echo
        print_error "Refusing to complete image export: OrcaSlicer strict-attestation refusal detected above."
        print_error "The offline bundle will NOT be marked as successfully exported."
        print_info "TAR files (excluding the refused OrcaSlicer layer) remain at: $target_dir"
        return 2
    fi
    if (( success_count == 0 )); then
        print_error "No images were exported. Populate the cache before saving."
        return 1
    fi
    if [[ "$incomplete" == true ]]; then
        if [[ "$mode" == complete ]]; then
            print_error "Incomplete offline bundle. Refresh missing images and rerun --prepare-offline."
            return 1
        fi
        print_warning "Partial export only. See $manifest_path for the saved images."
        return 0
    fi

    print_success "Images exported successfully!"
    print_info "TAR files location: $target_dir"
    print_info "You can now transfer this folder to offline machines"
    return 0
}

# Load images from TAR files
# Load images from TAR files (for --load-images flag)
load_images_from_tar() {
    local source_dir="${1:-.}"

    print_header "📤 Loading Images from TAR Files"

    if [ ! -d "$source_dir" ]; then
        print_error "Images directory not found: $source_dir"
        print_info "Use --pull-images --save-images first to download and export images"
        return 1
    fi

    # Use the core loading function
    if _load_tar_images "$source_dir"; then
        echo
        # Check if orcaslicer-binaries was loaded and set ORCA_ASSET_IMAGE
        # This enables the build system to skip downloading OrcaSlicer from GitHub
        for local_image in "${DOCKER_LOCAL_IMAGES[@]}"; do
            if docker image inspect "$local_image" >/dev/null 2>&1; then
                if [[ "$local_image" == orcaslicer-binaries:* ]]; then
                    export ORCA_ASSET_IMAGE="$local_image"
                    print_info "🚀 Using prebuilt OrcaSlicer binaries: $local_image (skipping GitHub download)"
                fi
            fi
        done

        # Also set ORCA_ASSET_PATH if available for Docker build context
        if [ -d "$source_dir/orcaslicer" ]; then
            export ORCA_ASSET_PATH="$source_dir/orcaslicer"
            print_info "OrcaSlicer assets available at: $ORCA_ASSET_PATH"
        fi

        return 0
    else
        return 1
    fi
}

# Download and cache OrcaSlicer AppImage
cache_orcaslicer() {
    local target_dir="${1:-.}"
    local version="${2:-latest}"

    # Skip slicer downloads on ARM
    if [ "$IS_ARM_PLATFORM" = "true" ]; then
        print_warning "Skipping OrcaSlicer download — not available on ARM architecture"
        return 0
    fi

    print_header "⬇️ Caching OrcaSlicer Linux AppImage"

    if [ ! -d "$target_dir" ]; then
        mkdir -p "$target_dir"
        print_success "Created cache directory: $target_dir"
    fi

    print_info "Looking up OrcaSlicer v${version} release information..."

    # Construct the GitHub API URL
    local release_url
    if [ "$version" = "latest" ]; then
        release_url="https://api.github.com/repos/OrcaSlicer/OrcaSlicer/releases/latest"
    else
        release_url="https://api.github.com/repos/OrcaSlicer/OrcaSlicer/releases/tags/v${version}"
    fi

    print_info "Fetching release info from GitHub API..."

    # Use curl to get release information
    local release_json
    if ! release_json=$(curl -s -L "$release_url" 2>/dev/null); then
        print_error "Failed to fetch release information from GitHub"
        return 1
    fi

    # Extract the AppImage download URL using multiple fallback strategies
    # Try jq first if available (cleaner parsing), fall back to grep/cut if not
    local download_url=""

    # Check if jq is available
    if command -v jq >/dev/null 2>&1; then
        # First try: Linux AppImage excluding aarch64 (prefer generic/x86_64)
        download_url=$(echo "$release_json" | jq -r '.assets[] | select(.name | contains("AppImage") and contains("Linux") and (contains("aarch64") | not)) | .browser_download_url' 2>/dev/null | head -1)

        if [ -z "$download_url" ]; then
            # Second try: any AppImage excluding aarch64
            download_url=$(echo "$release_json" | jq -r '.assets[] | select(.name | contains("AppImage") and (contains("aarch64") | not)) | .browser_download_url' 2>/dev/null | head -1)
        fi
    else
        # Fallback: use grep (less reliable but works without jq)
        # First try: Ubuntu AppImage variant
        download_url=$(echo "$release_json" | grep -o '"browser_download_url": "[^"]*Ubuntu[^"]*AppImage[^"]*"' | head -1 | cut -d'"' -f4 2>/dev/null)

        if [ -z "$download_url" ]; then
            # Second try: any Linux AppImage not aarch64
            download_url=$(echo "$release_json" | grep "Linux.*AppImage\|AppImage.*Linux" | grep -v "aarch64" | grep -o 'https://[^"]*AppImage[^"]*' | head -1 2>/dev/null)
        fi

        if [ -z "$download_url" ]; then
            # Last try: extract any AppImage URL not aarch64
            download_url=$(echo "$release_json" | grep -o 'https://[^"]*\.AppImage[^"]*' | grep -v "aarch64" | head -1 2>/dev/null)
        fi
    fi

    if [ -z "$download_url" ]; then
        print_error "Could not find AppImage asset for Linux in release"
        print_info "Alternative solutions:"
        print_info "1. Manual download from GitHub releases:"
        print_info "   https://github.com/OrcaSlicer/OrcaSlicer/releases"
        print_info ""
        print_info "2. Download using browser and save to:"
        print_info "   $target_dir/"
        print_info ""
        print_info "3. Set environment variable for manual file:"
        print_info "   export ORCA_ASSET_PATH='$target_dir'"
        return 1
    fi

    local file_name
    file_name=$(basename "$download_url" | cut -d'?' -f1)
    local app_image_path="$target_dir/$file_name"

    # Check if already cached and valid (>50MB)
    if [ -f "$app_image_path" ]; then
        local file_size
        file_size=$(stat -f%z "$app_image_path" 2>/dev/null || stat -c%s "$app_image_path" 2>/dev/null)
        if [ $file_size -gt 52428800 ]; then  # 50MB in bytes
            local size_mb=$((file_size / 1048576))
            print_success "OrcaSlicer AppImage already cached: $app_image_path ($size_mb MB)"
            return 0
        else
            print_warning "Found corrupted/incomplete AppImage ($((file_size / 1048576)) MB), deleting and re-downloading..."
            rm -f "$app_image_path"
        fi
    fi

    print_info "Found asset: $file_name"
    print_info "Download URL: $download_url"
    print_info ""
    print_info "Downloading OrcaSlicer v${version} Linux AppImage..."
    print_info "This may take several minutes depending on internet speed"

    # Download the file
    if ! curl -L -o "$app_image_path" "$download_url" 2>&1; then
        print_error "Failed to download OrcaSlicer AppImage"
        rm -f "$app_image_path"
        return 1
    fi

    # Verify file size
    local file_size
    file_size=$(stat -f%z "$app_image_path" 2>/dev/null || stat -c%s "$app_image_path" 2>/dev/null)
    local size_mb=$((file_size / 1048576))

    if [ $file_size -lt 52428800 ]; then  # 50MB
        print_error "Downloaded file too small ($size_mb MB), likely invalid"
        rm -f "$app_image_path"
        return 1
    fi

    # Verify ELF magic number
    local magic
    magic=$(xxd -p -l 4 "$app_image_path" 2>/dev/null || head -c 4 "$app_image_path" | od -An -tx1 | tr -d ' ')
    if [ "$magic" != "7f454c46" ] && [ -n "$magic" ]; then
        print_warning "Could not verify ELF magic bytes, but file size looks reasonable"
    elif [ "$magic" = "7f454c46" ]; then
        print_success "File verified as valid ELF binary (AppImage)"
    fi

    print_success "OrcaSlicer AppImage cached successfully"
    print_info "Location: $app_image_path"
    print_info "Size: $size_mb MB"
    print_info ""
    print_info "OrcaSlicer AppImage will be automatically detected during deployment"
    print_info "No environment variables or additional arguments needed!"

    return 0
}

# Build pre-upgraded base images with apt/apk updates baked in
build_base_images() {
    local target_dir="${1:-.}"

    print_header "🏗️  BUILDING PRE-UPGRADED BASE IMAGES & ORCASLICER BINARIES"
    print_info "Building base images with apt/apk updates + OrcaSlicer binary layer for offline deployment"
    echo

    local docker_dir="scripts/docker/dockerfiles"

    # Use consolidated DOCKER_IMAGES_CONFIG instead of local duplicate array
    local total_images=${#DOCKER_IMAGES_CONFIG[@]}
    local successful=0
    local failed=0

    # Generate cache-bust timestamp to force fresh package updates
    local cache_bust
    cache_bust=$(date +%s)

    for image_config in "${DOCKER_IMAGES_CONFIG[@]}"; do
        IFS='|' read -r base_image dockerfile upgraded_image <<< "$image_config"

        print_info "━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━"
        print_info "Building: $upgraded_image"
        print_info "  Base: $base_image"
        print_info "  Dockerfile: $dockerfile"
        print_info "━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━"

        local base_tag=${upgraded_image#*:}
        base_tag=${base_tag%-upgraded}
        if [ "$dockerfile" = Dockerfile.base-nginx ] && ! nginx_tag_supported "$base_tag"; then
            print_error "✗ Build failed: $upgraded_image"
            failed=$((failed + 1))
            echo
            continue
        fi

        # Prepare build command with optional platform
        local build_cmd=(docker build -f "$docker_dir/$dockerfile" -t "$upgraded_image" --label="printfarmer-precache=true" --build-arg "CACHE_BUST=$cache_bust" --build-arg "SDK_TAG=${SDK_TAG%-upgraded}")
        case "$dockerfile" in
            Dockerfile.base-aspnet) build_cmd+=(--pull --build-arg "ASPNET_TAG=${ASPNET_TAG%-upgraded}") ;;
            # Build each from the base its configured output tag names.
            Dockerfile.base-ubuntu) build_cmd+=(--build-arg "UBUNTU_TAG=$base_tag") ;;
            Dockerfile.base-node) build_cmd+=(--build-arg "NODE_TAG=$base_tag") ;;
            Dockerfile.base-nginx) build_cmd+=(--build-arg "NGINX_TAG=$base_tag") ;;
        esac

        local platform
        if ! platform=$(offline_base_platform "$base_image"); then
            print_warning "Cannot determine the consuming stage platform for $base_image"
            failed=$((failed + 1))
            continue
        fi
        if [ -n "$platform" ]; then
            build_cmd+=(--platform "$platform")
        fi

        build_cmd+=(.)

        if "${build_cmd[@]}" > /dev/null 2>&1; then

            print_success "✓ Build successful: $upgraded_image"
            ((successful++))
        else
            print_error "✗ Build failed: $upgraded_image"
            ((failed++))
        fi
        echo
    done

    # Build OrcaSlicer binary layer
    print_info "━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━"

    local orca_binary_image="orcaslicer-binaries:${ORCASLICER_VERSION}"
    local rebuild_orca_binary=false
    # Accept both documented truthy values (`true` from --rebuild-orcaslicer,
    # `1` from `ORCA_FORCE_REBUILD=1`) so operator-facing docs, help text, and
    # remediation messages remain accurate.
    if [[ "$ORCA_FORCE_REBUILD" == "1" || "$ORCA_FORCE_REBUILD" == "true" ]]; then
        print_info "ORCA_FORCE_REBUILD is set — clearing local orcaslicer-binaries:* tags before rebuild."
        if ! remove_local_orcaslicer_binaries_tags "$ORCASLICER_VERSION"; then
            return 2
        fi
        rebuild_orca_binary=true
    else
        local orca_cache_status
        if prepare_orcaslicer_binary_cache "$orca_binary_image" "$ORCASLICER_VERSION" "$ORCASLICER_SHA256"; then
            print_success "✓ $orca_binary_image already exists locally (skipping rebuild)"
            ((successful++))
        else
            orca_cache_status=$?
            if [[ "$orca_cache_status" -eq 10 ]]; then
                rebuild_orca_binary=true
            else
                return 2
            fi
        fi
    fi

    # Guard against silent-recovery failure. `remove_local_orcaslicer_binaries_tags`
    # logs a warning per un-removable tag but always returns 0 so other callers can
    # keep composing on top of it. In this offline path the subsequent rebuild
    # branch is gated only on the `rebuild_orca_binary` flag; if the specific
    # offline-target tag still exists after recovery (e.g. a running container is
    # holding the reference, or the daemon returned an error), the rebuilt image
    # can silently reuse the stale layer and the offline export would ship an
    # unattested OrcaSlicer binary layer. Refuse to proceed so strict attestation
    # cannot be silently bypassed.
    #
    # This guard returns exit code 2 (not 1) so callers can distinguish an
    # OrcaSlicer strict-attestation failure — where the offline bundle MUST NOT
    # be exported — from soft non-Orca base-image build failures (return 1),
    # which have a documented fallback via standard image pulls.
    #
    # Regardless of whether the persisting image would pass strict validation,
    # a caller-requested rebuild that leaves the tag in place means the daemon
    # refused the removal (running container, layer share, etc.). The
    # subsequent `docker build` may reuse the stale layer, so we must refuse.
    if [[ "$rebuild_orca_binary" == "true" ]] && docker image inspect "$orca_binary_image" >/dev/null 2>&1; then
        print_error "Refusing to proceed with offline preparation: stale $orca_binary_image could not be removed after recovery."
        print_error "Strict attestation cannot be re-established while the unattested tag persists on this host."
        print_error "Investigate what is holding the reference:"
        print_error "  docker ps -a --filter ancestor=$orca_binary_image"
        print_error "  docker image ls --filter reference=$orca_binary_image --digests"
        print_error "Remove the reference and rerun with --rebuild-orcaslicer / ORCA_FORCE_REBUILD=1."
        return 2
    fi

    if [[ "$rebuild_orca_binary" == "true" ]]; then
        print_info "Building: $orca_binary_image"
        print_info "  Extracts OrcaSlicer Linux AppImage for caching"
        print_info "  Dockerfile: Dockerfile.base-orcaslicer-binaries"
        print_info "━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━"

        # Prepare build args - include ORCA_ASSET_PATH if available for offline builds
        local build_args=(
            --no-cache
            -f "$docker_dir/Dockerfile.base-orcaslicer-binaries"
            -t "$orca_binary_image"
            --label="printfarmer-precache=true"
            --build-arg "ORCASLICER_VERSION=$ORCASLICER_VERSION"
            --build-arg "ORCASLICER_SHA256=$ORCASLICER_SHA256"
            --build-arg "CACHE_BUST=$cache_bust"
        )

        # Add platform flag if DOCKER_BUILD_PLATFORM is set (e.g., on macOS Apple Silicon)
        if [ -n "${DOCKER_BUILD_PLATFORM:-}" ]; then
            build_args+=(--platform "${DOCKER_BUILD_PLATFORM}")
        fi

        # Pass cached AppImage path if available (for offline deployments)
        if [ -n "${ORCA_ASSET_PATH:-}" ]; then
            build_args+=(--build-arg "ORCA_ASSET_PATH=$ORCA_ASSET_PATH")
            print_info "Using cached OrcaSlicer from: $ORCA_ASSET_PATH"
        fi

        build_args+=(.)

        if docker build "${build_args[@]}" > /dev/null 2>&1; then
            if ! validate_orcaslicer_binary_image "$orca_binary_image" "$ORCASLICER_VERSION" "$ORCASLICER_SHA256"; then
                print_error "Built OrcaSlicer binary layer failed identity validation."
                # Strict-attestation failure — remove the failed cache so a retry
                # can succeed, then return 2 so prepare_offline_deployment aborts
                # before save_images_to_tar can export the freshly-built but
                # unattested image (see guard above for full rationale).
                remove_local_orcaslicer_binaries_tags "$ORCASLICER_VERSION" || true
                return 2
            fi
            print_success "✓ Build successful: $orca_binary_image"
            ((successful++))
        else
            print_error "✗ Build failed: $orca_binary_image"
            # No attested OrcaSlicer binary layer is available; refuse to let the
            # offline bundle ship without one. Clean up any partial cache first
            # so subsequent runs start from a known-empty state.
            remove_local_orcaslicer_binaries_tags "$ORCASLICER_VERSION" || true
            return 2
        fi
    fi
    echo

    # Pull BuildKit Dockerfile frontend (required for # syntax=docker/dockerfile:1)
    print_info "━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━"
    print_info "Pulling: docker/dockerfile:1"
    print_info "  BuildKit Dockerfile frontend parser"
    print_info "  Required for advanced Dockerfile syntax features"
    print_info "━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━"

    if docker pull docker/dockerfile:1 > /dev/null 2>&1; then
        print_success "✓ Pulled: docker/dockerfile:1"
        ((successful++))
    else
        print_warning "⚠ Failed to pull docker/dockerfile:1 (builds may require network)"
    fi
    echo

    print_info "━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━"
    print_header "Base Image Build Summary"
    print_info "Successful: $successful/$((total_images + 2))"
    print_info "Failed: $failed/$total_images"

    if [ "$failed" -gt 0 ]; then
        print_warning "Some base images failed to build. Continuing with standard images."
        return 1
    fi

    print_success "All base images and OrcaSlicer binaries built successfully!"
    return 0
}

# Prepare offline deployment - comprehensive preparation
prepare_offline_deployment() {
    local target_dir="${1:-.}"

    print_header "🚀 OFFLINE DEPLOYMENT PREPARATION"
    print_info "This process prepares all materials needed for offline deployment:"
    print_info "  1. Build pre-upgraded base images with apt/apk updates (300-500MB)"
    print_info "  2. Build OrcaSlicer binary layer (100-200MB)"
    print_info "  3. Export all images to TAR files (450-700MB)"
    print_info "  4. Download and cache OrcaSlicer AppImage (100-200MB)"
    print_info ""
    print_info "Total time: ~25-35 minutes (depends on internet speed and system performance)"
    echo

    # A refused base would otherwise fail only its own build, and the bundle
    # would still be exported with an nginx the frontend runtime cannot use.
    nginx_tag_supported "${NGINX_TAG:-alpine}" || return 1

    local start_time
    start_time=$(date +%s)
    local succeeded=true
    local upgraded_built=false

    # Step 1: Build pre-upgraded base images (including OrcaSlicer binaries)
    print_header "STEP 1/4: Building Pre-Upgraded Base Images & OrcaSlicer Binary Layer"
    # Capture build_base_images return code so we can distinguish:
    #   0 → all base images and OrcaSlicer layer built and strictly attested
    #   1 → some non-Orca base image builds failed; documented soft fallback via
    #       standard image pulls in Step 2
    #   2 → OrcaSlicer strict-attestation guard tripped (stale unattested tag on
    #       host, build failed, or freshly-built layer failed identity check).
    #       In this case save_images_to_tar would otherwise ship an unattested
    #       orcaslicer-binaries:* layer via DOCKER_LOCAL_IMAGES, so the offline
    #       export path is aborted here.
    local build_rc=0
    build_base_images "$target_dir" || build_rc=$?
    if [ "$build_rc" -eq 0 ]; then
        upgraded_built=true
        print_success "Pre-upgraded base images built successfully"
    elif [ "$build_rc" -eq 2 ]; then
        echo
        print_error "Base image preparation failed with strict OrcaSlicer attestation guard triggered (build_base_images rc=$build_rc)."
        print_error "Refusing to continue offline preparation — the offline bundle would otherwise ship an unattested OrcaSlicer binary layer via DOCKER_LOCAL_IMAGES."
        print_error "Remediate the failure above (typically a stale local orcaslicer-binaries:* tag) and rerun."
        return 1
    else
        print_warning "Some base images failed to build, will use standard images as fallback"
    fi

    # BuildKit does not necessarily put FROM images into the local image store.
    if [ "$upgraded_built" = true ]; then
        echo
        print_header "STEP 2/4: Pulling Compose Runtime Images"
        if ! pull_base_images "$POSTGRES_RUNTIME_IMAGE" "$NGINX_RUNTIME_IMAGE"; then
            print_warning "Runtime pull failed; export requires compatible cached copies of both runtime images."
        fi
    else
        echo
        print_header "STEP 2/4: Pulling Base Container Images (Fallback)"
        if ! pull_base_images; then
            print_error "Failed to pull base images"
            succeeded=false
        fi
    fi

    if [ "$succeeded" = true ]; then
        echo
        print_header "STEP 3/4: Exporting All Images (including OrcaSlicer binaries) to TAR Files"
        if ! save_images_to_tar "$target_dir" complete; then
            print_error "Failed to export images to TAR"
            succeeded=false
        fi

        if [ "$succeeded" = true ]; then
            echo
            print_header "STEP 4/4: Caching OrcaSlicer AppImage"
            if ! cache_orcaslicer "$target_dir/orcaslicer" "latest"; then
                print_warning "Failed to cache OrcaSlicer AppImage (optional)"
                # Don't fail overall if OrcaSlicer download fails
            fi
        fi

        # Cleanup: Remove dangling images and original base images to save disk space
        if [ "$succeeded" = true ]; then
            echo
            print_header "CLEANUP: Removing Redundant Images"
            print_info "Removing dangling images and original base images (upgraded versions exported)..."

            # Remove dangling images (leftover from builds)
            local dangling_count
            dangling_count=$(docker images -f "dangling=true" -q | wc -l)
            if [ "$dangling_count" -gt 0 ]; then
                docker image prune -f > /dev/null 2>&1
                print_success "✓ Removed $dangling_count dangling image(s)"
            fi

            # Keep required runtime names and standard fallbacks on the preparing host.
            local removed_count=0
            for image in "${DOCKER_BASE_IMAGES[@]}"; do
                if grep -Fxq "$image" "$target_dir/manifest.txt"; then continue; fi
                if docker images --quiet "$image" 2>/dev/null | grep -q .; then
                    if docker rmi "$image" > /dev/null 2>&1; then
                        print_info "  Removed: $image"
                        ((removed_count++))
                    fi
                fi
            done

            if [ "$removed_count" -gt 0 ]; then
                print_success "✓ Removed $removed_count original base image(s)"
            fi

            print_success "✓ Cleanup complete"
        fi
    fi

    local end_time
    end_time=$(date +%s)
    local elapsed=$((end_time - start_time))
    local elapsed_min=$((elapsed / 60))

    echo
    print_header "OFFLINE PREPARATION SUMMARY"

    if [ "$succeeded" = true ]; then
        print_success "✓ Offline deployment materials prepared successfully!"
        if [[ "$DOCKER_BUILD_PLATFORM" == linux/arm64 ]]; then
            print_info "This ARM64 bundle does not include the linux/amd64 ASP.NET base for slicer-host and workers."
        fi
        print_info "Location: $target_dir"
        print_info "Contents:"
        print_info "  - Pre-upgraded base images with apt/apk updates (TAR files)"
        print_info "  - OrcaSlicer binary layer (extracted and cached)"
        print_info "  - OrcaSlicer AppImage for distributed slicing (optional)"
        print_info "  - Manifest files for offline loading"
        print_info "Total time: ${elapsed_min} minutes"
        echo
        print_info "Next steps:"
        print_info "  1. Transfer the '$target_dir' folder to your offline machine"
        print_info "  2. Run: ./scripts/deploy-docker.sh --deploy-offline --images-dir <path-to-images-folder>"
        print_info "     (The script will auto-detect and load cached images + OrcaSlicer binaries)"
        echo
        return 0
    else
        print_error "✗ Offline preparation failed. Check errors above and retry."
        print_info "Total time: ${elapsed_min} minutes"
        return 1
    fi
}

# Deploy using cached offline materials
deploy_offline_mode() {
    local source_dir="${1:-.}"

    print_header "🔌 OFFLINE DEPLOYMENT MODE"
    print_info "Loading pre-cached container images and preparing deployment"
    echo

    # Check if images directory exists
    if [ ! -d "$source_dir" ]; then
        print_error "Images directory not found: $source_dir"
        print_info "Run with --prepare-offline first to download and cache all materials"
        return 1
    fi

    # Load cached images from TAR files
    print_header "STEP 1/2: Loading Cached Container Images"
    if ! load_images_from_tar "$source_dir"; then
        print_error "Failed to load cached images"
        return 1
    fi

    # Auto-load OrcaSlicer if available
    echo
    print_header "STEP 2/2: Loading OrcaSlicer AppImage (Optional)"
    local orca_dir="$source_dir/orcaslicer"
    if [ -d "$orca_dir" ]; then
        auto_load_orcaslicer "$orca_dir"
    else
        print_info "OrcaSlicer cache not found - distributed slicing will be disabled"
    fi

    echo
    print_success "✓ Offline images loaded successfully!"
    print_info "Proceeding with deployment configuration..."
    return 0
}

# Tear down existing deployment
# Improved tear-down: stop services in a safe order with retries and a kill
# fallback. Extracted to top-level scope (rather than nested inside
# tear_down_deployment) so it can be unit-tested in isolation by sourcing
# this script and calling it directly with a mocked `docker` function
# (issue #1847).
stop_compose_services() {
    local env_file="$1"; shift
    local compose_file="$1"; shift

    print_info "Tearing down compose project: env_file='${env_file:-<none>}' compose_file='$compose_file'"

    # Preferred ordered list: stop frontends and API first, then workers, then monitoring/telemetry, then database
    # NOTE: pgAdmin is NOT in this list - it is intentionally preserved during teardown for debugging
    local ordered_services=(frontend api orcaslicer-worker orcaslicer-worker-multistage worker prometheus grafana jaeger otel-collector database registry)

    # If an env file was provided, load its variables and pass it to docker compose commands
    local env_arg=( )
    if [ -n "${env_file:-}" ] && [ -f "$env_file" ]; then
        # Source the env file to export variables into the current shell context
        # This prevents "variable is not set. Defaulting to a blank string" warnings from docker compose
        set -a
        # shellcheck source=/dev/null
        source "$env_file"
        set +a
        env_arg=(--env-file "$env_file")
    fi

    # ORCA_WORKER_COUNT>1 renders orcaslicer-worker-1..N as distinct
    # services instead of a single "orcaslicer-worker" (issue #1847);
    # append any that exist in this compose file so they get the same
    # graceful-stop-then-kill handling as the other worker names above.
    # (The final `down` below would remove them regardless, but ordered
    # stop lets other services drain first.)
    local scaled_worker_svc
    while IFS= read -r scaled_worker_svc; do
        [ -n "$scaled_worker_svc" ] && ordered_services+=("$scaled_worker_svc")
    done < <(docker compose "${env_arg[@]:-}" -f "$compose_file" ps --services 2>/dev/null | grep -E '^orcaslicer-worker-[0-9]+$' || true)

    for svc in "${ordered_services[@]}"; do
        # Check if the service exists in this compose file
        if docker compose "${env_arg[@]:-}" -f "$compose_file" ps --services 2>/dev/null | grep -qx "$svc"; then
            print_info "Stopping service: $svc"
            # Attempt a graceful stop first
            docker compose "${env_arg[@]:-}" -f "$compose_file" stop -t 20 "$svc" || true

            # Wait up to 20s for container(s) to exit. Pass "$svc" as a
            # positional filter to `ps` itself (rather than grep -E "$svc"
            # over unfiltered output) so e.g. "orcaslicer-worker-1" cannot
            # substring-match "orcaslicer-worker-10"/"-11" once counts
            # reach double digits (issue #1847).
            for i in $(seq 1 10); do
                running=$(docker compose "${env_arg[@]:-}" -f "$compose_file" ps --format '{{.Name}} {{.State}}' "$svc" 2>/dev/null || true)
                if [ -z "$running" ]; then
                    print_success "Service $svc stopped"
                    break
                fi
                sleep 2
            done

            # If still present, attempt docker kill then rm -f
            running_now=$(docker compose "${env_arg[@]:-}" -f "$compose_file" ps --format '{{.Name}} {{.State}}' "$svc" 2>/dev/null || true)
            if [ -n "$running_now" ]; then
                print_warning "Service $svc did not stop cleanly; killing container(s)"
                # Get container ids for the service (compose project-scoped names)
                docker compose "${env_arg[@]:-}" -f "$compose_file" ps --quiet "$svc" | xargs -r docker kill || true
                docker compose "${env_arg[@]:-}" -f "$compose_file" rm -f -v "$svc" || true
            else
                # Remove the stopped service to clean up networks/volumes when possible
                docker compose "${env_arg[@]:-}" -f "$compose_file" rm -f -v "$svc" 2>/dev/null || true
            fi
        fi
    done

    # Finally, bring remaining services down and remove volumes
    # Use --rmi local to only remove locally-built images, preserving base images
    print_info "Running: docker compose ${env_file:+--env-file $env_file} -f $compose_file down --volumes --rmi local"
    # shellcheck disable=SC2086
    if [ -n "${env_file:-}" ] && [ -f "$env_file" ]; then
        docker compose --env-file "$env_file" -f "$compose_file" down --volumes --rmi local || true
    else
        docker compose -f "$compose_file" down --volumes --rmi local || true
    fi
}

tear_down_deployment() {
    print_header "🧹 Tearing Down PrintFarmer Deployment"

    print_warning "This will:"
    echo "  1. Stop and remove ALL Docker containers"
    echo "  2. Remove ALL Docker volumes (⚠️  ALL DATA WILL BE DELETED!)"
    echo "  3. Remove all PrintFarmer Docker images"
    echo "  4. Prune dangling images (base images are preserved)"
    echo "  5. Clear Docker builder cache"
    echo "  6. Clean up generated configuration files"
    echo -e "  7. ${RED}Remove ALL bind-mounted storage INCLUDING DATABASE${NC}"
    echo

    if [ "$NON_INTERACTIVE" = "false" ]; then
        echo -e "${RED}⚠️  WARNING: This is a destructive operation!${NC}"
        echo -e "${RED}   All database data and uploaded files will be permanently deleted.${NC}"
        echo
        read -p "Are you sure you want to continue? Type 'yes' to confirm: " confirm

        if [ "$confirm" != "yes" ]; then
            print_info "Tear-down cancelled."
            exit 0
        fi
    fi

    echo
    print_info "Starting tear-down process..."

    # First attempt: bring down compose-managed stacks so containers created by compose
    # are removed with the correct project name and associated volumes/networks.
    print_info "Attempting to stop compose stacks..."

    # Run tear-down with appropriate env file and compose file
    if [ -f docker-compose.yml ]; then
        # Use .env if available, otherwise proceed without env file
        if [ -f .env ]; then
            stop_compose_services ".env" "docker-compose.yml"
        else
            stop_compose_services "" "docker-compose.yml"
        fi
    fi

    # 1. Stop all remaining running containers (fallback)
    print_info "Step 1/8: Stopping any remaining running Docker containers..."
    local running_containers
    running_containers=$(timeout 10 docker ps -q 2>/dev/null || true)
    if [ -n "$running_containers" ]; then
        timeout 15 docker stop $running_containers 2>/dev/null || true
        print_success "Stopped running containers (attempted)"
    else
        print_info "No running containers found"
    fi

    # 2. Remove all remaining containers (force remove any leftovers)
    print_info "Step 2/8: Removing any remaining Docker containers..."
    local all_containers
    all_containers=$(timeout 10 docker ps -aq 2>/dev/null || true)
    if [ -n "$all_containers" ]; then
        # Try normal remove first, then force-remove to handle odd states
        timeout 15 docker rm $all_containers 2>/dev/null || true
        # Re-query and force remove stubborn containers
        remaining=$(timeout 10 docker ps -aq 2>/dev/null || true)
        if [ -n "$remaining" ]; then
            print_warning "Some containers remain after normal removal. Attempting force remove..."
            timeout 15 docker rm -f $remaining 2>/dev/null || true
        fi

        # Final check
        final_check=$(timeout 10 docker ps -aq 2>/dev/null || true)
        if [ -z "$final_check" ]; then
            print_success "Containers removed"
        else
            print_warning "Some containers could not be removed. Run 'docker ps -a' to inspect and remove manually."
            # Attempt best-effort force removal of commonly-named PrintFarmer containers
            print_info "Attempting force removal of known PrintFarmer containers (best-effort)..."
            docker_force_remove_matching_containers || true
        fi
    else
        print_info "No containers to remove"
    fi

    # Additionally, ensure any supported database containers are removed explicitly
    # This helps on systems where compose project names or previous runs left DB containers behind
    print_info "Ensuring PrintFarmer database containers are removed"
    # Look for both generic database containers and provider-specific legacy containers
    containers=$(docker ps -a --format '{{.Names}}' | grep -E "printfarmer-database|pfarm-(postgres|sqlserver)" || true)
    if [ -n "$containers" ]; then
        print_warning "Found database containers to remove: $containers"
        docker rm -f $containers 2>/dev/null || true
        print_success "Removed database containers: $containers"
        audit_log "remove" "teardown: removed database containers: $containers"
    fi

    # 3. Remove all volumes
    print_info "Step 3/8: Removing all Docker volumes..."
    local vol_list
    vol_list=$(timeout 10 docker volume ls -q 2>/dev/null || true)
    if [ -n "$vol_list" ]; then
        # Remove volumes with force flag (-f) to handle in-use volumes
        # Also handle per-project volumes explicitly (e.g., pfarm_printfarmer-database)
        echo "$vol_list" | while read -r vol; do
            timeout 5 docker volume rm -f "$vol" 2>/dev/null && echo "  • Removed $vol" || echo "  ⚠ Failed to remove $vol (may be in use)"
        done
        print_success "Volumes removal attempted"
    else
        print_info "No volumes to remove"
    fi

    # 4. Remove PrintFarmer images
    print_info "Step 4/8: Removing PrintFarmer Docker images..."
    docker_cleanup_printfarmer_images force

    # 5. Docker system cleanup (preserve base images for faster rebuilds)
    print_info "Step 5/8: Cleaning up Docker system..."
    docker_system_cleanup preserve-base

    # 6. Clear Docker builder cache for next build
    print_info "Step 6/8: Clearing Docker builder cache..."
    docker builder prune -af 2>/dev/null || true
    print_success "Builder cache cleared"

    # 7. Remove external storage paths (data persistence directories)
    # NOTE: Must run BEFORE step 8 because it needs to read .deploy-config
    print_header "Step 7/8: Removing External Storage Directories"
    local external_paths_removed=0

    # Load current config to find external paths
    local external_models_path=""
    local external_gcode_path=""
    local external_profiles_path=""
    local external_app_data_path=""
    local external_database_path=""
    local external_dataprotection_path=""

    if [ -f ".deploy-config" ]; then
        print_info "Loading external paths from .deploy-config..."
        # Extract paths directly from config file without sourcing (safer)
        external_models_path=$(grep "^EXTERNAL_MODELS_PATH=" ./.deploy-config 2>/dev/null | cut -d= -f2- | tr -d '\r' || true)
        external_gcode_path=$(grep "^EXTERNAL_GCODE_PATH=" ./.deploy-config 2>/dev/null | cut -d= -f2- | tr -d '\r' || true)
        external_profiles_path=$(grep "^EXTERNAL_PROFILES_PATH=" ./.deploy-config 2>/dev/null | cut -d= -f2- | tr -d '\r' || true)
        external_app_data_path=$(grep "^EXTERNAL_APP_DATA_PATH=" ./.deploy-config 2>/dev/null | cut -d= -f2- | tr -d '\r' || true)
        external_database_path=$(grep "^EXTERNAL_DATABASE_PATH=" ./.deploy-config 2>/dev/null | cut -d= -f2- | tr -d '\r' || true)
        external_dataprotection_path=$(grep "^EXTERNAL_DATAPROTECTION_PATH=" ./.deploy-config 2>/dev/null | cut -d= -f2- | tr -d '\r' || true)
        # Also load feature flags
        local cfg_pgadmin=$(grep "^ENABLE_PGADMIN=" ./.deploy-config 2>/dev/null | cut -d= -f2- | tr -d '\r' || true)
        if [ -n "$cfg_pgadmin" ]; then
            ENABLE_PGADMIN="$cfg_pgadmin"
        fi
    else
        print_info "No .deploy-config found - checking environment variables..."
    fi

    # Array of paths and descriptions for display
    # NOTE: Remove paths from config even if they don't exist yet (config is source of truth)
    local paths_to_remove=()
    if [ -n "$external_models_path" ]; then
        paths_to_remove+=("$external_models_path:Models")
    fi
    if [ -n "$external_gcode_path" ]; then
        paths_to_remove+=("$external_gcode_path:G-code")
    fi
    if [ -n "$external_profiles_path" ]; then
        paths_to_remove+=("$external_profiles_path:Profiles")
    fi
    if [ -n "$external_app_data_path" ]; then
        paths_to_remove+=("$external_app_data_path:App Data")
    fi
    if [ -n "$external_dataprotection_path" ]; then
        paths_to_remove+=("$external_dataprotection_path:Data Protection Keys")
    fi
    # Note: Database is handled separately due to permission issues

    # Separate array for interactive-only prompts (includes database)
    local paths_interactive_only=()
    if [ -n "$external_database_path" ]; then
        paths_interactive_only+=("$external_database_path:Database")
    fi

    if [ "$NON_INTERACTIVE" = "false" ]; then
        # In interactive mode, include database in the removal list
        if [ -n "$external_database_path" ]; then
            paths_to_remove+=("$external_database_path:Database")
        fi

        if [ ${#paths_to_remove[@]} -gt 0 ]; then
            echo
            print_warning "External storage directories configured:"
            for path_entry in "${paths_to_remove[@]}"; do
                local path="${path_entry%:*}"
                local desc="${path_entry#*:}"
                if [ -d "$path" ]; then
                    echo "  • [$desc] $path (exists)"
                else
                    echo "  • [$desc] $path (not yet created)"
                fi
            done
            echo
            read -p "Do you want to remove all external storage data? (y/n) [n]: " remove_storage
        else
            print_info "No external storage directories configured in .deploy-config"
            remove_storage="n"
        fi

        if [ "$remove_storage" = "y" ] || [ "$remove_storage" = "Y" ]; then
            for path_entry in "${paths_to_remove[@]}"; do
                local path="${path_entry%:*}"
                local desc="${path_entry#*:}"
                if [ -d "$path" ]; then
                    # Try regular removal first
                    if rm -rf "$path" 2>/dev/null; then
                        echo "  • Removed [$desc] $path"
                        ((external_paths_removed++)) || true
                        audit_log "remove" "teardown: removed external storage: $path"
                    elif sudo rm -rf "$path" 2>/dev/null; then
                        # Fallback to sudo if permission denied (e.g., Docker-owned files)
                        echo "  • Removed [$desc] $path (with sudo)"
                        ((external_paths_removed++)) || true
                        audit_log "remove" "teardown: removed external storage: $path (with sudo)"
                    else
                        echo "  • Failed to remove [$desc] $path (permission denied)"
                        audit_log "remove" "teardown: failed to remove external storage: $path (permission denied)"
                    fi
                else
                    echo "  • Skipped [$desc] $path (not found)"
                fi
            done
            if [ $external_paths_removed -gt 0 ]; then
                print_success "External storage directories removed"
            fi
        else
            print_info "Kept external storage directories (data preserved)"
        fi
    else
        # In non-interactive mode with --tear-down: remove ALL storage INCLUDING database
        # This provides a complete reset to fresh state

        # Add database to the removal list
        if [ -n "$external_database_path" ]; then
            paths_to_remove+=("$external_database_path:Database")
        fi

        if [ ${#paths_to_remove[@]} -gt 0 ]; then
            print_warning "Removing ALL external storage directories (from config):"
            for path_entry in "${paths_to_remove[@]}"; do
                local path="${path_entry%:*}"
                local desc="${path_entry#*:}"
                if [ -d "$path" ]; then
                    print_info "Removing [$desc]: $path"
                    # Try regular removal first
                    if rm -rf "$path" 2>/dev/null; then
                        echo "  • Removed [$desc] $path"
                        ((external_paths_removed++)) || true
                        audit_log "remove" "teardown: removed external storage: $path"
                    elif sudo rm -rf "$path" 2>/dev/null; then
                        # Fallback to sudo if permission denied (e.g., Docker-owned files)
                        echo "  • Removed [$desc] $path (with sudo)"
                        ((external_paths_removed++)) || true
                        audit_log "remove" "teardown: removed external storage: $path (with sudo)"
                    else
                        echo "  • Failed to remove [$desc] $path (permission denied)"
                        audit_log "remove" "teardown: failed to remove external storage: $path (permission denied)"
                    fi
                else
                    print_info "Skipped [$desc] $path (not found)"
                fi
            done
            if [ $external_paths_removed -gt 0 ]; then
                print_success "✓ External storage directories removed: $external_paths_removed"
            fi
        else
            print_info "✓ No external storage directories configured - nothing to remove"
        fi
    fi

    # 8. Remove generated files
    print_info "Step 8/8: Removing generated configuration and build artifacts..."
    local files_removed=0

    # Remove docker-compose files
    if [ -f docker-compose.yml ]; then
        rm -f docker-compose.yml
        echo "  • Removed docker-compose.yml"
        ((files_removed++)) || true
    fi

    if [ -f docker-compose.override.yml ]; then
        rm -f docker-compose.override.yml
        echo "  • Removed docker-compose.override.yml"
        ((files_removed++)) || true
    fi

    # Remove environment file
    if [ -f .env ]; then
        rm -f .env
        echo "  • Removed .env"
        ((files_removed++)) || true
    fi

    # Remove generated dockerfiles folder
    if [ -d dockerfiles ]; then
        rm -rf dockerfiles
        echo "  • Removed dockerfiles/ directory"
        ((files_removed++)) || true
    fi

    # Ask about .deploy-config separately
    if [ -f .deploy-config ]; then
        if [ "$NON_INTERACTIVE" = "false" ]; then
            echo
            print_warning "Found .deploy-config (saved deployment preferences)"
            read -p "Do you want to keep this file? (y/n) [y]: " keep_config
            if [ "$keep_config" = "n" ] || [ "$keep_config" = "N" ]; then
                rm -f .deploy-config
                echo "  • Removed .deploy-config"
                ((files_removed++)) || true
            else
                print_info "Kept .deploy-config (your preferences will be remembered)"
            fi
        else
            # In non-interactive mode, keep the config by default
            print_info "Kept .deploy-config (preserved for next deployment)"
        fi
    fi

    if [ $files_removed -gt 0 ]; then
        print_success "Configuration files cleaned"
    else
        print_info "No configuration files to remove"
    fi

    echo
    print_success "✨ Tear-down complete!"
    echo
    print_info "You can now run './scripts/deploy-docker.sh' to start a fresh deployment."

    exit 0
}

# Show help message
show_help() {
    cat << EOF
PrintFarmer Docker Deployment Script

USAGE:
    ./scripts/deploy-docker.sh [OPTIONS]

OPTIONS:
    -h, --help              Show this help message
    -n, --dry-run           Validate configuration without starting containers
    -b, --batch             Run in non-interactive mode (uses defaults/env vars)
        --non-interactive   Same as --batch
        --redeploy          Rebuild and restart using existing configuration
                            (detects previous deployment automatically)
    --tear-down             Tear down existing deployment (stops containers, removes
        --teardown          volumes, and ALL bind-mounted storage including database).
        --clean             Useful for starting completely fresh.
    --no-cache              Build Docker images without using cache. Use when NuGet
                            packages are corrupted from .NET version migrations.
    --rebuild-orcaslicer    Delete any local orcaslicer-binaries:* tags before
                            deploying and force a strict, freshly-labelled rebuild
                            with --no-cache. Equivalent to ORCA_FORCE_REBUILD=1.
                            Use when upgrading through PR #1089 and the local
                            cache carries only the pre-#1089 `orcaslicer.version`
                            label (missing `orcaslicer.sha256`). The strict
                            validator is preserved; only local
                            `orcaslicer-binaries:...` short tags are touched —
                            registry-qualified ORCA_ASSET_IMAGE values
                            (containing '/', '.', or '@') are never modified.
    --build-verbosity LEVEL Set Docker build verbosity: quiet (default), minimal, normal, detailed
        --verbose-build     Shorthand for --build-verbosity detailed
        --cleanup-generated Remove generated Docker files after deployment (default keeps them)
        --keep-generated    Preserve generated files (default; retained for compatibility)
    --native-arch           Build for the host's native architecture instead of forcing amd64.
                            Use on Raspberry Pi or when building ARM images on Apple Silicon.
    --platform PLATFORM     Explicitly set the Docker build platform (e.g., linux/arm64).
                            Offline images require linux/amd64 or linux/arm64
                            (including linux/aarch64 and linux/arm64/v8).
SMART IMAGE CACHING - Automatic offline support:
    * Downloaded images are automatically cached for offline use
    * Subsequent deployments use cached images when available (NO arguments needed)
    * Automatically searches: ./docker-images, ~/docker-images, /mnt/usb/docker-images
    * Cache location: ~/.printfarmer/images-cache.json

ORCASLICER AUTO-DISCOVERY - Automatic offline support:
    * Cached OrcaSlicer AppImage is automatically discovered and used
    * NO arguments needed - searches the same cache locations as Docker images
    * Automatically searches: ./docker-images/orcaslicer, ~/docker-images/orcaslicer, etc.
    * Legacy local orcaslicer-binaries:* tags are removed and rebuilt automatically
    * Set ORCA_FORCE_REBUILD=1 or pass --rebuild-orcaslicer for an explicit clean rebuild

SIMPLIFIED OFFLINE DEPLOYMENT (RECOMMENDED):
    Single command prepares ALL offline materials (pre-upgraded base images + OrcaSlicer):

    On machine WITH internet:
        ./scripts/deploy-docker.sh --prepare-offline

        This will:
          - Build pre-upgraded base images with apt/apk updates included
          - Build OrcaSlicer binary layer (extracted and cached)
          - Pull and export all Docker images to TAR files
          - Download OrcaSlicer AppImage

        Total size: ~2-2.5GB (depending on system)
        Total time: ~25-35 minutes

    Transfer ./docker-images folder to offline machine, then:

    On machine WITHOUT internet:
        ./scripts/deploy-docker.sh --deploy-offline

        This will:
          - Auto-detect and load cached Docker images
          - Auto-detect and load OrcaSlicer binary layer
          - Load cached OrcaSlicer AppImage (if available)
          - Proceed with normal deployment

MANUAL IMAGE MANAGEMENT OPTIONS (Advanced):
    --prepare-offline            Build and export base, runtime and OrcaSlicer images; cache AppImage. Offline slicing requires --platform linux/amd64.
    --deploy-offline             Load cached images + OrcaSlicer binaries and proceed with deployment
    --pull-images                Download all base container images from registry
    --save-images                Save cached images to TAR (partial saves allowed; empty saves fail)
    --load-images                Manually load saved images from TAR files
    --images-dir PATH            Directory for storing image TAR files (default: ./docker-images)
    --cache-orcaslicer           Download OrcaSlicer Linux AppImage for offline use
    --load-cached-orcaslicer     Show cached OrcaSlicer AppImage info

COMPOSE GENERATOR OPTIONS:
        --exclude-monitoring Disable monitoring stack (Prometheus, Grafana) - enabled by default
        --exclude-telemetry Disable telemetry/observability (OpenTelemetry, Jaeger) - enabled by default
        --include-monitoring Legacy flag - monitoring now included by default
        --include-telemetry Legacy flag - telemetry now included by default
        --include-security  Include security configurations
        --include-registry  Include local Docker registry
        --include-discovery Include network printer discovery service
        --include-go2rtc    Include go2rtc RTSP-to-WebRTC bridge for camera streams
        --include-obico-ml  Deploy Obico ML for advisory print-failure analysis
        --exclude-obico-ml  Do not deploy Obico ML
        --include-printguard Deploy PrintGuard for advisory print-failure analysis
        --exclude-printguard Do not deploy PrintGuard
        --enable-pgadmin    Deploy pgAdmin 4 for PostgreSQL database debugging (PostgreSQL only)
        --output-dir DIR    Output directory for generated files (default: repository root)

REGISTRY DEPLOYMENT OPTIONS:
    Use pre-built images from GitHub Container Registry instead of building locally.
    Images are built and pushed via GitHub Actions on push to main/release or tags.

    --use-registry              Pull pre-built images from container registry (skip local builds;
                                requires Docker Compose 2.19.0 or newer)
    --registry-host HOST        Registry host (default: ghcr.io/olyforge3d)
    --registry-tag TAG          Image tag to pull (default: latest)

    VERSION CONTROL:
      Tags are automatically created by GitHub Actions:
        latest          - Latest build from main branch
        <branch>        - Branch name (e.g., main, release, feat/new-feature)
        sha-<commit>    - Git commit SHA (e.g., sha-abc1234)
        v<version>      - Semantic version from git tag (e.g., v1.2.3, v1.2)

      Examples:
        --registry-tag latest              # Latest from main branch
        --registry-tag main                # Explicit main branch
        --registry-tag v1.2.3              # Specific release version
        --registry-tag sha-abc1234         # Specific commit

VERIFY / UTILITY OPTIONS:
    --verify-deployment   Run verification steps only against an existing deployment (no generation/start)
    --validate-storage    Check external storage directory permissions (useful for troubleshooting)
    --env-file FILE       Use a specific .env file for verification or compose commands
    --config-file FILE    Use a specific deployment config file instead of $REPO_ROOT/.deploy-config

INITIAL ADMIN SETUP OPTIONS:
    --auto-admin                Create initial admin user automatically after deployment
    --auto-admin-config FILE    Load auto-admin settings from config file (searches: ~/.auto-admin-config, ~/.config/printfarmer/auto-admin-config, ./.auto-admin-config)
    --auto-admin-username USER  Set admin username (default: admin)
    --auto-admin-password PASS  Set admin password (default: auto-generated)
    --auto-admin-email EMAIL    Set admin email (default: admin@printfarmer.local)

EXAMPLES:
    # Interactive deployment (recommended for first-time setup)
    ./scripts/deploy-docker.sh

    # Quick redeploy with rebuild (uses existing configuration)
    ./scripts/deploy-docker.sh --redeploy

    # Tear down existing deployment and clean up
    ./scripts/deploy-docker.sh --tear-down
    # Force tear down (skip typing 'yes' prompt)
    ./scripts/deploy-docker.sh --tear-down --non-interactive

    # Validate configuration without deploying
    ./scripts/deploy-docker.sh --dry-run

    # Non-interactive deployment (for automation/CI)
    ./scripts/deploy-docker.sh --non-interactive

    # Verify-only mode against an existing deployment (useful in CI)
    ./scripts/deploy-docker.sh --verify-deployment --env-file .env --config-file .deploy-config

    # Check storage directory permissions (troubleshooting)
    ./scripts/deploy-docker.sh --validate-storage

    # Check storage with a specific config file
    ./scripts/deploy-docker.sh --validate-storage --config-file .deploy-config

    # Deploy with automatic initial admin setup (skip setup wizard)
    ./scripts/deploy-docker.sh --non-interactive --auto-admin

    # === OFFLINE DEPLOYMENT ===

    # Prepare ALL offline materials to auto-discoverable location (RECOMMENDED)
    ./scripts/deploy-docker.sh --prepare-offline --images-dir ./docker-images
    ./scripts/deploy-docker.sh --prepare-offline --images-dir ~/docker-images

    # Prepare to USB drive (specify path when deploying)
    ./scripts/deploy-docker.sh --prepare-offline --images-dir /media/usb/docker-images

    # Deploy from cache (auto-discovers ./docker-images or ~/docker-images)
    ./scripts/deploy-docker.sh --deploy-offline

    # Deploy from a specific cache location (e.g., USB drive)
    ./scripts/deploy-docker.sh --deploy-offline --images-dir /media/usb/docker-images

    # Manual image management
    ./scripts/deploy-docker.sh --pull-images                    # Download images
    ./scripts/deploy-docker.sh --pull-images --save-images      # Download and export TAR
    ./scripts/deploy-docker.sh --save-images --images-dir ~/docker-images  # Export to auto-discoverable path
    ./scripts/deploy-docker.sh --load-images                    # Load from auto-discovered path
    ./scripts/deploy-docker.sh --cache-orcaslicer --images-dir ~/docker-images  # Cache to auto-discoverable path

    # Deploy specific architecture with additional services
    ./scripts/deploy-docker.sh --include-monitoring

    # Deploy with full observability stack
    ./scripts/deploy-docker.sh --include-monitoring --include-telemetry

    # Deploy with discovery, security and registry
    ./scripts/deploy-docker.sh --include-discovery --include-security --include-registry

    # Deploy with printer discovery service
    ./scripts/deploy-docker.sh --include-discovery

    # Deploy with monitoring + discovery + auto-admin
    ./scripts/deploy-docker.sh --include-monitoring --include-discovery --auto-admin

    # Non-interactive deployment with all options
    ./scripts/deploy-docker.sh --non-interactive --include-monitoring --include-telemetry --include-security --include-discovery

    # === REGISTRY DEPLOYMENT (Pre-built images from GitHub) ===

    # Deploy using latest pre-built images from GitHub Container Registry
    ./scripts/deploy-docker.sh --use-registry

    # Deploy a specific version (git tag)
    ./scripts/deploy-docker.sh --use-registry --registry-tag v1.2.3

    # Deploy from a specific branch
    ./scripts/deploy-docker.sh --use-registry --registry-tag main

    # Deploy a specific commit (SHA)
    ./scripts/deploy-docker.sh --use-registry --registry-tag sha-abc1234

    # Deploy from a custom registry host
    ./scripts/deploy-docker.sh --use-registry --registry-host my-registry.example.com:5000 --registry-tag latest

    # Non-interactive registry deployment
    ./scripts/deploy-docker.sh --non-interactive --use-registry --registry-tag v1.0.0

DEPLOYMENT ARCHITECTURE:
    PrintFarmer uses a containerized microservices architecture with separate containers
    for API, frontend, database, and optional worker services.

DATABASE OPTIONS:
    1. PostgreSQL      - Open source, recommended for most users
    2. SQL Server      - Microsoft SQL Server (choose edition during setup)
                         • Developer: Free, full-featured (dev/test only)
                         • Express: Free, production-ready (10GB limit)
                         • Standard/Enterprise: Requires commercial license
    4. External        - Use your own database server

NETWORK MODES:
    1. Bridge          - Standard Docker networking (default)

DATA PERSISTENCE (P0 Requirement):
    During interactive deployment, you'll be prompted to configure external storage
    for critical data that must survive container recreation:

    • 3D Model Storage   - Maps to host directory (default: /var/lib/printfarmer/models)
    • Generated G-code   - Maps to host directory (default: /var/lib/printfarmer/gcode)
    • Slicer Profiles    - Maps to host directory (default: /var/lib/printfarmer/slicer-profiles)

    With external storage enabled:
    ✅ Data persists across container recreation (docker-compose down/up)
    ✅ Data survives image rebuild
    ✅ Data only deleted when explicitly removing the host directory
    ✅ Database deletion does NOT affect these directories
    ✅ Can easily backup/restore files from host filesystem

    To enable external storage in non-interactive mode, set:
        export USE_EXTERNAL_STORAGE=yes
        export EXTERNAL_MODELS_PATH=/path/to/models
        export EXTERNAL_GCODE_PATH=/path/to/gcode
        export EXTERNAL_PROFILES_PATH=/path/to/profiles
        ./scripts/deploy-docker.sh --non-interactive

PRINTER DISCOVERY:
    The network printer discovery service automatically scans your local network
    to find compatible 3D printers (Moonraker, PrusaLink, OctoPrint, SDCP).
    - Runs on the configured Docker network and can be tuned via discovery ranges
    - Scans configurable IP ranges periodically
    - Supports both automatic push and manual pull discovery modes
    - Accessible via API endpoint: POST /api/discovery/scan

For more information, see:
    - DOCKER_DEPLOYMENT.md
    - LOCAL_DEVELOPMENT.md
    - docs/PRINTER_DISCOVERY_ARCHITECTURE.md
    - README.md
    - OFFLINE_DEPLOYMENT_GUIDE.md

EOF
    exit 0
}

# Configuration file location (always stored in the repository root)
# Use an absolute path so the script loads the same config regardless of CWD
CONFIG_FILE="$REPO_ROOT/.deploy-config"

# Capture and restore explicit caller-supplied values across a config `source`.
#
# `.deploy-config` persists worker keys unconditionally (for example
# `ENABLE_ORCA_WORKER=${ENABLE_ORCA_WORKER:-no}`), so sourcing it overwrites
# whatever the caller passed on the command line. That silently breaks the
# documented recovery path for a farm whose worker was disabled:
#   ENABLE_ORCA_WORKER=yes ORCA_WORKER_COUNT=1 ./scripts/deploy-docker.sh --non-interactive
# The failure is upstream of normalize_worker_configuration(), which probes with
# `${VAR+x}` and therefore cannot distinguish a caller's value from a persisted
# one once the clobber has happened (issue #1258).
#
# `${VAR+x}` distinguishes "unset" from "explicitly empty", so an intentional
# empty override is preserved and still fails validation downstream rather than
# being silently replaced by a persisted value. Uses eval rather than an
# associative array to stay Bash 3.2 compatible (macOS /bin/bash).
CONFIG_OVERRIDE_VARS="ENABLE_DISTRIBUTED_SLICING ENABLE_ORCA_WORKER ORCA_WORKER_COUNT ORCA_HOST_PORT SERVER_HOST HTTP_PORT HTTPS_PORT BIND_ADDRESS DEPLOY_OBICO_ML DEPLOY_PRINTGUARD PFARM__Obico__Enabled PFARM__Obico__ObicoApiUrl PFARM__PrintGuardShadow__Enabled PFARM__PrintGuardShadow__ApiUrl PFARM__PrintGuardShadow__ApiToken PFARM__PrintGuardShadow__RequestTimeoutSeconds PFARM__PrintGuardShadow__CaptureTimeoutSeconds WebAuthn__RelyingPartyId WebAuthn__RelyingPartyName WebAuthn__Origin"

capture_config_overrides() {
    local name
    for name in $CONFIG_OVERRIDE_VARS; do
        eval "if [ \"\${${name}+x}\" = \"x\" ]; then
                  _CONFIG_OVERRIDE_SET_${name}=1
                  _CONFIG_OVERRIDE_VAL_${name}=\"\${${name}}\"
              else
                  _CONFIG_OVERRIDE_SET_${name}=0
              fi"
    done
}

restore_config_overrides() {
    local name
    local webauthn_override_set=false
    for name in $CONFIG_OVERRIDE_VARS; do
        if [ "$name" = "WebAuthn__RelyingPartyId" ] ||
           [ "$name" = "WebAuthn__RelyingPartyName" ] ||
           [ "$name" = "WebAuthn__Origin" ]; then
            eval "if [ \"\${_CONFIG_OVERRIDE_SET_${name}:-0}\" = \"1\" ]; then webauthn_override_set=true; fi"
        fi
        eval "if [ \"\${_CONFIG_OVERRIDE_SET_${name}:-0}\" = \"1\" ]; then
                  ${name}=\"\${_CONFIG_OVERRIDE_VAL_${name}}\"
              fi
              unset _CONFIG_OVERRIDE_SET_${name} _CONFIG_OVERRIDE_VAL_${name}"
    done

    if [ "$webauthn_override_set" = "true" ]; then
        WEBAUTHN_CONFIG_SOURCE=explicit
    fi
}

load_webauthn_configuration_source() {
    case "${WebAuthn__ConfigurationSource:-derived}" in
        explicit|true)
            WEBAUTHN_CONFIG_SOURCE=explicit
            ;;
        derived|false|"")
            WEBAUTHN_CONFIG_SOURCE=derived
            unset WebAuthn__RelyingPartyId WebAuthn__RelyingPartyName WebAuthn__Origin
            ;;
        *)
            print_error "WebAuthn__ConfigurationSource must be 'explicit' or 'derived'."
            return 1
            ;;
    esac
}

detect_webauthn_configuration_source() {
    if [ "${WebAuthn__RelyingPartyId+x}" = "x" ] ||
       [ "${WebAuthn__RelyingPartyName+x}" = "x" ] ||
       [ "${WebAuthn__Origin+x}" = "x" ]; then
        WEBAUTHN_CONFIG_SOURCE=explicit
    else
        WEBAUTHN_CONFIG_SOURCE=derived
    fi
}

resolve_webauthn_configuration() {
    local server_host="${SERVER_HOST:-localhost}"
    local port_suffix=""

    if ! [[ "$server_host" =~ ^([A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?\.)*[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?$ ]] ||
       [[ "$server_host" =~ ^[0-9]+(\.[0-9]+){3}$ ]]; then
        print_error "SERVER_HOST must be a bare DNS hostname, not an IP address, scheme, port, or path."
        return 1
    fi

    WebAuthn__RelyingPartyId="${WebAuthn__RelyingPartyId:-$server_host}"
    WebAuthn__RelyingPartyName="${WebAuthn__RelyingPartyName:-PrintFarmer}"

    if [ -z "${WebAuthn__Origin:-}" ]; then
        if [ "$server_host" = "localhost" ]; then
            if [ "${HTTP_PORT:-80}" != "80" ]; then
                port_suffix=":${HTTP_PORT}"
            fi
            WebAuthn__Origin="http://${server_host}${port_suffix}"
        elif [ "${HTTPS_PORT:-0}" != "0" ]; then
            if [ "${HTTPS_PORT}" != "443" ]; then
                port_suffix=":${HTTPS_PORT}"
            fi
            WebAuthn__Origin="https://${server_host}${port_suffix}"
        else
            print_error "HTTPS_PORT must be configured for a non-localhost SERVER_HOST so WebAuthn can use HTTPS."
            return 1
        fi
    fi
}

load_previous_config() {
    if [ -f "$CONFIG_FILE" ]; then
        print_info "Found previous deployment configuration"

        # Snapshot explicit caller overrides before the config can clobber them.
        # This also protects the DISABLE_SLICER_BUILDS force-disable policy
        # applied during startup, which must likewise beat persisted values.
        capture_config_overrides

        # Source the config file to load variables
        # shellcheck disable=SC1090
        source "$CONFIG_FILE"
        load_webauthn_configuration_source || exit 1
        validate_deployment_network || exit 1
        apply_discovery_override
        enforce_supported_orcaslicer_release

        # Explicit overrides win over persisted values.
        restore_config_overrides

        # Establish POSTGRES_PASSWORD as the single source of truth before any
        # downstream defaults/prompts read it (issue #1392).
        migrate_legacy_db_credentials

        # Mark that we loaded values from disk so downstream logic can
        # treat redacted placeholders as "not set" when necessary.
        LOADED_DEPLOY_CONFIG=true

        print_success "Loaded configuration from $CONFIG_FILE"

        # Display key settings that will be used as defaults
        if [ -n "${ARCHITECTURE:-}" ]; then
            echo -e "  ${BLUE}Architecture:${NC} $ARCHITECTURE"
        fi
        if [ -n "${DB_PROVIDER:-}" ]; then
            echo -e "  ${BLUE}Database:${NC} $DB_PROVIDER"
        fi
        if [ -n "${NETWORK_MODE:-}" ]; then
            echo -e "  ${BLUE}Network Mode:${NC} $NETWORK_MODE"
        fi
        if [ "${AUTO_ADMIN:-false}" = "true" ]; then
            echo -e "  ${BLUE}Auto-Admin Setup:${NC} Enabled (${AUTO_ADMIN_USERNAME:-admin})"
        fi

        # Display external storage paths if configured
        if [ -n "${EXTERNAL_MODELS_PATH:-}" ] || [ -n "${EXTERNAL_GCODE_PATH:-}" ] || [ -n "${EXTERNAL_PROFILES_PATH:-}" ] || [ -n "${EXTERNAL_APP_DATA_PATH:-}" ] || [ -n "${EXTERNAL_DATABASE_PATH:-}" ] || [ -n "${EXTERNAL_DATAPROTECTION_PATH:-}" ] || [ -n "${EXTERNAL_PGADMIN_PATH:-}" ]; then
            echo -e "  ${BLUE}External Storage:${NC}"
            if [ -n "${EXTERNAL_MODELS_PATH:-}" ]; then
                echo -e "    • Models:    $EXTERNAL_MODELS_PATH"
            fi
            if [ -n "${EXTERNAL_GCODE_PATH:-}" ]; then
                echo -e "    • G-code:    $EXTERNAL_GCODE_PATH"
            fi
            if [ -n "${EXTERNAL_PROFILES_PATH:-}" ]; then
                echo -e "    • Profiles:  $EXTERNAL_PROFILES_PATH"
            fi
            if [ -n "${EXTERNAL_DATAPROTECTION_PATH:-}" ]; then
                echo -e "    • Keys:      $EXTERNAL_DATAPROTECTION_PATH"
            fi
            if [ -n "${EXTERNAL_APP_DATA_PATH:-}" ]; then
                echo -e "    • App Data:  $EXTERNAL_APP_DATA_PATH"
            fi
            if [ -n "${EXTERNAL_DATABASE_PATH:-}" ]; then
                echo -e "    • Database:  $EXTERNAL_DATABASE_PATH"
            fi
            if [ -n "${EXTERNAL_PGADMIN_PATH:-}" ]; then
                echo -e "    • pgAdmin:   $EXTERNAL_PGADMIN_PATH"
            fi
        fi

        print_info "Previous settings will be used as defaults (press Enter to accept)"
        echo
        return 0
    fi
    return 1
}

validate_http_bind_address() {
    if [ "${BIND_ADDRESS+x}" != "x" ] && [ -f "${ENV_FILE:-.env}" ]; then
        BIND_ADDRESS="$(get_kv_from_file "${ENV_FILE:-.env}" "BIND_ADDRESS" || true)"
    fi
    BIND_ADDRESS="${BIND_ADDRESS:-0.0.0.0}"

    local ipv4_pattern='^(0|[1-9][0-9]{0,2})(\.(0|[1-9][0-9]{0,2})){3}$'
    if ! [[ "$BIND_ADDRESS" =~ $ipv4_pattern ]]; then
        print_error "BIND_ADDRESS must be an IPv4 address."
        return 1
    fi

    local -a octets
    local octet
    IFS=. read -r -a octets <<< "$BIND_ADDRESS"
    for octet in "${octets[@]}"; do
        if [ "$octet" -gt 255 ]; then
            print_error "BIND_ADDRESS must be an IPv4 address."
            return 1
        fi
    done
    export BIND_ADDRESS
}

http_probe_host() {
    if [ "${INSTALLER_LAB:-false}" = "true" ] && [ "${HTTP_ONLY:-false}" = "true" ]; then
        printf '%s\n' localhost
        return
    fi
    case "${BIND_ADDRESS:-0.0.0.0}" in
        0.0.0.0|127.0.0.1) printf '%s\n' localhost ;;
        *) printf '%s\n' "$BIND_ADDRESS" ;;
    esac
}

# Save current configuration for future use
save_deployment_config() {
    print_header "💾 Saving Deployment Configuration"

    print_info "Saving configuration to $CONFIG_FILE for future deployments"
    validate_http_bind_address || return 1
    resolve_webauthn_configuration || return 1

    local bootstrap_secret="${PFARM__Setup__BootstrapSecret:-}"
    if [ -z "$bootstrap_secret" ] && [ -f "$CONFIG_FILE" ]; then
        bootstrap_secret="$(get_kv_from_file "$CONFIG_FILE" "PFARM__Setup__BootstrapSecret" || true)"
    fi
    if [ -z "$bootstrap_secret" ] && [ -f "${ENV_FILE:-.env}" ]; then
        bootstrap_secret="$(get_kv_from_file "${ENV_FILE:-.env}" "PFARM__Setup__BootstrapSecret" || true)"
    fi
    if [ -z "$bootstrap_secret" ]; then
        bootstrap_secret="$(generate_bootstrap_secret)" || return 1
    fi
    if [[ ! "$bootstrap_secret" =~ ^[A-Za-z0-9_-]{32,}$ ]]; then
        print_error "PFARM__Setup__BootstrapSecret must use at least 32 URL-safe characters."
        return 1
    fi
    PFARM__Setup__BootstrapSecret="$bootstrap_secret"
    set_exported_env_var "PFARM__Setup__BootstrapSecret" "$PFARM__Setup__BootstrapSecret"

    # Decide which DB include flags to persist. Only persist flags for the
    # actively selected DB provider to avoid accidentally saving unrelated
    # database credentials or enabling other DB containers in future runs.
    SAVE_INCLUDE_POSTGRES=${INCLUDE_POSTGRES:-no}
    SAVE_INCLUDE_SQLSERVER=${INCLUDE_SQLSERVER:-no}
    case "${DB_PROVIDER:-}" in
        postgres)
            SAVE_INCLUDE_POSTGRES=yes
            SAVE_INCLUDE_SQLSERVER=no
            ;;
        sqlserver)
            SAVE_INCLUDE_POSTGRES=no
            SAVE_INCLUDE_SQLSERVER=yes
            ;;
        *)
            # Leave provided values as-is for unknown/external providers
            ;;
    esac

    cat > "$CONFIG_FILE" << EOF
# PrintFarmer Deployment Configuration
# Generated on $(date)
# This file can be used for non-interactive deployments or as defaults for interactive mode
#
# Usage:
#   Interactive (uses these as defaults): ./scripts/deploy-docker.sh
#   Non-interactive (uses these exactly):  ./scripts/deploy-docker.sh --non-interactive
#   Dry-run:                               ./scripts/deploy-docker.sh --dry-run

# Architecture
ARCHITECTURE=$ARCHITECTURE
COMPOSE_FILE=$COMPOSE_FILE

# Database Configuration
DB_PROVIDER=$DB_PROVIDER
DB_PASSWORD=$(printf '%q' "${DB_PASSWORD:-}")

# Persist include flags only for the selected provider to avoid leaking
# unrelated DB credentials or enabling unintended DB containers later.
INCLUDE_POSTGRES=$SAVE_INCLUDE_POSTGRES
INCLUDE_SQLSERVER=$SAVE_INCLUDE_SQLSERVER
# Connection string (generic)
CONNECTION_STRING=$(printf '%q' "$CONNECTION_STRING")
# Network Configuration
ENABLE_DISCOVERY=$ENABLE_DISCOVERY
ALLOW_LOCAL_NETWORK=$ALLOW_LOCAL_NETWORK
NETWORK_RANGES=$(printf '%q' "$NETWORK_RANGES")
NETWORK_MODE=${NETWORK_MODE:-bridge}
HTTP_PORT=$HTTP_PORT
HTTPS_PORT=${HTTPS_PORT:-0}
BIND_ADDRESS=$BIND_ADDRESS
SERVER_HOST=${SERVER_HOST:-localhost}

# Passkey / WebAuthn configuration is derived from the current network settings
# unless the caller explicitly supplied an override.
WebAuthn__ConfigurationSource=${WEBAUTHN_CONFIG_SOURCE:-derived}
EOF

if [ "${WEBAUTHN_CONFIG_SOURCE:-derived}" = "explicit" ]; then
        cat >> "$CONFIG_FILE" << EOF
WebAuthn__RelyingPartyId=$(printf '%q' "$WebAuthn__RelyingPartyId")
WebAuthn__RelyingPartyName=$(printf '%q' "$WebAuthn__RelyingPartyName")
WebAuthn__Origin=$(printf '%q' "$WebAuthn__Origin")
EOF
    fi

    cat >> "$CONFIG_FILE" << EOF

# Application Settings - Pre-populate Setup Wizard
PFARM__NetworkDiscovery__EnableDiscovery=${ENABLE_DISCOVERY}
PFARM__NetworkDiscovery__DiscoverySubnets=$(printf '%q' "$NETWORK_RANGES")
EOF

    # Persist provider-specific DB variables only for the selected provider
    case "${DB_PROVIDER:-}" in
        postgres)
            cat >> "$CONFIG_FILE" << EOF

# PostgreSQL Configuration
POSTGRES_DB=${POSTGRES_DB:-printfarmer}
POSTGRES_USER=${POSTGRES_USER:-postgres}
POSTGRES_PASSWORD=$(printf '%q' "${POSTGRES_PASSWORD:-}")
EOF
            ;;
        sqlserver)
            cat >> "$CONFIG_FILE" << EOF

# SQL Server Configuration
SQLSERVER_DB=${SQLSERVER_DB:-printfarmer}
SQLSERVER_PASSWORD=$(printf '%q' "${SQLSERVER_PASSWORD:-}")
SQLSERVER_PORT=${SQLSERVER_PORT:-1433}
SQLSERVER_EDITION=${SQLSERVER_EDITION:-Developer}
EOF
            ;;
        *)
            # external or unknown provider: persist the generic connection string and leave provider-specifics out
            ;;
    esac

    if [ "$ARCHITECTURE" = "microservices" ]; then
        echo "API_PORT=$API_PORT" >> "$CONFIG_FILE"
    fi

    cat >> "$CONFIG_FILE" << EOF

# Application Settings
ENVIRONMENT=$ENVIRONMENT
ENABLE_SWAGGER=$ENABLE_SWAGGER
ENABLE_DETAILED_LOGGING=$ENABLE_DETAILED_LOGGING
ENABLE_PGADMIN=$ENABLE_PGADMIN

# Developer Security Options
# DevMode Auth Bypass - allows GET requests to skip authentication (Development only!)
DEVMODE_BYPASS_AUTH=${DEVMODE_BYPASS_AUTH:-false}

# Observability & Monitoring Configuration
# Monitoring and telemetry are now ENABLED by default for production deployments
# Use --exclude-monitoring or --exclude-telemetry to disable
INCLUDE_MONITORING=${INCLUDE_MONITORING:-true}
INCLUDE_TELEMETRY=${INCLUDE_TELEMETRY:-true}
INCLUDE_SECURITY=${INCLUDE_SECURITY:-false}
INCLUDE_REGISTRY=${INCLUDE_REGISTRY:-false}
INCLUDE_DISCOVERY=${INCLUDE_DISCOVERY:-false}

# Distributed Slicing
ENABLE_DISTRIBUTED_SLICING=$ENABLE_DISTRIBUTED_SLICING
ENABLE_ORCA_WORKER=${ENABLE_ORCA_WORKER:-no}
ORCA_WORKER_COUNT=${ORCA_WORKER_COUNT:-0}
ORCA_HOST_PORT=${ORCA_HOST_PORT:-8081}
ORCASLICER_VERSION=$SUPPORTED_ORCASLICER_VERSION
ORCASLICER_SHA256=$SUPPORTED_ORCASLICER_SHA256

EOF

    # Save JWT signing key to preserve user sessions across deployments
    if [ -n "${Jwt__Key:-}" ]; then
        cat >> "$CONFIG_FILE" << EOF

# JWT Authentication (preserved to maintain user sessions)
# Changing this key will invalidate all existing user sessions
Jwt__Key=$Jwt__Key
Jwt__Issuer=${Jwt__Issuer:-PrintFarmer}
Jwt__Audience=${Jwt__Audience:-PrintFarmer}
EOF
    fi

    # Save the bootstrap registration key alongside other deployment secrets.
    if [ -n "${WORKER_SHARED_API_KEY:-}" ]; then
        cat >> "$CONFIG_FILE" << EOF

# Worker bootstrap registration key
WORKER_SHARED_API_KEY=$WORKER_SHARED_API_KEY
EOF
    fi

    if [ -n "${PROMOTION_SHARED_API_KEY:-}" ]; then
        cat >> "$CONFIG_FILE" << EOF

# Private API-to-slicer-host artifact promotion key
PROMOTION_SHARED_API_KEY=$PROMOTION_SHARED_API_KEY
EOF
    fi

    if [ "$ARCHITECTURE" = "microservices" ] && [ "${OVERRIDE_WORKER_ENDPOINTS:-no}" = "yes" ]; then
        cat >> "$CONFIG_FILE" << EOF

# Worker Endpoints (Advanced)
OVERRIDE_WORKER_ENDPOINTS=yes
EOF
        [ "${ENABLE_ORCA_WORKER}" = "yes" ] && echo "ORCA_WORKER_ENDPOINT=${ORCA_WORKER_ENDPOINT}" >> "$CONFIG_FILE"
    fi

    if [ "${ENABLE_SPOOLMAN:-no}" = "yes" ]; then
        cat >> "$CONFIG_FILE" << EOF

# Spoolman Integration
ENABLE_SPOOLMAN=yes
DEPLOY_SPOOLMAN_CONTAINER=${DEPLOY_SPOOLMAN_CONTAINER:-no}
SPOOLMAN_BASE_URL=$SPOOLMAN_BASE_URL
SPOOLMAN_PORT=${SPOOLMAN_PORT:-7912}
SPOOLMAN_IMAGE=${SPOOLMAN_IMAGE:-ghcr.io/olyforge3d/spoolman:latest}

# Application Settings - Pre-populate Setup Wizard
PFARM__Spoolman__BaseUrl=$SPOOLMAN_BASE_URL
EOF
    else
        echo -e "\n# Spoolman Integration\nENABLE_SPOOLMAN=no\nDEPLOY_SPOOLMAN_CONTAINER=no" >> "$CONFIG_FILE"
    fi

    # go2rtc config
    if [ "${DEPLOY_GO2RTC:-no}" = "yes" ]; then
        cat >> "$CONFIG_FILE" << EOF

# go2rtc Camera Streaming
DEPLOY_GO2RTC=yes
GO2RTC_PORT=${GO2RTC_PORT:-1984}
GO2RTC_RTSP_PORT=${GO2RTC_RTSP_PORT:-8554}
GO2RTC_IMAGE=${GO2RTC_IMAGE:-alexxit/go2rtc:1.9.8}
EOF
    else
        echo -e "\n# go2rtc Camera Streaming\nDEPLOY_GO2RTC=no" >> "$CONFIG_FILE"
    fi

    cat >> "$CONFIG_FILE" << EOF

# Advisory print-failure analysis providers (optional, independently selectable)
DEPLOY_OBICO_ML=${DEPLOY_OBICO_ML:-no}
DEPLOY_PRINTGUARD=${DEPLOY_PRINTGUARD:-no}
EOF

    # Save external storage configuration (P0 Data Persistence)
    cat >> "$CONFIG_FILE" << EOF

# External Storage Configuration (P0 - Critical Data Persistence)
# Ensures 3D models and G-code files persist independently from container lifecycle
# Data only deleted when explicitly removing these directories
USE_EXTERNAL_STORAGE=${USE_EXTERNAL_STORAGE:-no}
EXTERNAL_MODELS_PATH=${EXTERNAL_MODELS_PATH:-}
EXTERNAL_GCODE_PATH=${EXTERNAL_GCODE_PATH:-}
EXTERNAL_PROFILES_PATH=${EXTERNAL_PROFILES_PATH:-}
EXTERNAL_APP_DATA_PATH=${EXTERNAL_APP_DATA_PATH:-}
EXTERNAL_DATABASE_PATH=${EXTERNAL_DATABASE_PATH:-}
EXTERNAL_DATAPROTECTION_PATH=${EXTERNAL_DATAPROTECTION_PATH:-}
EXTERNAL_PGADMIN_PATH=${EXTERNAL_PGADMIN_PATH:-}
EOF

    cat >> "$CONFIG_FILE" << EOF

# Initial Admin Setup (Optional)
# Set AUTO_ADMIN=true to automatically create admin user on deployment
# This skips the setup wizard in the UI
AUTO_ADMIN=${AUTO_ADMIN:-false}
AUTO_ADMIN_USERNAME=${AUTO_ADMIN_USERNAME:-admin}
AUTO_ADMIN_PASSWORD=$(printf '%q' "${AUTO_ADMIN_PASSWORD:-}")
AUTO_ADMIN_EMAIL=${AUTO_ADMIN_EMAIL:-admin@printfarmer.local}
PFARM__Setup__BootstrapSecret=$PFARM__Setup__BootstrapSecret

# Operating System (detected)
OS=$OS

# Note: To use this configuration:
# 1. For interactive mode with these defaults: ./scripts/deploy-docker.sh
# 2. For non-interactive deployment:          ./scripts/deploy-docker.sh --non-interactive
# 3. To override specific values:             export VARIABLE=value && ./scripts/deploy-docker.sh --non-interactive
EOF

    chmod 600 "$CONFIG_FILE"
    print_success "Configuration saved to $CONFIG_FILE"
    print_info "Re-run script to use these settings, or edit file to customize"
}

# Detect OS and Docker environment
detect_environment() {
    print_header "🔍 Environment Detection"

    # Detect OS
    if [[ "$OSTYPE" == "linux-gnu"* ]]; then
        OS="linux"
        print_info "Detected Linux - Full Docker networking support available"
    elif [[ "$OSTYPE" == "darwin"* ]]; then
        OS="macos"
        print_warning "Detected macOS - Limited WiFi device access in Docker"
        print_warning "Consider using local development for active development"
    elif [[ "$OSTYPE" == "msys" ]] || [[ "$OSTYPE" == "win32" ]]; then
        OS="windows"
        print_info "Detected Windows - Good Docker support"
    else
        OS="unknown"
        print_warning "Unknown OS detected"
    fi

    # Check Docker
    if command -v docker &> /dev/null; then
        DOCKER_VERSION=$(docker --version | cut -d' ' -f3 | cut -d',' -f1)
        print_success "Docker found: $DOCKER_VERSION"
    else
        print_error "Docker not found! Please install Docker first."
        print_info "Visit: https://docs.docker.com/get-docker/"
        exit 1
    fi

    # Check Docker Compose
    if docker compose version &> /dev/null; then
        COMPOSE_VERSION=$(docker compose version | head -n1 | cut -d' ' -f4)
        print_success "Docker Compose found: $COMPOSE_VERSION"
    else
        print_error "Docker Compose not found! Please install Docker Compose."
        exit 1
    fi

    # Check if Docker is running
    if docker ps &> /dev/null; then
        print_success "Docker daemon is running"
    else
        print_error "Docker daemon is not running! Please start Docker."
        exit 1
    fi
}

# Check for .NET SDK and offer installation
check_dotnet_sdk() {
    echo
    print_info "Checking for .NET SDK..."

    if command -v dotnet &> /dev/null; then
        DOTNET_VERSION=$(cd "$REPO_ROOT" && dotnet --version 2>/dev/null) || DOTNET_VERSION="unavailable"
        if [[ "$DOTNET_VERSION" == "$DOTNET_SDK_VERSION" ]]; then
            print_success ".NET SDK selected: $DOTNET_VERSION (global.json)"
        else
            print_warning ".NET SDK version $DOTNET_VERSION detected"
            print_warning "Local builds require exactly SDK $DOTNET_SDK_VERSION from global.json"
            print_info "Docker builds will still work, but local development may have issues"
        fi
    else
        print_warning ".NET SDK not found"
        print_info "While Docker deployment doesn't require .NET SDK on the host,"
        print_info "having it installed allows for local development and debugging."
        echo

        if [ "$NON_INTERACTIVE" = "true" ]; then
            print_info "Skipping .NET SDK installation in non-interactive mode"
            print_info "To install manually, visit: https://dotnet.microsoft.com/download"
            return 0
        fi

        prompt_yes_no "Would you like to install .NET SDK now?" "no" "INSTALL_DOTNET"

        if [ "$INSTALL_DOTNET" = "yes" ]; then
            install_dotnet_sdk
        else
            print_info "Continuing without .NET SDK installation"
            print_info "You can install it later from: https://dotnet.microsoft.com/download"
        fi
    fi
}

# Install .NET SDK using official installation script
install_dotnet_sdk() {
    print_header "📦 Installing .NET SDK"

    local install_script="dotnet-install.sh"
    local install_url="https://dot.net/v1/dotnet-install.sh"

    # Download installation script
    print_info "Downloading .NET installation script..."
    if command -v curl &> /dev/null; then
        curl -fsSL "$install_url" -o "$install_script"
    elif command -v wget &> /dev/null; then
        wget -q "$install_url" -O "$install_script"
    else
        print_error "Neither curl nor wget found. Cannot download .NET installer."
        print_info "Please install .NET manually: https://dotnet.microsoft.com/download"
        return 1
    fi

    if [ ! -f "$install_script" ]; then
        print_error "Failed to download .NET installation script"
        return 1
    fi

    chmod +x "$install_script"
    print_success "Installation script downloaded"

    # Install the exact SDK approved in global.json.
    print_info "Installing .NET SDK $DOTNET_SDK_VERSION..."
    print_info "This may take a few minutes..."

    if [ "$OS" = "windows" ]; then
        print_warning "Automated .NET installation not supported on Windows"
        print_info "Please download and install from: https://dotnet.microsoft.com/download"
        print_info "After installation, re-run this script"
        rm -f "$install_script"
        exit 1
    fi

    # Run installation script
    if ./"$install_script" --version "$DOTNET_SDK_VERSION" --install-dir "$HOME/.dotnet"; then
        print_success ".NET SDK $DOTNET_SDK_VERSION installed successfully"

        # Add to PATH for current session
        export PATH="$HOME/.dotnet:$PATH"
        export DOTNET_ROOT="$HOME/.dotnet"

        # Provide instructions for permanent PATH setup
        echo
        print_info "To make .NET available in future sessions, add to your shell profile:"
        echo
        if [ "$OS" = "macos" ]; then
            echo "  echo 'export PATH=\"\$HOME/.dotnet:\$PATH\"' >> ~/.zshrc"
            echo "  echo 'export DOTNET_ROOT=\"\$HOME/.dotnet\"' >> ~/.zshrc"
        else
            echo "  echo 'export PATH=\"\$HOME/.dotnet:\$PATH\"' >> ~/.bashrc"
            echo "  echo 'export DOTNET_ROOT=\"\$HOME/.dotnet\"' >> ~/.bashrc"
        fi
        echo

        # Verify installation
        if command -v dotnet &> /dev/null; then
            "$PYTHON_CMD" "$REPO_ROOT/scripts/dotnet-sdk.py" verify || return 1
        else
            print_warning "Installation completed but 'dotnet' command not found in PATH"
            print_info "You may need to start a new terminal session"
        fi

        # Clean up
        rm -f "$install_script"
    else
        print_error ".NET SDK installation failed"
        print_info "Please install manually: https://dotnet.microsoft.com/download"
        rm -f "$install_script"
        return 1
    fi
}

# Set standard deployment constants
choose_architecture() {
    ARCHITECTURE="microservices"
    ENV_FILE=".env"
    COMPOSE_FILE="docker-compose.yml"

    if [ "$NON_INTERACTIVE" = "true" ]; then
        return 0
    fi

    print_header "🏗️  Deployment Architecture"

    echo -e "${GREEN}Standard Deployment${NC}"
    echo "   • Separate containers for API, Web, Database, and Workers"
    echo "   • PostgreSQL or SQL Server database support"
    echo "   • External storage for data persistence"
    echo "   • Built with multi-stage Docker builds for efficiency"
    echo

    print_success "Using standard deployment architecture"
}

# Utility: check if a string is a positive integer
is_positive_int() {
    [[ "$1" =~ ^[0-9]+$ ]] && [ "$1" -ge 0 ]
}

# Normalize a supported boolean to the representation expected by its consumer.
normalize_boolean_value() {
    local variable_name="$1"
    local value="$2"
    local true_value="$3"
    local false_value="$4"
    local normalized_value

    normalized_value=$(printf '%s' "$value" | tr '[:upper:]' '[:lower:]')

    case "$normalized_value" in
        yes|true|1|on)
            NORMALIZED_BOOLEAN_VALUE="$true_value"
            ;;
        no|false|0|off)
            NORMALIZED_BOOLEAN_VALUE="$false_value"
            ;;
        *)
            print_error "Unsupported boolean value '$value' for $variable_name. Use yes/no, true/false, 1/0, or on/off."
            return 1
            ;;
    esac
}

provider_deploy_prompt_default() {
    local variable_name="$1"
    local raw_value
    eval "raw_value=\${${variable_name}:-no}"

    if ! normalize_boolean_value "$variable_name" "$raw_value" "yes" "no" >&2; then
        print_warning "Ignoring malformed persisted $variable_name value; defaulting to no" >&2
        printf '%s' "no"
        return 0
    fi

    printf '%s' "$NORMALIZED_BOOLEAN_VALUE"
}

normalize_provider_deploy_setting() {
    local variable_name="$1"
    local raw_value
    eval "raw_value=\${${variable_name}:-no}"

    if normalize_boolean_value "$variable_name" "$raw_value" "yes" "no"; then
        eval "$variable_name=\$NORMALIZED_BOOLEAN_VALUE"
    else
        print_warning "Ignoring malformed persisted $variable_name value; defaulting to no"
        eval "$variable_name=no"
    fi
}

go2rtc_prompt_default() {
    if ! normalize_boolean_value \
        "DEPLOY_GO2RTC" \
        "${DEPLOY_GO2RTC:-no}" \
        "yes" \
        "no" >&2; then
        print_warning "Ignoring malformed persisted DEPLOY_GO2RTC value; defaulting to no" >&2
        printf '%s' "no"
        return 0
    fi

    printf '%s' "$NORMALIZED_BOOLEAN_VALUE"
}

# Normalize worker settings after loading config and before validation or output.
normalize_worker_configuration() {
    local distributed_is_set=false
    local worker_enable_is_set=false
    local worker_count_is_set=false
    local worker_host_is_set=false
    local force_disable="$SLICER_BUILDS_FORCE_DISABLED"

    [ "${ENABLE_DISTRIBUTED_SLICING+x}" = "x" ] && distributed_is_set=true
    [ "${ENABLE_ORCA_WORKER+x}" = "x" ] && worker_enable_is_set=true
    [ "${ORCA_WORKER_COUNT+x}" = "x" ] && worker_count_is_set=true
    [ "${ORCA_HOST_PORT+x}" = "x" ] && worker_host_is_set=true

    if [[ -n "${DISABLE_SLICER_BUILDS:-}" ]]; then
        if ! normalize_boolean_value "DISABLE_SLICER_BUILDS" "$DISABLE_SLICER_BUILDS" "true" "false"; then
            return 1
        fi
        if [[ "$NORMALIZED_BOOLEAN_VALUE" == "true" ]]; then
            force_disable=true
        fi
    fi

    if [[ "$distributed_is_set" == "true" && -z "$ENABLE_DISTRIBUTED_SLICING" ]]; then
        print_error "ENABLE_DISTRIBUTED_SLICING cannot be empty."
        return 1
    fi
    if ! normalize_boolean_value \
        "ENABLE_DISTRIBUTED_SLICING" \
        "${ENABLE_DISTRIBUTED_SLICING:-false}" \
        "true" \
        "false"; then
        return 1
    fi
    ENABLE_DISTRIBUTED_SLICING="$NORMALIZED_BOOLEAN_VALUE"

    if [[ "$worker_enable_is_set" == "true" ]]; then
        if [[ -z "$ENABLE_ORCA_WORKER" ]]; then
            print_error "ENABLE_ORCA_WORKER cannot be empty."
            return 1
        fi
        if ! normalize_boolean_value "ENABLE_ORCA_WORKER" "$ENABLE_ORCA_WORKER" "yes" "no"; then
            return 1
        fi
        ENABLE_ORCA_WORKER="$NORMALIZED_BOOLEAN_VALUE"
    fi

    if [[ "$worker_count_is_set" == "true" ]]; then
        if [[ -z "$ORCA_WORKER_COUNT" ]] || ! is_positive_int "$ORCA_WORKER_COUNT"; then
            print_error "ORCA_WORKER_COUNT must be a non-negative integer."
            return 1
        fi
    fi

    if [[ "$worker_host_is_set" == "true" ]]; then
        if [[ -z "$ORCA_HOST_PORT" ]] || ! is_positive_int "$ORCA_HOST_PORT" ||
            [[ "$ORCA_HOST_PORT" -lt 1 || "$ORCA_HOST_PORT" -gt 65535 ]]; then
            print_error "ORCA_HOST_PORT must be an integer from 1 through 65535."
            return 1
        fi
    else
        ORCA_HOST_PORT=8081
    fi

    if [[ "$force_disable" == "true" ]]; then
        ENABLE_ORCA_WORKER=no
        ORCA_WORKER_COUNT=0
        ORCA_WORKER_INSTANCE_ID=""
        return 0
    fi

    if [[ "$ENABLE_DISTRIBUTED_SLICING" != "true" ]]; then
        ENABLE_ORCA_WORKER=no
        ORCA_WORKER_COUNT=0
        ORCA_WORKER_INSTANCE_ID=""
        return 0
    fi

    if [[ "$worker_enable_is_set" == "false" && "$worker_count_is_set" == "false" ]]; then
        print_warning "Legacy distributed slicing configuration has no OrcaSlicer worker settings; enabling one worker to preserve the intended slicing service."
        ENABLE_ORCA_WORKER=yes
        ORCA_WORKER_COUNT=1
    elif [[ "$worker_enable_is_set" == "false" ]]; then
        if [[ "$ORCA_WORKER_COUNT" -eq 0 ]]; then
            ENABLE_ORCA_WORKER=no
        else
            ENABLE_ORCA_WORKER=yes
        fi
    elif [[ "$ENABLE_ORCA_WORKER" == "yes" ]]; then
        ORCA_WORKER_COUNT="${ORCA_WORKER_COUNT:-1}"
    else
        ORCA_WORKER_COUNT=0
    fi

    # A stable Worker:InstanceId lets the registry upsert the same worker/service
    # record across redeploys instead of accumulating a duplicate every restart
    # (issue #1528). For a single worker that's this env var, applied via
    # docker-compose.orcaslicer-worker.yml. For count>1 (issue #1847),
    # compose-generator.sh instead renders N distinct orcaslicer-worker-1..N
    # services, each with its own Worker__InstanceId literal baked directly
    # into the compose file, so ORCA_WORKER_INSTANCE_ID stays unused/blank
    # here for the scaled case -- setting it would be misleading since no
    # single env var can identify N different services.
    if [[ "$ENABLE_ORCA_WORKER" == "yes" && "$ORCA_WORKER_COUNT" -eq 1 ]]; then
        ORCA_WORKER_INSTANCE_ID="orcaslicer-worker-1"
    else
        ORCA_WORKER_INSTANCE_ID=""
    fi
}

# Utility: check if TCP port is already in use on host
port_in_use() {
    local port=$1
    # Try lsof first, fallback to netstat / ss
    if command -v lsof >/dev/null 2>&1; then
        lsof -Pi :"$port" -sTCP:LISTEN -t >/dev/null 2>&1 && return 0 || return 1
    elif command -v ss >/dev/null 2>&1; then
        ss -ltn | awk '{print $4}' | grep -E "(:|\.)$port$" >/dev/null 2>&1 && return 0 || return 1
    else
        netstat -an 2>/dev/null | grep -E "LISTEN|TCP" | grep -E "[:\.]$port[[:space:]]" >/dev/null 2>&1 && return 0 || return 1
    fi
}

# Return success when the expected container from the current deployment publishes
# the host port. Redeploy validation runs before those containers are recreated.
container_publishes_host_port() {
    local container_name=$1
    local port=$2

    docker port "$container_name" 2>/dev/null | grep -Eq ":${port}$"
}

# Find next free port starting from given number
find_next_free_port() {
    local start=$1
    local p=$start
    local limit=$((start+200)) # safeguard loop
    while [ $p -le $limit ]; do
        if ! port_in_use "$p"; then
            echo "$p"
            return 0
        fi
        p=$((p+1))
    done
    echo "$start" # fallback
    return 1
}

effective_docker_runtime_architecture() {
    local platform="${DOCKER_DEFAULT_PLATFORM:-}"
    if [ -z "$platform" ]; then
        platform=$(docker info --format '{{.OSType}}/{{.Architecture}}' 2>/dev/null) || return 1
    fi
    [ -n "$platform" ] || return 1

    local architecture="$platform"
    if [[ "$architecture" == */* ]]; then
        architecture="${architecture#*/}"
        architecture="${architecture%%/*}"
    fi
    printf '%s' "$architecture" | tr '[:upper:]' '[:lower:]'
}

validate_obico_ml_image_reference() {
    local image="$1"
    local unsafe_characters="$image"
    local LC_ALL=C

    unsafe_characters="${unsafe_characters//[[:alnum:]._:@+-]/}"
    unsafe_characters="${unsafe_characters//\//}"
    unsafe_characters="${unsafe_characters//\[/}"
    unsafe_characters="${unsafe_characters//\]/}"

    if [[ -z "$image" || -n "$unsafe_characters" ]]; then
        print_error "OBICO_ML_IMAGE must be a single-line Docker image reference without whitespace or shell metacharacters." >&2
        return 1
    fi
}

effective_obico_ml_image() {
    local env_file="${ENV_FILE:-.env}"
    local shell_image="${OBICO_ML_IMAGE:-}"
    local image="${OBICO_ML_IMAGE_DEFAULT:-$shell_image}"
    if [ -n "$shell_image" ] && [ "$shell_image" != "${OBICO_ML_IMAGE_DEFAULT:-}" ]; then
        image="$shell_image"
    elif [ -f "$env_file" ] && grep -q '^OBICO_ML_IMAGE=' "$env_file"; then
        image=$(get_kv_from_file "$env_file" "OBICO_ML_IMAGE")
        if [ -z "$image" ]; then
            image="${OBICO_ML_IMAGE_DEFAULT:-$OBICO_ML_IMAGE}"
        fi
    fi

    case "$image" in
        \"*\") image="${image:1:${#image}-2}" ;;
        \'*\') image="${image:1:${#image}-2}" ;;
    esac

    if [ -n "$image" ] && ! validate_obico_ml_image_reference "$image"; then
        return 1
    fi

    printf '%s' "$image"
}

validate_obico_runtime_platform() {
    [ "${DEPLOY_OBICO_ML:-no}" = "yes" ] || return 0

    local image
    if ! image=$(effective_obico_ml_image); then
        return 1
    fi

    if [ "$image" != "${OBICO_ML_IMAGE_DEFAULT:-}" ]; then
        return 0
    fi

    local require_known="${1:-false}"
    local architecture
    if ! architecture=$(effective_docker_runtime_architecture); then
        if [ "$require_known" = "true" ]; then
            print_error "Cannot determine the effective Docker runtime platform for the bundled Obico ML API."
            print_info "Check Docker connectivity or disable the bundled Obico service with --exclude-obico-ml."
            return 1
        fi
        print_warning "Could not determine the Docker runtime platform; verify the bundled Obico image supports the target before deployment."
        return 0
    fi

    case "$architecture" in
        amd64|x86_64|x64)
            ;;
        *)
            print_error "The pinned bundled Obico ML API image supports AMD64 runtime targets only; detected '$architecture'."
            print_info "Use an AMD64 Docker runtime target (with emulation if needed), configure a compatible image with OBICO_ML_IMAGE, or disable the bundled service with --exclude-obico-ml and configure an external Obico API."
            return 1
            ;;
    esac
}

# Validate configuration & enforce safe constraints (ports, scaling, numeric values)
validate_configuration() {
    print_header "🧪 Validating Configuration"
    validate_http_bind_address || return 1
    validate_obico_runtime_platform || return 1

    : "${ENABLE_DISTRIBUTED_SLICING:=false}"
    : "${ENABLE_ORCA_WORKER:=no}"
    : "${ORCA_WORKER_COUNT:=0}"

    case "${DB_PROVIDER:-}" in
        postgres|sqlserver)
            ;;
        *)
            print_error "Unsupported database provider '${DB_PROVIDER:-unset}'."
            print_info "Docker deployments support PostgreSQL and SQL Server."
            return 1
            ;;
    esac

    # Validate numeric worker counts
    for var in ORCA_WORKER_COUNT; do
        val=${!var:-0}
        if ! is_positive_int "$val"; then
            print_warning "Invalid value '$val' for $var. Resetting to 1."
            eval "$var=1"
        fi
    done

    # If distributed slicing disabled, zero out counts
    if [ "${ENABLE_DISTRIBUTED_SLICING:-false}" != "true" ]; then
        ORCA_WORKER_COUNT=0
    fi

    # Automatic port suggestion helper
    suggest_port_replacement() {
        local var_name=$1
        local current_val=$2
        local description=$3
        local new_port
        new_port=$(find_next_free_port $((current_val+1)))
        if [ "$new_port" != "$current_val" ]; then
            print_warning "$description port $current_val is in use. Suggested free port: $new_port"
            if [ "$NON_INTERACTIVE" = "true" ]; then
                # Auto-accept suggestion in non-interactive mode
                eval "$var_name=$new_port"
                print_info "[non-interactive] $description port remapped $current_val -> $new_port"
            else
                prompt_yes_no "Use suggested port $new_port instead of $current_val?" "yes" USE_REPLACEMENT
                if [ "$USE_REPLACEMENT" = "yes" ]; then
                    eval "$var_name=$new_port"
                    print_success "$description port changed to $new_port"
                else
                    print_warning "Keeping original $description port $current_val (may fail on startup)."
                fi
            fi
        else
            print_warning "$description port $current_val is in use and no alternative found within range."
        fi
    }

    # Port availability checks with optional remapping
    if [ -n "${HTTP_PORT:-}" ] \
        && port_in_use "$HTTP_PORT" \
        && ! { [ "${REDEPLOY:-false}" = "true" ] && container_publishes_host_port "printfarmer-nginx-proxy" "$HTTP_PORT"; }; then
        suggest_port_replacement HTTP_PORT "$HTTP_PORT" "HTTP"
    fi
    if [ -n "${API_PORT:-}" ] \
        && port_in_use "$API_PORT" \
        && ! { [ "${REDEPLOY:-false}" = "true" ] && container_publishes_host_port "printfarmer-api" "$API_PORT"; }; then
        suggest_port_replacement API_PORT "$API_PORT" "API"
    fi

    # Worker port handling
    ORCA_HOST_PORT=${ORCA_HOST_PORT:-8081}
    # Allow remap for workers (we will rely on variable interpolation in compose file)
    if [ "$ENABLE_ORCA_WORKER" = "yes" ] \
        && [ "$ORCA_WORKER_COUNT" -gt 0 ] \
        && port_in_use "$ORCA_HOST_PORT" \
        && ! { [ "${REDEPLOY:-false}" = "true" ] && container_publishes_host_port "printfarmer-orcaslicer-worker-1" "$ORCA_HOST_PORT"; }; then
        suggest_port_replacement ORCA_HOST_PORT "$ORCA_HOST_PORT" "Orca worker"
    fi

    # Logical consistency: worker enabled but count 0 -> adjust to 1
    if [ "$ENABLE_ORCA_WORKER" = "yes" ] && [ "$ORCA_WORKER_COUNT" -eq 0 ]; then
        print_warning "ENABLE_ORCA_WORKER=yes but ORCA_WORKER_COUNT=0. Setting count=1."
        ORCA_WORKER_COUNT=1
    fi


    # If distributed slicing disabled but workers were enabled by mistake
    if [ "$ENABLE_DISTRIBUTED_SLICING" != "true" ] && [ "$ENABLE_ORCA_WORKER" = "yes" ]; then
        print_warning "Workers enabled but distributed slicing disabled. Forcing workers off."
        ENABLE_ORCA_WORKER=no
        ORCA_WORKER_COUNT=0
    fi

    if [ "$NON_INTERACTIVE" = "true" ]; then
        print_info "Effective OrcaSlicer worker configuration: enabled=$ENABLE_ORCA_WORKER, count=$ORCA_WORKER_COUNT"
    fi

    # Recompute the stable worker InstanceId (issue #1528): the adjustments just
    # above can still change ENABLE_ORCA_WORKER/ORCA_WORKER_COUNT after
    # normalize_worker_configuration already set it, so re-derive it here from
    # the final values. Only a single, non-scaled worker gets a stable ID;
    # scaled replicas keep generating a random per-process identity because
    # Docker Compose applies identical environment to every replica.
    if [ "$ENABLE_ORCA_WORKER" = "yes" ] && [ "$ORCA_WORKER_COUNT" -eq 1 ]; then
        ORCA_WORKER_INSTANCE_ID="orcaslicer-worker-1"
    else
        ORCA_WORKER_INSTANCE_ID=""
    fi

    print_success "Validation complete."
}

# Configure database settings
configure_database() {
    # In non-interactive mode, use pre-loaded config if available
    if [ "$NON_INTERACTIVE" = "true" ] && [ -n "${DB_PROVIDER:-}" ]; then
        case "$DB_PROVIDER" in
            postgres|sqlserver)
                ;;
            *)
                print_error "Unsupported database provider '$DB_PROVIDER'."
                print_info "Docker deployments support PostgreSQL and SQL Server."
                return 1
                ;;
        esac

        print_info "Using configured database: $DB_PROVIDER"
        # Derive downstream variables that save_deployment_config references so
        # a stale .deploy-config (missing CONNECTION_STRING / INCLUDE_* flags)
        # does not trip `set -u` in the config heredoc.
        if [ -z "${CONNECTION_STRING:-}" ]; then
            case "$DB_PROVIDER" in
                postgres)
                    CONNECTION_STRING="Host=database;Database=${POSTGRES_DB:-printfarmer};Username=${POSTGRES_USER:-postgres};Pass""word=${POSTGRES_PASSWORD:-}"
                    ;;
                sqlserver)
                    CONNECTION_STRING="Server=sqlserver;Database=${SQLSERVER_DB:-printfarmer};User Id=sa;Pass""word=${SQLSERVER_PASSWORD:-};TrustServerCertificate=True;"
                    ;;
                *)
                    CONNECTION_STRING=""
                    ;;
            esac
        fi
        case "$DB_PROVIDER" in
            postgres)  INCLUDE_POSTGRES="${INCLUDE_POSTGRES:-yes}"  ;;
            sqlserver) INCLUDE_SQLSERVER="${INCLUDE_SQLSERVER:-yes}" ;;
        esac
        return 0
    fi

    print_header "💾 Database Configuration"

    echo -e "${BLUE}Database options:${NC}"
    echo "1. PostgreSQL (recommended) - Included container"
    echo "2. SQL Server - Included container"
    echo "3. External database - Your own database server"
    echo

    # Map DB_PROVIDER to menu choice number for default
    local default_choice="1"
    case "${DB_PROVIDER:-postgres}" in
        postgres) default_choice="1" ;;
        sqlserver) default_choice="2" ;;
        external) default_choice="3" ;;
    esac

    prompt_with_default "Choose database [1=PostgreSQL, 2=SQL Server, 3=External]:" "$default_choice" "DB_CHOICE"

    case "$DB_CHOICE" in
        1|postgres|PostgreSQL)
            DB_PROVIDER="postgres"
            prompt_with_default "PostgreSQL database name:" "${POSTGRES_DB:-printfarmer}" "POSTGRES_DB"
            prompt_with_default "PostgreSQL username:" "${POSTGRES_USER:-postgres}" "POSTGRES_USER"
            # If no password provided yet, generate a secure random password so interactive prompt shows it as the default
            if [ -z "${POSTGRES_PASSWORD:-}" ]; then
                POSTGRES_PASSWORD=$(generate_random_password)
                # Do not overwrite an explicitly provided DB_PASSWORD variable
                DB_PASSWORD=${DB_PASSWORD:-$POSTGRES_PASSWORD}
            fi
            prompt_with_default "PostgreSQL password:" "${POSTGRES_PASSWORD:-postgres}" "POSTGRES_PASSWORD"
            DB_PASSWORD="$POSTGRES_PASSWORD"
            CONNECTION_STRING="Host=database;Database=$POSTGRES_DB;Username=$POSTGRES_USER;Password=$POSTGRES_PASSWORD"
            INCLUDE_POSTGRES="yes"
            ;;
        2|sqlserver|"SQL Server")
            DB_PROVIDER="sqlserver"
            echo
            echo -e "${BLUE}SQL Server Edition:${NC}"
            echo "1. Developer - Free, full-featured (recommended for development/testing)"
            echo "2. Express - Free, limited features (10GB max, production-ready)"
            echo "3. Standard - Commercial license required"
            echo "4. Enterprise - Commercial license required"
            echo
            prompt_with_default "Choose SQL Server edition [1=Developer, 2=Express, 3=Standard, 4=Enterprise]:" "${SQLSERVER_EDITION:-1}" "SQLSERVER_EDITION_CHOICE"

            case "$SQLSERVER_EDITION_CHOICE" in
                1|developer|Developer)
                    SQLSERVER_EDITION="Developer"
                    ;;
                2|express|Express)
                    SQLSERVER_EDITION="Express"
                    ;;
                3|standard|Standard)
                    SQLSERVER_EDITION="Standard"
                    print_warning "Standard edition requires a valid SQL Server license"
                    ;;
                4|enterprise|Enterprise)
                    SQLSERVER_EDITION="Enterprise"
                    print_warning "Enterprise edition requires a valid SQL Server license"
                    ;;
                *)
                    SQLSERVER_EDITION="Developer"
                    print_info "Using Developer edition as default"
                    ;;
            esac

            print_info "Using SQL Server $SQLSERVER_EDITION edition"
            echo
            prompt_with_default "SQL Server database name:" "${SQLSERVER_DB:-printfarmer}" "SQLSERVER_DB"
            # Pre-generate SQL Server SA password if none exists so interactive prompt shows a secure default
            if [ -z "${SQLSERVER_PASSWORD:-}" ]; then
                SQLSERVER_PASSWORD=$(generate_random_password)
                DB_PASSWORD=${DB_PASSWORD:-$SQLSERVER_PASSWORD}
            fi
            prompt_with_default "SQL Server SA password:" "${SQLSERVER_PASSWORD:-YourStrong!Password123}" "SQLSERVER_PASSWORD"
            prompt_with_default "SQL Server host port (1433 is default, use different if port conflict):" "${SQLSERVER_PORT:-1433}" "SQLSERVER_PORT"
            DB_PASSWORD="$SQLSERVER_PASSWORD"
            CONNECTION_STRING="Server=sqlserver;Database=$SQLSERVER_DB;User Id=sa;Password=$SQLSERVER_PASSWORD;TrustServerCertificate=True;"
            INCLUDE_SQLSERVER="yes"
            ;;
        3|external|External)
            prompt_with_default "External database provider [postgres/sqlserver]:" "postgres" "EXT_DB_TYPE"
            prompt_with_default "Database host:" "your-host" "EXT_DB_HOST"
            prompt_with_default "Database name:" "printfarmer" "EXT_DB_NAME"
            prompt_with_default "Database username:" "user" "EXT_DB_USER"
            prompt_with_default "Database password:" "password" "EXT_DB_PASSWORD"

            case "$EXT_DB_TYPE" in
                postgres)
                    CONNECTION_STRING="Host=$EXT_DB_HOST;Database=$EXT_DB_NAME;Username=$EXT_DB_USER;Password=$EXT_DB_PASSWORD"
                    ;;
                sqlserver)
                    CONNECTION_STRING="Server=$EXT_DB_HOST;Database=$EXT_DB_NAME;User Id=$EXT_DB_USER;Password=$EXT_DB_PASSWORD;TrustServerCertificate=True;"
                    ;;
            esac
            DB_PROVIDER="$EXT_DB_TYPE"
            ;;
        *)
            print_warning "Unknown choice, using PostgreSQL as fallback"
            DB_PROVIDER="postgres"
            POSTGRES_DB="printfarmer"
            POSTGRES_USER="postgres"
            POSTGRES_PASSWORD="postgres"
            DB_PASSWORD="postgres"
            CONNECTION_STRING="Host=database;Database=$POSTGRES_DB;Username=$POSTGRES_USER;Password=$POSTGRES_PASSWORD"
            INCLUDE_POSTGRES="yes"
            ;;
    esac
}

validate_deployment_network() {
    case "${NETWORK_MODE:-bridge}" in
        bridge) NETWORK_MODE=bridge ;;
        *)
            print_error "Only bridge networking is supported. Set NETWORK_MODE to bridge in the environment and saved deployment configuration."
            return 1
            ;;
    esac
}

apply_discovery_override() {
    if [ "${CLI_INCLUDE_DISCOVERY:-false}" = "true" ]; then
        INCLUDE_DISCOVERY=true
        ENABLE_DISCOVERY=true
    fi
}

# Configure networking
configure_networking() {
    validate_deployment_network || return 1
    # In non-interactive mode, use pre-loaded config if available
    if [ "$NON_INTERACTIVE" = "true" ] && [ -n "${NETWORK_MODE:-}" ]; then
        print_info "Using configured network mode: $NETWORK_MODE"
        # Derive port variables that save_deployment_config references so a
        # stale .deploy-config (missing HTTP_PORT / HTTPS_PORT / API_PORT)
        # does not trip `set -u` in the config heredoc.
        HTTP_PORT="${HTTP_PORT:-8080}"
        HTTPS_PORT="${HTTPS_PORT:-8443}"
        API_PORT="${API_PORT:-5245}"
        return 0
    fi

    print_header "🌐 Network Configuration"

    # All services run on the docker bridge network for service discovery by hostname
    # Printer discovery uses routed TCP/HTTP probes on the application bridge.
    print_success "All services on bridge network with service discovery"
    NETWORK_MODE="bridge"
    print_info "API will be accessible at http://api:5245 within the docker network"
    print_info "Printer discovery service will scan configured IP ranges for devices"

    echo
    echo -e "${BLUE}Configure external access:${NC}"
    prompt_with_default "HTTP port for web access:" "8080" "HTTP_PORT"

    # Warn about port 80 requiring elevated privileges
    if [ "$HTTP_PORT" = "80" ] && [ "$OS" = "linux" ]; then
        print_warning "Port 80 requires elevated privileges. Docker must be running with proper permissions."
        print_info "If containers fail to start, consider using port 8080 or run with: sudo docker compose ..."
    fi

    prompt_with_default "HTTPS port for secure web access (0 to disable):" "8443" "HTTPS_PORT"

    prompt_with_default "API port (for direct API access):" "5245" "API_PORT"
}

# Adjust connection strings for network mode
adjust_connection_strings_for_network_mode() {
    # Host-mode connection adjustments removed. No-op.
    return 0
}



# Configure distributed slicing and worker settings
# Must run BEFORE configure_external_storage so storage prompts can
# conditionally show model/profile paths when slicing is enabled.
configure_slicing() {
    # In non-interactive mode, use pre-loaded config if available
    if [ "$NON_INTERACTIVE" = "true" ]; then
        print_info "Using configured distributed slicing: ${ENABLE_DISTRIBUTED_SLICING:-false}"
        normalize_worker_configuration
        return $?
    fi

    print_header "🔪 Distributed Slicing Configuration"

    prompt_yes_no "Enable distributed slicing (uses external slicer workers)?" "yes" "ENABLE_DIST_SLICING_CHOICE"
    if [ "$ENABLE_DIST_SLICING_CHOICE" = "yes" ]; then
        ENABLE_DISTRIBUTED_SLICING=true
    else
        ENABLE_DISTRIBUTED_SLICING=false
    fi

    # Worker enablement & scaling (only meaningful if distributed slicing enabled)
    if [ "$ENABLE_DISTRIBUTED_SLICING" = "true" ]; then
        echo
        echo -e "${BLUE}Configure slicer workers. You can enable OrcaSlicer workers and specify replica counts.${NC}"
        # Default to 'no' to avoid accidental enabling when slicer work is paused
        prompt_yes_no "Enable OrcaSlicer worker(s)?" "no" "ENABLE_ORCA_WORKER"
        if [ "$ENABLE_ORCA_WORKER" = "yes" ]; then
            enforce_supported_orcaslicer_release
            print_info "Using repository-supported OrcaSlicer version $ORCASLICER_VERSION"
            prompt_with_default "Number of OrcaSlicer worker replicas:" "1" "ORCA_WORKER_COUNT"
        else
            ORCA_WORKER_COUNT=0
        fi

        # Allow endpoint override (advanced)
        prompt_yes_no "Override default worker service endpoints?" "no" "OVERRIDE_WORKER_ENDPOINTS"
        if [ "$OVERRIDE_WORKER_ENDPOINTS" = "yes" ]; then
            if [ "$ENABLE_ORCA_WORKER" = "yes" ]; then
                prompt_with_default "OrcaSlicer worker endpoint (API reachable URL):" "http://orcaslicer-worker:8080" "ORCA_WORKER_ENDPOINT"
            fi
        fi
    else
        ENABLE_ORCA_WORKER=no
        ORCA_WORKER_COUNT=0
    fi

    normalize_worker_configuration
}

# Configure additional settings
configure_external_storage() {
    # In non-interactive mode, use pre-loaded config if available
    if [ "$NON_INTERACTIVE" = "true" ] && [ -n "${USE_EXTERNAL_STORAGE:-}" ]; then
        print_info "Using configured external storage: $USE_EXTERNAL_STORAGE"

        # Apply defaults for any missing paths when external storage is enabled
        if [ "$USE_EXTERNAL_STORAGE" = "yes" ] || [ "$USE_EXTERNAL_STORAGE" = "true" ]; then
            # G-code storage is always needed (manual uploads, slicer uploads)
            EXTERNAL_GCODE_PATH="${EXTERNAL_GCODE_PATH:-$HOME/.printfarmer/gcode}"
            # Slicer-only storage: models and profiles only when distributed slicing is enabled
            if [ "${ENABLE_DISTRIBUTED_SLICING:-false}" = "true" ]; then
                EXTERNAL_MODELS_PATH="${EXTERNAL_MODELS_PATH:-$HOME/.printfarmer/models}"
                EXTERNAL_PROFILES_PATH="${EXTERNAL_PROFILES_PATH:-$HOME/.printfarmer/slicer-profiles}"
            else
                EXTERNAL_MODELS_PATH=""
                EXTERNAL_PROFILES_PATH=""
            fi
            EXTERNAL_DATAPROTECTION_PATH="${EXTERNAL_DATAPROTECTION_PATH:-$HOME/.printfarmer/dataprotection-keys}"
            EXTERNAL_DATABASE_PATH="${EXTERNAL_DATABASE_PATH:-$HOME/.printfarmer/database}"
            EXTERNAL_PGADMIN_PATH="${EXTERNAL_PGADMIN_PATH:-$HOME/.printfarmer/pgadmin}"

            # Create directories that don't exist
            for dir in "$EXTERNAL_MODELS_PATH" "$EXTERNAL_GCODE_PATH" "$EXTERNAL_PROFILES_PATH" "$EXTERNAL_DATAPROTECTION_PATH" "$EXTERNAL_DATABASE_PATH" "$EXTERNAL_PGADMIN_PATH"; do
                if [ -n "$dir" ] && [ ! -d "$dir" ]; then
                    mkdir -p "$dir" 2>/dev/null && print_success "Created directory: $dir"
                fi
            done
        fi
        return 0
    fi

    print_header "💾 External Storage Configuration (P0 Data Persistence)"

    echo -e "${BLUE}3D Model Storage & G-Code Library${NC}"
    echo "These critical data files should persist independently from container lifecycles."
    echo "They will only be deleted when database files are removed explicitly."
    echo

    # Check if external storage was already configured
    if [ -z "${USE_EXTERNAL_STORAGE:-}" ]; then
        prompt_yes_no "Use external host directories for model uploads and G-code? (Required for data persistence)" "yes" "USE_EXTERNAL_STORAGE"
    else
        if [ "${USE_EXTERNAL_STORAGE}" = "true" ] || [ "${USE_EXTERNAL_STORAGE}" = "yes" ]; then
            USE_EXTERNAL_STORAGE="yes"
        else
            USE_EXTERNAL_STORAGE="no"
        fi
    fi

    if [ "$USE_EXTERNAL_STORAGE" = "yes" ]; then
        print_success "External storage enabled - data will persist on host filesystem"
        echo

        # G-code storage directory (always needed - manual uploads, slicer uploads)
        local default_gcode_path="${EXTERNAL_GCODE_PATH:-$HOME/.printfarmer/gcode}"
        prompt_with_default "Host directory for G-code files:" "$default_gcode_path" "EXTERNAL_GCODE_PATH"

        # Ensure directory exists
        if ! mkdir -p "$EXTERNAL_GCODE_PATH" 2>/dev/null; then
            print_error "Failed to create G-code directory: $EXTERNAL_GCODE_PATH"
            print_info "Please ensure the directory path is writable or change the path above"
            return 1
        fi
        print_success "G-code directory ready: $EXTERNAL_GCODE_PATH"

        # Slicer-only storage: models and profiles only when distributed slicing is enabled
        if [ "${ENABLE_DISTRIBUTED_SLICING:-false}" = "true" ]; then
            # Model storage directory (defaults to user's home directory - no sudo needed)
            local default_models_path="${EXTERNAL_MODELS_PATH:-$HOME/.printfarmer/models}"
            prompt_with_default "Host directory for 3D model storage (all uploaded models):" "$default_models_path" "EXTERNAL_MODELS_PATH"

            # Ensure directory exists
            if ! mkdir -p "$EXTERNAL_MODELS_PATH" 2>/dev/null; then
                print_error "Failed to create models directory: $EXTERNAL_MODELS_PATH"
                print_info "Please ensure the directory path is writable or change the path above"
                return 1
            fi
            print_success "Models directory ready: $EXTERNAL_MODELS_PATH"

            # Slicer profiles directory (defaults to user's home directory, optional)
            local default_profiles_path="${EXTERNAL_PROFILES_PATH:-$HOME/.printfarmer/slicer-profiles}"
            prompt_with_default "Host directory for slicer profiles (optional):" "$default_profiles_path" "EXTERNAL_PROFILES_PATH"

            # Ensure directory exists
            if ! mkdir -p "$EXTERNAL_PROFILES_PATH" 2>/dev/null; then
                print_error "Failed to create slicer profiles directory: $EXTERNAL_PROFILES_PATH"
                print_info "Please ensure the directory path is writable or change the path above"
                return 1
            fi
            print_success "Slicer profiles directory ready: $EXTERNAL_PROFILES_PATH"
        else
            print_info "Distributed slicing disabled - skipping model/profile storage directories"
            EXTERNAL_MODELS_PATH=""
            EXTERNAL_PROFILES_PATH=""
        fi

        # Data Protection keys storage (ASP.NET Core encryption keys - persists across container restarts)
        local default_dataprotection_path="${EXTERNAL_DATAPROTECTION_PATH:-$HOME/.printfarmer/dataprotection-keys}"
        prompt_with_default "Host directory for Data Protection keys (encryption keys):" "$default_dataprotection_path" "EXTERNAL_DATAPROTECTION_PATH"

        # Ensure directory exists
        if ! mkdir -p "$EXTERNAL_DATAPROTECTION_PATH" 2>/dev/null; then
            print_error "Failed to create Data Protection keys directory: $EXTERNAL_DATAPROTECTION_PATH"
            print_info "Please ensure the directory path is writable or change the path above"
            return 1
        fi
        print_success "Data Protection keys directory ready: $EXTERNAL_DATAPROTECTION_PATH"

        # Database storage directory (PostgreSQL/SQL Server)
        local default_database_path="${EXTERNAL_DATABASE_PATH:-$HOME/.printfarmer/database}"
        prompt_with_default "Host directory for database storage (PostgreSQL/SQL Server):" "$default_database_path" "EXTERNAL_DATABASE_PATH"

        # Ensure directory exists
        if ! mkdir -p "$EXTERNAL_DATABASE_PATH" 2>/dev/null; then
            print_error "Failed to create database directory: $EXTERNAL_DATABASE_PATH"
            print_info "Please ensure the directory path is writable or change the path above"
            return 1
        fi
        print_success "Database directory ready: $EXTERNAL_DATABASE_PATH"

        # pgAdmin storage directory (pgAdmin configuration and sessions)
        local default_pgadmin_path="${EXTERNAL_PGADMIN_PATH:-$HOME/.printfarmer/pgadmin}"
        prompt_with_default "Host directory for pgAdmin data (configuration and sessions):" "$default_pgadmin_path" "EXTERNAL_PGADMIN_PATH"

        # Ensure directory exists
        if ! mkdir -p "$EXTERNAL_PGADMIN_PATH" 2>/dev/null; then
            print_error "Failed to create pgAdmin directory: $EXTERNAL_PGADMIN_PATH"
            print_info "Please ensure the directory path is writable or change the path above"
            return 1
        fi
        print_success "pgAdmin directory ready: $EXTERNAL_PGADMIN_PATH"

        print_success "External storage directories configured:"
        [ -n "$EXTERNAL_MODELS_PATH" ] && echo "  • Models:       $EXTERNAL_MODELS_PATH"
        [ -n "$EXTERNAL_GCODE_PATH" ] && echo "  • G-code:       $EXTERNAL_GCODE_PATH"
        [ -n "$EXTERNAL_PROFILES_PATH" ] && echo "  • Profiles:     $EXTERNAL_PROFILES_PATH"
        echo "  • Keys:         $EXTERNAL_DATAPROTECTION_PATH (Encryption keys)"
        echo "  • Database:     $EXTERNAL_DATABASE_PATH (PostgreSQL/SQL Server)"
        echo "  • pgAdmin:      $EXTERNAL_PGADMIN_PATH (pgAdmin configuration)"
        echo
        print_info "⚠️  Data Persistence Guarantee:"
        echo "  • Data survives container recreation (docker-compose down/up)"
        echo "  • Data survives image rebuild"
        echo "  • Data only deleted if you explicitly remove these directories"

    else
        print_warning "Docker-managed volumes will be used - data may be lost if volumes are removed"
        print_warning "⚠️  WARNING: Uploaded models and G-code will NOT persist across container recreation"
        print_warning "To preserve user data, use external storage (answer 'yes' on next deployment)"
        print_info "For development/testing only: Recommended to use external storage for any persistent deployment"
        USE_EXTERNAL_STORAGE="no"
        EXTERNAL_MODELS_PATH=""
        EXTERNAL_GCODE_PATH=""
        EXTERNAL_PROFILES_PATH=""
        EXTERNAL_APP_DATA_PATH=""
        EXTERNAL_DATABASE_PATH=""
        EXTERNAL_DATAPROTECTION_PATH=""
        EXTERNAL_PGADMIN_PATH=""
    fi
}

configure_additional() {
    # In non-interactive mode, use pre-loaded config if available
    if [ "$NON_INTERACTIVE" = "true" ] && [ -n "${ENVIRONMENT:-}" ]; then
        print_info "Using configured environment: $ENVIRONMENT"
        if [ -n "${CLI_INCLUDE_MONITORING:-}" ]; then
            # --include-monitoring or --exclude-monitoring was explicitly passed;
            # CLI_INCLUDE_MONITORING is only ever set (to "true" or "false") in
            # that case, so honor it as-is rather than re-defaulting it.
            INCLUDE_MONITORING="$CLI_INCLUDE_MONITORING"
            if [ "$INCLUDE_MONITORING" = "true" ]; then
                print_info "Monitoring stack enabled via CLI flag"
            else
                print_info "Monitoring stack disabled via CLI flag"
            fi
        else
            # Mirror the interactive path's monitoring/telemetry-enabled-by-default
            # posture so INCLUDE_MONITORING is always assigned before later
            # references (e.g. generate_deployment_config) expand it under `set -u`.
            INCLUDE_MONITORING=${INCLUDE_MONITORING:-true}
        fi
        if [ -n "${CLI_INCLUDE_TELEMETRY:-}" ]; then
            INCLUDE_TELEMETRY="$CLI_INCLUDE_TELEMETRY"
            if [ "$INCLUDE_TELEMETRY" = "true" ]; then
                print_info "Telemetry/observability enabled via CLI flag"
            else
                print_info "Telemetry/observability disabled via CLI flag"
            fi
        else
            INCLUDE_TELEMETRY=${INCLUDE_TELEMETRY:-true}
        fi
        if [ "${CLI_INCLUDE_SECURITY:-false}" = "true" ]; then
            INCLUDE_SECURITY=true
            print_info "Security configurations enabled via CLI flag"
        else
            INCLUDE_SECURITY=${INCLUDE_SECURITY:-false}
        fi
        if [ "${CLI_INCLUDE_REGISTRY:-false}" = "true" ]; then
            INCLUDE_REGISTRY=true
            print_info "Local Docker registry enabled via CLI flag"
        else
            INCLUDE_REGISTRY=${INCLUDE_REGISTRY:-false}
        fi
        if [ "${CLI_INCLUDE_DISCOVERY:-false}" = "true" ]; then
            INCLUDE_DISCOVERY=true
            ENABLE_DISCOVERY=true
            ALLOW_LOCAL_NETWORK=true
            print_info "Network printer discovery enabled via CLI flag"
        else
            # Optional discovery was not requested via --include-discovery. Give these
            # variables safe defaults here so downstream config persistence
            # (save_deployment_config) and env-file generation can reference them
            # under `set -u` without aborting with an unbound-variable error.
            INCLUDE_DISCOVERY=${INCLUDE_DISCOVERY:-false}
            ENABLE_DISCOVERY=${ENABLE_DISCOVERY:-false}
            ALLOW_LOCAL_NETWORK=${ALLOW_LOCAL_NETWORK:-false}
        fi
        NETWORK_RANGES=${NETWORK_RANGES:-}

        normalize_provider_deploy_setting DEPLOY_OBICO_ML
        normalize_provider_deploy_setting DEPLOY_PRINTGUARD
        if [ -n "${CLI_DEPLOY_OBICO_ML:-}" ]; then
            DEPLOY_OBICO_ML="$CLI_DEPLOY_OBICO_ML"
            print_info "Obico ML service selection set via CLI flag"
        fi
        if [ -n "${CLI_DEPLOY_PRINTGUARD:-}" ]; then
            DEPLOY_PRINTGUARD="$CLI_DEPLOY_PRINTGUARD"
            print_info "PrintGuard service selection set via CLI flag"
        fi

        # ENABLE_SWAGGER/ENABLE_DETAILED_LOGGING are only assigned by the
        # interactive Development/Production branch below. Mirror that same
        # environment-based default here so the non-interactive path never
        # leaves them unset before save_deployment_config and env-file
        # generation expand them under `set -u`.
        if [ "$ENVIRONMENT" = "Development" ]; then
            ENABLE_SWAGGER=${ENABLE_SWAGGER:-true}
            ENABLE_DETAILED_LOGGING=${ENABLE_DETAILED_LOGGING:-true}
        else
            ENABLE_SWAGGER=${ENABLE_SWAGGER:-false}
            ENABLE_DETAILED_LOGGING=${ENABLE_DETAILED_LOGGING:-false}
        fi
        DEVMODE_BYPASS_AUTH=${DEVMODE_BYPASS_AUTH:-false}

        return 0
    fi

    print_header "⚙️  Additional Configuration"

    # Initialize monitoring/observability variables with defaults if not already set
    # Monitoring and telemetry are NOW ENABLED BY DEFAULT for production observability
    INCLUDE_MONITORING=${INCLUDE_MONITORING:-true}
    INCLUDE_TELEMETRY=${INCLUDE_TELEMETRY:-true}
    INCLUDE_SECURITY=${INCLUDE_SECURITY:-false}
    INCLUDE_REGISTRY=${INCLUDE_REGISTRY:-false}
    ENABLE_ELASTIC_STACK=${ENABLE_ELASTIC_STACK:-}
    local elastic_stack_from_env=""
    if [ -n "$ENABLE_ELASTIC_STACK" ]; then
        elastic_stack_from_env="true"
    fi

    prompt_with_default "Environment [Development/Production]:" "Development" "ENVIRONMENT"

    if [ "$ENVIRONMENT" = "Development" ]; then
        ENABLE_SWAGGER="true"
        ENABLE_DETAILED_LOGGING="true"
        print_info "Development mode: Swagger UI and detailed logging enabled"

        # Ask about DevMode auth bypass for easier debugging
        echo
        echo -e "${YELLOW}Developer Security Option:${NC}"
        echo "DevMode Auth Bypass allows GET requests to skip authentication for easier debugging."
        echo "This should NEVER be enabled in production - it bypasses security for read operations."
        prompt_yes_no "Enable DevMode Auth Bypass (GET requests skip auth)?" "yes" "DEVMODE_BYPASS_AUTH_CHOICE"
        if [ "$DEVMODE_BYPASS_AUTH_CHOICE" = "yes" ]; then
            DEVMODE_BYPASS_AUTH="true"
            print_warning "⚠️  DevMode Auth Bypass ENABLED - GET requests will skip authentication"
        else
            DEVMODE_BYPASS_AUTH="false"
        fi
    else
        ENABLE_SWAGGER="false"
        ENABLE_DETAILED_LOGGING="false"
        DEVMODE_BYPASS_AUTH="false"
        print_info "Production mode: Swagger UI, detailed logging, and auth bypass disabled"
    fi

    echo
    echo -e "${BLUE}Observability & Monitoring Configuration${NC}"
    echo "PrintFarmer supports optional monitoring and telemetry stacks for production deployments."

    # Only offer monitoring/telemetry prompts if not already set by CLI flags
    if [ "${CLI_INCLUDE_MONITORING:-false}" = "false" ]; then
        # If INCLUDE_MONITORING was previously set (e.g., from env/.env), use it to seed the interactive choice
        if [ -z "${INCLUDE_MONITORING_CHOICE:-}" ] && [ -n "${INCLUDE_MONITORING:-}" ]; then
            if [[ "${INCLUDE_MONITORING}" =~ ^(true|yes|1)$ ]]; then
                INCLUDE_MONITORING_CHOICE="yes"
            else
                INCLUDE_MONITORING_CHOICE="no"
            fi
        fi
        prompt_yes_no "Enable monitoring stack (Prometheus, Grafana)?" "no" "INCLUDE_MONITORING_CHOICE"
        if [ "$INCLUDE_MONITORING_CHOICE" = "yes" ]; then
            INCLUDE_MONITORING="true"
        else
            INCLUDE_MONITORING="false"
        fi
    else
        print_info "Monitoring stack enabled via CLI flag"
        INCLUDE_MONITORING="true"
    fi

    if [ "$INCLUDE_MONITORING" = "true" ]; then
        local system_arch
        system_arch=$(uname -m 2>/dev/null || echo "unknown")
        local elastic_supported="true"
        case "$system_arch" in
            arm*|aarch64)
                elastic_supported="false"
                ;;
        esac

        local normalized_elastic=""
        if [ -n "$ENABLE_ELASTIC_STACK" ]; then
            normalized_elastic=$(printf '%s' "$ENABLE_ELASTIC_STACK" | tr '[:upper:]' '[:lower:]')
        fi

        if [ "$elastic_supported" != "true" ]; then
            if [[ "$normalized_elastic" =~ ^(true|yes|1)$ ]]; then
                print_warning "Elastic Stack is not supported on architecture $system_arch; ignoring ENABLE_ELASTIC_STACK request"
            fi
            ENABLE_ELASTIC_STACK="false"
            print_info "Elastic Stack not available on architecture $system_arch; monitoring will include Prometheus and Grafana only"
        else
            if [[ "$normalized_elastic" =~ ^(true|yes|1)$ ]]; then
                ENABLE_ELASTIC_STACK="true"
                print_info "Elastic Stack enabled via ENABLE_ELASTIC_STACK environment configuration"
            elif [[ "$normalized_elastic" =~ ^(false|no|0)$ ]]; then
                ENABLE_ELASTIC_STACK="false"
                if [ "$elastic_stack_from_env" = "true" ]; then
                    print_info "Elastic Stack disabled via ENABLE_ELASTIC_STACK environment configuration"
                fi
            elif [ "$NON_INTERACTIVE" = "true" ] || [ "${CLI_INCLUDE_MONITORING:-false}" = "true" ]; then
                ENABLE_ELASTIC_STACK="false"
            else
                echo
                echo -e "${BLUE}Monitoring Stack Options${NC}"
                echo "  1. Prometheus + Grafana (lightweight, recommended)"
                echo "  2. Prometheus + Grafana + Elastic Stack (adds Elasticsearch, Logstash, Kibana)"
                # Seed monitoring stack mode from an existing value if present so the prompt shows the previous selection
                if [ -z "${MONITORING_STACK_MODE:-}" ] && [ -n "${MONITORING_STACK_MODE:-}" ]; then
                    : # nothing to do (placeholder)
                fi
                if [ -n "${MONITORING_STACK_MODE:-}" ]; then
                    default_monitoring_mode="${MONITORING_STACK_MODE}"
                else
                    default_monitoring_mode="1"
                fi
                prompt_with_default "Select monitoring stack option [1-2]:" "$default_monitoring_mode" "MONITORING_STACK_MODE"
                case "$MONITORING_STACK_MODE" in
                    2|elastic|Elastic)
                        ENABLE_ELASTIC_STACK="true"
                        ;;
                    *)
                        ENABLE_ELASTIC_STACK="false"
                        ;;
                esac
            fi
        fi
    else
        ENABLE_ELASTIC_STACK="false"
    fi

    if [ "${CLI_INCLUDE_TELEMETRY:-false}" = "false" ]; then
        # Seed telemetry prompt from existing INCLUDE_TELEMETRY value if present
        if [ -z "${INCLUDE_TELEMETRY_CHOICE:-}" ] && [ -n "${INCLUDE_TELEMETRY:-}" ]; then
            if [[ "${INCLUDE_TELEMETRY}" =~ ^(true|yes|1)$ ]]; then
                INCLUDE_TELEMETRY_CHOICE="yes"
            else
                INCLUDE_TELEMETRY_CHOICE="no"
            fi
        fi
        prompt_yes_no "Enable telemetry/observability (OpenTelemetry)?" "no" "INCLUDE_TELEMETRY_CHOICE"
        if [ "$INCLUDE_TELEMETRY_CHOICE" = "yes" ]; then
            INCLUDE_TELEMETRY="true"
        fi
    else
        print_info "Telemetry/observability enabled via CLI flag"
        INCLUDE_TELEMETRY="true"
    fi

    # Persist selection early so re-running the interactive flow picks up previous choices
    persist_env_key() {
        local key="$1"; local val="$2"
        [ -n "$ENV_FILE" ] || return 0
        # Ensure file exists
        touch "$ENV_FILE"
        # If key exists, replace; otherwise append
        if grep -qE "^${key}=" "$ENV_FILE"; then
            # Use awk to reliably replace the first occurrence
            awk -v k="$key" -v v="$val" 'BEGIN{FS=OFS="="} $1==k {$2=v; print; next} {print}' "$ENV_FILE" > "${ENV_FILE}.tmp" && mv "${ENV_FILE}.tmp" "$ENV_FILE"
        else
            echo "${key}=${val}" >> "$ENV_FILE"
        fi
    }

    # Save monitoring/telemetry choices so the next interactive run uses them as defaults
    if [ -n "${INCLUDE_MONITORING:-}" ]; then
        persist_env_key "INCLUDE_MONITORING" "${INCLUDE_MONITORING}"
    fi
    if [ -n "${INCLUDE_TELEMETRY:-}" ]; then
        persist_env_key "INCLUDE_TELEMETRY" "${INCLUDE_TELEMETRY}"
    fi
    if [ -n "${MONITORING_STACK_MODE:-}" ]; then
        persist_env_key "MONITORING_STACK_MODE" "${MONITORING_STACK_MODE}"
    fi
    if [ -n "${INCLUDE_SECURITY:-}" ]; then
        persist_env_key "INCLUDE_SECURITY" "${INCLUDE_SECURITY}"
    fi
    if [ -n "${INCLUDE_REGISTRY:-}" ]; then
        persist_env_key "INCLUDE_REGISTRY" "${INCLUDE_REGISTRY}"
    fi
    if [ -n "${INCLUDE_DISCOVERY:-}" ]; then
        persist_env_key "INCLUDE_DISCOVERY" "${INCLUDE_DISCOVERY}"
    fi

    if [ "${CLI_INCLUDE_SECURITY:-false}" = "false" ]; then
        prompt_yes_no "Enable security configurations (enhanced security headers, HTTPS)?" "no" "INCLUDE_SECURITY_CHOICE"
        if [ "$INCLUDE_SECURITY_CHOICE" = "yes" ]; then
            INCLUDE_SECURITY="true"
        fi
    else
        print_info "Security configurations enabled via CLI flag"
        INCLUDE_SECURITY="true"
    fi

    if [ "${CLI_INCLUDE_REGISTRY:-false}" = "false" ]; then
        prompt_yes_no "Enable local Docker registry (for development/air-gapped deployments)?" "no" "INCLUDE_REGISTRY_CHOICE"
        if [ "$INCLUDE_REGISTRY_CHOICE" = "yes" ]; then
            INCLUDE_REGISTRY="true"
        fi
    else
        print_info "Local Docker registry enabled via CLI flag"
        INCLUDE_REGISTRY="true"
    fi

    if [ "${CLI_INCLUDE_DISCOVERY:-false}" = "false" ]; then
        echo -e "${BLUE}Network Discovery Configuration${NC}"
        echo "Network discovery allows PrintFarmer to find 3D printers on your network."
        echo

        if [ "$OS" = "macos" ] && [ "$ARCHITECTURE" = "docker" ]; then
            print_warning "macOS Docker has limited network access. Discovery may not work for all WiFi-connected printers."
        fi

        # Use previously configured value as default if available
        local default_discovery="no"
        if [ "${ENABLE_DISCOVERY:-}" = "true" ]; then
            default_discovery="yes"
        fi

        prompt_yes_no "Enable network printer discovery?" "$default_discovery" "INCLUDE_DISCOVERY_CHOICE"

        if [ "$INCLUDE_DISCOVERY_CHOICE" = "yes" ]; then
            INCLUDE_DISCOVERY="true"
            ALLOW_LOCAL_NETWORK="true"

            echo
            echo -e "${BLUE}Configure IP address ranges to scan for printers:${NC}"
            echo "Common ranges:"
            echo "  • 192.168.0.0/16 (Most home networks: 192.168.x.x)"
            echo "  • 10.0.0.0/8 (Corporate networks: 10.x.x.x)"
            echo "  • 172.16.0.0/12 (Docker networks: 172.16.x.x-172.31.x.x)"
            echo

            prompt_with_default "Network ranges to scan (comma-separated):" "192.168.0.0/16,10.0.0.0/8" "NETWORK_RANGES"
        else
            INCLUDE_DISCOVERY="false"
            ALLOW_LOCAL_NETWORK="false"
            NETWORK_RANGES=""
        fi
    else
        print_info "Network printer discovery enabled via CLI flag"
        INCLUDE_DISCOVERY="true"
        ALLOW_LOCAL_NETWORK="true"
    fi

    # Map INCLUDE_DISCOVERY to ENABLE_DISCOVERY for downstream use
    if [ "$INCLUDE_DISCOVERY" = "true" ]; then
        ENABLE_DISCOVERY="true"
    else
        ENABLE_DISCOVERY="false"
    fi


    if [ "${NON_INTERACTIVE:-false}" = "true" ] && [ -n "${ENABLE_SPOOLMAN:-}" ]; then
        # Non-interactive: preserve pre-loaded Spoolman config from .deploy-config/env
        # (mirrors configure_database / configure_networking short-circuit behavior)
        DEPLOY_SPOOLMAN_CONTAINER="${DEPLOY_SPOOLMAN_CONTAINER:-no}"
        SPOOLMAN_BASE_URL="${SPOOLMAN_BASE_URL:-}"
        SPOOLMAN_PORT="${SPOOLMAN_PORT:-7912}"
        SPOOLMAN_IMAGE="${SPOOLMAN_IMAGE:-ghcr.io/olyforge3d/spoolman:latest}"
        print_info "Spoolman integration: ENABLE_SPOOLMAN=$ENABLE_SPOOLMAN, BASE_URL=${SPOOLMAN_BASE_URL:-<none>}"
    else
        echo
        echo -e "${BLUE}Spoolman Integration${NC}"
        echo "Spoolman provides centralized filament spool tracking."
        echo "  1) Deploy Spoolman as a container alongside PrintFarmer"
        echo "  2) Use an existing Spoolman instance (enter URL)"
        echo "  3) Skip (you can configure later in the UI)"
        prompt_with_default "Choose an option [1/2/3]:" "3" "SPOOLMAN_OPTION"
        DEPLOY_SPOOLMAN_CONTAINER=no
        case "$SPOOLMAN_OPTION" in
            1)
                ENABLE_SPOOLMAN=yes
                DEPLOY_SPOOLMAN_CONTAINER=yes
                prompt_with_default "Host port for Spoolman web UI:" "7912" "SPOOLMAN_PORT"
                SPOOLMAN_BASE_URL="http://spoolman:8000"
                prompt_with_default "Spoolman container image:" "ghcr.io/olyforge3d/spoolman:latest" "SPOOLMAN_IMAGE"
                ;;
            2)
                ENABLE_SPOOLMAN=yes
                prompt_with_default "Spoolman base URL (protocol + host[:port], no trailing slash):" "http://spoolman:7912" "SPOOLMAN_BASE_URL"
                # Derive port from URL
                _tmp=${SPOOLMAN_BASE_URL#*://}
                _hostport=${_tmp%%/*}
                if [[ "$_hostport" == *:* ]]; then
                    SPOOLMAN_PORT=${_hostport##*:}
                else
                    if [[ $SPOOLMAN_BASE_URL == https://* ]]; then SPOOLMAN_PORT=443; else SPOOLMAN_PORT=80; fi
                fi
                ;;
            *)
                ENABLE_SPOOLMAN=no
                SPOOLMAN_BASE_URL=""
                SPOOLMAN_PORT=""
                ;;
        esac
    fi

    # go2rtc RTSP-to-WebRTC bridge
    echo
    echo -e "${BLUE}go2rtc Camera Streaming${NC}"
    echo "go2rtc provides RTSP-to-WebRTC bridging for low-latency camera streams."
    if [ "${CLI_INCLUDE_GO2RTC:-}" = "true" ]; then
        print_info "go2rtc enabled via CLI flag"
        DEPLOY_GO2RTC=yes
    else
        local default_go2rtc
        default_go2rtc=$(go2rtc_prompt_default) || return 1
        prompt_yes_no "Deploy go2rtc sidecar for camera streaming?" "$default_go2rtc" "DEPLOY_GO2RTC_ANSWER"
        if [ "$DEPLOY_GO2RTC_ANSWER" = "yes" ]; then
            DEPLOY_GO2RTC=yes
        else
            DEPLOY_GO2RTC=no
        fi
    fi

    # Advisory print-failure analysis providers are independent and disabled
    # unless selected. CLI choices take precedence over persisted defaults.
    local provider_default
    if [ -n "${CLI_DEPLOY_OBICO_ML:-}" ]; then
        DEPLOY_OBICO_ML="$CLI_DEPLOY_OBICO_ML"
        print_info "Obico ML service selection set via CLI flag"
    else
        provider_default=$(provider_deploy_prompt_default DEPLOY_OBICO_ML) || return 1
        prompt_yes_no "Deploy Obico ML service for advisory print-failure analysis?" "$provider_default" "DEPLOY_OBICO_ML_ANSWER"
        DEPLOY_OBICO_ML="$DEPLOY_OBICO_ML_ANSWER"
    fi
    if [ -n "${CLI_DEPLOY_PRINTGUARD:-}" ]; then
        DEPLOY_PRINTGUARD="$CLI_DEPLOY_PRINTGUARD"
        print_info "PrintGuard service selection set via CLI flag"
    else
        provider_default=$(provider_deploy_prompt_default DEPLOY_PRINTGUARD) || return 1
        prompt_yes_no "Deploy PrintGuard for advisory print-failure analysis?" "$provider_default" "DEPLOY_PRINTGUARD_ANSWER"
        DEPLOY_PRINTGUARD="$DEPLOY_PRINTGUARD_ANSWER"
    fi
}

# Export the shared credential used only for printer-discovery event ingestion.
export_discovery_service_key() {
    if [ "$ARCHITECTURE" != "microservices" ]; then
        return 0
    fi

    if [ -z "${DISCOVERY_SHARED_API_KEY:-}" ]; then
        DISCOVERY_SHARED_API_KEY=$(generate_slicer_api_key)
        print_info "Generated a discovery service authentication key"
    else
        print_info "Reusing the existing discovery service authentication key"
    fi

    cat >> "$ENV_FILE" << EOF

# Printer discovery service-to-service authentication
DISCOVERY_SHARED_API_KEY=$DISCOVERY_SHARED_API_KEY
EOF
}

# Generate the main environment file for docker deployment
generate_env_file() {
    print_header "📝 Generating Configuration"

    # Set default env file if not already set
    ENV_FILE="${ENV_FILE:-.env}"
    validate_http_bind_address || return 1

    # Resolve this before reading or truncating ENV_FILE so redeploys retain the key.
    resolve_deployment_shared_keys || return 1
    resolve_webauthn_configuration || return 1

    local obico_enabled obico_api_url printguard_enabled printguard_api_url
    local obico_ml_image
    local printguard_api_token printguard_request_timeout_seconds printguard_capture_timeout_seconds
    local printguard_cpu_limit printguard_memory_limit printguard_cpu_request printguard_memory_request
    if ! obico_ml_image=$(effective_obico_ml_image); then
        return 1
    fi

    if [ "$obico_ml_image" = "${OBICO_ML_IMAGE_DEFAULT:-}" ]; then
        obico_ml_image=""
    fi
    if [ "${PFARM__Obico__Enabled+x}" = "x" ]; then
        obico_enabled="$PFARM__Obico__Enabled"
    else
        obico_enabled=$([ "${DEPLOY_OBICO_ML:-no}" = "yes" ] && printf true || printf false)
    fi
    if [ "${PFARM__Obico__ObicoApiUrl+x}" = "x" ]; then
        obico_api_url="$PFARM__Obico__ObicoApiUrl"
    elif [ -f "$ENV_FILE" ] && grep -q '^PFARM__Obico__ObicoApiUrl=' "$ENV_FILE"; then
        obico_api_url=$(get_kv_from_file "$ENV_FILE" "PFARM__Obico__ObicoApiUrl")
        if [ -z "$obico_api_url" ] && [ "${DEPLOY_OBICO_ML:-no}" = "yes" ]; then
            obico_api_url="http://obico-ml-api:3333"
        fi
    elif [ "${DEPLOY_OBICO_ML:-no}" = "yes" ]; then
        obico_api_url="http://obico-ml-api:3333"
    else
        obico_api_url=""
    fi
    if [ "${PFARM__PrintGuardShadow__Enabled+x}" = "x" ]; then
        printguard_enabled="$PFARM__PrintGuardShadow__Enabled"
    else
        printguard_enabled=$([ "${DEPLOY_PRINTGUARD:-no}" = "yes" ] && printf true || printf false)
    fi
    if [ "${PFARM__PrintGuardShadow__ApiUrl+x}" = "x" ]; then
        printguard_api_url="$PFARM__PrintGuardShadow__ApiUrl"
    elif [ -f "$ENV_FILE" ] && grep -q '^PFARM__PrintGuardShadow__ApiUrl=' "$ENV_FILE"; then
        printguard_api_url=$(get_kv_from_file "$ENV_FILE" "PFARM__PrintGuardShadow__ApiUrl")
        if [ -z "$printguard_api_url" ] && [ "${DEPLOY_PRINTGUARD:-no}" = "yes" ]; then
            printguard_api_url="http://printguard:8000"
        fi
    elif [ "${DEPLOY_PRINTGUARD:-no}" = "yes" ]; then
        printguard_api_url="http://printguard:8000"
    else
        printguard_api_url=""
    fi
    if [ "${PFARM__PrintGuardShadow__ApiToken+x}" = "x" ]; then
        printguard_api_token="$PFARM__PrintGuardShadow__ApiToken"
    elif [ -f "$ENV_FILE" ] && grep -q '^PFARM__PrintGuardShadow__ApiToken=' "$ENV_FILE"; then
        printguard_api_token=$(get_kv_from_file "$ENV_FILE" "PFARM__PrintGuardShadow__ApiToken")
    else
        printguard_api_token=""
    fi
    if [ "${PFARM__PrintGuardShadow__RequestTimeoutSeconds+x}" = "x" ]; then
        printguard_request_timeout_seconds="$PFARM__PrintGuardShadow__RequestTimeoutSeconds"
    elif [ -f "$ENV_FILE" ] && grep -q '^PFARM__PrintGuardShadow__RequestTimeoutSeconds=' "$ENV_FILE"; then
        printguard_request_timeout_seconds=$(get_kv_from_file "$ENV_FILE" "PFARM__PrintGuardShadow__RequestTimeoutSeconds")
    else
        printguard_request_timeout_seconds="5"
    fi
    if [ "${PFARM__PrintGuardShadow__CaptureTimeoutSeconds+x}" = "x" ]; then
        printguard_capture_timeout_seconds="$PFARM__PrintGuardShadow__CaptureTimeoutSeconds"
    elif [ -f "$ENV_FILE" ] && grep -q '^PFARM__PrintGuardShadow__CaptureTimeoutSeconds=' "$ENV_FILE"; then
        printguard_capture_timeout_seconds=$(get_kv_from_file "$ENV_FILE" "PFARM__PrintGuardShadow__CaptureTimeoutSeconds")
    else
        printguard_capture_timeout_seconds="5"
    fi
    if [ "${PRINTGUARD_CPU_LIMIT+x}" = "x" ]; then
        printguard_cpu_limit="$PRINTGUARD_CPU_LIMIT"
    elif [ -f "$ENV_FILE" ] && grep -q '^PRINTGUARD_CPU_LIMIT=' "$ENV_FILE"; then
        printguard_cpu_limit=$(get_kv_from_file "$ENV_FILE" "PRINTGUARD_CPU_LIMIT")
    else
        printguard_cpu_limit="2.0"
    fi
    if [ "${PRINTGUARD_MEMORY_LIMIT+x}" = "x" ]; then
        printguard_memory_limit="$PRINTGUARD_MEMORY_LIMIT"
    elif [ -f "$ENV_FILE" ] && grep -q '^PRINTGUARD_MEMORY_LIMIT=' "$ENV_FILE"; then
        printguard_memory_limit=$(get_kv_from_file "$ENV_FILE" "PRINTGUARD_MEMORY_LIMIT")
    else
        printguard_memory_limit="2gb"
    fi
    if [ "${PRINTGUARD_CPU_REQUEST+x}" = "x" ]; then
        printguard_cpu_request="$PRINTGUARD_CPU_REQUEST"
    elif [ -f "$ENV_FILE" ] && grep -q '^PRINTGUARD_CPU_REQUEST=' "$ENV_FILE"; then
        printguard_cpu_request=$(get_kv_from_file "$ENV_FILE" "PRINTGUARD_CPU_REQUEST")
    else
        printguard_cpu_request="0.5"
    fi
    if [ "${PRINTGUARD_MEMORY_REQUEST+x}" = "x" ]; then
        printguard_memory_request="$PRINTGUARD_MEMORY_REQUEST"
    elif [ -f "$ENV_FILE" ] && grep -q '^PRINTGUARD_MEMORY_REQUEST=' "$ENV_FILE"; then
        printguard_memory_request=$(get_kv_from_file "$ENV_FILE" "PRINTGUARD_MEMORY_REQUEST")
    else
        printguard_memory_request="512m"
    fi

    # Preserve existing secrets before overwriting .env file
    # This ensures JWT key and other secrets persist across redeploys
    # Check both .env and .deploy-config (config takes precedence as source of truth)
    if [ -z "${Jwt__Key:-}" ]; then
        # Try .deploy-config first (canonical source)
        if [ -f "$CONFIG_FILE" ]; then
            local config_jwt_key
            config_jwt_key=$(get_kv_from_file "$CONFIG_FILE" "Jwt__Key" || true)
            if [ -n "$config_jwt_key" ]; then
                Jwt__Key="$config_jwt_key"
            fi
        fi
        # Fallback to .env if not in config
        if [ -z "${Jwt__Key:-}" ] && [ -f "$ENV_FILE" ]; then
            local env_jwt_key
            env_jwt_key=$(get_kv_from_file "$ENV_FILE" "Jwt__Key" || true)
            if [ -n "$env_jwt_key" ]; then
                Jwt__Key="$env_jwt_key"
            fi
        fi
    fi

    print_info "Creating environment file: $ENV_FILE"

    # Generate dynamic CORS origins based on configured ports
    CORS_ORIGINS="http://localhost:3000"

    # Frontend on HTTP_PORT, API on API_PORT
    CORS_ORIGINS="${CORS_ORIGINS},http://localhost:${HTTP_PORT},http://localhost:${API_PORT}"

    # Add HTTPS origins if enabled
    if [ "${HTTPS_PORT:-0}" != "0" ]; then
        CORS_ORIGINS="${CORS_ORIGINS},https://localhost:${HTTPS_PORT}"
    fi

    # Resolve ORCASLICER_CONTAINER_DIGEST before the heredoc below, since the
    # resolution emits print_success/print_warning output that must not be
    # captured into the .env file's variable text (issue #2164).
    resolve_orcaslicer_container_digest

    cat > "$ENV_FILE" << EOF
# PrintFarmer Docker Configuration
# Generated by deploy-docker.sh on $(date)

# Architecture
DEPLOYMENT_TYPE=$ARCHITECTURE

# Application Settings
ASPNETCORE_ENVIRONMENT=$ENVIRONMENT
ASPNETCORE_URLS=http://0.0.0.0:8080

# Database Configuration
DB_PROVIDER=$DB_PROVIDER
EOF
    chmod 600 "$ENV_FILE" || return 1
    if [ -n "$obico_ml_image" ]; then
        echo "OBICO_ML_IMAGE=$obico_ml_image" >> "$ENV_FILE"
        set_exported_env_var "OBICO_ML_IMAGE" "$obico_ml_image"
    fi

    # Clear provider include flags to avoid accidental emission of other DB secrets
    INCLUDE_POSTGRES=${INCLUDE_POSTGRES:-no}
    INCLUDE_SQLSERVER=${INCLUDE_SQLSERVER:-no}

    # Emit provider-specific database environment variables and derive canonical connection string
    # NOTE: do not default to 'postgres' here — if DB_PROVIDER is not explicitly set, skip provider-specific secrets
    case "${DB_PROVIDER:-}" in
        postgres)
            POSTGRES_DB=${POSTGRES_DB:-printfarmer}
            POSTGRES_USER=${POSTGRES_USER:-postgres}
            POSTGRES_PORT=${POSTGRES_PORT:-5432}
            # Generate a random password if none supplied
            POSTGRES_PASSWORD=${POSTGRES_PASSWORD:-}
            if [ -z "$POSTGRES_PASSWORD" ]; then
                POSTGRES_PASSWORD=$(generate_random_password)
                print_info "Generated random PostgreSQL password (saved to env file)"
            fi
            echo "POSTGRES_DB=$POSTGRES_DB" >> "$ENV_FILE"
            echo "POSTGRES_USER=$POSTGRES_USER" >> "$ENV_FILE"
            echo "POSTGRES_PASSWORD=$POSTGRES_PASSWORD" >> "$ENV_FILE"
            echo "POSTGRES_PORT=$POSTGRES_PORT" >> "$ENV_FILE"
            CONNECTION_STRING="Host=database;Database=$POSTGRES_DB;Username=$POSTGRES_USER;Password=$POSTGRES_PASSWORD"
            ;;
        sqlserver)
            SQLSERVER_DB=${SQLSERVER_DB:-printfarmer}
            # Prefer an explicitly provided SQLSERVER_PASSWORD, then DB_PASSWORD, otherwise generate one
            SQLSERVER_PASSWORD=${SQLSERVER_PASSWORD:-${DB_PASSWORD:-}}
            SQLSERVER_PORT=${SQLSERVER_PORT:-1433}

            if [ -z "$SQLSERVER_PASSWORD" ]; then
                # Generate a random strong password for SA
                SQLSERVER_PASSWORD=$(generate_random_password)
                print_info "Generated random SQL Server SA password (saved to env file)"
            fi

            # Use MSSQL_SA_PASSWORD as canonical key used across templates
            MSSQL_SA_PASSWORD=${MSSQL_SA_PASSWORD:-$SQLSERVER_PASSWORD}

            echo "SQLSERVER_DB=$SQLSERVER_DB" >> "$ENV_FILE"
            echo "SQLSERVER_PASSWORD=$SQLSERVER_PASSWORD" >> "$ENV_FILE"
            echo "SQLSERVER_PORT=$SQLSERVER_PORT" >> "$ENV_FILE"
            echo "MSSQL_SA_PASSWORD=$MSSQL_SA_PASSWORD" >> "$ENV_FILE"
            CONNECTION_STRING="Server=sqlserver;Database=$SQLSERVER_DB;User Id=sa;Password=$SQLSERVER_PASSWORD;TrustServerCertificate=True;"
            ;;
        external)
            # External DB details were collected during configure_database() into EXT_DB_* variables
            EXT_DB_TYPE=${EXT_DB_TYPE:-postgres}
            echo "EXT_DB_TYPE=$EXT_DB_TYPE" >> "$ENV_FILE"
            echo "EXT_DB_HOST=${EXT_DB_HOST:-}" >> "$ENV_FILE"
            echo "EXT_DB_NAME=${EXT_DB_NAME:-}" >> "$ENV_FILE"
            echo "EXT_DB_USER=${EXT_DB_USER:-}" >> "$ENV_FILE"
            # Do not echo passwords to stdout here if empty; still include the var name for clarity
            echo "EXT_DB_PASSWORD=${EXT_DB_PASSWORD:-}" >> "$ENV_FILE"
            # Use connection string previously built in configure_database()
            CONNECTION_STRING=${CONNECTION_STRING:-}
            ;;
        *)
            # Unknown provider: fall back to any pre-derived CONNECTION_STRING
            CONNECTION_STRING=${CONNECTION_STRING:-}
            ;;
    esac

    # Write unified default connection string key consumed by Program.cs
    # Use the configured connection string as-is (bridge networking expected)
    CONNECTION_STRING_TO_WRITE="$CONNECTION_STRING"
    # IMPORTANT: Do NOT quote the connection string in the .env file - Docker Compose
    # includes literal quotes as part of the value, breaking connection string parsing.
    # The application reads only ConnectionStrings__Default and determines the provider
    # from the DB_PROVIDER environment variable. Provider-specific keys are not used.
    echo "ConnectionStrings__Default=$CONNECTION_STRING_TO_WRITE" >> "$ENV_FILE"
    echo "CONNECTION_STRING=$CONNECTION_STRING_TO_WRITE" >> "$ENV_FILE"
    set_exported_env_var "ConnectionStrings__Default" "$CONNECTION_STRING_TO_WRITE"
    set_exported_env_var "CONNECTION_STRING" "$CONNECTION_STRING_TO_WRITE"

    # Generate monitoring service credentials
    GRAFANA_ADMIN_PASSWORD=${GRAFANA_ADMIN_PASSWORD:-$(generate_random_password)}
    VAULT_DEV_ROOT_TOKEN=${VAULT_DEV_ROOT_TOKEN:-$(generate_random_password)}

    # Setup pgAdmin credentials from AUTO_ADMIN variables if available
    AUTO_ADMIN_USERNAME=${AUTO_ADMIN_USERNAME:-admin}
    AUTO_ADMIN_EMAIL=${AUTO_ADMIN_EMAIL:-admin@printfarmer.local}
    AUTO_ADMIN_PASSWORD=${AUTO_ADMIN_PASSWORD:-}
    if [ -z "$AUTO_ADMIN_PASSWORD" ]; then
        AUTO_ADMIN_PASSWORD=$(generate_random_password)
        print_info "Generated random pgAdmin password (saved to env file)"
    fi

    # Only emit ORCA_WORKER_INSTANCE_ID when it has a real value. Leaving the
    # entire line out (rather than writing it with an empty value) when scaled
    # keeps `${ORCA_WORKER_INSTANCE_ID:-}` substitution in the compose template
    # behaving identically, while avoiding an env file key that looks like a
    # stable identity was assigned to what are actually distinct replicas
    # (issue #1528).
    ORCA_WORKER_INSTANCE_ID_ENV_LINE=""
    if [ -n "$ORCA_WORKER_INSTANCE_ID" ]; then
        ORCA_WORKER_INSTANCE_ID_ENV_LINE="ORCA_WORKER_INSTANCE_ID=$ORCA_WORKER_INSTANCE_ID"
    fi

    cat >> "$ENV_FILE" << EOF

# Initial-admin bootstrap proof
PFARM__Setup__BootstrapSecret=$PFARM__Setup__BootstrapSecret

# Monitoring & Observability Credentials
GRAFANA_ADMIN_USER=admin
GRAFANA_ADMIN_PASSWORD=$GRAFANA_ADMIN_PASSWORD
VAULT_DEV_ROOT_TOKEN=$VAULT_DEV_ROOT_TOKEN

# pgAdmin Configuration (if enabled)
AUTO_ADMIN_USERNAME=$AUTO_ADMIN_USERNAME
AUTO_ADMIN_EMAIL=$AUTO_ADMIN_EMAIL
AUTO_ADMIN_PASSWORD=$AUTO_ADMIN_PASSWORD

# Network Configuration
ALLOW_LOCAL_NETWORK=$ALLOW_LOCAL_NETWORK
ALLOWED_NETWORK_RANGES=$NETWORK_RANGES
NETWORK_MODE=${NETWORK_MODE:-bridge}

# CORS Configuration
CORS__AllowedOrigins=$CORS_ORIGINS

# Passkey / WebAuthn Configuration
WebAuthn__RelyingPartyId=$WebAuthn__RelyingPartyId
WebAuthn__RelyingPartyName=$WebAuthn__RelyingPartyName
WebAuthn__Origin=$WebAuthn__Origin

# Feature Flags
ENABLE_SWAGGER=$ENABLE_SWAGGER
ENABLE_DETAILED_LOGGING=$ENABLE_DETAILED_LOGGING
ENABLE_DISTRIBUTED_SLICING=$ENABLE_DISTRIBUTED_SLICING
ORCA_WORKER_COUNT=$ORCA_WORKER_COUNT
ENABLE_ORCA_WORKER=$ENABLE_ORCA_WORKER
ORCA_HOST_PORT=$ORCA_HOST_PORT
# Stable worker identity for redeploys of a single (non-scaled) worker; omitted
# entirely when scaled so replicas keep distinct, per-process identities (issue #1528).
$ORCA_WORKER_INSTANCE_ID_ENV_LINE

# Profile Task Check - auto-disable when slicing workers are disabled
PROFILE_TASK_CHECK_ENABLED=$([ "$ENABLE_ORCA_WORKER" = "yes" ] && echo "true" || echo "false")

# Developer Security Options (Development only!)
DEVMODE_BYPASS_AUTH=${DEVMODE_BYPASS_AUTH:-false}

# Slicer Versions
ORCASLICER_VERSION=$SUPPORTED_ORCASLICER_VERSION
ORCASLICER_SHA256=$SUPPORTED_ORCASLICER_SHA256
# Resolved above by resolve_orcaslicer_container_digest() from the worker image's
# repository digest when available (registry pull/push). deploy_containers()
# re-resolves and rewrites this value after the worker image build/pull
# completes, so it reflects the image actually being deployed rather than
# whatever existed at .env-generation time. Empty means calibration
# generation is unavailable for this deployment while ordinary slicing can
# continue (issue #2164).
ORCASLICER_CONTAINER_DIGEST=$ORCASLICER_CONTAINER_DIGEST

# Docker Base Image Tags - Use values from container-versions.conf (single source of truth)
# If not set by config file, these defaults are used
# Using Ubuntu 24.04 (Noble) with glibc 2.39 for AssimpNetter native library compatibility
# Check for upgraded images and use them if available (appends -upgraded suffix)
SDK_TAG=$(resolve_image_tag "mcr.microsoft.com/dotnet/sdk" "$SDK_TAG")
ASPNET_TAG=$(resolve_image_tag "mcr.microsoft.com/dotnet/aspnet" "${ASPNET_TAG:-10.0-noble}")
NODE_TAG=$(resolve_image_tag "node" "${NODE_TAG:-24-alpine}")
NGINX_TAG=$(resolve_image_tag "nginx" "${NGINX_TAG:-alpine}")
UBUNTU_TAG=$(resolve_image_tag "ubuntu" "${UBUNTU_TAG:-24.04}")

# Standalone Service Image Tags (override compose template defaults for normal deployments)
NGINX_IMAGE=$NGINX_RUNTIME_IMAGE
POSTGRES_IMAGE=$POSTGRES_RUNTIME_IMAGE
SQLSERVER_IMAGE=mcr.microsoft.com/mssql/server:2022-latest

# Spoolman
SPOOLMAN_ENABLED=${ENABLE_SPOOLMAN:-no}
DEPLOY_SPOOLMAN_CONTAINER=${DEPLOY_SPOOLMAN_CONTAINER:-no}
SPOOLMAN_BASE_URL=${SPOOLMAN_BASE_URL:-}
SPOOLMAN_PORT=${SPOOLMAN_PORT:-7912}
SPOOLMAN_IMAGE=${SPOOLMAN_IMAGE:-ghcr.io/olyforge3d/spoolman:latest}

# go2rtc Camera Streaming
DEPLOY_GO2RTC=${DEPLOY_GO2RTC:-no}
GO2RTC_PORT=${GO2RTC_PORT:-1984}
GO2RTC_RTSP_PORT=${GO2RTC_RTSP_PORT:-8554}
GO2RTC_IMAGE=${GO2RTC_IMAGE:-alexxit/go2rtc:1.9.8}

# Application Settings - PFARM Configuration
PFARM__Spoolman__BaseUrl=${SPOOLMAN_BASE_URL:-}
PFARM__NetworkDiscovery__EnableDiscovery=$ENABLE_DISCOVERY
PFARM__NetworkDiscovery__DiscoverySubnets=$NETWORK_RANGES
PFARM__Obico__Enabled=$obico_enabled
PFARM__Obico__ObicoApiUrl=$obico_api_url
PFARM__PrintGuardShadow__Enabled=$printguard_enabled
PFARM__PrintGuardShadow__ApiUrl=$printguard_api_url
PFARM__PrintGuardShadow__ApiToken=$printguard_api_token
PFARM__PrintGuardShadow__RequestTimeoutSeconds=$printguard_request_timeout_seconds
PFARM__PrintGuardShadow__CaptureTimeoutSeconds=$printguard_capture_timeout_seconds
PRINTGUARD_CPU_LIMIT=$printguard_cpu_limit
PRINTGUARD_MEMORY_LIMIT=$printguard_memory_limit
PRINTGUARD_CPU_REQUEST=$printguard_cpu_request
PRINTGUARD_MEMORY_REQUEST=$printguard_memory_request

# Port Configuration
HTTP_PORT=$HTTP_PORT
HTTPS_PORT=${HTTPS_PORT:-0}
BIND_ADDRESS=$BIND_ADDRESS
# API_URL for health checks (used by ComprehensiveHealthCheck to probe internal endpoints)
# This must be a valid loopback address that can be reached from within the container
API_URL=http://localhost:5245

# External Storage Configuration (P0 - Critical Data Persistence)
# Maps 3D models and G-code to persistent host directories
# Data persists across container recreation, only deleted when explicitly removing these paths
USE_EXTERNAL_STORAGE=${USE_EXTERNAL_STORAGE:-no}
EXTERNAL_MODELS_PATH=${EXTERNAL_MODELS_PATH:-}
EXTERNAL_GCODE_PATH=${EXTERNAL_GCODE_PATH:-}
EXTERNAL_PROFILES_PATH=${EXTERNAL_PROFILES_PATH:-}
EXTERNAL_APP_DATA_PATH=${EXTERNAL_APP_DATA_PATH:-}
EXTERNAL_DATABASE_PATH=${EXTERNAL_DATABASE_PATH:-}
EXTERNAL_DATAPROTECTION_PATH=${EXTERNAL_DATAPROTECTION_PATH:-}
EXTERNAL_PGADMIN_PATH=${EXTERNAL_PGADMIN_PATH:-}
EOF

    # Append ARM platform overrides if running on ARM
    if [ "$IS_ARM_PLATFORM" = "true" ]; then
        cat >> "$ENV_FILE" << EOF

# ARM Platform — 3D model and slicing features disabled
PFARM__Slicer__Enabled=false
PFARM__Platform__ModelFilesEnabled=false
PFARM__Platform__ThumbnailGenerationEnabled=false
PFARM__Platform__Architecture=${SYSTEM_ARCH}
EOF
        print_info "ARM platform overrides written to .env"
    fi

    # Append go2rtc API integration settings when the sidecar is enabled
    if [ "${DEPLOY_GO2RTC:-no}" = "yes" ]; then
        cat >> "$ENV_FILE" << EOF

# go2rtc API Integration
PFARM__Go2Rtc__Enabled=true
PFARM__Go2Rtc__BaseUrl=http://go2rtc:1984
EOF
        print_info "go2rtc API integration settings written to .env"
    fi

    # Small summary for generated environment file: show which sensitive values were included
    mask_secret() {
        local s="$1"
        if [ -z "$s" ]; then
            echo "(not set)"
            return
        fi
        local len=${#s}
        if [ $len -le 8 ]; then
            echo "$s"
            return
        fi
        local head=${s:0:4}
        local tail=${s: -4}
        echo "${head}****${tail}"
    }

    print_header "📦 Environment file generated"
    print_info "Environment file: $ENV_FILE"
    print_info "Database provider: ${DB_PROVIDER:-postgres}"

    case "${DB_PROVIDER:-postgres}" in
        postgres)
            print_info "PostgreSQL credentials included (masked):"
            echo "  POSTGRES_USER=$(mask_secret "$POSTGRES_USER")"
            echo "  POSTGRES_PASSWORD=$(mask_secret "$POSTGRES_PASSWORD")"
            ;;
        sqlserver)
            print_info "SQL Server credentials included (masked):"
            echo "  SQLSERVER_DB=${SQLSERVER_DB:-printfarmer}"
            echo "  MSSQL_SA_PASSWORD=$(mask_secret "$MSSQL_SA_PASSWORD")"
            ;;
        external)
            print_info "External DB configuration included (credentials not displayed)."
            ;;
    esac

    print_info "Monitoring & Observability credentials generated (masked):"
    echo "  GRAFANA_ADMIN_USER=admin"
    echo "  GRAFANA_ADMIN_PASSWORD=$(mask_secret "$GRAFANA_ADMIN_PASSWORD")"
    echo "  VAULT_DEV_ROOT_TOKEN=$(mask_secret "$VAULT_DEV_ROOT_TOKEN")"

    print_warning "Generated passwords are sensitive. Store .env files securely and restrict access (chmod 600)."
    print_info "To view all credentials, run: grep 'PASSWORD\|TOKEN' $ENV_FILE || true"

    if [ "$ARCHITECTURE" = "microservices" ]; then
        cat >> "$ENV_FILE" << EOF
API_PORT=$API_PORT

EOF
    fi

    # Emit SQL Server entries only if SQL Server is selected or explicitly requested
    if [ "${DB_PROVIDER:-}" = "sqlserver" ] || [ "${INCLUDE_SQLSERVER:-no}" = "yes" ]; then
        cat >> "$ENV_FILE" << EOF

# SQL Server Configuration
SQLSERVER_DB=${SQLSERVER_DB:-printfarmer}
SQLSERVER_PASSWORD=${SQLSERVER_PASSWORD:-$DB_PASSWORD}
SQLSERVER_PORT=${SQLSERVER_PORT:-1433}
MSSQL_SA_PASSWORD=${SQLSERVER_PASSWORD:-$DB_PASSWORD}
MSSQL_PID=${SQLSERVER_EDITION:-Developer}
ACCEPT_EULA=Y
EOF
    fi


    # Generate JWT signing key (only if not already set - preserves existing key on redeploy)
    # This prevents user sessions from being invalidated on every deployment
    if [ -z "${Jwt__Key:-}" ]; then
        Jwt__Key=$(generate_jwt_key)
        print_info "Generated new JWT signing key for authentication"
    else
        print_info "Using existing JWT signing key (sessions preserved)"
    fi

    # Write JWT configuration to env file
    cat >> "$ENV_FILE" << EOF

# JWT Authentication Configuration
# Key is auto-generated on first deploy and preserved on subsequent deploys
# Changing this key will invalidate all existing user sessions
Jwt__Key=$Jwt__Key
Jwt__Issuer=${Jwt__Issuer:-PrintFarmer}
Jwt__Audience=${Jwt__Audience:-PrintFarmer}
EOF

    echo "" >> "$ENV_FILE"
    echo "# Worker bootstrap registration key (registry-issued credentials protect worker-only routes)" >> "$ENV_FILE"
    echo "WORKER_SHARED_API_KEY=$WORKER_SHARED_API_KEY" >> "$ENV_FILE"
    echo "" >> "$ENV_FILE"
    echo "# Private API-to-slicer-host artifact promotion key" >> "$ENV_FILE"
    echo "PROMOTION_SHARED_API_KEY=$PROMOTION_SHARED_API_KEY" >> "$ENV_FILE"

    export_discovery_service_key

    # Confirm authentication setup without emitting secret material.
    if [ "$ENABLE_ORCA_WORKER" = "yes" ] && [ "$ORCA_WORKER_COUNT" -gt 0 ]; then
        echo
        print_info "Slicer worker bootstrap authentication is configured (secret hidden)."
        print_info "Each registered worker receives a distinct service identity and API key."
    fi

    print_success "Environment file created: $ENV_FILE"

    # Also create a standard .env file for docker-compose default behavior
    if [ "$ENV_FILE" != ".env" ]; then
        print_info "Creating standard .env file"
        cp "$ENV_FILE" .env
        print_success "Standard .env file created"
    fi
}

# Detect credential divergence between generated env and existing DB container
# Non-destructive by default: warns and exits in non-interactive mode if mismatch found.
detect_db_credential_divergence() {
    # Skip detection during dry-run or when DB provider is external
    if [ "${DRY_RUN:-false}" = "true" ]; then
        return 0
    fi

    local provider="${DB_PROVIDER:-postgres}"
    if [ "$provider" = "external" ]; then
        return 0
    fi

    # Helper to compare a container env var
    compare_container_env() {
        local container_name_pattern="$1"
        local env_key="$2"
        local generated_value="$3"

        # Find a matching container
        local cid
        cid=$(docker ps -aq --filter "name=$container_name_pattern" | head -n1 || true)
        if [ -z "$cid" ]; then
            return 1
        fi

        # Read env from container inspect
        local container_env
        container_env=$(docker inspect "$cid" --format '{{json .Config.Env}}' 2>/dev/null || true)
        if [ -z "$container_env" ]; then
            return 1
        fi

        # Extract value
        local val
        val=$(echo "$container_env" | tr -d '[]"' | tr ',' '\n' | sed -n "s/^${env_key}=\(.*\)/\1/p" | tail -1 || true)
        if [ -z "$val" ]; then
            return 2
        fi

        if [ "$val" != "$generated_value" ]; then
            echo "$cid:$env_key:$val"
            return 0
        fi
        return 3
    }

    # Get generated passwords from env file if set
    local gen_pg_pw gen_sql_pw
    gen_pg_pw=$(get_env_value "POSTGRES_PASSWORD" || true)
    gen_sql_pw=$(get_env_value "SQLSERVER_PASSWORD" || get_env_value "MSSQL_SA_PASSWORD" || true)

    local mismatch_info=""

    case "$provider" in
        postgres)
            if [ -n "$gen_pg_pw" ]; then
                # check typical container names
                for pattern in "printfarmer-database-postgres" "printfarmer-database" "pfarm-postgres"; do
                    local result
                    result=$(compare_container_env "$pattern" "POSTGRES_PASSWORD" "$gen_pg_pw" ) || true
                    if [ -n "$result" ]; then
                        mismatch_info="$result"
                        break
                    fi
                done
            fi
            ;;
        sqlserver)
            if [ -n "$gen_sql_pw" ]; then
                for pattern in "printfarmer-database-sqlserver" "printfarmer-database" "pfarm-sqlserver"; do
                    local result
                    result=$(compare_container_env "$pattern" "MSSQL_SA_PASSWORD" "$gen_sql_pw" ) || true
                    if [ -n "$result" ]; then
                        mismatch_info="$result"
                        break
                    fi
                done
            fi
            ;;
        *)
            ;;
    esac

    if [ -n "$mismatch_info" ]; then
        print_warning "Detected a mismatch between generated DB credentials and an existing DB container: $mismatch_info"
        print_warning "This usually means the DB volume was initialized earlier with a different password."
        print_info "Options:"
        echo "  1) Run ALTER USER inside DB to sync the password (non-destructive)"
        echo "  2) Backup DB, remove volume and recreate stack (destructive)"
        echo "  3) Abort deployment and investigate manually"

        if [ "${NON_INTERACTIVE:-false}" = "true" ]; then
            print_error "Non-interactive mode: aborting due to credential divergence. Use --force-sync-db-password or --recreate-db to auto-resolve."
            exit 1
        fi

        # Prompt user for action
        echo
        read -p "Choose action [1=ALTER USER, 2=Recreate DB (destructive), 3=Abort] (default 3): " action || true
        action=${action:-3}
        case "$action" in
            1)
                print_info "You chose ALTER USER. To proceed, run the following command manually or rerun with --force-sync-db-password to attempt automatic sync."
                ;;
            2)
                print_warning "You chose to recreate the DB: this will remove volumes and reinitialize the database."
                ;;
            *)
                print_info "Aborting deployment. No changes made."
                exit 1
                ;;
        esac
    fi
}

# Generate React .env.production file for Docker builds
generate_react_env_production() {
    local react_dir=""

    if [[ -n "${CLI_OUTPUT_DIR:-}" ]]; then
        react_dir="$CLI_OUTPUT_DIR/src/Web/ReactApp"
        mkdir -p "$react_dir"
    fi

    local candidates=(
        "$REPO_ROOT/src/Web/ReactApp"
        "$REPO_ROOT/Web/ReactApp"
        "./src/Web/ReactApp"
        "./Web/ReactApp"
    )

    if [[ -z "$react_dir" ]]; then
        for path in "${candidates[@]}"; do
            if [ -d "$path" ]; then
                react_dir="$path"
                break
            fi
        done
    fi
    if [ -z "$react_dir" ]; then
        print_warning "React app directory not found, skipping React environment setup"
        return 0
    fi

    print_info "Creating React production environment file"

    cat > "$react_dir/.env.production" << 'EOF'
# React Production Build Configuration
# Auto-generated by deploy-docker.sh
# These relative URLs work through the Nginx proxy in Docker deployment

# API base URL - relative path routes through Nginx
VITE_API_BASE_URL=/api

# SignalR hub URL - relative path routes through Nginx
VITE_SIGNALR_PRINTERS_URL=/hubs/printers
EOF
    print_success "React production environment configured: $react_dir/.env.production"
}

# Detect the Docker Desktop / BuildKit containerd snapshot corruption signature described in
# issue #1527: a cached BuildKit layer references a containerd snapshot key that no longer
# exists in the local snapshotter store (typically left behind by a prior interrupted or failed
# build attempt sharing the same builder cache). This is an upstream BuildKit/containerd defect,
# not a repository build-stage ordering or COPY-path problem — see docs/DOCKER_DEPLOYMENT.md
# "BuildKit Snapshot Corruption Recovery (issue #1527)" for details. Matching is deliberately
# OS-agnostic: the same containerd snapshotter architecture can hit this on Linux Docker Engine
# too, not just Docker Desktop on Windows/macOS.
is_buildkit_snapshot_corruption() {
    local log_file="$1"
    grep -Eq 'failed to commit [A-Za-z0-9_-]+ to [A-Za-z0-9_-]+ during finalize' "$log_file" && \
        grep -Eq 'failed to stat active key during commit' "$log_file" && \
        grep -Eq 'snapshot [A-Za-z0-9_-]+ does not exist: not found' "$log_file"
}

# Run a `docker compose build` invocation, and if it fails with the BuildKit/containerd snapshot
# corruption signature above, automatically retry once with --no-cache.
#
# This is a narrow, non-destructive repair: it does not run `docker builder prune` and does not
# remove any unrelated images or volumes. It only forces this one build invocation to bypass the
# poisoned cache layer so the affected stage recompiles from scratch. If the build succeeds (the
# common case, on every platform), this function is a transparent pass-through with identical
# exit-code semantics to running the command directly. If the --no-cache retry also fails, the
# error is not this known signature (or the corruption is deeper than a single layer) and the
# caller reports the failure as usual.
run_compose_build_with_snapshot_repair() {
    local -a cmd=("$@")
    local build_log
    build_log="$(mktemp)"
    # Ensure the captured build log (which may include --build-arg values) is removed once this
    # function returns via any path (success, failure, or an early `return`). Deliberately scoped
    # to RETURN only, not INT/TERM/EXIT: bash traps are not function-scoped, so registering an
    # INT/TERM/EXIT handler here would leak past this call and could silently override the
    # script's own EXIT trap (see cleanup_orca_override below) or swallow a user's Ctrl+C instead
    # of letting the script terminate. A hard interrupt mid-build may leave this temp file behind,
    # matching the existing risk profile of this script's other unprotected `mktemp` call sites.
    # shellcheck disable=SC2064
    trap "rm -f '$build_log'" RETURN
    local rc=0

    set +e
    "${cmd[@]}" 2>&1 | tee "$build_log"
    rc=${PIPESTATUS[0]}
    set -e

    if [ "$rc" -ne 0 ] && is_buildkit_snapshot_corruption "$build_log"; then
        print_warning "Detected a BuildKit/containerd snapshot corruption error (issue #1527):"
        print_warning "  a cached layer's snapshot no longer exists in the local BuildKit store."
        print_warning "This is a known upstream Docker Desktop/BuildKit defect, not a repository build issue."
        print_warning "Retrying this build with --no-cache to bypass the poisoned cache layer"
        print_warning "(no images or volumes are being removed)..."

        # Insert --no-cache immediately after the "build" subcommand rather than blindly
        # appending it at the end of the argv. Some call sites (e.g. the OrcaSlicer
        # `docker build ... -t ... $BUILD_ARGS .` invocation) end with a positional build
        # context path, and relying on the docker/buildx CLI to accept interspersed flags
        # after a positional argument is CLI-version-dependent behavior we should not assume.
        local -a retry_cmd=()
        local inserted=0
        local token
        for token in "${cmd[@]}"; do
            retry_cmd+=("$token")
            if [ "$inserted" -eq 0 ] && [ "$token" = "build" ]; then
                retry_cmd+=(--no-cache)
                inserted=1
            fi
        done
        if [ "$inserted" -eq 0 ]; then
            # No literal "build" subcommand token found (shouldn't happen for our call sites);
            # fall back to appending at the end.
            retry_cmd+=(--no-cache)
        fi

        set +e
        "${retry_cmd[@]}" 2>&1 | tee -a "$build_log"
        rc=${PIPESTATUS[0]}
        set -e
        if [ "$rc" -ne 0 ]; then
            print_error "Build still failed after --no-cache retry. See docs/DOCKER_DEPLOYMENT.md"
            print_error "'BuildKit Snapshot Corruption Recovery (issue #1527)' for further Docker Desktop"
            print_error "recovery steps (restarting the BuildKit daemon, or Docker Desktop itself)."
        fi
    fi

    return "$rc"
}

# Generate docker-compose override if needed
# Build and deploy
deploy_containers() {
    print_header "🚀 Building and Deploying Containers"

    if [ "$DRY_RUN" = "true" ]; then
        validate_obico_runtime_platform || return 1
    else
        validate_obico_runtime_platform true || return 1
    fi

    # Source the .env file into the current shell so that environment variables
    # are available to the script and are properly passed to docker compose.
    # This ensures that health check commands can access variables like MSSQL_SA_PASSWORD.
    if [ -f "$ENV_FILE" ]; then
        print_info "Loading environment variables from $ENV_FILE"
        load_env_file
        ensure_database_passwords
        ensure_connection_string_password
        load_env_file
        sync_env_var_with_file "ConnectionStrings__Default"
        print_info "Environment loaded successfully"
    else
        print_warning "Environment file $ENV_FILE not found; some variables may be missing"
    fi

    print_info "Step 1/3: Building Docker images..."
    print_info "This may take several minutes on first run..."
    print_info "Build verbosity: $BUILD_VERBOSITY (set with --build-verbosity or --verbose-build)"
    # Always include selected compose file
    local compose_cmd=(docker compose --env-file "$ENV_FILE" -f "$COMPOSE_FILE")

    # Registry deployment: pull pre-built images instead of building locally
    if [ "$DRY_RUN" = "true" ]; then
        print_info "Dry-run mode: skipping image build. (Would run: docker compose build)"
    elif [ "$USE_REGISTRY" = "true" ]; then
        print_header "📦 Using Pre-built Images from Registry"
        print_info "Registry: $REGISTRY_HOST"
        print_info "Tag: $REGISTRY_IMAGE_TAG"

        # Export registry variables for compose file
        export REGISTRY_HOST
        export REGISTRY_IMAGE_TAG

        # Write these to .env so they persist
        update_kv_file "$ENV_FILE" "REGISTRY_HOST" "$REGISTRY_HOST"
        update_kv_file "$ENV_FILE" "REGISTRY_IMAGE_TAG" "$REGISTRY_IMAGE_TAG"

        # Create registry override file that uses pre-built images
        local registry_override="docker-compose.registry-override.yml"
        cat > "$registry_override" << EOF
# Auto-generated: Pull images from container registry instead of building
# Registry: ${REGISTRY_HOST}
# Tag: ${REGISTRY_IMAGE_TAG}

services:
  api:
    image: ${REGISTRY_HOST}/printfarmer-api:${REGISTRY_IMAGE_TAG}
    build: !reset null

  frontend:
    image: ${REGISTRY_HOST}/printfarmer-frontend:${REGISTRY_IMAGE_TAG}
    build: !reset null
EOF

        # Add printer-discovery if discovery is enabled
        if [ "${CLI_INCLUDE_DISCOVERY:-false}" = "true" ] || grep -q "printer-discovery:" "$COMPOSE_FILE" 2>/dev/null; then
            cat >> "$registry_override" << EOF

  printer-discovery:
    image: ${REGISTRY_HOST}/printfarmer-printer-discovery:${REGISTRY_IMAGE_TAG}
    build: !reset null
EOF
        fi

        print_info "Created registry override: $registry_override"
        compose_cmd+=( -f "$registry_override" )

        # Compose releases before 2.19.0 keep the build definitions despite
        # !reset (2.18 for only some services), so the preflight could build a
        # registry service from source. Check the merged configuration first.
        local reset_python
        reset_python=$(resolve_python_cmd) || return 1
        if ! "$reset_python" "$SCRIPT_DIR/registry/runtime_preflight.py" --registry-service api \
            --registry-service frontend --registry-service printer-discovery "${compose_cmd[@]}"; then
            print_error "Registry deployment stopped before pulling images (Docker Compose ${COMPOSE_VERSION:-version unknown})."
            return 1
        fi

        # Pull images from registry
        print_info "Pulling images from registry..."
        local images_to_pull=(
            "${REGISTRY_HOST}/printfarmer-api:${REGISTRY_IMAGE_TAG}"
            "${REGISTRY_HOST}/printfarmer-frontend:${REGISTRY_IMAGE_TAG}"
        )

        # Add printer-discovery if enabled
        if [ "${CLI_INCLUDE_DISCOVERY:-false}" = "true" ] || grep -q "printer-discovery:" "$COMPOSE_FILE" 2>/dev/null; then
            images_to_pull+=("${REGISTRY_HOST}/printfarmer-printer-discovery:${REGISTRY_IMAGE_TAG}")
        fi

        local pull_failed=false
        for img in "${images_to_pull[@]}"; do
            print_info "  Pulling $img..."
            if ! docker pull "$img"; then
                print_error "Failed to pull: $img"
                pull_failed=true
            else
                print_success "  ✓ Pulled $img"
            fi
        done

        if [ "$pull_failed" = "true" ]; then
            print_error "Some images failed to pull from registry"
            print_info "Make sure you have access to the registry and the images exist"
            print_info "Available tags: latest, main, release, v1.0.0, sha-<commit>"
            exit 1
        fi

        print_success "All images pulled from registry"

        # Skip the local build process
        print_info "Skipping local build (using registry images)"

    else
        # Refuse a non-Alpine nginx before any OrcaSlicer or build preparation.
        nginx_tag_supported "${NGINX_TAG:-alpine}" || return 1
        # Auto-loading cached tar files can have installed the upgraded base
        # after generation of the Compose file and its environment.
        if [[ "$ASPNET_TAG" != *-upgraded ]]; then
            ASPNET_TAG=$(resolve_image_tag "mcr.microsoft.com/dotnet/aspnet" "$ASPNET_TAG")
        fi
        if [[ "$ASPNET_TAG" == *-upgraded ]] && aspnet_platform_conflicts "mcr.microsoft.com/dotnet/aspnet:$ASPNET_TAG" &&
           test_image_exists "mcr.microsoft.com/dotnet/aspnet:${ASPNET_TAG%-upgraded}"; then
            print_warning "Ignoring $ASPNET_TAG for $DOCKER_BUILD_PLATFORM. Using the standard ASP.NET base."
            ASPNET_TAG=${ASPNET_TAG%-upgraded}
            check_aspnet_base "mcr.microsoft.com/dotnet/aspnet:$ASPNET_TAG" || return 1
        fi
        if [[ "$ASPNET_TAG" == *-upgraded ]]; then
            check_aspnet_base "mcr.microsoft.com/dotnet/aspnet:$ASPNET_TAG" || return 1
        fi
        if ! GIT_SHA="$(resolve_local_build_git_sha "$REPO_ROOT" "${GIT_SHA:-}")"; then
            return 1
        fi
        export GIT_SHA

        # ----- Prepare optional slicer assets ---------------------------------
        # ORCA_ASSET_IMAGE  -> name of a prebuilt assets image (registry or local)
        # ORCA_ASSET_PATH   -> local path containing extracted orcaslicer files (orca7z/ or orcaslicer-dist/)
        # ORCA_ASSET_URL    -> URL to download an asset (handled as needed)
        ORCA_ASSET_IMAGE=${ORCA_ASSET_IMAGE:-}
        ORCA_ASSET_PATH=${ORCA_ASSET_PATH:-}
        ORCA_ASSET_URL=${ORCA_ASSET_URL:-}
        local orca_clean_rebuild=false

        if [[ "$ORCA_FORCE_REBUILD" == "1" || "$ORCA_FORCE_REBUILD" == "true" ]]; then
            ORCA_ASSET_IMAGE=""
        fi

        # Clean directories with literal backslashes created by dotnet ef on WSL.
        # These cannot be excluded by .dockerignore (backslash is an escape char in Go filepath.Match)
        # and cause MSB3552 "Resource file **/*.resx cannot be found" during Docker builds.
        local backslash_dirs
        backslash_dirs=$(find ./src -maxdepth 3 -type d 2>/dev/null | grep '\\' || true)
        if [ -n "$backslash_dirs" ]; then
            print_info "Cleaning dotnet ef backslash directories from build context..."
            echo "$backslash_dirs" | while IFS= read -r dir; do
                rm -rf "$dir"
            done
        fi

        # Prepare a temporary build_context folder that will be used by docker compose build
        BUILD_CTX_DIR="./.tmp_build_context"
        mkdir -p "$BUILD_CTX_DIR"

        # Ensure Dockerfile.multistage exists at repo root (primary source for all Docker builds)
        if [ ! -f "./Dockerfile.multistage" ]; then
            print_error "Dockerfile.multistage not found at repository root - required for consolidated OrcaSlicer builds"
            exit 1
        fi

        if [ -n "$ORCA_ASSET_IMAGE" ]; then
            print_info "Using Orca assets image: $ORCA_ASSET_IMAGE"
            # Only pull operator-owned registry references. Local short tags are
            # rebuilt from the repository-pinned release when absent or stale.
            if ! docker image inspect "$ORCA_ASSET_IMAGE" >/dev/null 2>&1; then
                if ! is_local_orcaslicer_binaries_image "$ORCA_ASSET_IMAGE"; then
                    docker pull "$ORCA_ASSET_IMAGE" || true
                    if ! docker image inspect "$ORCA_ASSET_IMAGE" >/dev/null 2>&1; then
                        print_error "Registry-qualified ORCA_ASSET_IMAGE '$ORCA_ASSET_IMAGE' is unavailable."
                        print_error "Update the pinned image, unset ORCA_ASSET_IMAGE, or set ORCA_FORCE_REBUILD=1 (or pass --rebuild-orcaslicer)."
                        exit 1
                    fi
                else
                    print_warning "Image $ORCA_ASSET_IMAGE not found locally and doesn't look like a registry image"
                fi
            else
                print_info "Image $ORCA_ASSET_IMAGE found locally (skipping pull)"
            fi
        elif [ -n "$ORCA_ASSET_PATH" ]; then
            if [ -d "$ORCA_ASSET_PATH" ]; then
                print_info "Copying Orca assets from $ORCA_ASSET_PATH into temporary build context"
                rm -rf "$BUILD_CTX_DIR/orca" || true
                mkdir -p "$BUILD_CTX_DIR/orca"
                cp -a "$ORCA_ASSET_PATH"/. "$BUILD_CTX_DIR/orca/"
            else
                print_warning "ORCA_ASSET_PATH '$ORCA_ASSET_PATH' not found; skipping"
            fi
        elif [ -n "$ORCA_ASSET_URL" ]; then
            print_info "Downloading Orca asset from $ORCA_ASSET_URL into temporary build context"
            mkdir -p "$BUILD_CTX_DIR/orca" && curl -fsSL "$ORCA_ASSET_URL" -o "$BUILD_CTX_DIR/orca/orca_asset" || print_warning "Download failed"
            # Extraction logic could be added here depending on asset type
        fi

        # If we prepared files into .tmp_build_context, make them available to docker-compose by copying into repo root under build_context/
        if [ -d "$BUILD_CTX_DIR" ]; then
            rm -rf ./build_context || true
            mv "$BUILD_CTX_DIR" ./build_context
            print_info "Prepared temporary build_context at ./build_context"
        fi

        # Build orcaslicer-binaries layer first if orca worker is enabled (optimized caching)
        # Note: All binary downloading and extraction is now consolidated in Dockerfile.multistage orcaslicer-binaries stage
        if ! validate_orcaslicer_rebuild_request "$ORCA_FORCE_REBUILD" "$ENABLE_ORCA_WORKER" "$IS_ARM_PLATFORM"; then
            exit 1
        fi
        if [ "$IS_ARM_PLATFORM" = "true" ] && [ "$ENABLE_ORCA_WORKER" = "yes" ]; then
            print_warning "Skipping OrcaSlicer worker build — not available on ARM architecture"
            ENABLE_ORCA_WORKER="no"
        fi
        if [ "$ENABLE_ORCA_WORKER" = "yes" ]; then
            unset _PF_SKIP_ORCA_BUILD
            ORCA_VERSION="${ORCASLICER_VERSION:-2.4.2}"
            if [ -z "${ORCASLICER_SHA256:-}" ]; then
                print_error "No authoritative OrcaSlicer checksum is configured for version ${ORCA_VERSION}."
                print_error "Set ORCASLICER_SHA256 to the official upstream AppImage SHA-256."
                exit 1
            fi
            print_info "Building orcaslicer-binaries:${ORCA_VERSION} layer (optimized caching via Dockerfile.multistage)..."

            # Build binary layer with automatic download and extraction
            BUILD_ARGS="--build-arg ORCASLICER_VERSION=${ORCA_VERSION} --build-arg ORCASLICER_SHA256=${ORCASLICER_SHA256} --build-arg ALLOW_STUB=false"

            # Add GitHub token if available (to avoid rate limits)
            if [ -n "${GITHUB_TOKEN:-}" ]; then
                BUILD_ARGS="$BUILD_ARGS --build-arg GITHUB_TOKEN=${GITHUB_TOKEN}"
            fi

            # Optional escape hatch: --rebuild-orcaslicer / ORCA_FORCE_REBUILD=1
            # unconditionally clears any local orcaslicer-binaries:* tags before we
            # try to reuse them. Preserves strict validation on whatever is built
            # next while eliminating the "legacy label" surprise for operators
            # upgrading through PR #1089.
            #
            # Truthy set: "true" (set by --rebuild-orcaslicer) and "1" (documented
            # env value). Anything else is treated as false so operators don't
            # get silent partial activations.
            if [[ "$ORCA_FORCE_REBUILD" == "1" || "$ORCA_FORCE_REBUILD" == "true" ]]; then
                print_info "Forcing a clean OrcaSlicer binary cache rebuild."
                if ! remove_local_orcaslicer_binaries_tags "$ORCA_VERSION"; then
                    exit 1
                fi
                ORCA_ASSET_IMAGE=""
                orca_clean_rebuild=true
            fi

            # If caller supplied a prebuilt ORCA_ASSET_IMAGE and it exists locally, tag and skip building
            if [ -n "${ORCA_ASSET_IMAGE:-}" ]; then
                local orca_asset_status
                if prepare_orcaslicer_binary_cache "${ORCA_ASSET_IMAGE}" "$ORCA_VERSION" "$ORCASLICER_SHA256"; then
                    print_info "Found verified ORCA_ASSET_IMAGE: ${ORCA_ASSET_IMAGE} - tagging for use and skipping build"
                    docker tag "${ORCA_ASSET_IMAGE}" "orcaslicer-binaries:${ORCA_VERSION}"
                    docker tag "${ORCA_ASSET_IMAGE}" "orcaslicer-binaries:latest"
                    export _PF_SKIP_ORCA_BUILD=1
                else
                    orca_asset_status=$?
                    if [[ "$orca_asset_status" -eq 10 ]]; then
                        ORCA_ASSET_IMAGE=""
                        orca_clean_rebuild=true
                    else
                        exit 1
                    fi
                fi
            fi

            # Auto-detect if orcaslicer-binaries image already exists locally (even if not from ORCA_ASSET_IMAGE)
            # This handles the case where images were loaded externally before this script runs
            if [ "${_PF_SKIP_ORCA_BUILD:-0}" != "1" ] && [ "$orca_clean_rebuild" != "true" ]; then
                if docker image inspect "orcaslicer-binaries:${ORCA_VERSION}" >/dev/null 2>&1; then
                    local orca_cache_status
                    if prepare_orcaslicer_binary_cache "orcaslicer-binaries:${ORCA_VERSION}" "$ORCA_VERSION" "$ORCASLICER_SHA256"; then
                        print_success "✓ orcaslicer-binaries:${ORCA_VERSION} already exists locally - skipping rebuild"
                        export _PF_SKIP_ORCA_BUILD=1
                    else
                        orca_cache_status=$?
                        if [[ "$orca_cache_status" -eq 10 ]]; then
                            orca_clean_rebuild=true
                        else
                            exit 1
                        fi
                    fi
                fi
            fi

            # Ensure a root-level Dockerfile.multistage exists for build commands
            if [ ! -f "./Dockerfile.multistage" ]; then
                print_error "Dockerfile.multistage not found - required for OrcaSlicer builds"
                exit 1
            fi

            if [ "${_PF_SKIP_ORCA_BUILD:-0}" = "1" ]; then
                print_success "Skipping orcaslicer-binaries build (using prebuilt image)"
            else
                # Keep this pin through a snapshot retry, but release it before
                # binary attestation without replacing the caller's EXIT trap.
                if ! (
                    trap unpin_base_build_tags EXIT
                    pin_base_build_tag "ubuntu" "${UBUNTU_TAG:-24.04}" "${compose_cmd[@]}" || exit 1
                    ORCA_BUILD_CMD=(docker build)
                    if [ -n "${DOCKER_BUILD_PLATFORM:-}" ]; then
                        ORCA_BUILD_CMD+=(--platform "${DOCKER_BUILD_PLATFORM}")
                    fi
                    if [[ "$orca_clean_rebuild" == "true" ]]; then
                        ORCA_BUILD_CMD+=(--no-cache)
                    fi
                    ORCA_BUILD_CMD+=(-f Dockerfile.multistage --target orcaslicer-binaries
                        -t "orcaslicer-binaries:${ORCA_VERSION}" -t "orcaslicer-binaries:latest"
                        $BUILD_ARGS --build-arg "UBUNTU_TAG=$PINNED_BASE_TAG" .)
                    run_compose_build_with_snapshot_repair "${ORCA_BUILD_CMD[@]}"
                ); then
                    print_error "Failed to build orcaslicer-binaries:${ORCA_VERSION} layer"
                    print_error "This layer contains the OrcaSlicer binary and will be cached for optimal build performance"
                    exit 1
                fi
                if ! validate_orcaslicer_binary_image "orcaslicer-binaries:${ORCA_VERSION}" "$ORCA_VERSION" "$ORCASLICER_SHA256"; then
                    print_error "New OrcaSlicer binary layer failed identity validation."
                    exit 1
                fi
                print_success "orcaslicer-binaries:${ORCA_VERSION} layer built successfully (cached for future builds)"
            fi
        fi

        # Note: slicer-base stage is now part of Dockerfile.multistage (orcaslicer-worker target)
        # No separate build needed - docker compose build will handle it automatically

        # If we have a prebuilt orcaslicer-binaries image, create an override compose file
        # that uses additional_contexts to make Docker use the cached image instead of rebuilding
        ORCA_OVERRIDE_FILE=""
        cleanup_orca_override() {
            if [ -n "${ORCA_OVERRIDE_FILE:-}" ] && [ -f "${ORCA_OVERRIDE_FILE}" ]; then
                rm -f "${ORCA_OVERRIDE_FILE}"
            fi
        }
        # Build command - may include override file for orcaslicer binaries caching
        local build_compose_cmd=("${compose_cmd[@]}")
        if [ "${_PF_SKIP_ORCA_BUILD:-0}" = "1" ] && [ -n "${ORCA_VERSION:-}" ]; then
            ORCA_OVERRIDE_FILE="${SCRIPT_DIR}/.orca-binaries-override.yml"
            {
                echo "# Auto-generated: Use prebuilt orcaslicer-binaries image instead of building"
                echo "services:"
                if [ "$ENABLE_ORCA_WORKER" = "yes" ] && [ "${ORCA_WORKER_COUNT:-1}" -gt 1 ]; then
                    # count>1 renders orcaslicer-worker-1..N as distinct services
                    # (issue #1847) rather than a single "orcaslicer-worker"
                    # service, so this override must target every one of them.
                    local orca_i
                    for ((orca_i = 1; orca_i <= ORCA_WORKER_COUNT; orca_i++)); do
                        echo "  orcaslicer-worker-${orca_i}:"
                        echo "    build:"
                        echo "      additional_contexts:"
                        echo "        orcaslicer-binaries: docker-image://orcaslicer-binaries:${ORCA_VERSION}"
                    done
                else
                    echo "  orcaslicer-worker:"
                    echo "    build:"
                    echo "      additional_contexts:"
                    echo "        orcaslicer-binaries: docker-image://orcaslicer-binaries:${ORCA_VERSION}"
                fi
            } > "${ORCA_OVERRIDE_FILE}"
            print_info "Using prebuilt orcaslicer-binaries:${ORCA_VERSION} (via additional_contexts override)"
            # Add override file to BUILD command only (not the main compose_cmd used for 'up')
            build_compose_cmd+=(-f "${ORCA_OVERRIDE_FILE}")
            # Ensure cleanup on exit
            trap cleanup_orca_override EXIT
        fi

        # Now build all services
        # Support passing --platform to docker compose build when requested
        # Prepare build args including ORCA_ASSET_PATH for offline deployments.
        declare -a compose_build_args=(--build-arg "BUILD_VERBOSITY=${BUILD_VERBOSITY}" --build-arg "GIT_SHA=${GIT_SHA}"
            --build-arg "ASPNET_TAG=$ASPNET_TAG")

        # Add --no-cache if requested (useful when NuGet packages are corrupted from .NET version migrations)
        if [ "$NO_CACHE" = "true" ]; then
            compose_build_args+=(--no-cache)
            print_info "Building without cache (--no-cache enabled)"
        fi

        # Copy AppImage files to build context if they exist (for offline builds)
        # Docker cannot access host paths in build args, so we must copy files into the build context
        if [ "${_PF_SKIP_ORCA_BUILD:-0}" != "1" ] && [ -n "${ORCA_ASSET_PATH:-}" ] && [ -d "${ORCA_ASSET_PATH}" ]; then
            print_info "Copying OrcaSlicer AppImage files to build context for Docker access..."
            mkdir -p ./build_context/orcaslicer
            # Copy all AppImage files from the source directory to build context
            if cp "${ORCA_ASSET_PATH}"/*.AppImage ./build_context/orcaslicer/ 2>/dev/null; then
                print_success "✓ Copied AppImage files to ./build_context/orcaslicer"
                # Update ORCA_ASSET_PATH to point to the build context directory
                export ORCA_ASSET_PATH="./build_context/orcaslicer"
                compose_build_args+=(--build-arg "ORCA_ASSET_PATH=${ORCA_ASSET_PATH}")
                print_info "Using AppImage from build context: ${ORCA_ASSET_PATH}"
            else
                print_warning "No AppImage files found in ${ORCA_ASSET_PATH}, will attempt download during build"
            fi
        fi

        # When using prebuilt orcaslicer-binaries image via additional_contexts,
        # tell the Dockerfile to skip building the binary and use only what's in the prebuilt image
        if [ "${_PF_SKIP_ORCA_BUILD:-0}" = "1" ]; then
            compose_build_args+=(--build-arg "ALLOW_STUB=false" --build-arg "_SKIP_ORCA_BINARY_BUILD=1")
            print_info "Configuring build to use verified prebuilt orcaslicer-binaries (skip binary build)"
        fi

        # Generated Compose files can hold literal base tags from before the
        # cache was checked, so name the verified upgraded or standard bases.
        # Verified upgraded bases are pinned to their checked image IDs only
        # now, so every path from here removes the pins again.
        pin_base_build_tag "ubuntu" "${UBUNTU_TAG:-24.04}" "${build_compose_cmd[@]}"
        compose_build_args+=(--build-arg "UBUNTU_TAG=$PINNED_BASE_TAG")
        pin_base_build_tag "node" "${NODE_TAG:-24-alpine}" "${build_compose_cmd[@]}"
        compose_build_args+=(--build-arg "NODE_TAG=$PINNED_BASE_TAG")
        pin_base_build_tag "nginx" "${NGINX_TAG:-alpine}" "${build_compose_cmd[@]}"
        compose_build_args+=(--build-arg "NGINX_TAG=$PINNED_BASE_TAG")
        pin_base_build_tag "mcr.microsoft.com/dotnet/sdk" "$SDK_TAG" "${build_compose_cmd[@]}"
        compose_build_args+=(--build-arg "SDK_TAG=$PINNED_BASE_TAG")

        if [ -n "${DOCKER_BUILD_PLATFORM:-}" ]; then
            print_info "Attempting docker compose build with platform ${DOCKER_BUILD_PLATFORM}"
            # Try using the --platform flag first (supported on modern compose). If it fails
            # (for example older compose binary that reports unknown flag), fall back to
            # setting DOCKER_DEFAULT_PLATFORM and retrying without the flag.
            if run_compose_build_with_snapshot_repair "${build_compose_cmd[@]}" --progress=plain build "${compose_build_args[@]}" --platform "${DOCKER_BUILD_PLATFORM}"; then
                print_success "Docker images built successfully"
            else
                print_warning "docker compose build --platform failed; retrying with DOCKER_DEFAULT_PLATFORM fallback"
                export DOCKER_DEFAULT_PLATFORM="${DOCKER_BUILD_PLATFORM}"
                if run_compose_build_with_snapshot_repair "${build_compose_cmd[@]}" --progress=plain build "${compose_build_args[@]}"; then
                    print_success "Docker images built successfully (using DOCKER_DEFAULT_PLATFORM=${DOCKER_BUILD_PLATFORM})"
                else
                    unpin_base_build_tags
                    print_error "Failed to build Docker images (even with DOCKER_DEFAULT_PLATFORM)"
                    print_error "For detailed build logs, run: ./debug-docker-build.sh"
                    exit 1
                fi
            fi
        else
            if run_compose_build_with_snapshot_repair "${build_compose_cmd[@]}" --progress=plain build "${compose_build_args[@]}"; then
                print_success "Docker images built successfully"
            else
                unpin_base_build_tags
                print_error "Failed to build Docker images"
                print_error "For detailed build logs, run: ./debug-docker-build.sh"
                print_info "To force a clean rebuild, run: ./scripts/deploy-docker.sh --tear-down --non-interactive"
                exit 1
            fi
        fi
        unpin_base_build_tags

        # Clean up the temporary override file if it was created
        cleanup_orca_override
    fi

    # Re-resolve ORCASLICER_CONTAINER_DIGEST now that the worker image build
    # (or registry pull) above has completed, and persist the fresh value into
    # $ENV_FILE so the imminent `docker compose --env-file "$ENV_FILE" up`
    # picks it up. The resolution in generate_env_file() ran BEFORE this
    # build/pull step, so on a clean host it would have found no image yet
    # (leaving calibration unavailable even though this deploy just built one),
    # and on a redeploy it could have attested the *previous* image's digest --
    # a stale attestation that no longer matches what is actually running
    # (issue #2164).
    resolve_orcaslicer_container_digest
    if [ -f "$ENV_FILE" ]; then
        update_kv_file "$ENV_FILE" "ORCASLICER_CONTAINER_DIGEST" "$ORCASLICER_CONTAINER_DIGEST"
    fi

    if [ "$DRY_RUN" != "true" ]; then
        validate_obico_runtime_platform true || return 1
    fi

    print_info "Step 2/3: Starting containers..."
    print_info "Bringing up services with configuration from $ENV_FILE"

    # Activate profiles for enabled workers (compose v2 profiles)
    # Build complete compose command with profiles BEFORE the 'up' subcommand
    local final_compose_cmd=("${compose_cmd[@]}")

    if [ "$ENABLE_ORCA_WORKER" = "yes" ] && [ "$ORCA_WORKER_COUNT" -gt 0 ]; then
        final_compose_cmd+=(--profile orca)
    fi

    if [ "$DRY_RUN" != "true" ]; then
        local python_cmd
        python_cmd=$(resolve_python_cmd) || return 1
        # Keep this array nonempty under macOS Bash 3.2 with nounset.
        local preflight_cmd=("$python_cmd" "$SCRIPT_DIR/registry/runtime_preflight.py")
        # Registry mode still has locally built slicer services on some profiles.
        if [ "$USE_REGISTRY" = "true" ]; then
            preflight_cmd+=(--build-missing)
        fi
        local runtime_pins
        if ! runtime_pins=$("${preflight_cmd[@]}" "${final_compose_cmd[@]}"); then
            print_error "For stale local images, run ./scripts/deploy-docker.sh --pull-images on a connected host and rebuild the affected services. For registry images, select a serviced release."
            return 1
        fi
        final_compose_cmd+=(-f -)
    fi

    # These can modify live bind mounts. Delay until every candidate has passed.
    if [[ -n "${deferred_config_args[0]:-}" ]]; then
        PF_GENERATOR_STAGE=configs "$SCRIPT_DIR/docker/compose-generator.sh" "${deferred_config_args[@]}" || return 1
    fi
    prepare_external_storage_directories || print_warning "Some external storage directories could not be prepared - Docker will attempt to create them"
    prepare_orcaslicer_worker_temp_directories || print_warning "OrcaSlicer worker temp directories could not be prepared - Docker will attempt to create them"
    prepare_pgadmin_setup || print_warning "pgAdmin setup could not be fully prepared"
    validate_external_storage_permissions || print_warning "External storage permission validation found issues - attempting deployment anyway"
    ensure_tls_certificates

    # Bring up services
    if [ "$DRY_RUN" = "true" ]; then
        print_info "Dry-run mode: not starting containers."
        print_info "Would run: ${final_compose_cmd[*]} up -d"
    else
        # If microservices architecture, start the database first to speed up readiness
        if [ "$ARCHITECTURE" = "microservices" ]; then
            print_info "Bringing up database service first to speed readiness"
            # Decide which services to start
            local infra_services=(database)
            # Note: Using generic 'database' service name that supports multiple providers via environment variables

            # Run infra services up
            # Optionally include --remove-orphans
            local remove_orphans_flag=""
            if [ "${COMPOSE_REMOVE_ORPHANS}" = "true" ] || [ "${COMPOSE_REMOVE_ORPHANS}" = "1" ]; then
                remove_orphans_flag="--remove-orphans"
            fi

            # Preflight: if starting database with SQL Server provider, ensure host port is free to avoid Docker bind errors
            if echo " ${infra_services[*]} " | grep -q " database " && [ "${DB_PROVIDER:-postgres}" = "sqlserver" ]; then
                local sql_host_port=${SQLSERVER_PORT:-1433}
                if nc -z localhost "$sql_host_port" 2>/dev/null; then
                    print_warning "SQL Server host port $sql_host_port is already in use. Attempting to identify owner..."

                    # Try to find a container listening on that port
                    local owner_container
                    owner_container=$(docker ps --format '{{.Names}} {{.Ports}}' | grep ":${sql_host_port}->" | awk '{print $1}' | head -n1 || true)

                    if [ -n "$owner_container" ]; then
                        print_info "Port $sql_host_port appears bound by container: $owner_container"
                        if [ "$NON_INTERACTIVE" = "true" ]; then
                                    if [ "${COMPOSE_REMOVE_ORPHANS:-true}" = "true" ]; then
                                        print_info "Non-interactive: removing container $owner_container"
                                        docker rm -f "$owner_container" || true
                                        audit_log "remove" "preflight: removed owner container $owner_container binding port $sql_host_port"
                                    else
                                        print_error "Non-interactive and COMPOSE_REMOVE_ORPHANS=false: cannot auto-remove $owner_container. Exiting."
                                        exit 3
                                    fi
                                else
                            # Interactive prompt: ask to remove only that container
                            echo
                            print_info "Remove container $owner_container that is binding port $sql_host_port? (y/N)"
                            read -r resp || true
                            if [[ "$resp" =~ ^([yY][eE][sS]|[yY])$ ]]; then
                                docker rm -f "$owner_container" || true
                                audit_log "remove" "preflight: removed owner container $owner_container binding port $sql_host_port"
                                print_success "Removed $owner_container"
                            else
                                print_error "Please free port $sql_host_port or change SQLSERVER_PORT in your configuration. Aborting."
                                exit 3
                            fi
                        fi
                    else
                        print_error "No container owner found for port $sql_host_port; it may be a host process."
                        print_info "Diagnostic: sudo lsof -nP -iTCP:$sql_host_port -sTCP:LISTEN"
                        exit 3
                    fi
                fi
            fi

            if "${final_compose_cmd[@]}" up -d --no-build --pull never ${remove_orphans_flag} "${infra_services[@]}" <<< "$runtime_pins"; then
                print_success "Database service started"
            else
                print_warning "Failed to start infra services - continuing to full bring-up"
            fi

            # Wait for DB health/readiness
            if ! wait_for_database; then
                print_error "Database failed to become healthy. Cannot proceed with deployment."
                return 1
            fi

            # Detect orphan containers left by compose and suggest removal if any exist
            local orphan_list
            orphan_list=$(docker compose --env-file "$ENV_FILE" -f "$COMPOSE_FILE" ps --quiet --all 2>/dev/null | xargs -r docker inspect --format '{{.Name}} {{.State.Status}}' 2>/dev/null | grep -E "orphan|Exited|Created" || true)
            if [ -n "$orphan_list" ]; then
                print_warning "Found orphan or leftover containers that may interfere with startup:"
                echo "$orphan_list"
                print_info "Suggestion: run with --remove-orphans or manually remove the listed containers:"
                echo "  docker compose --env-file $ENV_FILE -f $COMPOSE_FILE up -d --remove-orphans"
            fi

            # Start API first, wait for it to become healthy, then start remaining services
            print_info "Starting API service first so it can initialize before frontend/workers"
            if "${final_compose_cmd[@]}" up -d --no-build --pull never api <<< "$runtime_pins"; then
                print_success "API container started (initial)"
            else
                print_warning "Failed to start API alone; will attempt full bring-up for all services"
            fi

            # Wait for API health endpoint before bringing up UI and workers
            if wait_for_api; then
                print_success "API reported Healthy via /health - starting remaining services"
            else
                print_warning "API did not become healthy within timeout. Proceeding to start remaining services anyway. Monitor API logs for issues."
            fi

            # Now start the remaining services (frontend, workers, etc.)
            if "${final_compose_cmd[@]}" up -d --no-build --pull never <<< "$runtime_pins"; then
                print_success "All containers started successfully"

                # Verify the docker-compose nginx-proxy is working
                if check_nginx_proxy; then
                    print_info "nginx proxy verification passed"
                else
                    print_error "nginx proxy verification FAILED - aborting deployment"
                    exit 2
                fi
            else
                print_error "Failed to start containers"
                exit 1
            fi
        else
            if "${final_compose_cmd[@]}" up -d --no-build --pull never <<< "$runtime_pins"; then
                print_success "Containers started successfully"
            else
                print_error "Failed to start containers"
                exit 1
            fi
        fi
    fi

    # Scaling: previously this ran `--scale orcaslicer-worker=$ORCA_WORKER_COUNT`
    # here for ORCA_WORKER_COUNT>1. That approach is gone (issue #1847): giving
    # Compose a single "orcaslicer-worker" service and scaling it produces
    # byte-identical replicas with no way to assign each a stable identity.
    # compose-generator.sh now renders N distinct orcaslicer-worker-1..N
    # services (each with its own Worker__InstanceId baked in) whenever
    # ORCA_WORKER_COUNT>1, and those are already started by the `up -d` calls
    # above -- no separate scale step is required.

    if [ "$DRY_RUN" = "true" ]; then
        print_info "Dry-run complete. No containers launched."
    else
        print_success "Step 3/3: Containers starting..."
        print_info "Waiting for all services to be healthy..."

        # Wait for containers to be healthy (with timeout)
        local max_wait=120  # 2 minutes total
        local wait_interval=5
        local elapsed=0
        local all_healthy=false

        while [ $elapsed -lt $max_wait ]; do
            # Check if all containers are healthy
        local unhealthy_count=$(dc ps --format json 2>/dev/null | grep -E '"Health":"(starting|unhealthy)"' | wc -l | tr -d ' ')

            if [ "$unhealthy_count" -eq 0 ]; then
                all_healthy=true
                print_success "All containers are healthy!"
                break
            fi

            # Show progress
            if [ $((elapsed % 15)) -eq 0 ]; then
                print_info "Still waiting for services to become healthy... ($elapsed seconds elapsed)"
                dc ps --format "table {{.Name}}\t{{.Status}}" 2>/dev/null | grep -E "starting|unhealthy" || true
            fi

            sleep $wait_interval
            elapsed=$((elapsed + wait_interval))
        done

        if [ "$all_healthy" = false ]; then
            print_warning "Some services may still be starting after ${max_wait}s. Checking detailed status..."
        fi

        # Reload nginx configuration to pick up any new service IPs from the deployment
        # This ensures DNS resolution is fresh and nginx uses correct upstream addresses
        if docker ps --format '{{.Names}}' | grep -q '^printfarmer-nginx-proxy$'; then
            print_info "Reloading nginx proxy configuration to pick up new service IPs..."
            if docker exec printfarmer-nginx-proxy nginx -s reload 2>/dev/null; then
                print_success "Nginx configuration reloaded successfully"
            else
                print_warning "Failed to reload nginx - container may not be fully started yet"
            fi
        fi
    fi
}


# Wait for database service to become healthy. Uses docker compose health status when available
wait_for_database() {
    # Only relevant for microservices where DB runs in compose
    if [ "$ARCHITECTURE" != "microservices" ]; then
        return 0
    fi

    print_info "Waiting for database service to be healthy (timeout: ${DB_WAIT_TIMEOUT:-300}s, increased for SQL Server)..."
    local timeout=${DB_WAIT_TIMEOUT:-300}
    local interval=3
    local elapsed=0

    # Use generic database service name (all providers use the same service)
    local db_service="database"

    while [ $elapsed -lt $timeout ]; do
        # Use docker compose ps JSON to look for Health or rely on container's port availability
        # Prefer checking container health status if available
        local health_state
        health_state=$(dc ps --format json 2>/dev/null | grep -o '"Name":"[^\"]*' | grep -o '[^\"]*$' | while read -r name; do
            # Match service by suffix
            if echo "$name" | grep -q "$db_service"; then
                docker inspect --format='{{json .State.Health.Status}}' "$name" 2>/dev/null || echo "unknown"
            fi
        done | head -n1 | tr -d '"') || true

        if [ "$health_state" = "healthy" ]; then
            print_success "Database ($db_service) reports healthy"
            return 0
        fi

        # As fallback, confirm the database is accepting connections
        if [ "${DB_PROVIDER:-postgres}" = "postgres" ]; then
            if postgres_readiness_check; then
                print_success "PostgreSQL is accepting connections"
                return 0
            fi
        elif [ "${DB_PROVIDER:-postgres}" = "sqlserver" ]; then
            if nc -z localhost ${SQLSERVER_PORT:-1433} 2>/dev/null; then
                print_success "SQL Server port ${SQLSERVER_PORT:-1433} reachable on localhost"
                return 0
            fi
        fi

        if [ $((elapsed % 15)) -eq 0 ]; then
            print_info "Still waiting for DB to become available... ($elapsed/$timeout seconds)"
            dc ps --format "table {{.Name}}\t{{.Status}}" 2>/dev/null | grep -E "starting|unhealthy|health" || true
        fi

        sleep $interval
        elapsed=$((elapsed + interval))
    done

    # Timeout reached - provide detailed diagnostics
    print_error "🔴 DATABASE HEALTH CHECK FAILED"
    print_error "Database did not become healthy within ${timeout}s timeout."
    print_error ""
    print_error "📊 DIAGNOSTIC INFORMATION:"
    print_error ""

    # Show container status
    print_error "Container Status:"
    dc ps --format "table {{.Name}}\t{{.Status}}\t{{.Health}}" 2>/dev/null || true
    print_error ""

    # Show logs from database container
    print_error "Recent Database Logs (last 50 lines):"
    dc logs database --tail 50 2>/dev/null || true
    print_error ""

    # SQL Server specific diagnostics
    if [ "${DB_PROVIDER:-postgres}" = "sqlserver" ]; then
        print_error "🔍 SQL SERVER SPECIFIC CHECKS:"
        print_error "- SA password complexity: Ensure MSSQL_SA_PASSWORD meets requirements"
        print_error "  (minimum 8 chars, uppercase, lowercase, number, special char)"
        print_error "- Check if port 1433 is in use: sudo lsof -i :1433"
        print_error "- Verify SA_PASSWORD in .env is correct: grep MSSQL_SA_PASSWORD .env"
        print_error ""
        print_error "Try restarting with a new strong password:"
        print_error "  rm .env 2>/dev/null"
        print_error "  ./scripts/deploy-docker.sh  # Let script generate new password"
    fi

    # Generic diagnostics
    print_error "🔧 TROUBLESHOOTING STEPS:"
    print_error "1. Check available disk space: df -h"
    print_error "2. Verify Docker daemon is running: docker ps"
    print_error "3. Check for port conflicts:"
    print_error "   - PostgreSQL: sudo lsof -i :5432"
    print_error "   - SQL Server: sudo lsof -i :1433"
    print_error "4. Check Docker logs for the database container:"
    print_error "   docker compose logs database"
    print_error "5. Increase timeout if on slow system:"
    print_error "   DB_WAIT_TIMEOUT=600 ./scripts/deploy-docker.sh"
    print_error "6. Clean up and retry:"
    print_error "   docker compose down -v"
    print_error "   ./scripts/deploy-docker.sh"
    print_error ""

    return 1
}


# List candidate orphan containers for the current compose project
list_orphan_containers() {
    # Return containers that are associated with the compose project label but not present in compose ps
    local project_label
    project_label=$(docker compose --env-file "$ENV_FILE" -f "$COMPOSE_FILE" ps --format '{{.Name}}' 2>/dev/null | sed 's/\///' | awk -F'_' '{print $1}' | head -n1 || true)
    # Fallback label
    project_label=${project_label:-pfarm}

    # Compose-known names
    docker compose --env-file "$ENV_FILE" -f "$COMPOSE_FILE" ps --format '{{.Name}}' 2>/dev/null | sort > /tmp/compose_names.txt || true
    # All docker names with compose project label
    docker ps -a --filter "label=com.docker.compose.project=$project_label" --format '{{.Names}}' | sort > /tmp/docker_names.txt || true

    comm -23 /tmp/docker_names.txt /tmp/compose_names.txt || true
}

# Prompt to remove listed orphan containers (interactive)
prompt_remove_orphans() {
    local orphans
    orphans=$(list_orphan_containers)
    if [ -z "$orphans" ]; then
        return 0
    fi

    print_warning "Detected potential orphan containers:\n$orphans"
    if [ "$NON_INTERACTIVE" = "true" ]; then
        if [ "${COMPOSE_REMOVE_ORPHANS:-true}" = "true" ]; then
            print_info "Non-interactive and COMPOSE_REMOVE_ORPHANS=true: removing orphans"
            removed=""
            while IFS= read -r c; do
                docker rm -f "$c" || true
                removed="$removed $c"
            done <<< "$orphans"
            audit_log "remove" "non-interactive: removed orphan containers:$removed"
            return 0
        else
            print_info "Non-interactive and COMPOSE_REMOVE_ORPHANS=false: skipping orphan removal"
            return 0
        fi
    fi

    echo
    print_info "Would you like to remove these orphan containers?"
    select opt in "Remove all" "Show logs" "Skip"; do
        case $opt in
            "Remove all")
                removed=""
                while IFS= read -r c; do
                    docker rm -f "$c" || true
                    removed="$removed $c"
                done <<< "$orphans"
                audit_log "remove" "interactive: removed orphan containers:$removed"
                print_success "Removed orphan containers"
                break
                ;;
            "Show logs")
                while IFS= read -r c; do
                    print_info "Logs for $c:"; docker logs --tail 50 "$c" || true; echo; done <<< "$orphans"
                ;;
            "Skip")
                print_info "Skipping orphan removal"
                break
                ;;
        esac
    done
}

fetch_api_health_summary() {
    local base_url="$1"
    local status_var="$2"
    local desc_var="$3"
    local http_var="$4"
    local payload_var="$5"

    local health_url="${base_url%/}/health"
    local raw
    raw=$(curl -s --max-time 5 "$health_url" -w "\n%{http_code}" 2>/dev/null || true)

    if [ -z "$raw" ]; then
        printf -v "$status_var" ''
        printf -v "$desc_var" ''
        printf -v "$http_var" '000'
        printf -v "$payload_var" ''
        return 1
    fi

    local http_code
    http_code=$(printf '%s\n' "$raw" | tail -n1 | tr -d '\r')
    local body
    body=$(printf '%s\n' "$raw" | sed '$d')

    local status desc
    status=$(printf '%s' "$body" | grep -o '"status":"[^"]*"' | head -n1 | cut -d '"' -f4)
    desc=$(printf '%s' "$body" | grep -o '"description":"[^"]*"' | head -n1 | cut -d '"' -f4)

    printf -v "$status_var" '%s' "$status"
    printf -v "$desc_var" '%s' "$desc"
    printf -v "$http_var" '%s' "$http_code"
    printf -v "$payload_var" '%s' "$body"

    if [ -z "$body" ]; then
        return 1
    fi

    if [ -z "$status" ]; then
        return 2
    fi

    return 0
}

api_health_status_is_deployable() {
    local status="$1"
    [ "$status" = "Healthy" ] || [ "$status" = "Degraded" ]
}

wait_for_api() {
    print_info "Waiting for API to become ready (validated via /health)..."
    local timeout=${API_WAIT_TIMEOUT:-180}
    local interval=3
    local elapsed=0
    local api_base="http://localhost:${API_PORT:-5245}"
    local healthz_url="${api_base}/healthz"
    local last_detail_log=-999

    while [ $elapsed -lt $timeout ]; do
        # Check if API container is actually running
        local container_state=$(docker compose ps -q api 2>/dev/null | xargs -I {} docker inspect -f '{{.State.Running}}' {} 2>/dev/null || echo "false")
        if [ "$container_state" = "false" ]; then
            # Container is not running - check if it exited with an error
            local exit_code=$(docker compose ps -q api 2>/dev/null | xargs -I {} docker inspect -f '{{.State.ExitCode}}' {} 2>/dev/null || echo "0")
            if [ "$exit_code" != "0" ]; then
                print_error "API container exited with error code $exit_code (not running)"
                run_api_diagnostics "🩺 API Startup Diagnostics"
                print_info "Recent API container logs:"
                docker compose logs api --tail 100 2>/dev/null || true
                echo
                exit 2
            fi
        fi

        local health_status="" health_desc="" health_http="" health_payload=""
        if fetch_api_health_summary "$api_base" health_status health_desc health_http health_payload; then
            if api_health_status_is_deployable "$health_status"; then
                if [ "$health_status" = "Degraded" ]; then
                    print_warning "API is ready but /health reports Degraded (HTTP ${health_http:-200})."
                    [ -n "$health_desc" ] && print_info "Health description: $health_desc"
                else
                    print_success "API /health reports Healthy (HTTP ${health_http:-200})"
                fi
                return 0
            fi

            if [ $((elapsed - last_detail_log)) -ge 15 ]; then
                print_warning "API responded but dependencies still initializing (status=${health_status:-unknown}, http=${health_http:-n/a})."
                [ -n "$health_desc" ] && print_info "Health description: $health_desc"

                if [ -n "$health_payload" ]; then
                    print_info "Latest /health payload (truncated):"
                    printf '%s\n' "$health_payload" | head -n 20
                fi
                last_detail_log=$elapsed
            fi
        else
            if curl -sf "$healthz_url" >/dev/null 2>&1; then
                if [ $((elapsed - last_detail_log)) -ge 15 ]; then
                    print_info "Quick /healthz responded but /health not ready yet. Waiting for database connectivity..."
                    last_detail_log=$elapsed
                fi
            fi
        fi

        if [ $((elapsed % 15)) -eq 0 ]; then
            print_info "Still waiting for API to become ready... ($elapsed/$timeout seconds)"
            dc ps --format "table {{.Name}}\t{{.Status}}" 2>/dev/null | grep -E "api|frontend|orcaslicer" || true
        fi

        sleep $interval
        elapsed=$((elapsed + interval))
    done

    print_warning "Timeout waiting for API readiness after ${timeout}s. Proceeding with deployment but UI may show errors until API stabilizes."
    local fail_on_timeout=${API_FAIL_ON_TIMEOUT:-true}

    if [ "$fail_on_timeout" = "true" ] || [ "$fail_on_timeout" = "1" ]; then
        run_api_diagnostics "🩺 API Startup Diagnostics"
        print_error "API did not reach a deployable health status within ${timeout}s and API_FAIL_ON_TIMEOUT is enabled. Failing deployment."
        echo
        print_info "Useful diagnostic commands to investigate the API container:"
        echo "  docker compose --env-file $ENV_FILE ps"
        echo "  docker compose --env-file $ENV_FILE logs api --no-color --tail 200"
        echo "  docker compose --env-file $ENV_FILE logs api -f"
        echo "  docker compose --env-file $ENV_FILE exec api sh -c 'ls -la /app'  # inspect container filesystem"
        echo "  docker compose --env-file $ENV_FILE exec api sh -c 'cat /app/logs/*.log 2>/dev/null || true'"
        echo "  docker compose --env-file $ENV_FILE up -d --build api  # rebuild and restart API"
        echo
        exit 2
    fi

    run_api_diagnostics "🩺 API Startup Diagnostics"
    return 1
}

# Lightweight check to validate that the browser-facing origin (nginx-proxy)
# correctly forwards /api requests to the API service. This is useful to
# catch misconfigured nginx upstreams (e.g. stale 8080 references) early.
check_nginx_proxy() {
    # Only check for microservices deployments where nginx-proxy is expected
    if [ "$ARCHITECTURE" != "microservices" ]; then
        return 0
    fi

    local proxy_host
    proxy_host="$(http_probe_host)"
    local proxy_port=${HTTP_PORT:-8080}
    local proxy_url="http://$proxy_host:$proxy_port/api/healthz"
    print_info "Verifying nginx proxy forwards /api to API: $proxy_url"

    # For microservices in bridge mode, verify the docker-compose nginx-proxy
    # (which is what we're using for microservices deployments)
    local retries=${PROXY_VERIFY_RETRIES:-6}
    local interval=${PROXY_VERIFY_INTERVAL:-5}
    local attempt=1
    local proxy_response

    while [ $attempt -le $retries ]; do
        if proxy_response=$(curl -sf --max-time 3 "$proxy_url" 2>/dev/null); then
            if [[ "$proxy_response" == *'"status"'* ]] || grep -q '^OK$' <<< "$proxy_response"; then
                print_success "✓ nginx proxy appears to forward /api to API (HTTP ${proxy_port})"
                return 0
            else
                print_info "  Proxy returned non-JSON/OK response (attempt ${attempt}/${retries})"
                printf '%s\n' "$proxy_response" | sed -n '1,40p'
            fi
        else
            print_info "  No response from proxy (attempt ${attempt}/${retries})"
        fi
        attempt=$((attempt + 1))
        sleep $interval
    done

    print_warning "✗ nginx proxy check failed after ${retries} attempts. Check /deploy/nginx/nginx-proxy.conf and ensure upstream points to api:5245"
    print_info "Example checks:"
    print_info "  docker compose --env-file $ENV_FILE -f $COMPOSE_FILE ps"
    print_info "  docker compose --env-file $ENV_FILE -f $COMPOSE_FILE logs nginx-proxy --tail 50"
    print_info "  docker exec printfarmer-nginx-proxy nginx -T | sed -n '1,200p'"
    return 1
}

# Perform automatic initial admin setup
setup_initial_admin() {
    log_header "🔐 Setting Up Initial Admin User"

    if [ "$AUTO_ADMIN" != "true" ]; then
        log_info "Auto-admin setup disabled (use --auto-admin to enable)"
        return 0
    fi

    # Determine API URL (Docker-specific logic)
    local api_url
    if [ -n "${DOCKER_PORT:-}" ]; then
        api_url="http://localhost:${DOCKER_PORT}"
    else
        api_url="http://localhost:5245"
    fi

    # Wait for API to be ready (Docker-specific wait logic)
    log_info "Waiting for API to be ready at $api_url/api/setup/status..."
    local max_attempts=30
    local attempt=0
    while [ $attempt -lt $max_attempts ]; do
        if curl -s -f -m 2 "$api_url/api/setup/status" > /dev/null 2>&1; then
            log_success "API is ready"
            break
        fi
        attempt=$((attempt + 1))
        if [ $attempt -lt $max_attempts ]; then
            sleep 2
        fi
    done

    if [ $attempt -ge $max_attempts ]; then
        log_error "API did not become ready after $((max_attempts * 2)) seconds"
        return 1
    fi

    # Use provided credentials
    local admin_username="${AUTO_ADMIN_USERNAME:-admin}"
    local admin_password="${AUTO_ADMIN_PASSWORD:-}"
    local admin_email="${AUTO_ADMIN_EMAIL:-admin@printfarmer.local}"

    # Generate a strong password if not provided
    if [ -z "$admin_password" ]; then
        admin_password=$(openssl rand -base64 16 2>/dev/null | tr -d '=+/' | cut -c1-16 || echo "PrintFarmer2025!")
        log_info "Generated admin password: $admin_password"
    fi

    # Call the common function to create admin via API
    if create_initial_admin "$api_url" "$admin_username" "$admin_password" "$admin_email" "$PFARM__Setup__BootstrapSecret"; then
        if [ "${AUTO_ADMIN_PASSWORD:-}" = "" ]; then
            log_warn "Save the generated password: $admin_password"
        fi
        return 0
    else
        return 1
    fi
}

# Generate TLS certificates if HTTPS is enabled and certs don't exist.
# Uses scripts/generate-certs.sh if available, otherwise generates inline.
tls_certificate_is_valid() {
    local cert_dir="$1"
    local cert_file="$cert_dir/tls.crt"
    local key_file="$cert_dir/tls.key"
    local ca_file="$cert_dir/ca.crt"
    local fullchain_file="$cert_dir/tls-fullchain.crt"

    if [ ! -f "$cert_file" ] || [ ! -f "$key_file" ] || [ ! -f "$ca_file" ]; then
        return 1
    fi

    if ! openssl x509 -in "$cert_file" -noout -text 2>/dev/null | grep -q "CA:FALSE"; then
        return 1
    fi

    if ! openssl x509 -in "$cert_file" -noout -text 2>/dev/null | grep -q "TLS Web Server Authentication"; then
        return 1
    fi

    if [ ! -f "$fullchain_file" ]; then
        return 1
    fi

    if ! openssl verify -CAfile "$ca_file" "$cert_file" >/dev/null 2>&1; then
        return 1
    fi

    return 0
}

ensure_tls_certificates() {
    if [ "${HTTPS_PORT:-0}" = "0" ]; then
        return 0
    fi

    local cert_dir="./deploy/nginx/certs"
    local legacy_cert_dir="./nginx/certs"
    local legacy_nginx_dir="./nginx"
    if tls_certificate_is_valid "$cert_dir" \
        && { [ ! -d "$legacy_nginx_dir" ] || tls_certificate_is_valid "$legacy_cert_dir"; }; then
        print_info "TLS certificates already exist at $cert_dir and passed validation"
        return 0
    fi

    for stale_cert_dir in "$cert_dir" "$legacy_cert_dir"; do
        if [ -f "$stale_cert_dir/tls.crt" ] || [ -f "$stale_cert_dir/tls.key" ] || [ -f "$stale_cert_dir/tls-fullchain.crt" ]; then
            print_warning "Existing TLS certificates at $stale_cert_dir are invalid or incomplete; regenerating"
            rm -f "$stale_cert_dir/tls.crt" "$stale_cert_dir/tls.key" "$stale_cert_dir/tls-fullchain.crt" "$stale_cert_dir/ca.crt" "$stale_cert_dir/ca.cer" "$stale_cert_dir/ca.key" "$stale_cert_dir/ca.srl"
        fi
    done

    print_info "Generating TLS certificates for HTTPS (port $HTTPS_PORT)..."
    if [ -x "./scripts/generate-certs.sh" ]; then
        ./scripts/generate-certs.sh "$cert_dir"
    else
        (
        mkdir -p "$cert_dir" || exit $?
        local temp_dir
        temp_dir="$(mktemp -d)" || exit $?
        local ca_config="$temp_dir/ca.cnf"
        local server_config="$temp_dir/server.cnf"
        trap 'rm -rf -- "$temp_dir"' EXIT

        local san_entries=("localhost" "printfarmer.local" "127.0.0.1")
        local lan_ip=""
        lan_ip=$(hostname -I 2>/dev/null | awk '{print $1}' || true)
        if [ -z "$lan_ip" ] && command -v route >/dev/null 2>&1 && command -v ipconfig >/dev/null 2>&1; then
            local active_interface=""
            active_interface=$(route -n get default 2>/dev/null | awk '/interface:/{print $2; exit}' || true)
            if [ -n "$active_interface" ]; then
                lan_ip=$(ipconfig getifaddr "$active_interface" 2>/dev/null || true)
            fi
        fi
        if [ -n "$lan_ip" ]; then
            san_entries+=("$lan_ip")
        fi
        local tailscale_ip=""
        if command -v tailscale >/dev/null 2>&1; then
            tailscale_ip=$(tailscale ip -4 2>/dev/null | head -n1 || true)
        fi
        if [ -n "$tailscale_ip" ] && [ "$tailscale_ip" != "$lan_ip" ]; then
            san_entries+=("$tailscale_ip")
        fi

        cat > "$ca_config" <<EOF || exit $?
[ req ]
distinguished_name = dn
x509_extensions = v3_ca
prompt = no

[ dn ]
CN = PrintFarmer Local CA
O = PrintFarmer

[ v3_ca ]
basicConstraints = critical,CA:TRUE
keyUsage = critical,keyCertSign,cRLSign
subjectKeyIdentifier = hash
authorityKeyIdentifier = keyid:always,issuer
EOF

        {
            echo "[ req ]"
            echo "distinguished_name = dn"
            echo "req_extensions = v3_req"
            echo "prompt = no"
            echo
            echo "[ dn ]"
            echo "CN = PrintFarmer"
            echo "O = PrintFarmer"
            echo
            echo "[ v3_req ]"
            echo "basicConstraints = critical,CA:FALSE"
            echo "keyUsage = critical,digitalSignature,keyEncipherment"
            echo "extendedKeyUsage = serverAuth"
            echo "subjectAltName = @alt_names"
            echo "subjectKeyIdentifier = hash"
            echo
            echo "[ alt_names ]"

            local dns_index=1
            local ip_index=1
            local san
            for san in "${san_entries[@]}"; do
                if [[ "$san" =~ ^([0-9]{1,3}\.){3}[0-9]{1,3}$ ]]; then
                    echo "IP.${ip_index} = ${san}"
                    ip_index=$((ip_index + 1))
                else
                    echo "DNS.${dns_index} = ${san}"
                    dns_index=$((dns_index + 1))
                fi
            done
        } > "$server_config" || exit $?

        openssl genrsa -out "$cert_dir/ca.key" 4096 2>/dev/null || exit $?
        openssl req -x509 -new -key "$cert_dir/ca.key" -sha256 -days 825 \
            -out "$cert_dir/ca.crt" -config "$ca_config" 2>/dev/null || exit $?
        openssl genrsa -out "$cert_dir/tls.key" 2048 2>/dev/null || exit $?
        openssl req -new -key "$cert_dir/tls.key" -out "$temp_dir/tls.csr" \
            -config "$server_config" 2>/dev/null || exit $?
        openssl x509 -req -in "$temp_dir/tls.csr" -CA "$cert_dir/ca.crt" \
            -CAkey "$cert_dir/ca.key" -CAcreateserial -out "$cert_dir/tls.crt" \
            -days 365 -sha256 -extfile "$server_config" -extensions v3_req 2>/dev/null || exit $?
        cat "$cert_dir/tls.crt" "$cert_dir/ca.crt" > "$cert_dir/tls-fullchain.crt" || exit $?
        openssl x509 -in "$cert_dir/ca.crt" -outform der -out "$cert_dir/ca.cer" || exit $?
        chmod 600 "$cert_dir/ca.key" "$cert_dir/tls.key" || exit $?
        chmod 644 "$cert_dir/ca.crt" "$cert_dir/ca.cer" "$cert_dir/tls.crt" "$cert_dir/tls-fullchain.crt" || exit $?
        print_success "TLS certificates generated at $cert_dir"
        print_info "Install $cert_dir/ca.cer on iPhone/iPad and enable trust in Certificate Trust Settings."
        print_info "Do not install tls.crt on iPhone/iPad; if Settings shows a trusted certificate named 'PrintFarmer', remove it and trust 'PrintFarmer Local CA' instead."
        print_info "Users can open http://<host>/install-ca to download the CA."
        )
    fi
}

# Pre-create external storage directories with proper ownership on the host
# This ensures directories exist with correct permissions BEFORE containers try to mount them
# Otherwise, Docker creates them as root when bind-mounting, breaking appuser access
prepare_external_storage_directories() {
    # Skip if external storage is not enabled
    if [ "${USE_EXTERNAL_STORAGE:-no}" != "yes" ]; then
        print_info "External storage not enabled - skipping pre-creation"
        return 0
    fi

    print_header "📁 Pre-creating External Storage Directories"

    local current_user
    current_user=$(whoami)
    local current_uid
    current_uid=$(id -u)

    print_info "Current user: $current_user (UID: $current_uid)"
    print_info "Target ownership: Will be readable by appuser (UID 1001) inside containers"
    echo

    local paths_created=0
    local paths_failed=0

    # Array of paths to create: "path:description"
    local paths_to_create=()

    if [ -n "${EXTERNAL_MODELS_PATH:-}" ]; then
        paths_to_create+=("${EXTERNAL_MODELS_PATH}:3D Models")
    fi
    if [ -n "${EXTERNAL_GCODE_PATH:-}" ]; then
        paths_to_create+=("${EXTERNAL_GCODE_PATH}:G-code Files")
    fi
    if [ -n "${EXTERNAL_PROFILES_PATH:-}" ]; then
        paths_to_create+=("${EXTERNAL_PROFILES_PATH}:Slicer Profiles")
    fi
    if [ -n "${EXTERNAL_APP_DATA_PATH:-}" ]; then
        paths_to_create+=("${EXTERNAL_APP_DATA_PATH}:Application Data")
    fi
    if [ -n "${EXTERNAL_DATABASE_PATH:-}" ]; then
        paths_to_create+=("${EXTERNAL_DATABASE_PATH}:Database")
    fi

    if [ ${#paths_to_create[@]} -eq 0 ]; then
        print_info "No external storage paths configured"
        return 0
    fi

    for path_entry in "${paths_to_create[@]}"; do
        local path="${path_entry%:*}"
        local desc="${path_entry#*:}"

        if [ -z "$path" ]; then
            continue
        fi

        # Create parent directory if needed
        local parent_dir
        parent_dir=$(dirname "$path")

        if [ ! -d "$parent_dir" ]; then
            print_info "Creating parent directory: $parent_dir"
            if ! mkdir -p "$parent_dir" 2>/dev/null; then
                print_error "Failed to create parent directory: $parent_dir"
                print_info "  Reason: Permission denied or invalid path"
                print_info "  Try: mkdir -p '$parent_dir' && chmod 775 '$parent_dir'"
                ((paths_failed++))
                continue
            fi
        fi

        # Create the storage directory itself
        if [ ! -d "$path" ]; then
            print_info "Creating directory: [$desc] $path"
            if ! mkdir -p "$path" 2>/dev/null; then
                print_error "Failed to create directory: $path"
                ((paths_failed++))
                continue
            fi
            print_success "Created: $path"
            ((paths_created++))
        else
            print_info "Directory already exists: [$desc] $path"
        fi

        # Fix permissions to 775 (rwxrwxr-x) so both the host user and container appuser
        # can write when they share a common group (for example gid 1001 / docker).
        if ! chmod 775 "$path" 2>/dev/null; then
            print_warning "Could not set permissions on $path - may have restricted access"
            ((paths_failed++))
            continue
        fi

        # Check current ownership (informational, not enforced)
        local current_owner
        current_owner=$(ls -ld "$path" | awk '{print $3":"$4}')
        print_info "  Current ownership: $current_owner"
        print_info "  Permissions set to: 775 (rwxrwxr-x)"

        # Verify permissions are now correct
        local perms
        perms=$(stat -c '%a' "$path" 2>/dev/null || stat -f '%A' "$path" 2>/dev/null || echo "unknown")
        if [ "$perms" != "775" ] && [ "$perms" != "unknown" ]; then
            print_warning "Permission verification returned: $perms (expected 775)"
        else
            print_success "  Permissions verified ✓"
        fi
    done

    echo
    print_header "Storage Directory Preparation Summary"
    print_info "Directories created: $paths_created"

    if [ $paths_failed -gt 0 ]; then
        print_warning "Failed to create/prepare: $paths_failed directories"
        print_warning "⚠️  Some storage directories may not be accessible. Docker will attempt to create them as root."
        print_info "If containers fail to start or report permission errors:"
        echo "  1. Fix the paths manually: mkdir -p <path> && chmod 775 <path>"
        echo "  2. Or re-run: ./scripts/deploy-docker.sh (will retry pre-creation)"
        return 1
    else
        print_success "✓ All external storage directories ready"
        echo
        print_info "Directory ownership summary:"
        for path_entry in "${paths_to_create[@]}"; do
            local path="${path_entry%:*}"
            local desc="${path_entry#*:}"
            if [ -d "$path" ]; then
                local owner
                owner=$(ls -ld "$path" 2>/dev/null | awk '{print $3}')
                echo "  [$desc] $path - owned by $owner, perms 775 ✓"
            fi
        done
        return 0
    fi
}

# prepare_orcaslicer_worker_temp_directories() now lives in docker-utils.sh (sourced above)
# so scripts/ci/smoke-daily-validation-stack.sh can call the same helper when it boots the
# daily immutable-image validation stack directly via compose-generator.sh (issue #2174).

# Prepare pgAdmin volume directory and auto-configuration
prepare_pgadmin_setup() {
    # Skip if pgAdmin is not enabled
    if [ "${ENABLE_PGADMIN:-false}" != "true" ]; then
        return 0
    fi

    # Only configure if using PostgreSQL
    if [ "$DB_PROVIDER" != "postgres" ]; then
        print_info "pgAdmin configuration skipped (PostgreSQL not selected)"
        return 0
    fi

    print_header "🐘 Preparing pgAdmin Configuration"

    # Ensure pgAdmin volume directory exists with proper permissions
    local pgadmin_vol="${EXTERNAL_PGADMIN_PATH:-.volumes/printfarmer-pgadmin}"

    if [ ! -d "$pgadmin_vol" ]; then
        print_info "Creating pgAdmin volume directory: $pgadmin_vol"
        if ! mkdir -p "$pgadmin_vol" 2>/dev/null; then
            if ! sudo mkdir -p "$pgadmin_vol" 2>/dev/null; then
                print_warning "Could not create pgAdmin volume directory"
                return 1
            fi
        fi
    fi

    # Fix permissions for pgAdmin container (pgadmin user is uid 5050 in the container)
    # Docker maps to the host user, but we need world-writable for safety
    if ! chmod 777 "$pgadmin_vol" 2>/dev/null; then
        print_info "Attempting to fix permissions with sudo..."
        if ! sudo chmod 777 "$pgadmin_vol" 2>/dev/null; then
            print_warning "Could not set optimal permissions on $pgadmin_vol"
            print_info "  Try: sudo chmod 777 $pgadmin_vol"
        fi
    fi
    print_success "pgAdmin volume directory ready: $pgadmin_vol"

    # Generate pgAdmin servers.json configuration to auto-register the PostgreSQL database
    generate_pgadmin_servers_config || return 1

    echo
    return 0
}

# Generate pgAdmin servers.json configuration with auto-registered PostgreSQL server
generate_pgadmin_servers_config() {
    local pgadmin_vol="${EXTERNAL_PGADMIN_PATH:-.volumes/printfarmer-pgadmin}"
    local servers_config="$pgadmin_vol/servers.json"

    print_info "Generating pgAdmin PostgreSQL server configuration: $servers_config"

    # Get database connection details from environment
    local db_host="${POSTGRES_HOST:-database}"
    local db_port="${POSTGRES_PORT:-5432}"
    local db_user="${POSTGRES_USER:-postgres}"
    local db_name="${POSTGRES_DB:-printfarmer}"

    # Create servers.json in correct format per pgAdmin documentation
    # See: https://www.pgadmin.org/docs/pgadmin4/latest/import_export_servers.html#json-format
    # Note: Password fields cannot be imported/exported - user must enter manually
    cat > "$servers_config" << 'EOF'
{
    "Servers": {
        "1": {
            "Name": "PrintFarmer PostgreSQL",
            "Group": "Servers",
            "Port": DB_PORT,
            "Username": "DB_USER",
            "Host": "DB_HOST",
            "MaintenanceDB": "postgres",
            "ConnectionParameters": {
                "sslmode": "prefer"
            },
            "Comment": "PrintFarmer database server - password must be entered manually on first connection"
        }
    }
}
EOF

    # Replace placeholders with actual values
    sed -i "s|\"DB_HOST\"|\"$db_host\"|g" "$servers_config"
    sed -i "s|DB_PORT|$db_port|g" "$servers_config"
    sed -i "s|\"DB_USER\"|\"$db_user\"|g" "$servers_config"

    print_success "pgAdmin servers configuration generated"
    return 0
}

# Validate external storage directories have correct permissions
# Returns 0 if all directories are properly configured, 1 if any issues found
validate_external_storage_permissions() {
    # Skip if external storage is not enabled
    if [ "${USE_EXTERNAL_STORAGE:-no}" != "yes" ]; then
        return 0
    fi

    print_header "🔐 Validating External Storage Permissions"

    local validation_passed=true
    local total_dirs=0
    local valid_dirs=0
    local invalid_dirs=0

    # Array of paths to validate: "path:description"
    local paths_to_validate=()

    if [ -n "${EXTERNAL_MODELS_PATH:-}" ]; then
        paths_to_validate+=("${EXTERNAL_MODELS_PATH}:3D Models")
    fi
    if [ -n "${EXTERNAL_GCODE_PATH:-}" ]; then
        paths_to_validate+=("${EXTERNAL_GCODE_PATH}:G-code Files")
    fi
    if [ -n "${EXTERNAL_PROFILES_PATH:-}" ]; then
        paths_to_validate+=("${EXTERNAL_PROFILES_PATH}:Slicer Profiles")
    fi
    if [ -n "${EXTERNAL_APP_DATA_PATH:-}" ]; then
        paths_to_validate+=("${EXTERNAL_APP_DATA_PATH}:Application Data")
    fi
    if [ -n "${EXTERNAL_DATABASE_PATH:-}" ]; then
        paths_to_validate+=("${EXTERNAL_DATABASE_PATH}:Database")
    fi
    if [ -n "${EXTERNAL_DATAPROTECTION_PATH:-}" ]; then
        paths_to_validate+=("${EXTERNAL_DATAPROTECTION_PATH}:Data Protection Keys")
    fi

    if [ ${#paths_to_validate[@]} -eq 0 ]; then
        return 0
    fi

    echo "Checking external storage directories..."
    echo

    for path_entry in "${paths_to_validate[@]}"; do
        local path="${path_entry%:*}"
        local desc="${path_entry#*:}"
        ((total_dirs++))

        if [ -z "$path" ]; then
            continue
        fi

        # Skip database directory validation - ownership will be changed by database provider
        if [ "$desc" = "Database" ]; then
            print_info "⊘ [$desc] $path (skipped - ownership managed by database provider)"
            ((valid_dirs++))
            continue
        fi

        if [ ! -d "$path" ]; then
            print_error "✗ [$desc] Directory not found: $path"
            ((invalid_dirs++))
            validation_passed=false
            continue
        fi

        # Container-mounted directories (G-code, Models, Profiles, Data Protection Keys)
        # are chown'd by the container entrypoint at startup. The deploy user doesn't
        # need write access — only verify the directory exists and is readable.
        case "$desc" in
            "G-code Files"|"3D Models"|"Slicer Profiles"|"Data Protection Keys")
                print_success "✓ [$desc] $path (exists - container manages permissions)"
                ((valid_dirs++))
                continue
                ;;
        esac

        # For remaining directories, check if readable and writable by current user
        if [ ! -r "$path" ]; then
            print_error "✗ [$desc] Directory not readable: $path"
            ((invalid_dirs++))
            validation_passed=false
            continue
        fi

        if [ ! -w "$path" ]; then
            print_error "✗ [$desc] Directory not writable: $path"
            print_info "   Run: sudo chmod 775 '$path' to fix permissions"
            ((invalid_dirs++))
            validation_passed=false
            continue
        fi

        # Check permissions
        local perms
        perms=$(stat -c '%a' "$path" 2>/dev/null || stat -f '%A' "$path" 2>/dev/null || echo "unknown")

        # Acceptable permissions: 775 (optimal), 755 (owner-only write), 777 (permissive)
        if [[ "$perms" =~ ^(755|777|775)$ ]]; then
            local owner
            owner=$(ls -ld "$path" 2>/dev/null | awk '{print $3}')
            print_success "✓ [$desc] $path"
            echo "    Owner: $owner, Permissions: $perms"
            ((valid_dirs++))
        else
            print_warning "⚠ [$desc] Unexpected permissions: $path"
            echo "    Expected: 775, 755, or 777"
            local perms_octal
            perms_octal=$(stat -c '%a' "$path" 2>/dev/null || stat -f '%OLp' "$path" 2>/dev/null | tail -c 4 || echo "unknown")
            echo "    Current: $perms_octal"
            print_info "   Run: sudo chmod 775 '$path' to fix permissions"
            ((invalid_dirs++))
            validation_passed=false
        fi
    done

    echo
    print_header "Storage Permission Validation Summary"
    print_info "Total directories: $total_dirs"
    print_info "Valid: $valid_dirs"
    print_info "Invalid/Inaccessible: $invalid_dirs"

    if [ "$validation_passed" = true ]; then
        print_success "✓ All external storage directories have correct permissions"
        return 0
    else
        print_error "✗ Some external storage directories have permission issues"
        echo
        print_warning "Fix permission issues before deployment:"
        echo "  • For user-owned directories: chmod 775 <path>"
        echo "  • For root-owned directories: sudo chmod 775 <path>"
        echo "  • Or re-run: ./scripts/deploy-docker.sh (will attempt to fix)"
        return 1
    fi
}

# Verify deployment
verify_deployment() {
    print_header "🔍 Verifying Deployment"

    if [ "$DRY_RUN" = "true" ]; then
        print_info "Dry-run mode: skipping live deployment verification."
        return 0
    fi

    local proxy_host
    proxy_host="$(http_probe_host)"
    local api_url="http://$proxy_host:$HTTP_PORT"
    if [ "$ARCHITECTURE" = "microservices" ]; then
        local direct_api_url="http://localhost:$API_PORT"
    fi

    print_info "Checking container status..."
    dc ps
    echo

    print_info "Running comprehensive health checks..."
    local health_check_failed=false

    # Test basic health endpoint
    print_info "Testing basic health endpoint..."
    local basic_health=$(curl -s "$api_url/healthz" 2>/dev/null)
    if [ -n "$basic_health" ] && (echo "$basic_health" | grep -q '"status":"ok"' || echo "$basic_health" | grep -q '^OK$'); then
        print_success "✓ Basic health check: OK"
    else
        print_warning "✗ Basic health check: FAILED (endpoint not responding or unexpected response)"
        if [ -n "$basic_health" ]; then
            print_info "Expected: JSON with \"status\":\"ok\" or plain OK"
            print_info "Actual: $basic_health"
        fi
        health_check_failed=true
    fi

    # Test comprehensive health endpoint
    print_info "Testing comprehensive health endpoint..."
    local health_json=$(curl -s "$api_url/health" 2>/dev/null)

    if [ -n "$health_json" ]; then
        # Check if it's JSON or simple text response
        if echo "$health_json" | grep -q '^{'; then
            # JSON response
            local health_status=$(echo "$health_json" | grep -o '"status":"[^"]*"' | head -1 | cut -d '"' -f4)

            if [ "$health_status" = "Healthy" ]; then
                print_success "✓ Comprehensive health check: Healthy"

                # Parse and display key health metrics
                if command -v jq >/dev/null 2>&1; then
                    print_info "Health check details:"
                    echo "$health_json" | jq -r '
                        .results | to_entries[] |
                        "  • \(.key): \(.value.description // .value.status // "OK")"
                    ' 2>/dev/null || true
                fi
            else
                print_warning "✗ Comprehensive health check: Status = ${health_status:-unknown}"
                print_info "Expected: JSON with \"status\":\"Healthy\" and detailed results"
                print_info "Actual response:"
                if command -v jq >/dev/null 2>&1; then
                    echo "$health_json" | jq '.' 2>/dev/null || echo "$health_json"
                else
                    echo "$health_json"
                fi
                health_check_failed=true
            fi
        elif echo "$health_json" | grep -q '^OK$'; then
            # Simple "OK" response
            print_success "✓ Comprehensive health check: OK"
        else
            print_warning "✗ Comprehensive health check: Unexpected response"
            print_info "Full health check result:"
            echo "$health_json"
            health_check_failed=true
        fi
    else
        print_warning "✗ Comprehensive health check: FAILED (no response)"

        # Retry once after brief delay
        print_info "Retrying after 5 seconds..."
        sleep 5
        health_json=$(curl -s "$api_url/health" 2>/dev/null)
        if [ -n "$health_json" ] && echo "$health_json" | grep -q '"status":"Healthy"'; then
            print_success "✓ Comprehensive health check: OK (after retry)"
        else
            print_warning "✗ Still failing - services may need more time to start"
            print_info "Tip: Run 'docker compose --env-file $ENV_FILE logs api' to see API logs"
            health_check_failed=true
        fi
    fi

    # Test an anonymous API endpoint without depending on catalog authorization policy.
    print_info "Testing API endpoints..."
    local endpoint_response=$(curl -s -w "\n%{http_code}" "$api_url/api/setup/status" 2>&1)
    local endpoint_body=$(echo "$endpoint_response" | head -n -1)
    local endpoint_status=$(echo "$endpoint_response" | tail -n 1)

    if [ "$endpoint_status" = "200" ] && echo "$endpoint_body" | grep -q '"needsSetup"'; then
        print_success "✓ API endpoints: OK (/api/setup/status)"
    else
        print_warning "✗ API endpoints: Failed"
        print_info "  HTTP Status: $endpoint_status"
        if [ -n "$endpoint_body" ]; then
            # Show first line of error response
            local error_line=$(echo "$endpoint_body" | head -n 1)
            print_info "  Response: ${error_line:0:120}"
        fi
        health_check_failed=true
    fi

    # Test worker health if enabled
    if [ "$ENABLE_ORCA_WORKER" = "yes" ]; then
        print_info "Testing OrcaSlicer worker..."
        local orca_checked=false
        local orca_container=""

        # Get the first OrcaSlicer worker container. With ORCA_WORKER_COUNT=1
        # the service is still named "orcaslicer-worker"; with count>1, N
        # distinct services are rendered instead (issue #1847), named
        # orcaslicer-worker-1..N, so probe -1 as representative.
        local orca_service="orcaslicer-worker"
        if [ "${ORCA_WORKER_COUNT:-1}" -gt 1 ]; then
            orca_service="orcaslicer-worker-1"
        fi
        orca_container=$(dc ps -q "$orca_service" 2>/dev/null | head -1)

        if [ -n "$orca_container" ]; then
            # Check container health via docker compose exec
            if dc exec -T "$orca_service" curl -sf "http://localhost:8080/healthz" >/dev/null 2>&1; then
                print_success "✓ OrcaSlicer worker: Healthy"
                orca_checked=true
            fi
        fi

        # Fallback: try localhost:port (works when worker port is bound to host)
        if [ "$orca_checked" = false ] && curl -sf "http://localhost:${ORCA_HOST_PORT:-8080}/healthz" >/dev/null 2>&1; then
            print_success "✓ OrcaSlicer worker: Healthy"
            orca_checked=true
        fi

        if [ "$orca_checked" = false ]; then
            print_warning "✗ OrcaSlicer worker: Not responding"
            print_info "  (Worker may still be starting. Check 'docker-compose -f $COMPOSE_FILE ps' and logs for details)"
            health_check_failed=true
        fi

        # Slicer-host always accompanies orca-worker
        print_info "Testing slicer-host..."
        local slicer_host_checked=false

        if dc exec -T slicer-host curl -sf "http://localhost:5246/healthz" >/dev/null 2>&1; then
            print_success "✓ Slicer host: Healthy"
            slicer_host_checked=true
        fi

        if [ "$slicer_host_checked" = false ]; then
            print_warning "✗ Slicer host: Not responding"
            print_info "  (Slicer host may still be starting. Check 'docker-compose -f $COMPOSE_FILE ps' and logs for details)"
            health_check_failed=true
        fi
    fi

    # Test pgAdmin health if enabled
    if [ "$ENABLE_PGADMIN" = "true" ] && [ "$DB_PROVIDER" = "postgres" ]; then
        print_info "Testing pgAdmin..."
        local pgadmin_checked=false

        # Check if pgAdmin container is running
        if docker ps --format '{{.Names}}' | grep -q "^printfarmer-pgadmin$"; then
            # Try to reach the pgAdmin health endpoint
            if curl -sf "http://localhost:5050/pgadmin/misc/ping" >/dev/null 2>&1; then
                print_success "✓ pgAdmin: Healthy"
                pgadmin_checked=true
            fi
        fi

        if [ "$pgadmin_checked" = false ]; then
            print_warning "✗ pgAdmin: Not responding"
            print_info "  (pgAdmin may still be starting. Check 'docker-compose -f $COMPOSE_FILE ps' and logs for details)"
            print_info "  URL: http://localhost:5050/pgadmin"
            health_check_failed=true
        fi
    fi

    local proxy_port=${HTTP_PORT:-8080}
    local proxy_url="http://$proxy_host:$proxy_port"

    print_info "Verifying browser-origin proxy: $proxy_url/api/setup/status"
    local proxy_retries=${API_HEALTH_RETRIES:-60}
    local proxy_interval=${API_HEALTH_INTERVAL:-5}
    local p_attempt=1
    local proxy_ok=false
    while [ $p_attempt -le $proxy_retries ]; do
        # Use short timeout to keep checks responsive
        # Capture HTTP status and Content-Type header for better diagnostics
        proxy_status=$(curl -s -o /tmp/_proxy_body -w "%{http_code}" -m 3 "$proxy_url/api/setup/status" 2>/dev/null || echo "000")
        proxy_ct=$(curl -sI -m 3 "$proxy_url/api/setup/status" 2>/dev/null | tr -d '\r' | awk -F": " '/Content-Type/{print $2; exit}') || proxy_ct=""

        if [ "$proxy_status" = "000" ]; then
            print_info "  No response from proxy (attempt ${p_attempt}/${proxy_retries})"
        else
            # Read a small snippet of the body for diagnostics
            proxy_snippet=$(head -c 1024 /tmp/_proxy_body | sed -n '1,20p' | sed -e 's/\x0/ /g') || proxy_snippet=""
            if echo "$proxy_snippet" | grep -q '^{'; then
                proxy_ok=true
                print_success "✓ Browser-origin proxy responding with JSON (HTTP ${proxy_status}, after ${p_attempt} attempt(s))"
                break
            else
                if echo "$proxy_snippet" | grep -qi '^<!doctype\|^<html'; then
                    print_info "  Proxy returned HTML (SPA) - proxy may be serving static site instead of routing /api (HTTP ${proxy_status}, Content-Type: ${proxy_ct})"
                else
                    print_info "  Proxy returned non-JSON response (HTTP ${proxy_status}, Content-Type: ${proxy_ct})"
                fi
                if [ -n "$proxy_snippet" ]; then
                    print_info "  Response snippet (first 1KB):"
                    echo "$proxy_snippet" | sed 's/^/    /'
                fi
            fi
        fi

        p_attempt=$((p_attempt + 1))
        sleep $proxy_interval
    done

    if [ "$proxy_ok" = false ]; then
        print_warning "✗ Browser-origin proxy did not return JSON after ${proxy_retries} attempts"
        print_info "Tip: Ensure the frontend/proxy is bound to host port $proxy_port and is routing /api to the API. Example host URL: http://$proxy_host:$proxy_port/api/setup/status"
        print_info "Common fixes:"
        print_info "  • If you're using microservices, ensure nginx-proxy is started and bound to the host port and that its config proxies /api -> api:5245."
        print_info "  • If nginx-proxy is not present, access the API locally on API port: http://localhost:$API_PORT/api/setup/status"
        print_info "  • If you see HTML, the request is hitting the frontend directly; either remap ports so nginx-proxy wins or configure frontend to not bind host ports in microservices mode."
        health_check_failed=true
    fi

    echo
    if [ "$health_check_failed" = true ]; then
        run_api_diagnostics "🩺 API Health Diagnostics"
        print_warning "⚠️  Some health checks failed. Services may still be initializing."
        print_info "Wait a few moments and check manually:"
        print_info "  • Health: curl http://$proxy_host:$HTTP_PORT/health | jq"
        print_info "  • Logs:   docker compose --env-file $ENV_FILE logs -f"
        echo
        return 1
    else
        print_success "✅ All health checks passed!"
        echo
        return 0
    fi
}

# Display final information
display_final_info() {
    local verification_passed="${1:-true}"

    print_header "🎉 Deployment Complete"

    if [ "$DRY_RUN" = "true" ]; then
        print_success "Dry-run summary (no containers started)"
    else
        if [ "$verification_passed" = true ]; then
            print_success "✅ PrintFarmer is now running and healthy!"
        else
            print_warning "⚠️  PrintFarmer is deployed but some health checks failed"
            print_info "Services may still be initializing - check status below"
        fi
    fi
    echo

    # Determine the hostname/IP to show in URLs
    local SERVER_HOST="${SERVER_HOST:-localhost}"
    if [ "$SERVER_HOST" = "localhost" ] && { [ "${DEPLOYING_TO_LINUX:-no}" = "yes" ] || [ "$OS" = "linux" ]; }; then
        # Try to get the primary IP address
        if command -v hostname >/dev/null 2>&1; then
            # Try hostname -I first (works on most Linux)
            local detected_ip=$(hostname -I 2>/dev/null | awk '{print $1}')
            if [ -z "$detected_ip" ]; then
                # Fallback: try ip route (works on most Linux)
                detected_ip=$(ip route get 1 2>/dev/null | awk '{print $7; exit}')
            fi
            if [ -z "$detected_ip" ]; then
                # Fallback: try hostname -i
                detected_ip=$(hostname -i 2>/dev/null | awk '{print $1}')
            fi
            if [ -n "$detected_ip" ] && [ "$detected_ip" != "127.0.0.1" ]; then
                SERVER_HOST="$detected_ip"
            else
                # Last resort: use hostname
                SERVER_HOST=$(hostname 2>/dev/null || echo "localhost")
            fi
        fi
    fi

    local tls_enabled=true
    if [ "${HTTPS_PORT:-0}" = "0" ] || { [ "${INSTALLER_LAB:-false}" = "true" ] && [ "${HTTP_ONLY:-false}" = "true" ]; }; then
        tls_enabled=false
    fi

    echo -e "${GREEN}Access URLs:${NC}"
    local http_bind_address="${BIND_ADDRESS:-0.0.0.0}"
    if [ "${INSTALLER_LAB:-false}" = "true" ] && [ "${HTTP_ONLY:-false}" = "true" ]; then
        http_bind_address="127.0.0.1"
    fi
    local http_local_only=false
    local http_host="$http_bind_address"
    case "$http_bind_address" in
        127.*)
            http_local_only=true
            http_host="$(http_probe_host)"
            echo -e "${BLUE}  🌐 Local-only HTTP: http://$http_host:$HTTP_PORT${NC}"
            ;;
        *)
            if [ "$http_bind_address" = "0.0.0.0" ]; then
                http_host="$SERVER_HOST"
            fi
            echo -e "${BLUE}  🌐 Web Interface (HTTP): http://$http_host:$HTTP_PORT${NC}"
            ;;
    esac
    echo -e "${BLUE}  🔑 Passkeys: ${WebAuthn__Origin}${NC}"

    if [ "$tls_enabled" = true ]; then
        echo -e "${BLUE}  🔒 Web Interface (LAN, HTTPS): https://$SERVER_HOST:$HTTPS_PORT${NC}"
        echo -e "${BLUE}  ❤️  Health Check (HTTPS): https://$SERVER_HOST:$HTTPS_PORT/healthz${NC}"
        print_info "For private-CA HTTPS, transfer only deploy/nginx/certs/ca.cer through a trusted channel and verify it before trusting it."
    else
        if [ "$http_local_only" = true ]; then
            print_warning "TLS is disabled: local-only HTTP on $http_bind_address:$HTTP_PORT; no LAN access."
        else
            print_warning "TLS is disabled: HTTP is available on $http_bind_address:$HTTP_PORT. Use HTTPS to protect credentials in transit."
        fi
    fi

    if [ "$ARCHITECTURE" = "microservices" ]; then
        echo -e "${BLUE}  🔧 Direct API (local-only): http://localhost:$API_PORT${NC}"
    fi

    echo -e "${BLUE}  ❤️  Health Check (HTTP): http://$http_host:$HTTP_PORT/healthz${NC}"

    # Show pgAdmin URL if enabled
    if [ "$ENABLE_PGADMIN" = "true" ] && [ "$DRY_RUN" != "true" ]; then
        echo -e "${BLUE}  🐘 pgAdmin (local-only): http://localhost:5050/pgadmin${NC}"
        echo -e "       ${YELLOW}Credentials: ${AUTO_ADMIN_USERNAME:-admin} / ${AUTO_ADMIN_EMAIL:-admin@printfarmer.local}${NC}"
    fi

    echo

    echo -e "${GREEN}Management Commands:${NC}"
    echo -e "${BLUE}  • View status:    docker compose --env-file $ENV_FILE ps${NC}"
    if [ "$DRY_RUN" != "true" ]; then
        echo -e "${BLUE}  • View logs:      docker compose --env-file $ENV_FILE logs -f${NC}"
        echo -e "${BLUE}  • Stop services:  docker compose --env-file $ENV_FILE down${NC}"
        echo -e "${BLUE}  • Update/restart: docker compose --env-file $ENV_FILE up -d --build${NC}"
    else
        echo -e "${BLUE}  • (Dry-run) To deploy: docker compose --env-file $ENV_FILE up -d --build${NC}"
    fi
    echo

    if [ "$ENABLE_DISCOVERY" = "yes" ]; then
        echo -e "${GREEN}Network Discovery:${NC}"
        echo -e "${BLUE}  • Configured ranges: $NETWORK_RANGES${NC}"
        if [ "$OS" = "macos" ]; then
            print_warning "  Note: macOS Docker may have limited WiFi device access"
        fi
        echo
    fi

    echo -e "${GREEN}Distributed Slicing:${NC}"
    echo -e "${BLUE}  • Enabled: $ENABLE_DISTRIBUTED_SLICING${NC}"
    if [ "$ENABLE_DISTRIBUTED_SLICING" = "true" ]; then
        echo -e "${BLUE}  • Orca Workers: $ORCA_WORKER_COUNT (enabled: $ENABLE_ORCA_WORKER)${NC}"
        print_calibration_status_line
    fi


    echo -e "${GREEN}Configuration Files:${NC}"
    echo -e "${BLUE}  • Environment: $ENV_FILE${NC}"
    echo -e "${BLUE}  • Compose: $COMPOSE_FILE${NC}"
    echo

    # Troubleshooting section
    if [ "$DRY_RUN" != "true" ]; then
        echo -e "${YELLOW}Troubleshooting:${NC}"
        echo -e "${BLUE}  • Check container status: docker compose --env-file $ENV_FILE ps${NC}"
        echo -e "${BLUE}  • View all logs: docker compose --env-file $ENV_FILE logs${NC}"
        echo -e "${BLUE}  • Check specific service: docker compose --env-file $ENV_FILE logs api${NC}"
        echo -e "${BLUE}  • Restart a service: docker compose --env-file $ENV_FILE restart api${NC}"

        # Show additional help if verification failed
        if [ "$verification_passed" = false ]; then
            echo
            echo -e "${YELLOW}⚠️  Health Check Failures - Common Solutions:${NC}"
            echo -e "${BLUE}  1. Check API container logs:${NC}"
            echo -e "     docker compose --env-file $ENV_FILE logs api | tail -50"
            echo -e "${BLUE}  2. Check if API crashed (exit code):${NC}"
            echo -e "     docker ps -a | grep api"
            echo -e "${BLUE}  3. Restart API container:${NC}"
            echo -e "     docker compose --env-file $ENV_FILE restart api"
            echo -e "${BLUE}  4. Rebuild and restart:${NC}"
            echo -e "     docker compose --env-file $ENV_FILE up -d --build api"
            echo -e "${BLUE}  5. Check health manually (wait 30s then):${NC}"
            echo -e "     curl http://$(http_probe_host):$HTTP_PORT/health | jq"
        fi

        # Port 80 specific troubleshooting
        if [ "$HTTP_PORT" = "80" ]; then
            echo
            echo -e "${YELLOW}Port 80 Notes:${NC}"
            echo -e "${BLUE}  • Requires elevated privileges on Linux${NC}"
            echo -e "${BLUE}  • Check if port is bound: sudo netstat -tlnp | grep :80${NC}"
            echo -e "${BLUE}  • If connection refused, check firewall: sudo ufw status${NC}"
        fi

        # Remote access troubleshooting
        if [ "$SERVER_HOST" != "localhost" ]; then
            echo
            echo -e "${YELLOW}Remote Access Notes:${NC}"
            if [ "$tls_enabled" = true ]; then
                echo -e "${BLUE}  • Ensure firewall allows HTTPS port $HTTPS_PORT for intended clients${NC}"
            fi
            if [ "$http_local_only" = false ]; then
                echo -e "${BLUE}  • Ensure firewall allows HTTP port $HTTP_PORT for intended clients; HTTPS is recommended${NC}"
            else
                echo -e "${BLUE}  • HTTP port $HTTP_PORT is local-only; opening firewall ports does not enable LAN access${NC}"
            fi
            echo -e "${BLUE}  • Direct API port $API_PORT is local-only${NC}"
            echo -e "${BLUE}  • Test from server: curl http://$(http_probe_host):$HTTP_PORT/healthz${NC}"
            echo -e "${BLUE}  • Check Docker networks: docker network ls${NC}"
        fi
        echo
    fi

    print_info "For troubleshooting, see: DOCKER_DEPLOYMENT.md"
    print_info "For local development, see: LOCAL_DEVELOPMENT.md"
}

# Redeploy existing deployment with rebuild
redeploy_existing() {
    print_header "🔄 Redeploying PrintFarmer (Rebuild Mode)"

    # Check if previous config exists
    if [ ! -f "$CONFIG_FILE" ]; then
        print_error "No previous deployment configuration found!"
        print_info "File expected: $CONFIG_FILE"
        print_info "Please run a full deployment first: ./scripts/deploy-docker.sh"
        exit 1
    fi

    print_info "Loading previous deployment configuration..."
    # Explicit caller overrides must survive the source here too, otherwise
    # `ENABLE_ORCA_WORKER=yes ... --redeploy` is silently ignored and the stale
    # value is written straight back out by save_deployment_config (issue #1258).
    capture_config_overrides
    # shellcheck disable=SC1090
    source "$CONFIG_FILE"
    load_webauthn_configuration_source || exit 1
    validate_deployment_network || exit 1
    apply_discovery_override
    enforce_supported_orcaslicer_release
    restore_config_overrides
    if ! normalize_worker_configuration; then
        print_error "Stored worker configuration is invalid."
        exit 1
    fi

    print_success "Loaded configuration:"
    echo -e "  ${BLUE}Architecture:${NC} $ARCHITECTURE"
    echo -e "  ${BLUE}Database:${NC} $DB_PROVIDER"
    echo -e "  ${BLUE}Network Mode:${NC} $NETWORK_MODE"
    echo -e "  ${BLUE}Compose File:${NC} $COMPOSE_FILE"
    echo

    # Force rebuild flag
    REBUILD=true

    # Set env file path
    ENV_FILE=".env"

    # Prefer the active .env's PostgreSQL credential over a stale/divergent
    # .deploy-config so a redeploy cannot crash-loop containers with a
    # mismatched password (issue #1392).
    migrate_legacy_db_credentials

    print_info "Starting redeployment with rebuild..."

    # Validate configuration first
    validate_configuration

    # Migrate saved state and generate fresh env files with the supported release.
    resolve_deployment_shared_keys || exit 1
    save_deployment_config
    generate_env_file
    generate_react_env_production

    local output_dir="$(pwd)"
    if ! generate_deployment_config \
        "${INCLUDE_MONITORING:-false}" \
        "${INCLUDE_TELEMETRY:-false}" \
        "${INCLUDE_SECURITY:-false}" \
        "${INCLUDE_REGISTRY:-false}" \
        "${INCLUDE_DISCOVERY:-false}" \
        "$output_dir" compose; then
        print_error "Failed to regenerate deployment configuration."
        exit 1
    fi

    # Remove stale legacy override file - the compose-generator produces a complete
    # docker-compose.yml that already includes the database service configuration.
    # A leftover docker-compose.override.yml would add a conflicting duplicate service.
    if [ -f "docker-compose.override.yml" ]; then
        print_info "Removing stale docker-compose.override.yml (database already in generated compose file)"
        rm -f docker-compose.override.yml
    fi

    # Deploy with rebuild
    deploy_containers

    # Keep a bounded recent cache for fast rebuilds. Cleanup alternates cache and
    # image pruning because each can release references held by the other.
    cleanup_redeploy_docker_artifacts \
        || print_warning "Redeployment completed, but some unused Docker artifacts could not be pruned"

    # A redeploy may be recovering a first deployment that stopped before the
    # configured initial-admin step. The setup endpoint is idempotent once an
    # administrator exists, so run the same post-readiness step as a full deploy.
    if ! setup_initial_admin; then
        print_error "Redeployment completed, but initial admin setup failed."
        return 1
    fi

    print_success "✅ Redeployment complete!"
    print_info "All containers have been rebuilt and restarted with the current configuration."
    print_calibration_status_line

    exit 0
}

# Handle pgAdmin deployment check/deployment
deploy_pgadmin_if_needed() {
    if [ "$ENABLE_PGADMIN" != "true" ] || [ "$DRY_RUN" = "true" ]; then
        return 0
    fi

    # Check if pgAdmin container is already running
    if docker ps -a --format '{{.Names}}' | grep -q "^printfarmer-pgadmin$"; then
        print_info "pgAdmin container already deployed"

        # Check if it's running
        if docker ps --format '{{.Names}}' | grep -q "^printfarmer-pgadmin$"; then
            print_success "pgAdmin is running and accessible"
        else
            print_info "pgAdmin container exists but is not running. Starting it..."
            if docker start printfarmer-pgadmin; then
                print_success "pgAdmin container started"
            else
                print_error "Failed to start pgAdmin container"
            fi
        fi
    else
        print_info "Deploying pgAdmin container..."

        # Check if docker-compose includes pgAdmin (it should if ENABLE_PGADMIN was true)
        if docker compose --env-file "${ENV_FILE:-.env}" -f "${COMPOSE_FILE:-docker-compose.yml}" ps --services 2>/dev/null | grep -qx "pgadmin"; then
            # pgAdmin is in the compose file, try to start it
            if docker compose --env-file "${ENV_FILE:-.env}" -f "${COMPOSE_FILE:-docker-compose.yml}" up -d pgadmin; then
                print_success "pgAdmin container deployed successfully"

                # Wait for pgAdmin to be healthy
                local retries=30
                while [ $retries -gt 0 ]; do
                    if docker compose --env-file "${ENV_FILE:-.env}" -f "${COMPOSE_FILE:-docker-compose.yml}" exec -T pgadmin wget --spider -q http://localhost:80/pgadmin/misc/ping 2>/dev/null; then
                        print_success "pgAdmin is healthy and ready"
                        return 0
                    fi
                    sleep 2
                    retries=$((retries - 1))
                done

                print_warning "pgAdmin is running but health check timed out - it may still be initializing"
            else
                print_error "Failed to deploy pgAdmin container"
            fi
        else
            print_warning "pgAdmin service not found in compose file - was the compose file generated with ENABLE_PGADMIN?"
        fi
    fi
}

# Configure pgAdmin servers by importing database connections
configure_pgadmin_servers() {
    if [ "$ENABLE_PGADMIN" != "true" ] || [ "$DRY_RUN" = "true" ]; then
        return 0
    fi

    # Server configuration is handled via servers.json pre-seeding (generated by
    # generate_pgadmin_servers_config) and mounted into the container at
    # /pgadmin4/servers.json. This is the officially supported approach per
    # https://www.pgadmin.org/docs/pgadmin4/latest/import_export_servers.html
    # The REST API endpoint (/api/v1/servers) was removed in newer pgAdmin versions.

    local PGADMIN_URL="http://localhost:5050/pgadmin"
    local DB_HOST="${POSTGRES_HOST:-database}"
    local DB_PORT="${POSTGRES_PORT:-5432}"
    local DB_USER="${POSTGRES_USER:-postgres}"

    print_success "PostgreSQL server pre-configured in pgAdmin via servers.json"
    print_info "Server: ${DB_HOST}:${DB_PORT}, User: ${DB_USER}"
    print_info "Access pgAdmin at ${PGADMIN_URL}"
    print_info "Note: Password must be entered on first connection"

    return 0
}

# Main execution
main() {
    local -a deferred_config_args=()
    # Handle help mode first
    if [ "$SHOW_HELP" = "true" ]; then
        show_help
        # Function exits, so we never reach here
    fi

    detect_webauthn_configuration_source
    validate_deployment_network || exit 1
    apply_discovery_override

    # Handle redeploy mode
    if [ "${REDEPLOY:-false}" = "true" ]; then
        redeploy_existing
        # Function exits, so we never reach here
    fi

    # Handle tear-down mode
    if [ "${TEAR_DOWN:-false}" = "true" ]; then
        tear_down_deployment
        # Function exits, so we never reach here
    fi

    # Handle regenerate-config mode (regenerates .env and docker-compose without affecting deployment)
    if [ "${REGENERATE_CONFIG:-false}" = "true" ]; then
        if [ ! -f "$CONFIG_FILE" ]; then
            print_error "No stored configuration found. Run normal setup first."
            exit 1
        fi
        print_header "🔄 Regenerating Configuration Files"
        print_info "Loading stored configuration from $CONFIG_FILE"
        # As with redeploy, explicit caller overrides must outlive this source
        # so --regenerate-config does not rewrite the stale worker values.
        capture_config_overrides
        # shellcheck disable=SC1090
        source "$CONFIG_FILE" || { print_error "Failed to load config"; exit 1; }
        load_webauthn_configuration_source || exit 1
        validate_deployment_network || exit 1
        apply_discovery_override
        enforce_supported_orcaslicer_release
        restore_config_overrides
        if ! normalize_worker_configuration; then
            print_error "Stored worker configuration is invalid."
            exit 1
        fi

        if ! validate_obico_runtime_platform; then
            print_error "Deployment configuration is invalid."
            exit 1
        fi

        # Establish POSTGRES_PASSWORD as the single source of truth before
        # regenerating .env (issue #1392).
        migrate_legacy_db_credentials

        resolve_deployment_shared_keys || exit 1
        save_deployment_config
        generate_env_file
        generate_react_env_production

        # Prepare pgAdmin volume and configuration
        prepare_pgadmin_setup || print_warning "pgAdmin setup could not be fully prepared"

        # Determine output directory
        local output_dir="$(pwd)"
        if generate_deployment_config "$INCLUDE_MONITORING" "$INCLUDE_TELEMETRY" "$INCLUDE_SECURITY" "$INCLUDE_REGISTRY" "${INCLUDE_DISCOVERY:-false}" "$output_dir"; then
            print_success "Configuration regenerated successfully"
            print_info "Updated files:"
            print_info "  - .env"
            print_info "  - docker-compose.yml"
            print_info "  - .env.react"
            if [ "${ENABLE_PGADMIN:-false}" = "true" ] && [ "$DB_PROVIDER" = "postgres" ]; then
                print_info "  - pgadmin-servers.json"
            fi
        else
            print_error "Failed to regenerate configuration"
            exit 1
        fi
        exit 0
    fi

    # Handle storage validation-only mode
    if [ "$VALIDATE_STORAGE_ONLY" = "true" ]; then
        print_header "🔍 Storage Permission Validation"

        # Load config if available to get storage paths
        if [ -f "$CONFIG_FILE" ]; then
            print_info "Loading configuration from $CONFIG_FILE"
            # shellcheck disable=SC1090
            source "$CONFIG_FILE"
        else
            print_info "No stored configuration found - checking environment variables"
        fi

        # Validate and exit
        if validate_external_storage_permissions; then
            exit 0
        else
            exit 1
        fi
    fi

    # Handle offline deployment modes (these modes exit after completion)
    if [ "$PREPARE_OFFLINE" = "true" ]; then
        if prepare_offline_deployment "$IMAGES_DIR"; then
            print_success "All offline materials prepared. You can now transfer the folder to your offline machine."
            exit 0
        else
            print_error "Failed to prepare offline deployment materials"
            exit 1
        fi
    fi

    if [ "$DEPLOY_OFFLINE" = "true" ]; then
        if deploy_offline_mode "$IMAGES_DIR"; then
            print_info "Continuing with interactive deployment configuration..."
            # Fall through to normal deployment flow below
        else
            print_error "Failed to load offline deployment materials"
            exit 1
        fi
    fi

    # Handle image management options (these exit early if used).
    #
    # Both `--pull-images --save-images` and the direct `--save-images` path
    # must propagate `save_images_to_tar`'s return code. Previously both paths
    # `exit 0` unconditionally, so an OrcaSlicer strict-attestation refusal
    # inside `save_images_to_tar` was invisible to operators and CI: the
    # exported tarball was missing but the CLI still reported success. Return
    # the actual save status so a refusal surfaces as a non-zero exit.
    if [ "$PULL_IMAGES" = "true" ]; then
        local save_rc=0
        if pull_base_images; then
            if [ "$SAVE_IMAGES" = "true" ]; then
                save_images_to_tar "$IMAGES_DIR" || save_rc=$?
            fi
        else
            save_rc=1
        fi
        exit "$save_rc"
    fi

    if [ "$SAVE_IMAGES" = "true" ]; then
        if [ "$PULL_IMAGES" != "true" ]; then
            print_info "Saving already downloaded images..."
        fi
        local save_rc=0
        save_images_to_tar "$IMAGES_DIR" || save_rc=$?
        exit "$save_rc"
    fi

    if [ "$LOAD_IMAGES" = "true" ]; then
        if load_images_from_tar "$IMAGES_DIR"; then
            print_info "Proceeding with deployment..."
        else
            exit 1
        fi
    fi

    if [ "$CACHE_ORCASLICER" = "true" ]; then
        cache_orcaslicer "$IMAGES_DIR/orcaslicer"
        exit 0
    fi

    if [ "$LOAD_CACHED_ORCASLICER" = "true" ]; then
        auto_load_orcaslicer "$IMAGES_DIR/orcaslicer"
        exit 0
    fi

    print_header "🚀 PrintFarmer Docker Deployment Setup"

    print_info "This script will help you deploy PrintFarmer using Docker containers."
    print_info "You'll be prompted for configuration with sensible defaults provided."
    echo

    # Verify repository assets are available even when executed outside repo root
    if [ ! -f "$REPO_ROOT/global.json" ] || [ ! -d "$REPO_ROOT/scripts/docker" ]; then
        print_error "Required repository assets not found"
        print_info "Expected files: $REPO_ROOT/global.json and $REPO_ROOT/scripts/docker/"
        exit 1
    fi

    # Inform user when running from a directory other than the repository root
    if [ "$(pwd)" != "$REPO_ROOT" ]; then
        print_info "Detected repository root at $REPO_ROOT"
        print_info "Running from $(pwd); generated deployment files will be created here"
    fi

    # Load previous configuration if available (sets defaults for interactive mode)
    load_previous_config || true

    # Execute setup steps
    detect_environment
    choose_architecture
    if ! configure_database; then
        print_error "Deployment configuration is invalid."
        exit 1
    fi

    configure_networking
    adjust_connection_strings_for_network_mode
    configure_slicing
    # Saved settings and interactive choices are only known after configure_slicing.
    if [[ "$DEPLOY_OFFLINE" == true || "$LOAD_IMAGES" == true ]]; then
        validate_offline_platforms || exit 1
    fi
    enforce_supported_orcaslicer_release
    configure_external_storage
    configure_additional
    if ! validate_configuration; then
        print_error "Deployment configuration is invalid."
        exit 1
    fi

    resolve_deployment_shared_keys || exit 1
    save_deployment_config
    generate_env_file
    generate_react_env_production

    # Generate deployment configuration using new compose generator
    # CLI flags take precedence over environment variables
    local include_monitoring="false"
    local include_telemetry="false"
    local include_security="false"
    local include_registry="false"

    # Set from CLI flags or environment variables
    if [ "${CLI_INCLUDE_MONITORING:-false}" = "true" ] || [ "${INCLUDE_MONITORING:-false}" = "true" ]; then
        include_monitoring="true"
    fi
    if [ "${CLI_INCLUDE_TELEMETRY:-false}" = "true" ] || [ "${INCLUDE_TELEMETRY:-false}" = "true" ]; then
        include_telemetry="true"
    fi
    if [ "${CLI_INCLUDE_SECURITY:-false}" = "true" ] || [ "${INCLUDE_SECURITY:-false}" = "true" ]; then
        include_security="true"
    fi
    if [ "${CLI_INCLUDE_REGISTRY:-false}" = "true" ] || [ "${INCLUDE_REGISTRY:-false}" = "true" ]; then
        include_registry="true"
    fi

    # Determine output directory (CLI option or default to current directory)
    local output_dir="${CLI_OUTPUT_DIR:-$(pwd)}"

    # Remove any stale docker-compose.override.yml left by previous deployments.
    # The compose-generator produces a single complete docker-compose.yml with the
    # database service already configured; an override would create a conflicting
    # duplicate service on the same port.
    if [ -f docker-compose.override.yml ]; then
        print_info "Removing stale docker-compose.override.yml (database already in generated compose file)"
        rm -f docker-compose.override.yml
    fi

    if ! generate_deployment_config "$INCLUDE_MONITORING" "$INCLUDE_TELEMETRY" "$INCLUDE_SECURITY" "$INCLUDE_REGISTRY" "$INCLUDE_DISCOVERY" "$output_dir" compose; then
        print_error "Failed to generate deployment configuration. Cannot proceed."
        exit 1
    fi
    print_success "Deployment configuration generated successfully"

    # Optional prepull for Apple Silicon or slow networks: pull common base images
    prepull_images() {
        if [ "${PREPULL:-false}" != "true" ]; then
            return 0
        fi

        print_info "Pre-pulling common images to speed builds on Apple Silicon (amd64)"
        # Respect DOCKER_DEFAULT_PLATFORM if set; otherwise default to linux/amd64 for arm64 hosts
        local platform_arg=""
        if [ -n "${DOCKER_DEFAULT_PLATFORM:-}" ]; then
            platform_arg="--platform ${DOCKER_DEFAULT_PLATFORM}"
        else
            platform_arg="--platform linux/amd64"
        fi

        # Minimal set of images used in compose; expand as needed
        # Uses ASPNET_TAG from container-versions.conf for consistency
        local images=("nginx:alpine" "postgres:15" "mcr.microsoft.com/dotnet/aspnet:${ASPNET_TAG}" "node:24-alpine")
        for img in "${images[@]}"; do
            print_info "Pulling $img ($platform_arg)"
            if docker pull $platform_arg "$img"; then
                print_success "Pulled $img"
            else
                print_warning "Failed pulling $img; continuing"
            fi
        done
    }

    # Run prepull step if requested
    prepull_images

    # Auto-load cached images if available (after all configuration prompts)
    # This searches common locations automatically - no user intervention needed
    # Pass empty string to trigger auto-discovery in common paths
    print_info "Checking for cached Docker images..."
    auto_load_cached_images ""

    # Auto-load OrcaSlicer AppImage if available
    auto_load_orcaslicer ""

    deploy_containers

    # Run auto-admin setup as soon as API is healthy (doesn't need pgAdmin)
    # This allows users to start using the application while pgAdmin is still starting
    if ! setup_initial_admin; then
        print_error "Deployment completed, but initial admin setup failed."
        return 1
    fi

    # Deploy pgAdmin if requested (can take longer to become healthy)
    deploy_pgadmin_if_needed || print_warning "pgAdmin deployment encountered issues"

    # Configure pgAdmin servers after deployment
    configure_pgadmin_servers || print_warning "pgAdmin server configuration encountered issues"

    # Run verification and capture result
    local verification_passed=true
    verify_deployment || verification_passed=false

    # Post-deployment validation: verify external storage is accessible
    if [ "$verification_passed" = true ]; then
        print_info "Validating external storage accessibility..."
        validate_external_storage_permissions || {
            print_warning "External storage post-deployment validation found issues"
            verification_passed=false
        }
    fi

    display_final_info "$verification_passed"

    # Cleanup generated files unless requested to keep them
    cleanup_generated_files

    if [ "$verification_passed" = true ]; then
        print_success "Setup completed successfully! 🎉"
    else
        print_warning "Setup completed with warnings - please check health status above"
        print_info "Services may need a few more moments to fully initialize"
        exit 1
    fi
}

apply_cli_env() {
    # container-versions.conf has already selected the SDK from global.json.
    # Allow that tag with or without its cache suffix, not a different SDK.
    case "$1" in
        "SDK_TAG=${SDK_TAG%-upgraded}"|"SDK_TAG=${SDK_TAG%-upgraded}-upgraded"|"DOTNET_SDK_VERSION=$DOTNET_SDK_VERSION") ;;
        SDK_TAG=*|SDK_TAG+=*|DOTNET_SDK_VERSION=*|DOTNET_SDK_VERSION+=*)
            print_error "The SDK is pinned by global.json. Remove the conflicting --env override."
            exit 2 ;;
    esac
    export -- "${1?}"
}

# Support a verify-only CLI mode so callers can run only the verification
# steps against an existing deployment (without generating files or starting
# containers). This parses a single long flag '--verify-deployment' and
# executes the `verify_deployment` function using the existing
# $CONFIG_FILE and/or .env if present.
VERIFY_DEPLOYMENT=false
_ARGS_KEEP=()

# Parse leftover CLI args to capture optional verify-only parameters
while [ $# -gt 0 ]; do
    case "$1" in
        -h|--help)
            SHOW_HELP=true
            shift
            ;;
        -n|--dry-run)
            DRY_RUN=true
            shift
            ;;
        -b|--batch|--non-interactive)
            NON_INTERACTIVE=true
            shift
            ;;
        --redeploy)
            REDEPLOY=true
            shift
            ;;
        --tear-down|--teardown|--clean)
            TEAR_DOWN=true
            shift
            ;;
        --no-cache)
            NO_CACHE=true
            shift
            ;;
        --rebuild-orcaslicer|--force-orca-rebuild)
            ORCA_FORCE_REBUILD=1
            shift
            ;;
        --regenerate-config)
            REGENERATE_CONFIG=true
            shift
            ;;
        --build-verbosity)
            if [ -n "${2:-}" ]; then
                BUILD_VERBOSITY="$2"
                shift 2
            else
                echo "Missing value for --build-verbosity" >&2; exit 2
            fi
            ;;
        --build-verbosity=*)
            BUILD_VERBOSITY="${1#--build-verbosity=}"
            shift
            ;;
        --verbose-build)
            BUILD_VERBOSITY="detailed"
            shift
            ;;
        --architecture)
            # Accepted for backwards compatibility, ignored
            if [ -n "${2:-}" ]; then
                shift 2
            else
                shift
            fi
            ;;
        --architecture=*)
            # Accepted for backwards compatibility, ignored
            shift
            ;;
        --native-arch)
            # Build for the host's native architecture instead of forcing amd64
            # Useful on Raspberry Pi (arm64) or when building ARM images on Apple Silicon
            USE_NATIVE_ARCH=true
            shift
            ;;
        --platform)
            # Explicitly set the Docker build platform (e.g., linux/arm64, linux/amd64)
            if [ -n "${2:-}" ]; then
                DOCKER_BUILD_PLATFORM="$2"
                shift 2
            else
                echo "Missing value for --platform" >&2; exit 2
            fi
            ;;
        --platform=*)
            DOCKER_BUILD_PLATFORM="${1#--platform=}"
            shift
            ;;
        --include-monitoring)
            # Legacy flag - monitoring now on by default
            CLI_INCLUDE_MONITORING=true
            shift
            ;;
        --include-telemetry)
            # Legacy flag - telemetry now on by default
            CLI_INCLUDE_TELEMETRY=true
            shift
            ;;
        --exclude-monitoring)
            # Opt-out of monitoring stack
            CLI_INCLUDE_MONITORING=false
            shift
            ;;
        --exclude-telemetry)
            # Opt-out of telemetry stack
            CLI_INCLUDE_TELEMETRY=false
            shift
            ;;
        --include-security)
            CLI_INCLUDE_SECURITY=true
            shift
            ;;
        --include-registry)
            CLI_INCLUDE_REGISTRY=true
            shift
            ;;
        --include-discovery)
            CLI_INCLUDE_DISCOVERY=true
            shift
            ;;
        --include-go2rtc)
            CLI_INCLUDE_GO2RTC=true
            DEPLOY_GO2RTC=yes
            shift
            ;;
        --include-obico-ml)
            CLI_DEPLOY_OBICO_ML=yes
            DEPLOY_OBICO_ML=yes
            shift
            ;;
        --exclude-obico-ml)
            CLI_DEPLOY_OBICO_ML=no
            DEPLOY_OBICO_ML=no
            shift
            ;;
        --include-printguard)
            CLI_DEPLOY_PRINTGUARD=yes
            DEPLOY_PRINTGUARD=yes
            shift
            ;;
        --exclude-printguard)
            CLI_DEPLOY_PRINTGUARD=no
            DEPLOY_PRINTGUARD=no
            shift
            ;;
        --use-registry)
            USE_REGISTRY=true
            shift
            ;;
        --registry-host)
            if [ -n "${2:-}" ]; then
                REGISTRY_HOST="$2"
                shift 2
            else
                echo "Missing value for --registry-host" >&2; exit 2
            fi
            ;;
        --registry-host=*)
            REGISTRY_HOST="${1#--registry-host=}"
            shift
            ;;
        --registry-tag)
            if [ -n "${2:-}" ]; then
                REGISTRY_IMAGE_TAG="$2"
                shift 2
            else
                echo "Missing value for --registry-tag" >&2; exit 2
            fi
            ;;
        --registry-tag=*)
            REGISTRY_IMAGE_TAG="${1#--registry-tag=}"
            shift
            ;;
        --output-dir)
            if [ -n "${2:-}" ]; then
                CLI_OUTPUT_DIR="$2"
                shift 2
            else
                echo "Missing value for --output-dir" >&2; exit 2
            fi
            ;;
        --output-dir=*)
            CLI_OUTPUT_DIR="${1#--output-dir=}"
            shift
            ;;
        --verify-deployment)
            VERIFY_DEPLOYMENT=true
            shift
            ;;
        --validate-storage)
            VALIDATE_STORAGE_ONLY=true
            shift
            ;;
        --env-file)
            if [ -n "${2:-}" ]; then
                ENV_FILE="$2"
                shift 2
            else
                echo "Missing value for --env-file" >&2; exit 2
            fi
            ;;
        --env-file=*)
            ENV_FILE="${1#--env-file=}"
            shift
            ;;
        --config-file)
            if [ -n "${2:-}" ]; then
                CONFIG_FILE="$2"
                shift 2
            else
                echo "Missing value for --config-file" >&2; exit 2
            fi
            ;;
        --prepull)
            PREPULL=true
            shift
            ;;
        --auto-admin-config)
            if [ -n "${2:-}" ]; then
                AUTO_ADMIN_CONFIG_FILE="$2"
                shift 2
            else
                echo "Missing value for --auto-admin-config" >&2; exit 2
            fi
            ;;
        --auto-admin-config=*)
            AUTO_ADMIN_CONFIG_FILE="${1#--auto-admin-config=}"
            shift
            ;;
        --auto-admin)
            AUTO_ADMIN=true
            shift
            ;;
        --auto-admin-username)
            if [ -n "${2:-}" ]; then
                AUTO_ADMIN_USERNAME="$2"
                shift 2
            else
                echo "Missing value for --auto-admin-username" >&2; exit 2
            fi
            ;;
        --auto-admin-username=*)
            AUTO_ADMIN_USERNAME="${1#--auto-admin-username=}"
            shift
            ;;
        --auto-admin-password)
            if [ -n "${2:-}" ]; then
                AUTO_ADMIN_PASSWORD="$2"
                shift 2
            else
                echo "Missing value for --auto-admin-password" >&2; exit 2
            fi
            ;;
        --auto-admin-password=*)
            AUTO_ADMIN_PASSWORD="${1#--auto-admin-password=}"
            shift
            ;;
        --auto-admin-email)
            if [ -n "${2:-}" ]; then
                AUTO_ADMIN_EMAIL="$2"
                shift 2
            else
                echo "Missing value for --auto-admin-email" >&2; exit 2
            fi
            ;;
        --auto-admin-email=*)
            AUTO_ADMIN_EMAIL="${1#--auto-admin-email=}"
            shift
            ;;
        --enable-pgadmin)
            ENABLE_PGADMIN=true
            shift
            ;;
        --config-file=*)
            CONFIG_FILE="${1#--config-file=}"
            shift
            ;;
        --prepare-offline)
            PREPARE_OFFLINE=true
            shift
            ;;
        --deploy-offline)
            DEPLOY_OFFLINE=true
            shift
            ;;
        --pull-images)
            PULL_IMAGES=true
            shift
            ;;
        --save-images)
            SAVE_IMAGES=true
            shift
            ;;
        --load-images)
            LOAD_IMAGES=true
            shift
            ;;
        --cache-orcaslicer)
            CACHE_ORCASLICER=true
            shift
            ;;
        --load-cached-orcaslicer)
            LOAD_CACHED_ORCASLICER=true
            shift
            ;;
        --images-dir)
            if [ -n "${2:-}" ]; then
                IMAGES_DIR="$2"
                shift 2
            else
                echo "Missing value for --images-dir" >&2; exit 2
            fi
            ;;
        --images-dir=*)
            IMAGES_DIR="${1#--images-dir=}"
            shift
            ;;
        --env)
            if [ -n "${2:-}" ]; then
                apply_cli_env "$2"
                shift 2
            else
                echo "Missing value for --env" >&2; exit 2
            fi
            ;;
        --env=*)
            apply_cli_env "${1#--env=}"
            shift
            ;;
        --)
            shift
            break
            ;;
        *)
            _ARGS_KEEP+=("$1")
            shift
            ;;
    esac
done

set -- "${_ARGS_KEEP[@]:-}"

# Build, pull and export must see the same tags, including both --env forms.
_init_image_arrays

# Apply --native-arch override after argument parsing
# This overrides the macOS Apple Silicon amd64 default
if [ "$USE_NATIVE_ARCH" = "true" ]; then
    case "$SYSTEM_ARCH" in
        arm64|aarch64) DOCKER_BUILD_PLATFORM="linux/arm64" ;;
        x86_64|amd64)  DOCKER_BUILD_PLATFORM="linux/amd64" ;;
    esac
    print_info "Using native architecture: $DOCKER_BUILD_PLATFORM (--native-arch)"
fi

# Use the same suffix for saving and selecting archives across equivalent CLI spellings.
if canonical_target=$(canonical_base_platform "$DOCKER_BUILD_PLATFORM"); then
    DOCKER_BUILD_PLATFORM=$canonical_target
    if [[ "$PREPARE_OFFLINE" == true || "$SAVE_IMAGES" == true || "$PULL_IMAGES" == true ||
          "$DEPLOY_OFFLINE" == true || "$LOAD_IMAGES" == true ]]; then
        validate_offline_platforms || exit 2
    fi
elif [[ "$PREPARE_OFFLINE" == true || "$DEPLOY_OFFLINE" == true || "$PULL_IMAGES" == true ||
        "$SAVE_IMAGES" == true || "$LOAD_IMAGES" == true ]]; then
    print_error "Unsupported offline platform '${DOCKER_BUILD_PLATFORM:-not detected}'. Pass --platform linux/amd64 or --platform linux/arm64."
    exit 2
fi

postgres_readiness_check() {
    local pg_user="${POSTGRES_USER:-postgres}"
    local pg_db="${POSTGRES_DB:-printfarmer}"
    local pg_password="${POSTGRES_PASSWORD:-}"

    dc exec -T database sh -c "PGPASSWORD='${pg_password}' pg_isready -U '${pg_user}' -d '${pg_db}' -h localhost" >/dev/null 2>&1
}


# Auto-detect and load auto-admin config if not explicitly provided via --auto-admin-config
if [ -z "$AUTO_ADMIN_CONFIG_FILE" ]; then
    auto_detect_admin_config
fi

# Load auto-admin config file if found (can be overridden by command-line flags)
if [ -n "$AUTO_ADMIN_CONFIG_FILE" ] && [ -f "$AUTO_ADMIN_CONFIG_FILE" ]; then
    load_auto_admin_config
fi

# If verify-only requested, load existing config and environment and run verification
if [ "$VERIFY_DEPLOYMENT" = "true" ]; then
    # Ensure CONFIG_FILE points to repo-local config if not already set
    CONFIG_FILE="${CONFIG_FILE:-$REPO_ROOT/.deploy-config}"
    if [ -f "$CONFIG_FILE" ]; then
        # shellcheck disable=SC1090
        source "$CONFIG_FILE" || true
    fi

    # Prefer an explicit .env file if present
    if [ -f .env ]; then
        ENV_FILE=".env"
    else
        ENV_FILE="${ENV_FILE:-.env}"
    fi

    # Basic compose file defaults when not set by config
    COMPOSE_FILE="${COMPOSE_FILE:-docker-compose.yml}"
    # Select the canonical generated Compose file.
    if [ -f docker-compose.yml ]; then
        COMPOSE_FILE="docker-compose.yml"
    fi

    print_header "🔍 Verify-only mode: running deployment verification"
    # Ensure dry-run is false so verify_deployment performs live checks
    DRY_RUN=false

    if verify_deployment; then
        print_success "Verify-only: deployment verification succeeded"
        exit 0
    else
        print_error "Verify-only: deployment verification failed"
        exit 2
    fi
fi

# Run main function only when script is executed directly (not when sourced)
if [[ "${BASH_SOURCE[0]}" == "${0}" ]]; then
    main "$@"
fi
