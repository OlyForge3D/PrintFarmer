#!/usr/bin/env bash
# ============================================================================
# PrintFarmer Installer
# One-command setup for your 3D printer management dashboard.
#
# Usage:
#   curl -fsSL https://raw.githubusercontent.com/OlyForge3D/PrintFarmer/main/install.sh | bash
#   curl -fsSL ... | bash -s -- --non-interactive
#   ./install.sh --help
#
# Options:
#   --non-interactive     Skip all prompts, use sensible defaults
#   --profile PROFILE     Deployment profile: lite, standard, or full
#   --version TAG         Container image tag (default: latest)
#   --port PORT           Local HTTP port (default: 8080)
#   --host HOST           Canonical HTTPS hostname for passkeys (default: localhost)
#   --dir DIR             Install directory (default: ./printfarmer)
#   --db sqlite|postgres  Database engine (default: sqlite)
#   --with-spoolman URL   Enable Spoolman filament tracking
#   --dry-run             Generate files only, don't start containers
#   --reuse-config        Reuse existing .env if found (preserves secrets)
#   --upgrade             Upgrade an existing installation in-place
#   --uninstall           Remove containers and images (preserves data)
#   --status              Show status of a running installation
#   --help, -h            Show this help
#
# The generated container port is bound to loopback. Expose the installation
# through an HTTPS reverse proxy when LAN or remote access is required.
#
# Environment variables:
#   PRINTFARMER_PORT      Same as --port
#   PRINTFARMER_HOST      Same as --host
#   PRINTFARMER_DIR       Same as --dir
#   PRINTFARMER_VERSION   Same as --version
#   PRINTFARMER_DB        Same as --db
#   PRINTFARMER_PROFILE   Same as --profile
# ============================================================================

set -euo pipefail

# ─── Version ────────────────────────────────────────────────────────────────
INSTALLER_VERSION="1.0.0"

# ─── Defaults ───────────────────────────────────────────────────────────────
REGISTRY_HOST="ghcr.io/olyforge3d"
IMAGE_TAG="${PRINTFARMER_VERSION:-latest}"
HTTP_PORT="${PRINTFARMER_PORT:-8080}"
SERVER_HOST="${PRINTFARMER_HOST:-localhost}"
SERVER_HOST_EXPLICIT=false
if [[ -n "${PRINTFARMER_HOST+x}" ]]; then
    SERVER_HOST_EXPLICIT=true
fi
INSTALL_DIR="${PRINTFARMER_DIR:-./printfarmer}"
DB_ENGINE="${PRINTFARMER_DB:-sqlite}"
DB_EXPLICIT=false
DEPLOY_PROFILE="${PRINTFARMER_PROFILE:-}"
NON_INTERACTIVE=false
SPOOLMAN_URL=""
DRY_RUN=false
DO_UPGRADE=false
DO_UNINSTALL=false
DO_STATUS=false
SHOW_HELP=false
REUSE_CONFIG=false

# ─── Terminal capabilities ──────────────────────────────────────────────────
USE_COLOR=true
if [[ ! -t 1 ]] || [[ "${NO_COLOR:-}" == "1" ]] || [[ "${TERM:-}" == "dumb" ]]; then
    USE_COLOR=false
fi

if [[ "$USE_COLOR" == "true" ]]; then
    RED='\033[0;31m'
    GREEN='\033[0;32m'
    YELLOW='\033[1;33m'
    BLUE='\033[0;34m'
    MAGENTA='\033[0;35m'
    CYAN='\033[0;36m'
    WHITE='\033[1;37m'
    DIM='\033[2m'
    BOLD='\033[1m'
    NC='\033[0m'
    CHECK='✔'
    CROSS='✖'
    ARROW='▸'
    SPINNER_CHARS='⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏'
else
    RED='' GREEN='' YELLOW='' BLUE='' MAGENTA='' CYAN='' WHITE='' DIM='' BOLD='' NC=''
    CHECK='[OK]' CROSS='[FAIL]' ARROW='>' SPINNER_CHARS='|/-\'
fi

# ─── Portability helpers (macOS ships bash 3.2, no ${var,,}) ────────────────
lc() { echo "$1" | tr '[:upper:]' '[:lower:]'; }
yn_yes() { local v; v="$(lc "${1:-}")"; [[ "$v" == "y" || "$v" == "yes" ]]; }
yn_no()  { local v; v="$(lc "${1:-}")"; [[ "$v" == "n" || "$v" == "no" ]]; }

generate_secret() {
    local length="${1:-48}"
    local raw=""
    if command -v openssl >/dev/null 2>&1; then
        raw="$(openssl rand -base64 256 2>/dev/null || true)"
    fi
    if [[ -z "$raw" && -r /dev/urandom ]] \
        && command -v dd >/dev/null 2>&1 \
        && command -v base64 >/dev/null 2>&1; then
        raw="$(dd if=/dev/urandom bs=256 count=1 2>/dev/null | base64 2>/dev/null || true)"
    fi
    raw="${raw//[\/+=[:space:]]/}"
    if [[ ${#raw} -lt $length ]]; then
        die "Unable to generate a secure secret. Install OpenSSL or provide a working /dev/urandom and base64."
    fi
    printf '%s' "${raw:0:$length}"
}

read_env_value() {
    local env_file="$1"
    local name="$2"
    grep -m1 "^${name}=" "$env_file" 2>/dev/null | cut -d= -f2- | tr -d '\r' || true
}

read_slicer_shared_key() {
    local env_file="$1"
    local name value
    for name in \
        WORKER_SHARED_API_KEY \
        WorkerAuth__SharedKey; do
        value="$(read_env_value "$env_file" "$name")"
        if [[ -n "$value" ]]; then
            printf '%s' "$value"
            return 0
        fi
    done
}

upsert_env_value() {
    local env_file="$1"
    local name="$2"
    local value="$3"
    local temp_file
    temp_file="$(mktemp "${env_file}.tmp.XXXXXX")"

    if ! ENV_NAME="$name" ENV_VALUE="$value" awk '
        BEGIN {
            prefix = ENVIRON["ENV_NAME"] "="
            value = ENVIRON["ENV_VALUE"]
        }
        index($0, prefix) == 1 {
            if (!written) {
                print prefix value
                written = 1
            }
            next
        }
        { print }
        END {
            if (!written) {
                print prefix value
            }
        }
    ' "$env_file" > "$temp_file"; then
        rm -f "$temp_file"
        die "Could not update $env_file"
    fi

    chmod 600 "$temp_file"
    mv "$temp_file" "$env_file"
}

ensure_upgrade_slicer_worker_key() {
    local env_file="$1"
    local compose_file="$2"

    if ! grep -q 'container_name: printfarmer-monolith' "$compose_file"; then
        return 0
    fi
    [[ -f "$env_file" ]] || die "Existing monolith installation is missing $env_file"

    local worker_key
    worker_key="$(read_slicer_shared_key "$env_file")"
    if [[ -z "$worker_key" ]]; then
        worker_key="$(generate_secret 64)"
    fi
    upsert_env_value "$env_file" "WORKER_SHARED_API_KEY" "$worker_key"

    if ! grep -q 'WorkerAuth__SharedKey=' "$compose_file"; then
        local temp_file
        temp_file="$(mktemp "${compose_file}.tmp.XXXXXX")"
        if ! awk '
            { print }
            /^[[:space:]]*- Jwt__Audience=/ && !inserted {
                print "      - WorkerAuth__SharedKey=${WORKER_SHARED_API_KEY}"
                inserted = 1
            }
            END {
                if (!inserted) {
                    exit 1
                }
            }
        ' "$compose_file" > "$temp_file"; then
            rm -f "$temp_file"
            die "Could not add slicer worker authentication to $compose_file"
        fi
        chmod 600 "$temp_file"
        mv "$temp_file" "$compose_file"
    fi

    info "Slicer worker authentication configuration is present"
}

ensure_upgrade_loopback_binding() {
    local compose_file="$1"
    local temp_file
    temp_file="$(mktemp "${compose_file}.tmp.XXXXXX")"

    if ! sed \
        -e 's#- "${HTTP_PORT:-8080}:5000"#- "127.0.0.1:${HTTP_PORT:-8080}:5000"#' \
        -e 's#- "${HTTP_PORT:-8080}:80"#- "127.0.0.1:${HTTP_PORT:-8080}:80"#' \
        -e 's#- "0.0.0.0:${HTTP_PORT:-8080}:5000"#- "127.0.0.1:${HTTP_PORT:-8080}:5000"#' \
        -e 's#- "0.0.0.0:${HTTP_PORT:-8080}:80"#- "127.0.0.1:${HTTP_PORT:-8080}:80"#' \
        "$compose_file" > "$temp_file"; then
        rm -f "$temp_file"
        die "Could not secure published HTTP binding in $compose_file"
    fi

    chmod 600 "$temp_file"
    mv "$temp_file" "$compose_file"
    info "Published HTTP binding is loopback-only"
}

# ─── Logging ────────────────────────────────────────────────────────────────
info()    { printf "  ${BLUE}${ARROW}${NC} %s\n" "$*"; }
ok()      { printf "  ${GREEN}${CHECK}${NC} %s\n" "$*"; }
warn()    { printf "  ${YELLOW}!${NC} %s\n" "$*"; }
fail()    { printf "  ${RED}${CROSS}${NC} %s\n" "$*" >&2; }
die()     { fail "$@"; exit 1; }
step()    { printf "\n${BOLD}  %s${NC}\n" "$*"; }
dimtext() { printf "  ${DIM}%s${NC}\n" "$*"; }

# Spinner for long-running operations
spinner() {
    local pid=$1 msg="${2:-Working...}"
    local i=0 len=${#SPINNER_CHARS}
    if [[ ! -t 1 ]]; then
        # Non-interactive: just wait
        wait "$pid" 2>/dev/null
        return $?
    fi
    while kill -0 "$pid" 2>/dev/null; do
        local char="${SPINNER_CHARS:$((i % len)):1}"
        printf "\r  ${CYAN}%s${NC} %s" "$char" "$msg"
        sleep 0.08
        i=$((i + 1))
    done
    wait "$pid" 2>/dev/null
    local rc=$?
    printf "\r\033[K"
    return $rc
}

# Run command with spinner
run_with_spinner() {
    local msg="$1"; shift
    "$@" >/dev/null 2>&1 &
    local pid=$!
    if spinner "$pid" "$msg"; then
        ok "$msg"
        return 0
    else
        fail "$msg"
        return 1
    fi
}

# ─── Parse arguments ───────────────────────────────────────────────────────
while [[ $# -gt 0 ]]; do
    case "$1" in
        --non-interactive)  NON_INTERACTIVE=true; shift ;;
        --version)          IMAGE_TAG="${2:?--version requires a tag}"; shift 2 ;;
        --version=*)        IMAGE_TAG="${1#*=}"; shift ;;
        --port)             HTTP_PORT="${2:?--port requires a number}"; shift 2 ;;
        --port=*)           HTTP_PORT="${1#*=}"; shift ;;
        --host)             SERVER_HOST="${2:?--host requires a DNS hostname}"; SERVER_HOST_EXPLICIT=true; shift 2 ;;
        --host=*)           SERVER_HOST="${1#*=}"; SERVER_HOST_EXPLICIT=true; shift ;;
        --dir)              INSTALL_DIR="${2:?--dir requires a path}"; shift 2 ;;
        --dir=*)            INSTALL_DIR="${1#*=}"; shift ;;
        --db)               DB_ENGINE="${2:?--db requires sqlite or postgres}"; DB_EXPLICIT=true; shift 2 ;;
        --db=*)             DB_ENGINE="${1#*=}"; DB_EXPLICIT=true; shift ;;
        --profile)          DEPLOY_PROFILE="${2:?--profile requires lite, standard, or full}"; shift 2 ;;
        --profile=*)        DEPLOY_PROFILE="${1#*=}"; shift ;;
        --with-spoolman)    SPOOLMAN_URL="${2:?--with-spoolman requires a URL}"; shift 2 ;;
        --with-spoolman=*)  SPOOLMAN_URL="${1#*=}"; shift ;;
        --dry-run)          DRY_RUN=true; shift ;;
        --reuse-config)     REUSE_CONFIG=true; shift ;;
        --upgrade)          DO_UPGRADE=true; shift ;;
        --uninstall)        DO_UNINSTALL=true; shift ;;
        --status)           DO_STATUS=true; shift ;;
        --help|-h)          SHOW_HELP=true; shift ;;
        *) warn "Unknown option: $1 (ignored)"; shift ;;
    esac
done

validate_webauthn_host() {
    local host="$1"

    if [[ ! "$host" =~ ^([A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?\.)*[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?$ ]] ||
       [[ "$host" =~ ^[0-9]+(\.[0-9]+){3}$ ]]; then
        die "Passkey host must be a bare DNS hostname, not an IP address, scheme, port, or path."
    fi
}

if [[ "$SERVER_HOST_EXPLICIT" == "true" ]]; then
    validate_webauthn_host "$SERVER_HOST"
fi

# ─── Help ───────────────────────────────────────────────────────────────────
if [[ "$SHOW_HELP" == "true" ]]; then
    cat <<'HELPEOF'

  PrintFarmer Installer

  USAGE
    ./install.sh [OPTIONS]
    curl -fsSL https://raw.githubusercontent.com/OlyForge3D/PrintFarmer/main/install.sh | bash
    curl ... | bash -s -- --non-interactive --port 9090

  OPTIONS
    --non-interactive     Skip prompts, use defaults (good for automation)
    --profile PROFILE     Deployment profile (lite, standard, full)
    --version TAG         Container image tag to pull (default: latest)
    --port PORT           Local HTTP port (default: 8080)
    --host HOST           Canonical HTTPS hostname for passkeys (default: localhost)
    --dir DIR             Where to install (default: ./printfarmer)
    --db sqlite|postgres  Database engine (default: sqlite — zero config)
    --with-spoolman URL   Connect to Spoolman for filament tracking
    --dry-run             Generate config files without starting containers
    --reuse-config        Reuse existing .env if found (preserves secrets/DB config)
    --upgrade             Pull latest images and restart an existing install
    --uninstall           Stop and remove containers (data volumes preserved)
    --status              Show running container status
    --help, -h            Show this help

  DEPLOYMENT PROFILES
    lite        Single container, SQLite, ideal for Raspberry Pi (4GB+ RAM)
    standard    API + Frontend + Nginx proxy, SQLite or PostgreSQL (8GB+ RAM)
    full        Standard + Monitoring + Discovery, PostgreSQL (16GB+ RAM)

  ENVIRONMENT VARIABLES
    PRINTFARMER_PORT      Equivalent to --port
    PRINTFARMER_HOST      Equivalent to --host
    PRINTFARMER_DIR       Equivalent to --dir
    PRINTFARMER_VERSION   Equivalent to --version
    PRINTFARMER_DB        Equivalent to --db
    PRINTFARMER_PROFILE   Equivalent to --profile
    NO_COLOR=1            Disable colored output

  EXAMPLES
    # Simplest install — everything defaults, just works
    ./install.sh

    # Install locally for an HTTPS reverse proxy at farm.example.com
    ./install.sh --non-interactive --host farm.example.com --port 9090 --db postgres

    # Lightweight install for Raspberry Pi
    ./install.sh --profile lite

    # Full install with monitoring and discovery
    ./install.sh --non-interactive --profile full

    # Upgrade to a specific version
    ./install.sh --upgrade --version v2.1.0

    # Reinstall preserving existing config (secrets, DB passwords, port)
    ./install.sh --reuse-config --dir /opt/printfarmer

    # Generate files for review before starting
    ./install.sh --dry-run

  ARM/Raspberry Pi Support:
    On ARM64 platforms, 3D model file support (STL, OBJ, STEP, 3MF) and slicing
    features are automatically disabled. G-code upload and all printer management
    features work normally.

    To force-enable (if you've compiled native libs yourself):
      PFARM__Platform__ModelFilesEnabled=true PFARM__Slicer__Enabled=true ./install.sh

  AFTER INSTALL
    Open http://localhost:8080 (or your chosen port) on the host.
    For LAN or remote access, configure an HTTPS reverse proxy and use its
    HTTPS hostname. You'll be guided through creating your admin account.

HELPEOF
    exit 0
fi

# ─── Banner ─────────────────────────────────────────────────────────────────
banner() {
    echo ""
    printf "${GREEN}"
    cat <<'ART'
    ____       _       __  ______
   / __ \_____(_)___  / /_/ ____/___ __________ ___  ___  _____
  / /_/ / ___/ / __ \/ __/ /_  / __ `/ ___/ __ `__ \/ _ \/ ___/
 / ____/ /  / / / / / /_/ __/ / /_/ / /  / / / / / /  __/ /
/_/   /_/  /_/_/ /_/\__/_/    \__,_/_/  /_/ /_/ /_/\___/_/
ART
    printf "${NC}"
    printf "    ${DIM}3D Printer Management Dashboard${NC}  ${CYAN}v${INSTALLER_VERSION}${NC}\n"
    echo ""
}

banner

# ═══════════════════════════════════════════════════════════════════════════
# PLATFORM DETECTION
# ═══════════════════════════════════════════════════════════════════════════
detect_platform() {
    local kernel arch
    kernel="$(uname -s 2>/dev/null || echo 'unknown')"
    arch="$(uname -m 2>/dev/null || echo 'unknown')"

    case "$kernel" in
        Linux)   OS="linux" ;;
        Darwin)  OS="macos" ;;
        MINGW*|MSYS*|CYGWIN*) OS="windows" ;;
        *)       OS="unknown" ;;
    esac

    case "$arch" in
        x86_64|amd64) ARCH="amd64" ;;
        aarch64|arm64) ARCH="arm64" ;;
        armv7*) ARCH="armv7" ;;
        *) ARCH="$arch" ;;
    esac

    # Detect Linux distro
    DISTRO="unknown"
    DISTRO_FAMILY="unknown"
    if [[ "$OS" == "linux" ]] && [[ -f /etc/os-release ]]; then
        # shellcheck disable=SC1091
        . /etc/os-release
        DISTRO="${ID:-unknown}"
        case "$DISTRO" in
            ubuntu|debian|raspbian|linuxmint|pop) DISTRO_FAMILY="debian" ;;
            fedora|rhel|centos|rocky|alma|ol) DISTRO_FAMILY="rhel" ;;
            arch|manjaro) DISTRO_FAMILY="arch" ;;
            opensuse*|sles) DISTRO_FAMILY="suse" ;;
            *) DISTRO_FAMILY="unknown" ;;
        esac
    elif [[ "$OS" == "macos" ]]; then
        DISTRO="macos"
        DISTRO_FAMILY="macos"
    fi

    # Detect WSL
    IS_WSL=false
    if [[ "$OS" == "linux" ]] && grep -qi microsoft /proc/version 2>/dev/null; then
        IS_WSL=true
    fi
}

detect_platform
dimtext "Platform: ${OS}/${ARCH} (${DISTRO})$( [[ "$IS_WSL" == "true" ]] && echo ' [WSL]' )"

# ─── ARM platform capability detection ──────────────────────────────────────
IS_ARM=false
case "$ARCH" in
    arm64|armv7)
        IS_ARM=true
        echo "⚠️  ARM platform detected ($ARCH) — 3D model and slicing features will be disabled"
        ;;
esac

# ─── Deployment profile selection ───────────────────────────────────────────
# Validate --profile if provided on CLI
if [[ -n "$DEPLOY_PROFILE" ]]; then
    DEPLOY_PROFILE="$(lc "$DEPLOY_PROFILE")"
    case "$DEPLOY_PROFILE" in
        lite|standard|full) ;;
        *) die "Invalid profile '$DEPLOY_PROFILE'. Choose: lite, standard, full" ;;
    esac
fi

# Resolve profile: CLI flag > interactive prompt > ARM auto-default > fallback
if [[ -z "$DEPLOY_PROFILE" ]]; then
    if [[ "$NON_INTERACTIVE" == "true" ]]; then
        # Non-interactive: ARM defaults to lite, otherwise standard (backward compat)
        if [[ "$IS_ARM" == "true" ]]; then
            DEPLOY_PROFILE="lite"
            info "ARM detected — defaulting to 'lite' profile (single container, SQLite)"
        else
            DEPLOY_PROFILE="standard"
        fi
    elif [[ -t 0 ]]; then
        # Interactive terminal: show profile menu
        if [[ "$IS_ARM" == "true" ]]; then
            echo ""
            info "ARM platform detected — 'lite' profile is recommended for this hardware."
        fi
        echo ""
        printf "  ${BOLD}Select deployment profile:${NC}\n"
        printf "    ${CYAN}1${NC}) ${BOLD}Lite${NC}      — Single container, SQLite, ideal for Raspberry Pi ${DIM}(4GB+ RAM)${NC}\n"
        printf "    ${CYAN}2${NC}) ${BOLD}Standard${NC}  — API + Frontend + Proxy, SQLite or PostgreSQL ${DIM}(8GB+ RAM)${NC}\n"
        printf "    ${CYAN}3${NC}) ${BOLD}Full${NC}      — Standard + Monitoring + Discovery, PostgreSQL ${DIM}(16GB+ RAM)${NC}\n"
        echo ""

        local_default="2"
        if [[ "$IS_ARM" == "true" ]]; then
            local_default="1"
        fi
        read -rp "$(printf "  ${BLUE}?${NC} Profile ${DIM}[%s]${NC}: " "$local_default")" profile_choice
        profile_choice="${profile_choice:-$local_default}"
        case "$profile_choice" in
            1|lite)     DEPLOY_PROFILE="lite" ;;
            2|standard) DEPLOY_PROFILE="standard" ;;
            3|full)     DEPLOY_PROFILE="full" ;;
            *)          warn "Invalid choice '$profile_choice', using standard"
                        DEPLOY_PROFILE="standard" ;;
        esac
    else
        # Piped/non-terminal input without --non-interactive: ARM→lite, else standard
        if [[ "$IS_ARM" == "true" ]]; then
            DEPLOY_PROFILE="lite"
            info "ARM detected — defaulting to 'lite' profile"
        else
            DEPLOY_PROFILE="standard"
        fi
    fi
fi

# Apply profile defaults
case "$DEPLOY_PROFILE" in
    lite)
        # Lite forces SQLite — no database container
        if [[ "$DB_ENGINE" != "sqlite" ]]; then
            warn "Lite profile uses SQLite — overriding --db $DB_ENGINE"
            DB_ENGINE="sqlite"
        fi
        ;;
    full)
        # Full defaults to PostgreSQL unless user explicitly chose sqlite
        if [[ "$DB_EXPLICIT" != "true" ]] && [[ -z "${PRINTFARMER_DB:-}" ]]; then
            DB_ENGINE="postgres"
        fi
        ;;
esac

ok "Profile: $DEPLOY_PROFILE"

# ═══════════════════════════════════════════════════════════════════════════
# STATUS / UNINSTALL / UPGRADE (early exits)
# ═══════════════════════════════════════════════════════════════════════════

resolve_install_dir() {
    if command -v realpath >/dev/null 2>&1; then
        INSTALL_DIR="$(realpath -m "$INSTALL_DIR" 2>/dev/null || echo "$INSTALL_DIR")"
    elif command -v readlink >/dev/null 2>&1; then
        # macOS: readlink -f may not exist, use pwd trick
        mkdir -p "$INSTALL_DIR" 2>/dev/null || true
        INSTALL_DIR="$(cd "$INSTALL_DIR" 2>/dev/null && pwd || echo "$INSTALL_DIR")"
    fi
}

detect_compose_cmd() {
    if docker compose version &>/dev/null 2>&1; then
        COMPOSE_CMD="docker compose"
    elif command -v docker-compose &>/dev/null 2>&1; then
        if [[ "$DO_STATUS" != true && "$DO_UNINSTALL" != true ]]; then
            local version
            version=$(docker-compose version --short 2>/dev/null) || die "Docker Compose v2 or newer is required for deployment."
            if [[ ! "$version" =~ ^v?([0-9]+)\. ]] || (( BASH_REMATCH[1] < 2 )); then
                die "Docker Compose v2 or newer is required for deployment; found docker-compose $version."
            fi
        fi
        COMPOSE_CMD="docker-compose"
    else
        COMPOSE_CMD=""
    fi
}

detect_compose_cmd

# --status
if [[ "$DO_STATUS" == "true" ]]; then
    resolve_install_dir
    if [[ ! -f "$INSTALL_DIR/docker-compose.yml" ]]; then
        die "No installation found at $INSTALL_DIR"
    fi
    step "PrintFarmer Status"
    cd "$INSTALL_DIR"
    $COMPOSE_CMD ps 2>/dev/null || die "Could not read container status"
    echo ""
    exit 0
fi

# --uninstall
if [[ "$DO_UNINSTALL" == "true" ]]; then
    resolve_install_dir
    if [[ ! -f "$INSTALL_DIR/docker-compose.yml" ]]; then
        die "No installation found at $INSTALL_DIR"
    fi
    step "Uninstalling PrintFarmer"
    warn "This will stop and remove containers. Data volumes are preserved."
    if [[ "$NON_INTERACTIVE" != "true" ]]; then
        read -rp "  Continue? [y/N]: " confirm
        yn_yes "$confirm" || { info "Cancelled."; exit 0; }
    fi
    cd "$INSTALL_DIR"
    $COMPOSE_CMD down --remove-orphans 2>/dev/null || true
    ok "Containers removed"
    dimtext "Data volumes preserved. To delete everything: $COMPOSE_CMD down -v"
    dimtext "Config files remain in: $INSTALL_DIR"
    echo ""
    exit 0
fi

# A failed first start leaves the generated defaults beside (not at) the bind
# sources. Recovery may fill missing files, never replace an operator's edits.
publish_installer_bind_configs() {
    local root=$1 profile=$2 path pending
    [[ "$profile" != lite ]] || return 0
    for path in "$root/nginx/nginx-proxy.conf" "$root/monitoring/prometheus/prometheus.yml"; do
        if [[ "$profile" != full && "$path" == */prometheus.yml ]]; then continue; fi
        pending="${path%/*}/.printfarmer-${path##*/}.pending"
        if [[ -f "$path" ]]; then
            rm -f "$pending" || return 1
        elif [[ -e "$path" || -L "$path" ]]; then
            printf 'Expected a regular bind-source file, not a directory, special file or broken link: %s\n' "$path" >&2
            return 1
        elif [[ -f "$pending" && ! -L "$pending" ]]; then
            mv -n "$pending" "$path" || return 1
        else
            printf 'Missing bind-source file: %s. Rerun install.sh to regenerate defaults.\n' "$path" >&2
            return 1
        fi
    done
}

# Compose accepts both KEY=value and KEY: value, optionally exported or quoted.
installer_dotenv_value() {
    local line value found=false pattern="^[[:space:]]*(export[[:space:]]+)?$1[[:space:]]*[:=][[:space:]]*(.*)$"
    [[ -f .env ]] || return 1
    while IFS= read -r line || [[ -n "$line" ]]; do
        line=${line#$'\xef\xbb\xbf'}
        line=${line%$'\r'}
        [[ "$line" =~ $pattern ]] || continue
        value=${BASH_REMATCH[2]} found=true
        case "$value" in
            \"*\"*) value=${value#\"}; value=${value%%\"*} ;;
            \'*\'*) value=${value#\'}; value=${value%%\'*} ;;
            *) value=${value%%[[:space:]]#*}; value=${value%"${value##*[![:space:]]}"} ;;
        esac
    done < .env
    [[ "$found" == true ]] && printf '%s' "$value"
}

# The curl installer and its generated helper must work without a checkout
# or host Python. Inspect local images, not a running app or its volumes.
# Like Compose, sets the caller's files and separator from COMPOSE_FILE and
# COMPOSE_PATH_SEPARATOR (default :) in the environment, else the project .env.
installer_compose_setting() {
    local alternate disabled
    # Generating a new .env would otherwise hide a misplaced BOM from Compose.
    if [[ -f .env ]] && ! LC_ALL=C awk 'NR > 1 && /^\357\273\277/ { exit 1 }' .env; then
        printf 'Cannot read .env as a Compose file. A UTF-8 BOM is allowed only at the start.\n' >&2
        return 1
    fi
    alternate=$(installer_dotenv_value COMPOSE_ENV_FILES) || alternate=''
    disabled=$(installer_dotenv_value COMPOSE_DISABLE_ENV_FILE) || disabled=''
    if [[ -n "${COMPOSE_ENV_FILES:-$alternate}" ]]; then
        printf 'Unset COMPOSE_ENV_FILES and use the installation .env before continuing.\n' >&2
        return 1
    fi
    case "${COMPOSE_DISABLE_ENV_FILE:-$disabled}" in
        ''|0|false|False|FALSE|f|F) ;;
        *) printf 'Unset COMPOSE_DISABLE_ENV_FILE so Compose reads the installation .env.\n' >&2; return 1 ;;
    esac
    if [[ -n "${COMPOSE_FILE+set}" ]] || files=$(installer_dotenv_value COMPOSE_FILE); then
        files=${COMPOSE_FILE-$files}
        if [[ -z "$files" ]]; then
            printf 'COMPOSE_FILE is empty. Unset it for default discovery or specify the Compose files.\n' >&2
            return 1
        fi
    else
        files=''
    fi
    if [[ -n "${COMPOSE_PATH_SEPARATOR+set}" ]]; then
        separator=$COMPOSE_PATH_SEPARATOR
    else
        separator=$(installer_dotenv_value COMPOSE_PATH_SEPARATOR) || separator=''
    fi
    [[ -n "$separator" ]] || separator=:
}

# Compare names in the physical directory, not inodes: publishing with mv
# replaces the managed pathname without changing any other hard link.
is_installer_base() {
    local base=$1 dir
    [[ "${base##*/}" == docker-compose.yml ]] || return 1
    [[ "$base" == */* ]] || return 0
    dir=$(CDPATH='' cd -- "${base%/*}/" 2>/dev/null && pwd -P) && [[ "$dir" == "$(pwd -P)" ]]
}

# During generation substitute the candidate for every occurrence of the
# managed file. Relative overrides still use the installation directory.
installer_compose_files() {
    local files separator file staged=${1:-}
    installer_files=()
    # Like Compose: the COMPOSE_FILE list, otherwise the first default file
    # and the first default override.
    installer_compose_setting || return 1
    if [[ -n "$files" ]]; then
        while :; do
            file=${files%%"$separator"*}
            if [[ -z "$file" || "$file" == - ]]; then
                printf 'COMPOSE_FILE must name a file at every position.\n' >&2
                return 1
            fi
            if [[ -n "$staged" ]] && is_installer_base "$file"; then file=$staged; fi
            installer_files+=(-f "$file")
            [[ "$files" == *"$separator"* ]] || break
            files=${files#*"$separator"}
        done
    else
        for file in compose.yaml compose.yml docker-compose.yml docker-compose.yaml ''; do
            if [[ -f "$file" || ( -n "$staged" && "$file" == docker-compose.yml ) ]]; then
                installer_files+=(-f "${staged:-$file}")
                break
            fi
        done
        if [[ -z "$file" ]]; then
            printf 'No Compose file in %s\n' "$PWD" >&2
            return 1
        fi
        for file in compose.override.yml compose.override.yaml docker-compose.override.yml docker-compose.override.yaml; do
            if [[ -f "$file" ]]; then
                installer_files+=(-f "$file")
                break
            fi
        done
    fi
}

# Sets installer_compose, naming the Compose files every other command uses,
# and installer_images, Compose's canonical "service image" pairs.
resolve_installer_services() {
    local config named
    installer_compose_files || return 1
    installer_compose=("$@" "${installer_files[@]}")
    # Pinned starts need the files named, so they must give the project
    # Compose selects itself; .env references Compose expands, for example,
    # are refused. Never print or save the interpolated config.
    if ! config=$("$@" config < /dev/null) || ! named=$("${installer_compose[@]}" config < /dev/null) || [[ "$config" != "$named" ]]; then
        printf 'Cannot name the Compose files this project uses. Set COMPOSE_FILE to a literal list of files.\n' >&2
        return 1
    fi
    installer_images=$(builtin printf '%s\n' "$config" | installer_service_images)
}

# Use Compose's canonical service -> image mapping, not the unordered --images list.
installer_service_images() {
    awk '
        /^services:$/ { services = 1; next }
        /^[^ ]/ { services = 0 }
        services && /^  [^ ]/ {
            if ($0 !~ /^  [a-zA-Z0-9_.-]+:$/) exit 1
            name = substr($1, 1, length($1)-1)
            count++
        }
        services && /^    image: / { print name, $2; images++ }
        END { if (!count || images != count) exit 1 }
    '
}

# Staging hides existing destinations, and mv to a directory would succeed inside it.
require_installer_outputs() {
    local target
    local targets=(.env docker-compose.yml)
    if [[ "$DO_UPGRADE" != true ]]; then
        targets+=(printfarmer.sh)
        if [[ "$IS_ARM" == true ]]; then targets+=(appsettings.Platform.json); fi
    fi
    for target in "${targets[@]}"; do
        if [[ -e "$target" && ! -f "$target" ]]; then
            printf '%s must be a regular file in the installation directory.\n' "$target" >&2
            return 1
        fi
    done
}

# install.sh generates and migrates docker-compose.yml in this directory, so
# it must be the first Compose file the installation selects; overrides may
# follow it. Checked by name rather than file identity, because the upgrade
# migrations replace the file, and without Compose so it can run before
# install.sh writes anything.
require_installer_base() {
    local files separator base
    require_installer_outputs || return 1
    installer_compose_setting || return 1
    if [[ -n "$files" ]]; then
        base=${files%%"$separator"*}
    elif [[ -f compose.yaml ]]; then
        base=compose.yaml
    elif [[ -f compose.yml ]]; then
        base=compose.yml
    elif [[ ! -f docker-compose.yml && -f docker-compose.yaml ]]; then
        base=docker-compose.yaml
    else
        return 0
    fi
    is_installer_base "$base" && return 0
    printf 'Compose would use %s, not the docker-compose.yml that install.sh manages here, as its base file. Start COMPOSE_FILE with docker-compose.yml, or remove the other default Compose file.\n' "$base" >&2
    return 1
}

# Prints KEY='VALUE' for a regenerated .env, refusing a value it cannot keep
# literally. Compose reads a backslash before the closing quote as an escape.
installer_kept_line() {
    if [[ "$2" == *[\'\$\\]* || "$2" == *$'\n'* || "$2" == *$'\r'* ]]; then
        printf 'Cannot keep %s=%s in the regenerated .env. Use a literal list without single quotes, backslashes, $ or line breaks.\n' "$1" "$2" >&2
        return 1
    fi
    printf "%s='%s'\n" "$1" "$2"
}

# Prints the COMPOSE_FILE and COMPOSE_PATH_SEPARATOR this run uses, from the
# environment or else the project .env, as literal .env lines, so later
# commands without them in the environment select the same files.
installer_kept_selection() {
    local value=''
    if [[ -n "${COMPOSE_FILE+set}" ]] || value=$(installer_dotenv_value COMPOSE_FILE); then
        installer_kept_line COMPOSE_FILE "${COMPOSE_FILE-$value}" || return 1
    fi
    value=''
    if [[ -n "${COMPOSE_PATH_SEPARATOR+set}" ]] || value=$(installer_dotenv_value COMPOSE_PATH_SEPARATOR); then
        installer_kept_line COMPOSE_PATH_SEPARATOR "${COMPOSE_PATH_SEPARATOR-$value}" || return 1
    fi
}

# Every service except the known non-.NET ones must pass the .NET inventory,
# so an unrecognized service fails closed. The go2rtc camera relay is exempt
# only while its image repository is go2rtc.
installer_dotnet_service() {
    local relay='^([^/@]+/)*go2rtc([:@][^/]*)?$'
    case "$1" in
        nginx-proxy|prometheus|frontend|database|grafana) return 1 ;;
        go2rtc) [[ ! "$2" =~ $relay ]] ;;
    esac
}

check_installer_dotnet_image() {
    local inventory framework
    if ! inventory=$(docker run --rm --network none --pull never --entrypoint dotnet "$1" --list-runtimes < /dev/null); then
        printf 'Cannot list .NET runtimes in %s\n' "$2" >&2
        return 1
    fi
    for framework in Microsoft.NETCore.App Microsoft.AspNetCore.App; do
        if ! awk -v name="$framework" '
            $1 == name && $2 ~ /^10\.0\.[1-9][0-9]*$/ && substr($2, 6) + 0 >= 16 { ok = 1 }
            END { exit !ok }
        ' <<< "$inventory"; then
            printf '%s requires %s 10.0.16 or a later stable 10.0 patch\n' "$2" "$framework" >&2
            return 1
        fi
    done
}

check_installer_runtimes() {
    local service image identity found=false
    resolve_installer_services "$@" || return 1
    installer_pins='services:'
    installer_bind_profile=lite
    while read -r service image; do
        [[ -n "$service" && -n "$image" && "$image" != -* ]] || return 1
        if ! identity=$(docker image inspect --format '{{.Id}}' "$image" 2>/dev/null); then
            docker pull "$image" || return 1
            identity=$(docker image inspect --format '{{.Id}}' "$image") || return 1
        fi
        [[ "$identity" =~ ^sha256:[0-9a-f]{64}$ ]] || return 1
        case "$service" in
            api|printfarmer|monolith) found=true ;;
            nginx-proxy) if [[ "$installer_bind_profile" != full ]]; then installer_bind_profile=standard; fi ;;
            prometheus) installer_bind_profile=full ;;
        esac
        installer_dotnet_service "$service" "$image" || continue
        check_installer_dotnet_image "$identity" "$image" || return 1
        printf -v installer_pins '%s\n  %s:\n    image: %s' "$installer_pins" "$service" "$identity"
    done <<< "$installer_images"
    if [[ "$found" != true ]]; then
        printf 'No PrintFarmer application image in Compose configuration\n' >&2
        return 1
    fi
}

# List what 'compose restart' selects for the configured services. Sets
# installer_restart_services (services with a container), installer_restart_ids
# ("service container" per service container), installer_restart_checks
# ("service container image created configured" for every selected container,
# including one-offs that Compose restarts before v2.7.0) and installer_missing
# ("service image" without a service container).
collect_installer_containers() {
    local service image containers container details identity oneoff created label records present version
    local oneoffs_restarted=true release='^v?([0-9]+)\.([0-9]+)\.' name='^[a-zA-Z0-9._-]+$'
    installer_restart_services='' installer_restart_ids='' installer_restart_checks='' installer_missing=''
    # An unknown version is treated like Compose before v2.7.0.
    if version=$("$@" version --short 2>/dev/null < /dev/null) &&
        [[ "$version" =~ $release ]] &&
        (( BASH_REMATCH[1] > 2 || (BASH_REMATCH[1] == 2 && BASH_REMATCH[2] >= 7) )); then
        oneoffs_restarted=false
    fi
    # List the project once: before v2.15.0, 'ps <service>' fails for a
    # configured service without a container. -a keeps stopped containers,
    # which restart also starts.
    if ! containers=$("${installer_compose[@]}" ps -a -q < /dev/null); then
        printf 'Cannot list Compose containers\n' >&2
        return 1
    fi
    records=''
    while read -r container; do
        [[ -n "$container" ]] || continue
        if [[ ! "$container" =~ ^[0-9a-f]{12,64}$ ]]; then
            printf 'Unexpected Compose container ID\n' >&2
            return 1
        fi
        if ! details=$(docker inspect --format '{{.Image}}|{{index .Config.Labels "com.docker.compose.oneoff"}}|{{.Config.Image}}|{{index .Config.Labels "com.docker.compose.service"}}' "$container" < /dev/null); then
            printf 'Cannot inspect container %s\n' "${container:0:12}" >&2
            return 1
        fi
        IFS='|' read -r identity oneoff created label <<< "$details"
        if [[ ! "$label" =~ $name ]]; then
            printf 'Unexpected Compose metadata for container %s\n' "${container:0:12}" >&2
            return 1
        fi
        records+="$label|$container|$identity|$oneoff|$created"$'\n'
    done <<< "$containers"
    while read -r service image; do
        [[ -n "$service" && -n "$image" && "$image" != -* ]] || return 1
        present=false
        while IFS='|' read -r label container identity oneoff created; do
            [[ "$label" == "$service" ]] || continue
            # A one-off never counts as the service's container.
            case "$oneoff" in
                False)
                    present=true
                    installer_restart_ids+="$service $container"$'\n'
                    ;;
                True) [[ "$oneoffs_restarted" == true ]] || continue ;;
                *)
                    printf 'Unexpected Compose metadata for %s container %s\n' "$service" "${container:0:12}" >&2
                    return 1
                    ;;
            esac
            if [[ ! "$identity" =~ ^sha256:[0-9a-f]{64}$ || -z "$created" ]]; then
                printf 'Unexpected image for %s container %s\n' "$service" "${container:0:12}" >&2
                return 1
            fi
            installer_restart_checks+="$service $container $identity $created $image"$'\n'
        done <<< "$records"
        if [[ "$present" == true ]]; then
            installer_restart_services+="$service "
        else
            installer_missing+="$service $image"$'\n'
        fi
    done <<< "$installer_images"
}

# 'compose restart' reuses existing containers, so classify and check each one
# by the image it was created from and runs, not the image its tag names now.
check_installer_containers() {
    local service image container identity created found=false
    resolve_installer_services "$@" || return 1
    collect_installer_containers "$@" || return 1
    while read -r service image; do
        [[ -n "$service" ]] || continue
        # An absent relay or unchecked service has nothing to restart.
        installer_dotnet_service "$service" "$image" || continue
        printf 'No %s container to restart. Use ./printfarmer.sh start.\n' "$service" >&2
        return 1
    done <<< "$installer_missing"
    while read -r service container identity created configured; do
        [[ -n "$service" ]] || continue
        case "$service" in api|printfarmer|monolith) found=true ;; esac
        # Exempt only when both the configured image and the one the container
        # was created from are exempt, such as go2rtc on both sides.
        if ! installer_dotnet_service "$service" "$created" && ! installer_dotnet_service "$service" "$configured"; then
            continue
        fi
        if ! check_installer_dotnet_image "$identity" "$service container ${container:0:12} ($identity)"; then
            printf 'Not restarted. Recreate it from checked images with ./printfarmer.sh start or update.\n' >&2
            return 1
        fi
    done <<< "$installer_restart_checks"
    if [[ "$found" != true ]]; then
        printf 'No PrintFarmer application image in Compose configuration\n' >&2
        return 1
    fi
}

# Compose selects containers again when it restarts them. Report a service
# container replaced in the meantime, which it may have restarted unchecked.
check_installer_restarted() {
    local checked=$1
    shift
    collect_installer_containers "$@" || return 1
    if [[ "$installer_restart_ids" != "$checked" ]]; then
        printf 'Containers changed during restart and may not have been checked. Recreate them from checked images with ./printfarmer.sh start.\n' >&2
        return 1
    fi
}

# --upgrade
if [[ "$DO_UPGRADE" == "true" ]]; then
    resolve_install_dir
    if [[ ! -f "$INSTALL_DIR/docker-compose.yml" ]]; then
        die "No installation found at $INSTALL_DIR. Run without --upgrade first."
    fi
    step "Upgrading PrintFarmer"
    cd "$INSTALL_DIR"
    # The migrations below edit docker-compose.yml, so stop before changing
    # anything when Compose would use another base file or cannot be named,
    # now or in later commands that use the selection stored in .env.
    { require_installer_base && (unset COMPOSE_FILE COMPOSE_PATH_SEPARATOR; require_installer_base) &&
        resolve_installer_services $COMPOSE_CMD; } ||
        die "Upgrade stopped before changing anything."
    if [[ "$IMAGE_TAG" != "latest" ]]; then
        # Update .env with new image tag
        if [[ -f .env ]]; then
            if grep -q '^IMAGE_TAG=' .env; then
                sed -i.bak "s/^IMAGE_TAG=.*/IMAGE_TAG=${IMAGE_TAG}/" .env && rm -f .env.bak
            fi
        fi
        info "Image tag → ${IMAGE_TAG}"
    fi
    ensure_upgrade_loopback_binding "docker-compose.yml"
    ensure_upgrade_slicer_worker_key ".env" "docker-compose.yml"
    run_with_spinner "Pulling latest images" "${installer_compose[@]}" pull || die "Pull failed"
    check_installer_runtimes $COMPOSE_CMD || die "Runtime preflight failed; existing containers were not restarted."
    publish_installer_bind_configs . "$installer_bind_profile"
    info "Restarting containers..."
    "${installer_compose[@]}" -f - up -d --remove-orphans --no-build --pull never <<< "$installer_pins"
    ok "Upgrade complete"
    echo ""
    exit 0
fi

# ═══════════════════════════════════════════════════════════════════════════
# PREREQUISITES
# ═══════════════════════════════════════════════════════════════════════════
step "Checking prerequisites"

# --- Docker ---
install_docker_hint() {
    echo ""
    case "$DISTRO_FAMILY" in
        debian)
            info "Install Docker with:"
            printf "    ${BOLD}curl -fsSL https://get.docker.com | sh${NC}\n"
            printf "    ${BOLD}sudo usermod -aG docker \$USER${NC}\n"
            dimtext "Then log out and back in, and re-run this installer."
            ;;
        rhel)
            info "Install Docker with:"
            printf "    ${BOLD}sudo dnf install -y docker-ce docker-ce-cli containerd.io docker-compose-plugin${NC}\n"
            printf "    ${BOLD}sudo systemctl enable --now docker${NC}\n"
            printf "    ${BOLD}sudo usermod -aG docker \$USER${NC}\n"
            ;;
        macos)
            info "Install Docker Desktop:"
            printf "    ${BOLD}https://www.docker.com/products/docker-desktop/${NC}\n"
            dimtext "Or with Homebrew: brew install --cask docker"
            ;;
        *)
            info "Install Docker: https://docs.docker.com/get-docker/"
            ;;
    esac
    echo ""
}

# Check Docker binary
if ! command -v docker &>/dev/null; then
    fail "Docker is not installed"
    install_docker_hint

    # Offer auto-install on supported Linux distros
    if [[ "$OS" == "linux" && "$DISTRO_FAMILY" =~ ^(debian|rhel)$ && "$NON_INTERACTIVE" != "true" ]]; then
        read -rp "  Install Docker automatically? [y/N]: " auto_install
        if yn_yes "$auto_install"; then
            step "Installing Docker"
            if curl -fsSL https://get.docker.com | sh 2>&1 | tail -5; then
                sudo usermod -aG docker "$USER" 2>/dev/null || true
                ok "Docker installed"
                warn "You may need to log out and back in for group changes."
                warn "Trying to continue with sudo..."
                # Try newgrp or sudo for this session
                if ! docker info &>/dev/null; then
                    die "Docker installed but not accessible yet. Log out, log back in, and re-run."
                fi
            else
                die "Docker installation failed. Install manually and re-run."
            fi
        else
            exit 1
        fi
    else
        exit 1
    fi
fi

# Check Docker daemon is running
if ! docker info &>/dev/null 2>&1; then
    fail "Docker daemon is not running"
    case "$OS" in
        linux)
            info "Start it with: ${BOLD}sudo systemctl start docker${NC}"
            if [[ "$NON_INTERACTIVE" != "true" ]]; then
                read -rp "  Start Docker now? [y/N]: " start_docker
                if yn_yes "$start_docker"; then
                    sudo systemctl start docker 2>/dev/null || die "Could not start Docker"
                    sleep 2
                    docker info &>/dev/null || die "Docker still not responding after start"
                    ok "Docker started"
                else
                    exit 1
                fi
            else
                exit 1
            fi
            ;;
        macos)
            info "Open Docker Desktop from your Applications folder"
            die "Start Docker Desktop and re-run this installer"
            ;;
        *)
            die "Start the Docker daemon and re-run this installer"
            ;;
    esac
fi

# Get Docker version (portable — no PCRE)
DOCKER_VER="$(docker --version 2>/dev/null | sed 's/[^0-9.]//g; s/\.$//' | head -c 20)"
ok "Docker ${DOCKER_VER:-unknown}"

# Check Docker Compose
if [[ -z "$COMPOSE_CMD" ]]; then
    fail "Docker Compose not found"
    case "$OS" in
        linux)
            info "Install the compose plugin:"
            printf "    ${BOLD}sudo apt-get install docker-compose-plugin${NC}  (Debian/Ubuntu)\n"
            printf "    ${BOLD}sudo dnf install docker-compose-plugin${NC}      (Fedora/RHEL)\n"
            ;;
        macos)
            info "Docker Desktop includes Compose. Make sure it's up to date."
            ;;
    esac
    die "Install Docker Compose and re-run."
fi

COMPOSE_VER="$($COMPOSE_CMD version 2>/dev/null | sed 's/[^0-9.]//g; s/\.$//' | head -c 20)"
ok "Docker Compose ${COMPOSE_VER:-unknown}"

# Check available disk space (warn if <2GB)
check_disk_space() {
    local target_dir="$1"
    local available_kb
    if command -v df >/dev/null 2>&1; then
        available_kb=$(df -k "$(dirname "$target_dir")" 2>/dev/null | tail -1 | awk '{print $4}')
        if [[ -n "$available_kb" ]] && [[ "$available_kb" =~ ^[0-9]+$ ]]; then
            local available_gb=$((available_kb / 1048576))
            if [[ $available_kb -lt 2097152 ]]; then
                warn "Low disk space: ~${available_gb}GB available (recommend 2GB+)"
            fi
        fi
    fi
}

# Check port availability
check_port() {
    local port="$1"
    if command -v lsof >/dev/null 2>&1; then
        if lsof -Pi ":$port" -sTCP:LISTEN -t >/dev/null 2>&1; then
            return 1
        fi
    elif command -v ss >/dev/null 2>&1; then
        if ss -tlnp 2>/dev/null | grep -q ":$port "; then
            return 1
        fi
    fi
    return 0
}

if ! check_port "$HTTP_PORT"; then
    warn "Port $HTTP_PORT is already in use"
    if [[ "$NON_INTERACTIVE" != "true" ]]; then
        read -rp "  Use a different port? [8081]: " alt_port
        HTTP_PORT="${alt_port:-8081}"
        if ! check_port "$HTTP_PORT"; then
            die "Port $HTTP_PORT is also in use. Free the port and try again."
        fi
        ok "Using port $HTTP_PORT"
    else
        die "Port $HTTP_PORT is in use. Use --port to specify another."
    fi
fi

# ═══════════════════════════════════════════════════════════════════════════
# INTERACTIVE CONFIGURATION
# ═══════════════════════════════════════════════════════════════════════════
ask() {
    local prompt="$1" default="$2" var="$3"
    if [[ "$NON_INTERACTIVE" == "true" ]]; then
        eval "$var=\"\${!var:-$default}\""
        return
    fi
    local current="${!var:-$default}"
    read -rp "$(printf "  ${BLUE}?${NC} %-30s ${DIM}[%s]${NC}: " "$prompt" "$current")" input
    eval "$var=\"${input:-$current}\""
}

if [[ "$NON_INTERACTIVE" != "true" ]]; then
    step "Configuration"
    dimtext "Press Enter to accept defaults."
    echo ""
fi

ask "Install directory"           "$INSTALL_DIR"  INSTALL_DIR
ask "HTTP port"                   "$HTTP_PORT"    HTTP_PORT
ask "Image version"               "$IMAGE_TAG"    IMAGE_TAG

# Only prompt for database if profile allows choice
if [[ "$DEPLOY_PROFILE" == "lite" ]]; then
    dimtext "Database: sqlite (lite profile)"
elif [[ "$DEPLOY_PROFILE" == "full" && "$DB_EXPLICIT" != "true" ]]; then
    dimtext "Database: postgres (full profile default)"
else
    ask "Database (sqlite/postgres)"  "$DB_ENGINE"    DB_ENGINE
fi

if [[ "$NON_INTERACTIVE" != "true" && -z "$SPOOLMAN_URL" ]]; then
    ask "Spoolman URL (blank=skip)" "" SPOOLMAN_URL
fi

# Validate DB engine
DB_ENGINE="$(lc "$DB_ENGINE")"
if [[ "$DB_ENGINE" != "sqlite" && "$DB_ENGINE" != "postgres" ]]; then
    warn "Unknown database '$DB_ENGINE', defaulting to sqlite"
    DB_ENGINE="sqlite"
fi

echo ""

# ═══════════════════════════════════════════════════════════════════════════
# INSTALLATION
# ═══════════════════════════════════════════════════════════════════════════
step "Installing PrintFarmer"

# Resolve install dir
resolve_install_dir
check_disk_space "$INSTALL_DIR"
mkdir -p "$INSTALL_DIR"
INSTALL_DIR=$(cd "$INSTALL_DIR" && pwd -P) || die "Cannot resolve the installation directory."
info "Directory: $INSTALL_DIR"
# Before replacing or generating any file, refuse a directory whose Compose
# selection has another base file or cannot be kept in the regenerated .env,
# which records the selection so later commands use it without COMPOSE_FILE
# in their environment.
KEPT_SELECTION=$(cd "$INSTALL_DIR" && require_installer_base && installer_kept_selection) ||
    die "No files were changed in $INSTALL_DIR."

# ─── Detect existing configuration ─────────────────────────────────────────
EXISTING_ENV=""
if [[ -f "$INSTALL_DIR/.env" ]]; then
    # Auto-detect: existing installation found
    if [[ "$REUSE_CONFIG" == "true" ]]; then
        EXISTING_ENV="$INSTALL_DIR/.env"
        ok "Reusing existing config: $EXISTING_ENV"
    elif [[ "$NON_INTERACTIVE" == "true" ]]; then
        # Non-interactive mode: reuse by default (safe — preserves secrets)
        EXISTING_ENV="$INSTALL_DIR/.env"
        ok "Existing config detected — reusing (non-interactive mode)"
    else
        warn "Existing installation found at $INSTALL_DIR/.env"
        read -rp "$(printf "  ${BLUE}?${NC} Reuse existing config (preserves secrets/DB)? ${DIM}[Y/n]${NC}: ")" reuse_yn
        if ! yn_no "$reuse_yn"; then
            EXISTING_ENV="$INSTALL_DIR/.env"
            ok "Reusing existing config"
        else
            warn "Generating fresh config (existing .env will be overwritten)"
        fi
    fi
fi

# Load values from existing .env if reusing
if [[ -n "$EXISTING_ENV" ]]; then
    # Extract preserved values (secrets we must not regenerate)
    _existing_jwt=$(grep "^Jwt__Key=" "$EXISTING_ENV" 2>/dev/null | cut -d= -f2- | tr -d '\r' || true)
    _existing_db_pw=$(grep "^POSTGRES_PASSWORD=" "$EXISTING_ENV" 2>/dev/null | cut -d= -f2- | tr -d '\r' || true)
    _existing_connstr=$(grep "^ConnectionStrings__Default=" "$EXISTING_ENV" 2>/dev/null | cut -d= -f2- | tr -d '\r' || true)
    _existing_provider=$(grep "^DB_PROVIDER=" "$EXISTING_ENV" 2>/dev/null | cut -d= -f2- | tr -d '\r' || true)
    _existing_port=$(grep "^HTTP_PORT=" "$EXISTING_ENV" 2>/dev/null | cut -d= -f2- | tr -d '\r' || true)
    _existing_profile=$(grep "^DEPLOY_PROFILE=" "$EXISTING_ENV" 2>/dev/null | cut -d= -f2- | tr -d '\r' || true)
    _existing_tag=$(grep "^IMAGE_TAG=" "$EXISTING_ENV" 2>/dev/null | cut -d= -f2- | tr -d '\r' || true)
    _existing_spoolman=$(grep "^PFARM__Spoolman__BaseUrl=" "$EXISTING_ENV" 2>/dev/null | cut -d= -f2- | tr -d '\r' || true)
    _existing_webauthn_rp_id=$(read_env_value "$EXISTING_ENV" "WebAuthn__RelyingPartyId")
    _existing_webauthn_rp_name=$(read_env_value "$EXISTING_ENV" "WebAuthn__RelyingPartyName")
    _existing_webauthn_origin=$(read_env_value "$EXISTING_ENV" "WebAuthn__Origin")
    _existing_worker_key="$(read_slicer_shared_key "$EXISTING_ENV")"
    _existing_grafana_pw=$(grep "^GRAFANA_ADMIN_PASSWORD=" "$EXISTING_ENV" 2>/dev/null | cut -d= -f2- | tr -d '\r' || true)

    # Apply preserved values (CLI flags override where explicitly set)
    if [[ -n "$_existing_jwt" ]]; then
        JWT_KEY_PRESERVED="$_existing_jwt"
    fi
    if [[ -n "$_existing_db_pw" ]]; then
        DB_PASSWORD="$_existing_db_pw"
    fi
    if [[ -n "$_existing_connstr" ]]; then
        CONNSTR_PRESERVED="$_existing_connstr"
    fi
    if [[ -n "$_existing_provider" ]]; then
        # Only override DB_ENGINE if user didn't explicitly set --db
        if [[ "$DB_EXPLICIT" != "true" ]]; then
            DB_ENGINE="$(lc "$_existing_provider")"
        fi
    fi
    if [[ -n "$_existing_port" && "$HTTP_PORT" == "${PRINTFARMER_PORT:-8080}" ]]; then
        HTTP_PORT="$_existing_port"
    fi
    if [[ -n "$_existing_profile" && -z "$DEPLOY_PROFILE" ]]; then
        DEPLOY_PROFILE="$_existing_profile"
    fi
    if [[ -n "$_existing_tag" && "$IMAGE_TAG" == "${PRINTFARMER_VERSION:-latest}" ]]; then
        # Don't override if user explicitly passed --version
        IMAGE_TAG="$_existing_tag"
    fi
    if [[ -n "$_existing_spoolman" && -z "$SPOOLMAN_URL" ]]; then
        SPOOLMAN_URL="$_existing_spoolman"
    fi
    if [[ "$SERVER_HOST_EXPLICIT" != "true" && -n "$_existing_webauthn_rp_id" && -n "$_existing_webauthn_origin" ]]; then
        SERVER_HOST="$_existing_webauthn_rp_id"
        WEBAUTHN_RP_NAME="$_existing_webauthn_rp_name"
        WEBAUTHN_ORIGIN="$_existing_webauthn_origin"
    fi
    if [[ -n "$_existing_worker_key" ]]; then
        WORKER_SHARED_API_KEY_PRESERVED="$_existing_worker_key"
    fi
    if [[ -n "$_existing_grafana_pw" ]]; then
        GRAFANA_ADMIN_PASSWORD_PRESERVED="$_existing_grafana_pw"
    fi

    dimtext "Preserved: JWT key, DB credentials, connection string"
    if [[ -n "$_existing_worker_key" ]]; then dimtext "Preserved: slicer worker key"; fi
    if [[ -n "$_existing_port" ]]; then dimtext "Port: $_existing_port"; fi
    if [[ -n "$_existing_profile" ]]; then dimtext "Profile: $_existing_profile"; fi
fi

validate_webauthn_host "$SERVER_HOST"

# ─── Generate secrets ───────────────────────────────────────────────────────
JWT_KEY="${JWT_KEY_PRESERVED:-$(generate_secret 64)}"
WORKER_SHARED_API_KEY="${WORKER_SHARED_API_KEY:-${WORKER_SHARED_API_KEY_PRESERVED:-$(generate_secret 64)}}"
# Grafana ships no safe default (see issue #1295); generate one whenever the
# "full" profile (which includes the monitoring stack) is selected so the
# compose file never has to fall back to a well-known admin/admin password.
if [[ "$DEPLOY_PROFILE" == "full" ]]; then
    GRAFANA_ADMIN_PASSWORD="${GRAFANA_ADMIN_PASSWORD:-${GRAFANA_ADMIN_PASSWORD_PRESERVED:-$(generate_secret 24)}}"
fi

if [[ -z "${WEBAUTHN_ORIGIN:-}" && "$SERVER_HOST" == "localhost" ]]; then
    WEBAUTHN_ORIGIN="http://localhost:${HTTP_PORT}"
elif [[ -z "${WEBAUTHN_ORIGIN:-}" ]]; then
    WEBAUTHN_ORIGIN="https://${SERVER_HOST}"
fi
WEBAUTHN_RP_NAME="${WEBAUTHN_RP_NAME:-PrintFarmer}"

# ─── Generate .env ──────────────────────────────────────────────────────────
info "Writing configuration..."

if [[ "$DB_ENGINE" == "postgres" ]]; then
    DB_PASSWORD="${DB_PASSWORD:-$(generate_secret 32)}"
fi
GENERATED_AT="$(date '+%Y-%m-%d %H:%M:%S')"
ENV_TEMP_FILE="$(mktemp "$INSTALL_DIR/.env.tmp.XXXXXX")"
COMPOSE_TEMP_FILE=""
STAGED_PROJECT=""
cleanup_generated_files() {
    rm -f "$ENV_TEMP_FILE"
    if [[ -n "$COMPOSE_TEMP_FILE" ]]; then rm -f "$COMPOSE_TEMP_FILE"; fi
    if [[ -n "$STAGED_PROJECT" ]]; then
        find "$STAGED_PROJECT" -maxdepth 1 -type l -delete
        rmdir "$STAGED_PROJECT"
    fi
}
trap cleanup_generated_files EXIT
trap 'exit 1' INT TERM HUP
chmod 600 "$ENV_TEMP_FILE"
COMPOSE_TEMP_FILE="$(mktemp "$INSTALL_DIR/.docker-compose.tmp.XXXXXX")"

if [[ "$DB_ENGINE" == "postgres" ]]; then
    CONNSTR="${CONNSTR_PRESERVED:-Host=database;Port=5432;Database=printfarmer;Username=printfarmer;Password=${DB_PASSWORD}}"
    cat > "$ENV_TEMP_FILE" <<ENVEOF
# PrintFarmer — generated ${GENERATED_AT}
REGISTRY_HOST=${REGISTRY_HOST}
IMAGE_TAG=${IMAGE_TAG}
HTTP_PORT=${HTTP_PORT}
DEPLOY_PROFILE=${DEPLOY_PROFILE}

# Database: PostgreSQL
DB_PROVIDER=Postgres
POSTGRES_DB=printfarmer
POSTGRES_USER=printfarmer
POSTGRES_PASSWORD=${DB_PASSWORD}
ConnectionStrings__Default=${CONNSTR}

# Auth
Jwt__Key=${JWT_KEY}
Jwt__Issuer=PrintFarmer
Jwt__Audience=PrintFarmer
WORKER_SHARED_API_KEY=${WORKER_SHARED_API_KEY}

# Runtime
ASPNETCORE_ENVIRONMENT=Production
DEVMODE_BYPASS_AUTH=false
CORS__AllowedOrigins=http://localhost:${HTTP_PORT}
WebAuthn__RelyingPartyId=${SERVER_HOST}
WebAuthn__RelyingPartyName=${WEBAUTHN_RP_NAME}
WebAuthn__Origin=${WEBAUTHN_ORIGIN}
ALLOW_LOCAL_NETWORK=false
ALLOWED_NETWORK_RANGES=192.168.0.0/16,10.0.0.0/8,172.16.0.0/12
PFARM__NetworkDiscovery__EnableDiscovery=true
PFARM__Spoolman__BaseUrl=${SPOOLMAN_URL}
ENVEOF
else
    # SQLite — no database container needed
    CONNSTR="${CONNSTR_PRESERVED:-Data Source=/data/printfarmer.db}"
    cat > "$ENV_TEMP_FILE" <<ENVEOF
# PrintFarmer — generated ${GENERATED_AT}
REGISTRY_HOST=${REGISTRY_HOST}
IMAGE_TAG=${IMAGE_TAG}
HTTP_PORT=${HTTP_PORT}
DEPLOY_PROFILE=${DEPLOY_PROFILE}

# Database: SQLite (zero config)
DB_PROVIDER=Sqlite
ConnectionStrings__Default=${CONNSTR}

# Auth
Jwt__Key=${JWT_KEY}
Jwt__Issuer=PrintFarmer
Jwt__Audience=PrintFarmer
WORKER_SHARED_API_KEY=${WORKER_SHARED_API_KEY}

# Runtime
ASPNETCORE_ENVIRONMENT=Production
DEVMODE_BYPASS_AUTH=false
CORS__AllowedOrigins=http://localhost:${HTTP_PORT}
WebAuthn__RelyingPartyId=${SERVER_HOST}
WebAuthn__RelyingPartyName=${WEBAUTHN_RP_NAME}
WebAuthn__Origin=${WEBAUTHN_ORIGIN}
ALLOW_LOCAL_NETWORK=false
ALLOWED_NETWORK_RANGES=192.168.0.0/16,10.0.0.0/8,172.16.0.0/12
PFARM__NetworkDiscovery__EnableDiscovery=true
PFARM__Spoolman__BaseUrl=${SPOOLMAN_URL}
ENVEOF
fi

# Append monitoring credentials when the "full" profile enables Grafana
if [[ "$DEPLOY_PROFILE" == "full" ]]; then
    cat >> "$ENV_TEMP_FILE" <<MONITORINGEOF

# Monitoring (Grafana admin credentials — no default; see issue #1295)
GRAFANA_ADMIN_PASSWORD=${GRAFANA_ADMIN_PASSWORD}
MONITORINGEOF
fi

# Append ARM platform overrides if running on ARM
if [[ "$IS_ARM" == "true" ]]; then
    cat >> "$ENV_TEMP_FILE" <<ARMEOF

# ARM Platform — 3D model and slicing features disabled
PFARM__Slicer__Enabled=false
PFARM__Platform__ModelFilesEnabled=false
PFARM__Platform__ThumbnailGenerationEnabled=false
PFARM__Platform__Architecture=${ARCH}
ARMEOF
fi

# Record the Compose file selection checked before any change.
[[ -z "$KEPT_SELECTION" ]] || printf '%s\n' "$KEPT_SELECTION" >> "$ENV_TEMP_FILE"

# A reinstall may use the same bind mounts as a running deployment.
stage_installer_bind_configs() {
    if [[ "$DEPLOY_PROFILE" == "lite" ]]; then return 0; fi
    local config
    mkdir -p "$INSTALL_DIR/nginx"
    config=$(mktemp "$INSTALL_DIR/nginx/.printfarmer-nginx.XXXXXX")
    cat > "$config" <<'NGINXEOF'
user nginx;
worker_processes auto;
pid /var/cache/nginx/nginx.pid;
error_log /var/log/nginx/error.log warn;

events { worker_connections 1024; }

http {
    include       /etc/nginx/mime.types;
    default_type  application/octet-stream;
    sendfile on;
    keepalive_timeout 65;
    client_max_body_size 500M;

    gzip on;
    gzip_vary on;
    gzip_min_length 1024;
    gzip_types text/plain text/css text/xml text/javascript application/javascript application/json;

    resolver 127.0.0.11:53 valid=10s;
    resolver_timeout 5s;

    upstream api_backend      { server api:5245; }
    upstream frontend_backend { server frontend:80; }

    server {
        listen 80;
        server_name _;

        # Health endpoints
        location = /healthz { proxy_pass http://api_backend/healthz; proxy_http_version 1.1; proxy_set_header Host $host; }
        location = /health  { proxy_pass http://api_backend/health;  proxy_http_version 1.1; proxy_set_header Host $host; }
        location = /ca.cer {
            alias /etc/nginx/certs/ca.cer;
            default_type application/x-x509-ca-cert;
            add_header Cache-Control "no-store" always;
        }
        location = /install-ca {
            default_type text/html;
            return 200 '<!doctype html><html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><title>Install PrintFarmer CA</title><style>body{font-family:-apple-system,BlinkMacSystemFont,"Segoe UI",sans-serif;max-width:48rem;margin:0 auto;padding:2rem;line-height:1.5;color:#111827}h1{font-size:1.75rem;margin-bottom:0.5rem}a.button{display:inline-block;background:#2563eb;color:#fff;text-decoration:none;padding:0.85rem 1.1rem;border-radius:0.6rem;font-weight:600;margin:1rem 0}ol{padding-left:1.25rem}code{background:#f3f4f6;padding:0.15rem 0.35rem;border-radius:0.3rem}</style></head><body><h1>Install the PrintFarmer iPhone certificate</h1><p>Use Safari on your iPhone or iPad.</p><p><a class="button" href="/ca.cer">Download PrintFarmer CA</a></p><ol><li>Tap <strong>Download</strong> when Safari asks.</li><li>Open <strong>Settings</strong>. You should see <strong>Profile Downloaded</strong> near the top.</li><li>Tap the downloaded profile and choose <strong>Install</strong>.</li><li>Then go to <strong>Settings &gt; General &gt; About &gt; Certificate Trust Settings</strong>.</li><li>Enable trust for <strong>PrintFarmer Local CA</strong>.</li><li>If you previously installed a certificate named <strong>PrintFarmer</strong>, remove it. Only trust <strong>PrintFarmer Local CA</strong>; do not install <code>tls.crt</code>.</li><li>Return to the PrintFarmer app and sign in again.</li></ol><p>If you are opening this page over <code>http://</code>, that is expected. The certificate must be installed before iPhone will trust your local <code>https://</code> server.</p></body></html>';
        }

        # API — long timeout for gcode dispatch
        location ~ ^/api/job-queue/[^/]+/dispatch$ {
            proxy_pass http://api_backend;
            proxy_http_version 1.1;
            proxy_set_header Upgrade $http_upgrade;
            proxy_set_header Connection 'upgrade';
            proxy_set_header Host $host;
            proxy_set_header X-Real-IP $remote_addr;
            proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
            proxy_set_header X-Forwarded-Proto $scheme;
            proxy_read_timeout 3600s;
            proxy_send_timeout 3600s;
            proxy_buffering off;
        }

        location /api/ {
            proxy_pass http://api_backend;
            proxy_http_version 1.1;
            proxy_set_header Upgrade $http_upgrade;
            proxy_set_header Connection 'upgrade';
            proxy_set_header Host $host;
            proxy_set_header X-Real-IP $remote_addr;
            proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
            proxy_set_header X-Forwarded-Proto $scheme;
            proxy_read_timeout 300s;
            proxy_send_timeout 300s;
            proxy_buffering off;
        }

        # SignalR WebSockets
        location /hubs/ {
            proxy_pass http://api_backend;
            proxy_http_version 1.1;
            proxy_set_header Upgrade $http_upgrade;
            proxy_set_header Connection "upgrade";
            proxy_set_header Host $host;
            proxy_set_header X-Real-IP $remote_addr;
            proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
            proxy_set_header X-Forwarded-Proto $scheme;
            proxy_read_timeout 3600s;
            proxy_send_timeout 3600s;
            proxy_buffering off;
        }

        # Frontend SPA
        location / {
            proxy_pass http://frontend_backend;
            proxy_set_header Host $host;
            proxy_set_header X-Real-IP $remote_addr;
            proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
            proxy_set_header X-Forwarded-Proto $scheme;
        }

        # Security headers
        add_header X-Frame-Options "SAMEORIGIN" always;
        add_header X-Content-Type-Options "nosniff" always;
        add_header X-XSS-Protection "1; mode=block" always;
        add_header Referrer-Policy "strict-origin-when-cross-origin" always;
    }
}
NGINXEOF
    chmod 644 "$config"
    mv "$config" "$INSTALL_DIR/nginx/.printfarmer-nginx-proxy.conf.pending"
    ok "Nginx defaults staged"

    if [[ "$DEPLOY_PROFILE" != "full" ]]; then return 0; fi
    mkdir -p "$INSTALL_DIR/monitoring/prometheus"
    config=$(mktemp "$INSTALL_DIR/monitoring/prometheus/.printfarmer-prometheus.XXXXXX")
    cat > "$config" <<'PROMEOF'
global:
  scrape_interval: 15s
  evaluation_interval: 15s

scrape_configs:
  - job_name: 'printfarmer-api'
    metrics_path: /metrics
    static_configs:
      - targets: ['api:5245']
PROMEOF
    chmod 644 "$config"
    mv "$config" "$INSTALL_DIR/monitoring/prometheus/.printfarmer-prometheus.yml.pending"
    ok "Prometheus defaults staged"
}

# ─── Generate docker-compose.yml ────────────────────────────────────────────
info "Generating docker-compose.yml..."

if [[ "$DEPLOY_PROFILE" == "lite" ]]; then
    # ── LITE: single monolith container ──────────────────────────────────────
    cat > "$COMPOSE_TEMP_FILE" <<COMPOSEEOF
# PrintFarmer — generated $(date '+%Y-%m-%d %H:%M:%S')
# Profile: lite | Database: sqlite | Single container
# Docs: https://github.com/OlyForge3D/PrintFarmer

name: printfarmer

services:
  # PrintFarmer Monolith (API + Frontend in one container)
  printfarmer:
    image: \${REGISTRY_HOST}/printfarmer-monolith:\${IMAGE_TAG}
    container_name: printfarmer-monolith
    restart: unless-stopped
    # Keep the default HTTP endpoint local-only. Use an HTTPS reverse proxy for LAN access.
    ports:
      - "127.0.0.1:\${HTTP_PORT:-8080}:5000"
    environment:
      - DEPLOYMENT_MODE=monolith
      - ASPNETCORE_ENVIRONMENT=\${ASPNETCORE_ENVIRONMENT:-Production}
      - ASPNETCORE_URLS=http://+:5000
      - DB_PROVIDER=Sqlite
      - DB_STARTUP_TIMEOUT=180
      - ConnectionStrings__Default=\${ConnectionStrings__Default}
      - Jwt__Key=\${Jwt__Key}
      - Jwt__Issuer=\${Jwt__Issuer:-PrintFarmer}
      - Jwt__Audience=\${Jwt__Audience:-PrintFarmer}
      - WorkerAuth__SharedKey=\${WORKER_SHARED_API_KEY}
      - WebAuthn__RelyingPartyId=\${WebAuthn__RelyingPartyId:?WebAuthn__RelyingPartyId must be set to the canonical deployment hostname in .env.}
      - WebAuthn__RelyingPartyName=\${WebAuthn__RelyingPartyName:-PrintFarmer}
      - WebAuthn__Origin=\${WebAuthn__Origin:?WebAuthn__Origin must be set to the canonical HTTPS deployment origin in .env.}
      - Security__DevModeBypassAuth=\${DEVMODE_BYPASS_AUTH:-false}
      - GCODE_STORAGE_PATH=/app/gcode
      - MODEL_UPLOAD_PATH=/app/models
      - PRINTER_FILE_THUMBNAIL_PATH=/data/printer-file-thumbnails
      - DATAPROTECTION_KEYS_PATH=/app/data-protection-keys
      - PFARM__Spoolman__BaseUrl=\${PFARM__Spoolman__BaseUrl:-}
      - PFARM__NetworkDiscovery__EnableDiscovery=\${PFARM__NetworkDiscovery__EnableDiscovery:-true}
      - Logging__LogLevel__Default=Information
      - Logging__LogLevel__Microsoft.AspNetCore=Warning
    volumes:
      - printfarmer-app-data:/data
      - printfarmer-model-storage:/app/models
      - printfarmer-gcode-storage:/app/gcode
      - printfarmer-slicer-profiles:/app/profiles
      - printfarmer-uploads:/app/uploads
      - printfarmer-dataprotection-keys:/app/data-protection-keys
    healthcheck:
      test: ["CMD", "sh", "-c", "curl -sf http://localhost:5000/healthz || exit 1"]
      interval: 30s
      timeout: 15s
      retries: 8
      start_period: 180s
    networks:
      - printfarmer-network

volumes:
  printfarmer-app-data:
  printfarmer-model-storage:
  printfarmer-gcode-storage:
  printfarmer-slicer-profiles:
  printfarmer-uploads:
  printfarmer-dataprotection-keys:

networks:
  printfarmer-network:
    name: printfarmer-network
    driver: bridge
COMPOSEEOF

else
    # ── STANDARD / FULL: microservices (api + frontend + nginx-proxy) ────────
    compose_api_depends=""
    compose_database_service=""
    compose_database_volume=""

    if [[ "$DB_ENGINE" == "postgres" ]]; then
        compose_api_depends='    depends_on:
      database:
        condition: service_healthy'
        compose_database_service='
  # PostgreSQL database
  database:
    image: postgres:16-alpine
    container_name: printfarmer-database
    restart: unless-stopped
    environment:
      POSTGRES_DB: ${POSTGRES_DB:-printfarmer}
      POSTGRES_USER: ${POSTGRES_USER:-printfarmer}
      POSTGRES_PASSWORD: ${POSTGRES_PASSWORD}
    volumes:
      - printfarmer-database:/var/lib/postgresql/data
    healthcheck:
      test: ["CMD-SHELL", "pg_isready -U ${POSTGRES_USER:-printfarmer} -d ${POSTGRES_DB:-printfarmer}"]
      interval: 10s
      timeout: 5s
      retries: 5
      start_period: 15s
    networks:
      - printfarmer-network'
        compose_database_volume='  printfarmer-database:'
    fi

    # Build monitoring + discovery services for full profile
    compose_extra_services=""
    compose_extra_volumes=""
    if [[ "$DEPLOY_PROFILE" == "full" ]]; then
        compose_extra_services='
  # Printer Discovery Service
  printer-discovery:
    image: ${REGISTRY_HOST}/printfarmer-api:${IMAGE_TAG}
    container_name: printfarmer-printer-discovery
    restart: unless-stopped
    entrypoint: ["dotnet", "Farm.PrinterDiscovery.dll"]
    environment:
      - ASPNETCORE_ENVIRONMENT=${ASPNETCORE_ENVIRONMENT:-Production}
      - ASPNETCORE_URLS=http://+:5247
      - Discovery__ApiBaseUrl=http://api:5245
      - EnablePeriodicDiscovery=${ENABLE_PERIODIC_DISCOVERY:-true}
      - ScanIntervalSeconds=${SCAN_INTERVAL_SECONDS:-300}
      - Subnets=${DISCOVERY_SUBNETS:-192.168.0.0/24}
      - ProbeTimeoutMs=${PROBE_TIMEOUT_MS:-1000}
      - MaxConcurrentProbes=${MAX_CONCURRENT_PROBES:-50}
      - PFARM__NetworkDiscovery__EnableDiscovery=${PFARM__NetworkDiscovery__EnableDiscovery:-true}
      - Logging__LogLevel__Default=Information
    depends_on:
      api:
        condition: service_healthy
    healthcheck:
      test: ["CMD", "curl", "-f", "http://localhost:5247/api/discovery/health"]
      interval: 30s
      timeout: 10s
      retries: 3
      start_period: 30s
    networks:
      - printfarmer-network
    deploy:
      resources:
        limits:
          cpus: "0.5"
          memory: 256M

  # Prometheus — metrics collection
  prometheus:
    image: prom/prometheus:latest
    container_name: printfarmer-prometheus
    restart: unless-stopped
    command:
      - "--config.file=/etc/prometheus/prometheus.yml"
      - "--storage.tsdb.path=/prometheus"
      - "--storage.tsdb.retention.time=200h"
      - "--web.enable-lifecycle"
    volumes:
      - ./monitoring/prometheus/prometheus.yml:/etc/prometheus/prometheus.yml:ro
      - printfarmer-prometheus-data:/prometheus
    expose:
      - "9090"
    healthcheck:
      test: ["CMD", "wget", "--no-verbose", "--tries=1", "--spider", "http://localhost:9090/-/healthy"]
      interval: 30s
      timeout: 10s
      retries: 3
    networks:
      - printfarmer-network

  # Grafana — dashboards
  grafana:
    image: grafana/grafana:latest
    container_name: printfarmer-grafana
    restart: unless-stopped
    environment:
      GF_SECURITY_ADMIN_PASSWORD: ${GRAFANA_ADMIN_PASSWORD:?GRAFANA_ADMIN_PASSWORD must be set to enable the monitoring stack}
      GF_SECURITY_ADMIN_USER: ${GRAFANA_ADMIN_USER:-admin}
      GF_AUTH_PROXY_ENABLED: "true"
      GF_AUTH_PROXY_HEADER_NAME: X-WEBAUTH-USER
      GF_AUTH_PROXY_HEADER_PROPERTY: username
      GF_AUTH_PROXY_AUTO_SIGN_UP: "true"
      GF_SERVER_ROOT_URL: "%(protocol)s://%(domain)s/grafana/"
      GF_SERVER_SERVE_FROM_SUB_PATH: "true"
      GF_SECURITY_ALLOW_EMBEDDING: "true"
    volumes:
      - printfarmer-grafana-data:/var/lib/grafana
    expose:
      - "3000"
    networks:
      - printfarmer-network'
        compose_extra_volumes='  printfarmer-prometheus-data:
  printfarmer-grafana-data:'
    fi

    cat > "$COMPOSE_TEMP_FILE" <<COMPOSEEOF
# PrintFarmer — generated $(date '+%Y-%m-%d %H:%M:%S')
# Profile: ${DEPLOY_PROFILE} | Database: ${DB_ENGINE} | Images: \${REGISTRY_HOST}/*:\${IMAGE_TAG}
# Docs: https://github.com/OlyForge3D/PrintFarmer

name: printfarmer

services:
${compose_database_service}
  # PrintFarmer API
  api:
    image: \${REGISTRY_HOST}/printfarmer-api:\${IMAGE_TAG}
    container_name: printfarmer-api
    restart: unless-stopped
${compose_api_depends}
    environment:
      - ASPNETCORE_ENVIRONMENT=\${ASPNETCORE_ENVIRONMENT:-Production}
      - ASPNETCORE_URLS=http://+:5245
      - DB_PROVIDER=\${DB_PROVIDER:-Sqlite}
      - ConnectionStrings__Default=\${ConnectionStrings__Default}
      - CORS__AllowedOrigins=\${CORS__AllowedOrigins:-http://localhost:3000,http://localhost:\${HTTP_PORT:-8080}}
      - DEPLOYMENT_MODE=microservices
      - ALLOW_LOCAL_NETWORK=\${ALLOW_LOCAL_NETWORK:-false}
      - ALLOWED_NETWORK_RANGES=\${ALLOWED_NETWORK_RANGES:-192.168.0.0/16,10.0.0.0/8}
      - Jwt__Key=\${Jwt__Key}
      - Jwt__Issuer=\${Jwt__Issuer:-PrintFarmer}
      - Jwt__Audience=\${Jwt__Audience:-PrintFarmer}
      - WebAuthn__RelyingPartyId=\${WebAuthn__RelyingPartyId:?WebAuthn__RelyingPartyId must be set to the canonical deployment hostname in .env.}
      - WebAuthn__RelyingPartyName=\${WebAuthn__RelyingPartyName:-PrintFarmer}
      - WebAuthn__Origin=\${WebAuthn__Origin:?WebAuthn__Origin must be set to the canonical HTTPS deployment origin in .env.}
      - Security__DevModeBypassAuth=\${DEVMODE_BYPASS_AUTH:-false}
      - GCODE_STORAGE_PATH=/app/gcode
      - MODEL_UPLOAD_PATH=/app/models
      - PRINTER_FILE_THUMBNAIL_PATH=/data/printer-file-thumbnails
      - DATAPROTECTION_KEYS_PATH=/app/data-protection-keys
      - PFARM__Spoolman__BaseUrl=\${PFARM__Spoolman__BaseUrl:-}
      - PFARM__NetworkDiscovery__EnableDiscovery=\${PFARM__NetworkDiscovery__EnableDiscovery:-true}
      - Logging__LogLevel__Default=Information
      - Logging__LogLevel__Microsoft.AspNetCore=Warning
    volumes:
      - printfarmer-app-data:/data
      - printfarmer-model-storage:/app/models
      - printfarmer-gcode-storage:/app/gcode
      - printfarmer-slicer-profiles:/app/profiles
      - printfarmer-dataprotection-keys:/app/data-protection-keys
    healthcheck:
      test: ["CMD", "sh", "-c", "curl -sf http://localhost:5245/healthz || exit 1"]
      interval: 30s
      timeout: 15s
      retries: 5
      start_period: 120s
    networks:
      - printfarmer-network

  # React Frontend (Nginx)
  frontend:
    image: \${REGISTRY_HOST}/printfarmer-frontend:\${IMAGE_TAG}
    container_name: printfarmer-frontend
    restart: unless-stopped
    depends_on:
      api:
        condition: service_healthy
    environment:
      - NGINX_PROXY_API=http://api:5245
    healthcheck:
      test: ["CMD", "curl", "-f", "http://localhost:80/health"]
      interval: 30s
      timeout: 10s
      retries: 3
    volumes:
      - ./nginx/certs:/etc/nginx/certs:ro
    networks:
      - printfarmer-network

  # Nginx reverse proxy — single entry point
  nginx-proxy:
    image: nginx:alpine
    container_name: printfarmer-nginx-proxy
    restart: unless-stopped
    # Keep the default HTTP endpoint local-only. Use an HTTPS reverse proxy for LAN access.
    ports:
      - "127.0.0.1:\${HTTP_PORT:-8080}:80"
    volumes:
      - ./nginx/nginx-proxy.conf:/etc/nginx/nginx.conf:ro
      - ./nginx/certs:/etc/nginx/certs:ro
    depends_on:
      - frontend
      - api
    healthcheck:
      test: ["CMD", "curl", "-f", "http://localhost:80/healthz"]
      interval: 30s
      timeout: 10s
      retries: 3
    networks:
      - printfarmer-network
${compose_extra_services}

volumes:
${compose_database_volume}
  printfarmer-app-data:
  printfarmer-model-storage:
  printfarmer-gcode-storage:
  printfarmer-slicer-profiles:
  printfarmer-dataprotection-keys:
${compose_extra_volumes}

networks:
  printfarmer-network:
    name: printfarmer-network
    driver: bridge
COMPOSEEOF

fi

# --env-file handles interpolation, but service env_file paths are relative
# to the first Compose file. Give both files their final names and keep
# neighboring inputs (including hidden env files) available by reference.
# A sibling also keeps ../ paths relative to the same parent. The generated
# files themselves stay on the destination filesystem for atomic replacement.
stage_parent=${INSTALL_DIR%/*}/
if [[ ! -w "$stage_parent" ]]; then stage_parent="$INSTALL_DIR/"; fi
# Snap Docker cannot read a hidden directory directly under the user's home.
STAGED_PROJECT=$(mktemp -d "${stage_parent}printfarmer-stage.XXXXXX")
ln -s "$ENV_TEMP_FILE" "$STAGED_PROJECT/.env"
ln -s "$COMPOSE_TEMP_FILE" "$STAGED_PROJECT/docker-compose.yml"
for input in "$INSTALL_DIR"/* "$INSTALL_DIR"/.[!.]* "$INSTALL_DIR"/..?*; do
    [[ -e "$input" && "$input" != "$STAGED_PROJECT" ]] || continue
    [[ "$input" != "$ENV_TEMP_FILE" && "$input" != "$COMPOSE_TEMP_FILE" ]] || continue
    case "${input##*/}" in .env|docker-compose.yml) continue ;; esac
    ln -s "$input" "$STAGED_PROJECT/"
done
if ! (
    cd "$INSTALL_DIR" && installer_compose_files "$STAGED_PROJECT/docker-compose.yml" &&
        $COMPOSE_CMD --env-file "$ENV_TEMP_FILE" "${installer_files[@]}" config < /dev/null |
        installer_service_images > /dev/null
); then
    die "Cannot validate the generated Compose project. Check the selected overrides. No files were replaced."
fi
(cd "$INSTALL_DIR" && require_installer_outputs) || die "Installation outputs changed. No files were replaced."
mv "$ENV_TEMP_FILE" "$INSTALL_DIR/.env"
mv "$COMPOSE_TEMP_FILE" "$INSTALL_DIR/docker-compose.yml"
[[ -f "$INSTALL_DIR/.env" && -f "$INSTALL_DIR/docker-compose.yml" ]] ||
    die "Could not publish the generated files in $INSTALL_DIR."
cleanup_generated_files
trap - EXIT INT TERM HUP
ok "Environment config"
ok "docker-compose.yml"

if [[ "$IS_ARM" == "true" ]]; then
    # For bare-metal (non-Docker) .NET deployments, write appsettings.Platform.json
    cat > "$INSTALL_DIR/appsettings.Platform.json" <<'PLATFORMEOF'
{
  "Slicer": {
    "Enabled": false
  },
  "Platform": {
    "ModelFilesEnabled": false,
    "ThumbnailGenerationEnabled": false,
    "Architecture": "arm64"
  }
}
PLATFORMEOF
    dimtext "Created appsettings.Platform.json for bare-metal .NET deployments"
fi
stage_installer_bind_configs

# ─── Write management helper script ─────────────────────────────────────────
cat > "$INSTALL_DIR/printfarmer.sh" <<MGMTEOF
#!/usr/bin/env bash
# PrintFarmer management helper
# Usage: ./printfarmer.sh [logs|status|stop|start|restart|update|backup]
set -euo pipefail
cd "\$(dirname "\$0")"
CMD="${COMPOSE_CMD}"
$(declare -f installer_dotenv_value)
$(declare -f installer_compose_setting)
$(declare -f is_installer_base)
$(declare -f installer_compose_files)
$(declare -f installer_service_images)
$(declare -f resolve_installer_services)
$(declare -f installer_dotnet_service)
$(declare -f check_installer_dotnet_image)
$(declare -f check_installer_runtimes)
$(declare -f collect_installer_containers)
$(declare -f check_installer_containers)
$(declare -f check_installer_restarted)
$(declare -f publish_installer_bind_configs)
start_checked() {
    check_installer_runtimes \$CMD || return 1
    publish_installer_bind_configs . "\$installer_bind_profile" || return 1
    "\${installer_compose[@]}" -f - up -d --no-build --pull never "\$@" <<< "\$installer_pins"
}
restart_checked() {
    check_installer_containers \$CMD || return 1
    # Name the checked services: without them, Compose v2.3-v2.9 also restart
    # containers of services no longer configured.
    "\${installer_compose[@]}" restart \$installer_restart_services || return 1
    check_installer_restarted "\$installer_restart_ids" \$CMD
}
case "\${1:-help}" in
    logs)    \$CMD logs -f --tail=100 ;;
    status)  \$CMD ps ;;
    stop)    \$CMD down ;;
    start)   start_checked ;;
    restart) restart_checked ;;
    update)  resolve_installer_services \$CMD && "\${installer_compose[@]}" pull && start_checked --remove-orphans ;;
    backup)
        echo "Backing up data volumes..."
        ts=\$(date +%Y%m%d_%H%M%S)
        docker run --rm -v printfarmer-app-data:/data -v "\$(pwd)":/backup alpine tar czf "/backup/printfarmer-backup-\$ts.tar.gz" -C /data .
        echo "Backup saved: printfarmer-backup-\$ts.tar.gz"
        ;;
    *)
        echo "Usage: ./printfarmer.sh [logs|status|stop|start|restart|update|backup]"
        ;;
esac
MGMTEOF
chmod +x "$INSTALL_DIR/printfarmer.sh"
ok "Management script (printfarmer.sh)"

# ═══════════════════════════════════════════════════════════════════════════
# SUMMARY
# ═══════════════════════════════════════════════════════════════════════════
echo ""
printf "  ${BOLD}${GREEN}━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━${NC}\n"
printf "  ${BOLD}            Installation Summary${NC}\n"
printf "  ${BOLD}${GREEN}━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━${NC}\n"
echo ""
printf "  ${BOLD}Profile${NC}      %s\n" "$DEPLOY_PROFILE"
printf "  ${BOLD}Directory${NC}    %s\n" "$INSTALL_DIR"
printf "  ${BOLD}Database${NC}     %s\n" "$DB_ENGINE"
printf "  ${BOLD}Port${NC}         %s\n" "$HTTP_PORT"
printf "  HTTP is local-only; LAN clients require an HTTPS reverse proxy.\n"
printf "  For private-CA HTTPS, transfer only the public CA through a trusted channel before connecting.\n"
printf "  The HTTP /install-ca page is host-local, not a LAN certificate bootstrap URL.\n"
if [[ "$SERVER_HOST" == "localhost" ]]; then
    printf "  ${BOLD}Passkeys${NC}     http://localhost:%s\n" "$HTTP_PORT"
else
    printf "  ${BOLD}Passkeys${NC}     https://%s (HTTPS reverse proxy required)\n" "$SERVER_HOST"
fi
printf "  ${BOLD}Version${NC}      %s\n" "$IMAGE_TAG"
if [[ -n "$SPOOLMAN_URL" ]]; then
    printf "  ${BOLD}Spoolman${NC}     %s\n" "$SPOOLMAN_URL"
fi
echo ""
printf "  ${DIM}Files generated:${NC}\n"
printf "    ${DIM}%s/docker-compose.yml${NC}\n" "$INSTALL_DIR"
printf "    ${DIM}%s/.env${NC}\n" "$INSTALL_DIR"
printf "    ${DIM}%s/printfarmer.sh${NC}\n" "$INSTALL_DIR"
echo ""

# ═══════════════════════════════════════════════════════════════════════════
# LAUNCH
# ═══════════════════════════════════════════════════════════════════════════
if [[ "$DRY_RUN" == "true" ]]; then
    publish_installer_bind_configs "$INSTALL_DIR" "$DEPLOY_PROFILE"
    info "Dry run complete — files generated but containers not started."
    echo ""
    printf "  To start: ${BOLD}cd %s && ./printfarmer.sh start${NC}\n" "$INSTALL_DIR"
    echo ""
    exit 0
fi

START=true
if [[ "$NON_INTERACTIVE" != "true" ]]; then
    read -rp "$(printf "  ${BLUE}?${NC} Start PrintFarmer now? ${DIM}[Y/n]${NC}: ")" yn
    case "$(lc "$yn")" in
        n|no) START=false ;;
    esac
fi

if [[ "$START" == "true" ]]; then
    cd "$INSTALL_DIR"
    # Generation keeps the base checked above; recheck before pulling anyway.
    if ! require_installer_base || ! resolve_installer_services $COMPOSE_CMD; then
        die "Containers were not started."
    fi

    run_with_spinner "Pulling container images (first run takes 2-5 min)" "${installer_compose[@]}" pull \
        || die "Failed to pull images. Check your internet connection and try again."

    check_installer_runtimes $COMPOSE_CMD || die "Runtime preflight failed; containers were not started."
    publish_installer_bind_configs . "$DEPLOY_PROFILE"
    info "Starting containers..."
    "${installer_compose[@]}" -f - up -d --remove-orphans --no-build --pull never <<< "$installer_pins"

    # Wait for health
    echo ""
    step "Waiting for services"

    MAX_WAIT=240
    WAITED=0
    INTERVAL=5
    API_READY=false

    # Container name depends on profile
    if [[ "$DEPLOY_PROFILE" == "lite" ]]; then
        HEALTH_CONTAINER="printfarmer-monolith"
        HEALTH_LABEL="Monolith"
        LOGS_SERVICE="printfarmer"
    else
        HEALTH_CONTAINER="printfarmer-api"
        HEALTH_LABEL="API"
        LOGS_SERVICE="api"
    fi

    while [[ $WAITED -lt $MAX_WAIT ]]; do
        if docker inspect --format='{{.State.Health.Status}}' "$HEALTH_CONTAINER" 2>/dev/null | grep -q healthy; then
            API_READY=true
            break
        fi
        local_status="$(docker inspect --format='{{.State.Health.Status}}' "$HEALTH_CONTAINER" 2>/dev/null || echo 'starting')"
        printf "\r  ${CYAN}⠼${NC} ${HEALTH_LABEL}: %-12s (${WAITED}s / ${MAX_WAIT}s)" "$local_status"
        sleep $INTERVAL
        WAITED=$((WAITED + INTERVAL))
    done
    printf "\r\033[K"

    if [[ "$API_READY" == "true" ]]; then
        ok "${HEALTH_LABEL} healthy"
    else
        warn "${HEALTH_LABEL} still starting — it may need another minute. Check: $COMPOSE_CMD logs $LOGS_SERVICE"
    fi

    # Final output
    echo ""
    printf "  ${BOLD}${GREEN}━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━${NC}\n"
    printf "  ${BOLD}  ${GREEN}${CHECK}${NC}${BOLD}  PrintFarmer is running!${NC}\n"
    printf "  ${BOLD}${GREEN}━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━${NC}\n"
    echo ""
    printf "  ${BOLD}Open in your browser:${NC}\n"
    if [[ "$SERVER_HOST" == "localhost" ]]; then
        printf "    Local:   ${BOLD}${CYAN}http://localhost:${HTTP_PORT}${NC}\n"
    else
        printf "    HTTPS:   ${BOLD}${CYAN}https://${SERVER_HOST}${NC} (reverse proxy)\n"
    fi
    echo ""
    printf "  ${BOLD}First time?${NC} You'll create your admin account in the browser.\n"
    echo ""
    printf "  ${BOLD}Manage your install:${NC}\n"
    printf "    ${DIM}cd %s${NC}\n" "$INSTALL_DIR"
    printf "    ${BOLD}./printfarmer.sh logs${NC}      Watch live logs\n"
    printf "    ${BOLD}./printfarmer.sh status${NC}    Container status\n"
    printf "    ${BOLD}./printfarmer.sh stop${NC}      Stop everything\n"
    printf "    ${BOLD}./printfarmer.sh update${NC}    Pull latest & restart\n"
    printf "    ${BOLD}./printfarmer.sh backup${NC}    Backup your data\n"
    echo ""
else
    publish_installer_bind_configs "$INSTALL_DIR" "$DEPLOY_PROFILE"
    printf "  To start later:\n"
    printf "    ${BOLD}cd %s && ./printfarmer.sh start${NC}\n" "$INSTALL_DIR"
    echo ""
fi
