#!/bin/bash
# Push pre-upgraded Docker images to local registry
# This makes the pre-built images available for docker compose builds
# Much simpler than TAR file management!

set -euo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$SCRIPT_DIR/docker/container-versions.conf"

# Colors
RED='\033[0;31m'
GREEN='\033[0;32m'
YELLOW='\033[1;33m'
BLUE='\033[0;34m'
NC='\033[0m'

print_header() {
    echo -e "\n${BLUE}╔════════════════════════════════════════════════════════════════╗${NC}"
    echo -e "${BLUE}║${NC} $1"
    echo -e "${BLUE}╚════════════════════════════════════════════════════════════════╝${NC}\n"
}

print_success() {
    echo -e "${GREEN}✓${NC} $1"
}

print_error() {
    echo -e "${RED}✗${NC} $1"
}

print_warning() {
    echo -e "${YELLOW}⚠${NC} $1"
}

print_info() {
    echo -e "${BLUE}ℹ${NC} $1"
}

REGISTRY_HOST=${REGISTRY_HOST:-localhost:5001}  # macOS AirPlay uses 5000, so default to 5001
REGISTRY_PORT=${REGISTRY_PORT:-5001}

print_header "Push Pre-Upgraded Images to Local Registry"

# A generated .env records resolved tags such as NODE_TAG=22-alpine-upgraded.
upgraded_source_tag() {
    local tag=$1
    while [[ "$tag" == *-upgraded ]]; do
        tag=${tag%-upgraded}
    done
    printf '%s' "$tag"
}

# Pre-upgraded images that were built with --prepare-offline. Follow the
# configured tags that deploy-docker.sh --prepare-offline builds.
SDK_TAG="${SDK_TAG%-upgraded}"
ASPNET_IMAGE="mcr.microsoft.com/dotnet/aspnet:${ASPNET_TAG%-upgraded}-upgraded"
UPGRADED_IMAGES=(
    "mcr.microsoft.com/dotnet/sdk:${SDK_TAG}-upgraded"
    "$ASPNET_IMAGE"
    "ubuntu:$(upgraded_source_tag "${UBUNTU_TAG:-24.04}")-upgraded"
    "node:$(upgraded_source_tag "${NODE_TAG:-24-alpine}")-upgraded"
    "postgres:16-alpine-upgraded"
    "nginx:$(upgraded_source_tag "${NGINX_TAG:-alpine}")-upgraded"
)

# Upgraded Ubuntu, Node and nginx bases record the image they were built from.
# Earlier builds had no label and always used the default tags, so an
# unlabelled image is trusted only under its default name.
check_upgraded_base() {
    local image=$1 base=$2 expected=${1%-upgraded}
    case "$image" in
        ubuntu:*|node:*|nginx:*) ;;
        *) return 0 ;;
    esac
    [[ "$base" == "$expected" ]] && return 0
    [[ -z "$base" || "$base" == "<no value>" ]] || return 1
    case "$expected" in
        ubuntu:24.04|node:24-alpine|nginx:alpine) return 0 ;;
    esac
    return 1
}

# Refuse to publish an ASP.NET base below the deployment runtime floor.
check_aspnet_base() {
    local options=(--image "$1")
    if [[ -n "${DOCKER_BUILD_PLATFORM:-}" ]]; then
        options+=(--platform "$DOCKER_BUILD_PLATFORM")
    fi
    "$PYTHON_CMD" "$SCRIPT_DIR/registry/runtime_preflight.py" "${options[@]}"
}

print_info "Registry: $REGISTRY_HOST"
echo

# The frontend runtime installs packages with apk, so only Alpine nginx images work.
if [[ "$(upgraded_source_tag "${NGINX_TAG:-alpine}")" != *alpine* ]]; then
    print_error "NGINX_TAG=${NGINX_TAG} is not an Alpine nginx image. The frontend runtime installs packages with apk; use a tag such as alpine or 1.27-alpine."
    exit 1
fi

# Step 1: Start registry if not running
print_info "Checking if local registry is running..."

if docker ps | grep -q local-registry; then
    print_success "Local registry is running"
else
    print_warning "Local registry not running - starting it..."
    print_info "Running: ./setup-local-registry.sh"
    if bash ./setup-local-registry.sh; then
        print_success "Registry started successfully"
    else
        print_error "Failed to start registry"
        exit 1
    fi
fi

echo

# Step 2: Verify all upgraded images exist locally. Publish the checked IDs,
# not tags that could change before pushing.
print_info "Checking for pre-upgraded images..."
missing=0
IMAGE_IDS=()
for i in "${!UPGRADED_IMAGES[@]}"; do
    image=${UPGRADED_IMAGES[$i]}
    IMAGE_IDS[i]=""
    if ! details=$(docker image inspect --format '{{.Id}}|{{index .Config.Labels "printfarmer-base-image"}}' "$image" 2>/dev/null); then
        print_warning "$image (NOT FOUND - will skip)"
        ((missing++)) || true
        continue
    fi
    IFS='|' read -r image_id base <<< "$details"
    if ! check_upgraded_base "$image" "$base"; then
        print_error "Refusing to publish $image: it is not verifiably built from ${image%-upgraded} (recorded base: ${base:-none})."
        print_info "Remove it with 'docker image rm $image', then rebuild it on a connected host with ./scripts/deploy-docker.sh --prepare-offline."
        exit 1
    fi
    if [[ "$image" == "$ASPNET_IMAGE" ]] && ! check_aspnet_base "$image_id"; then
        print_error "Refusing to publish $image. Rebuild it on a connected host with ./scripts/deploy-docker.sh --prepare-offline."
        exit 1
    fi
    IMAGE_IDS[i]=$image_id
    print_success "$image"
done

if [ $missing -eq ${#UPGRADED_IMAGES[@]} ]; then
    print_error "No upgraded images found!"
    print_info "Run: ./scripts/deploy-docker.sh --prepare-offline"
    exit 1
fi

echo

# Step 3: Test registry connectivity
print_info "Testing registry connectivity..."
if curl -f http://${REGISTRY_HOST}/v2/ >/dev/null 2>&1; then
    print_success "Registry is accessible at $REGISTRY_HOST"
else
    print_error "Cannot reach registry at $REGISTRY_HOST"
    print_info "Verify registry is running or set REGISTRY_HOST environment variable"
    exit 1
fi

echo

# Step 4: Tag and push images
print_header "Pushing Images to Registry"

success=0
failed=0
not_published=""

for i in "${!UPGRADED_IMAGES[@]}"; do
    image=${UPGRADED_IMAGES[$i]}
    # Skip if image doesn't exist
    if [[ -z "${IMAGE_IDS[$i]}" ]]; then
        print_warning "Skipping $image (not found)"
        not_published+="$image"$'\n'
        continue
    fi
    
    # Create registry image name (remove special characters)
    registry_image="${REGISTRY_HOST}/${image}"
    
    print_info "Tagging: $image → $registry_image"
    if docker tag "${IMAGE_IDS[$i]}" "$registry_image"; then
        print_info "Pushing: $registry_image (platform: linux/amd64)"
        # Push with explicit platform to ensure manifest is set correctly
        if docker push "$registry_image" 2>&1 | tail -3; then
            print_success "Pushed: $registry_image"
            ((success++)) || true
        else
            print_error "Failed to push: $registry_image"
            ((failed++)) || true
            not_published+="$image"$'\n'
        fi
    else
        print_error "Failed to tag: $image"
        ((failed++)) || true
        not_published+="$image"$'\n'
    fi
    echo
done

print_header "Summary"
print_success "Successfully pushed: $success images"
if [ $failed -gt 0 ]; then
    print_warning "Failed to push: $failed images"
fi
if [[ -n "$not_published" ]]; then
    while IFS= read -r image; do
        if [[ -n "$image" ]]; then print_error "Not published: $image"; fi
    done <<< "$not_published"
    print_info "Rebuild missing images with ./scripts/deploy-docker.sh --prepare-offline or fix the registry, then rerun this script."
    exit 1
fi

echo

# Step 5: Configure deployment to use registry
print_header "Next Steps"

print_info "1. Update your deployment to use the local registry:"
print_info "   Option A: Set DOCKER_REGISTRY environment variable"
echo "      export DOCKER_REGISTRY=localhost:5000"
echo "      ./scripts/deploy-docker.sh --non-interactive"
echo

print_info "   Option B: Manually configure compose file to use registry images"
echo "      Edit docker-compose.yml and change:"
echo "        FROM nginx:alpine → FROM localhost:5000/nginx:alpine-upgraded"
echo

print_info "2. Run deployment:"
echo "   ./scripts/deploy-docker.sh --non-interactive"
echo

print_info "3. Verify images are being used:"
echo "   docker images | grep localhost:5000"
echo

print_success "All upgraded images are now available in local registry!"
print_info "Registry location: $REGISTRY_HOST"
print_info "Data stored at: \$HOME/docker-registry-data"
