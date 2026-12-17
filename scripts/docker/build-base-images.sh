#!/bin/bash
# Script to build and cache pre-upgraded base images for offline deployments
# Run this ONCE online to create cached tar files for offline use

set -e

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$SCRIPT_DIR/container-versions.conf"
SDK_TAG="${SDK_TAG%-upgraded}"
ASPNET_TAG="${ASPNET_TAG%-upgraded}"
DOCKER_DIR="$SCRIPT_DIR/dockerfiles"
CACHE_DIR="${CACHE_DIR:-./.docker-cache}"

echo "=========================================="
echo "PrintFarmer Base Image Pre-Cache Builder"
echo "=========================================="
echo ""
echo "This script builds and caches pre-upgraded base images."
echo "Cache directory: $CACHE_DIR"
echo ""

# Create cache directory
mkdir -p "$CACHE_DIR"

# Base images to build and cache: base|Dockerfile|image deployment and the
# registry publisher use|archive name
declare -a IMAGES=(
    "ubuntu:24.04|Dockerfile.base-ubuntu|ubuntu:24.04-upgraded|ubuntu-24.04-upgraded.tar"
    "node:24-alpine|Dockerfile.base-node|node:24-alpine-upgraded|node-24-alpine-upgraded.tar"
    "mcr.microsoft.com/dotnet/aspnet:${ASPNET_TAG}|Dockerfile.base-aspnet|mcr.microsoft.com/dotnet/aspnet:${ASPNET_TAG}-upgraded|aspnet-${ASPNET_TAG}-upgraded.tar"
    "mcr.microsoft.com/dotnet/sdk:${SDK_TAG}|Dockerfile.base-sdk|mcr.microsoft.com/dotnet/sdk:${SDK_TAG}-upgraded|dotnet-sdk-${SDK_TAG}-upgraded.tar"
    "postgres:16-alpine|Dockerfile.base-postgres|postgres:16-alpine-upgraded|postgres-16-alpine-upgraded.tar"
    "nginx:alpine|Dockerfile.base-nginx|nginx:alpine-upgraded|nginx-alpine-upgraded.tar"
)

SUCCESS_COUNT=0
FAIL_COUNT=0

for image_config in "${IMAGES[@]}"; do
    IFS='|' read -r base_image dockerfile tag tar_name <<< "$image_config"
    
    echo "=========================================="
    echo "Building: $tag"
    echo "  Base: $base_image"
    echo "  Dockerfile: $dockerfile"
    echo "=========================================="
    
    build_options=()
    if [[ "$dockerfile" == Dockerfile.base-aspnet ]]; then
        build_options+=(--pull --build-arg "ASPNET_TAG=$ASPNET_TAG")
    fi
    if docker build "${build_options[@]}" \
        --build-arg "SDK_TAG=$SDK_TAG" \
        -f "$DOCKER_DIR/$dockerfile" \
        -t "$tag" \
        --label="printfarmer-precache=true" \
        .; then
        
        if [[ "$dockerfile" == Dockerfile.base-aspnet ]]; then
            "$PYTHON_CMD" "$SCRIPT_DIR/../registry/runtime_preflight.py" --image "$tag"
        fi
        echo "✓ Build successful: $tag"
        
        # Export to tar
        tar_file="$CACHE_DIR/$tar_name"
        echo "  Exporting to: $tar_file"
        
        if docker save -o "$tar_file" "$tag"; then
            tar_size=$(du -h "$tar_file" | cut -f1)
            echo "✓ Exported: $tar_file ($tar_size)"
            ((++SUCCESS_COUNT))
        else
            echo "✗ Export failed: $tar_file"
            ((FAIL_COUNT++))
        fi
    else
        echo "✗ Build failed: $tag"
        ((FAIL_COUNT++))
    fi
    
    echo ""
done

echo "=========================================="
echo "Pre-Cache Build Summary"
echo "=========================================="
echo "Successful: $SUCCESS_COUNT"
echo "Failed: $FAIL_COUNT"
echo ""
echo "Cached images in: $CACHE_DIR"
ls -lh "$CACHE_DIR"/*.tar 2>/dev/null || echo "No tar files found"
echo ""
echo "To deploy offline:"
echo "  1. Transfer all .tar files from $CACHE_DIR to offline system"
echo "  2. Run: docker load -i ubuntu-24.04-upgraded.tar"
echo "  3. Run: docker load -i node-24-alpine-upgraded.tar"
echo "  4. Run: docker load -i aspnet-${ASPNET_TAG}-upgraded.tar"
echo "  5. Run: docker load -i dotnet-sdk-${SDK_TAG}-upgraded.tar"
echo "  6. Run: docker load -i postgres-16-alpine-upgraded.tar"
echo "  7. Run: docker load -i nginx-alpine-upgraded.tar"
echo "  8. Then deploy: ./scripts/deploy-docker.sh --pull=missing"
echo ""
