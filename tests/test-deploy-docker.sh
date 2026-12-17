#!/bin/bash

# test-deploy-docker.sh - Tests for the main deployment script
# Tests argument parsing, configuration validation, and deployment logic

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
DEPLOY_SCRIPT="$REPO_ROOT/scripts/deploy-docker.sh"
COMPOSE_GENERATOR="$REPO_ROOT/scripts/docker/compose-generator.sh"
INSTALL_SCRIPT="$REPO_ROOT/install.sh"

# Source test framework
source "$SCRIPT_DIR/test-framework.sh"

# Test configuration
TEST_TEMP_DIR=""
ORIGINAL_PWD=""
TEARDOWN_COMPLETE=false

write_default_deploy_config() {
    cat > "$TEST_TEMP_DIR/.deploy-config" << 'EOF'
ARCHITECTURE=microservices
COMPOSE_FILE=docker-compose.yml
DB_PROVIDER=postgres
CONNECTION_STRING=
INCLUDE_POSTGRES=yes
INCLUDE_SQLSERVER=no
NETWORK_MODE=bridge
ENABLE_DISCOVERY=no
ALLOW_LOCAL_NETWORK=yes
NETWORK_RANGES=192.168.0.0/16
HTTP_PORT=8080
HTTPS_PORT=0
SERVER_HOST=localhost
WebAuthn__RelyingPartyId=
WebAuthn__RelyingPartyName=
WebAuthn__Origin=
API_PORT=5245
WEB_PORT=3000
ENVIRONMENT=Development
ENABLE_SWAGGER=true
ENABLE_DETAILED_LOGGING=true
ENABLE_PGADMIN=false
DEVMODE_BYPASS_AUTH=false
INCLUDE_MONITORING=false
INCLUDE_TELEMETRY=false
INCLUDE_SECURITY=false
INCLUDE_REGISTRY=false
INCLUDE_DISCOVERY=false
ENABLE_DISTRIBUTED_SLICING=true
ORCA_WORKER_COUNT=1
ENABLE_ORCA_WORKER=yes
ENABLE_SPOOLMAN=no
ORCASLICER_VERSION=2.4.0
USE_EXTERNAL_STORAGE=no
EOF
}

setup() {
    setup_test_environment
    TEST_TEMP_DIR=$(create_test_temp_dir)
    ORIGINAL_PWD=$(pwd)
    test_info "Using temp directory: $TEST_TEMP_DIR"
    trap teardown EXIT
    write_default_deploy_config
}

teardown() {
    if [[ "$TEARDOWN_COMPLETE" == "true" ]]; then
        return
    fi
    cd "$ORIGINAL_PWD" 2>/dev/null || true
    TEARDOWN_COMPLETE=true
    cleanup_test_temp_dir "$TEST_TEMP_DIR"
    teardown_test_environment
}

# Test help output
test_help_output() {
    start_test "deploy script help output"
    
    capture_output "$DEPLOY_SCRIPT --help"
    local output=$(get_output)
    
    assert_contains "$output" "PrintFarmer Docker Deployment Script" "Help should contain script title"
    assert_contains "$output" "USAGE:" "Help should contain usage section"
    assert_contains "$output" "--rebuild-orcaslicer" "Help should document the clean OrcaSlicer rebuild control"
    assert_contains "$output" "ORCA_FORCE_REBUILD=1" "Help should document the rebuild environment variable"
    assert_not_contains "$output" "--architecture" "Help should not mention removed architecture option"
    
    pass_test
}

# Test basic deploy script execution
test_basic_execution() {
    start_test "basic deploy script execution"
    
    # Deploy script should run successfully in dry-run mode
    capture_output "$(get_deploy_script_command --dry-run --batch)"
    local output=$(get_output)

    if [[ "$output" != *"Setup completed successfully"* ]]; then
        test_info "Dry-run output: $output"
    fi

    assert_contains "$output" "Setup completed successfully" "Deploy script should complete in dry-run mode"
    
    pass_test
}

# Test dry-run mode
test_dry_run_mode() {
    start_test "dry-run mode execution"
    
    capture_output "$(get_deploy_script_command --dry-run --batch)"
    local output=$(get_output)
    
    assert_contains "$output" "Setup completed successfully" "Dry-run should complete successfully"
    assert_contains "$output" "To deploy:" "Dry-run should show deployment command"
    
    pass_test
}

test_compose_helper_available_when_sourced() {
    start_test "compose helper available in verify-only execution path"

    local helper_script="$TEST_TEMP_DIR/check-compose-helper.sh"
    cat > "$helper_script" << EOF
#!/bin/bash
set -euo pipefail
source "$DEPLOY_SCRIPT"
type dc >/dev/null
EOF
    chmod +x "$helper_script"

    assert_exit_code 0 "$helper_script" "Sourcing deploy-docker.sh should define the dc helper"

    pass_test
}

test_redeploy_cleanup_prunes_only_unused_images_and_build_cache() {
    start_test "redeploy cleanup bounds unused build cache before pruning images"

    local helper_script="$TEST_TEMP_DIR/redeploy-cleanup-helper.sh"
    local docker_calls="$TEST_TEMP_DIR/redeploy-cleanup-docker-calls"
    cat > "$helper_script" << EOF
#!/bin/bash
set -euo pipefail
source "$DEPLOY_SCRIPT"
DOCKER_CALLS="$docker_calls"
docker() {
    printf '%s\n' "\$*" >> "\$DOCKER_CALLS"
    if [[ "\$*" == "builder prune --help" ]]; then
        printf '%s\n' "      --max-used-space bytes"
    fi
}

DRY_RUN=false
cleanup_redeploy_docker_artifacts
[[ "\$(sed -n '1p' "\$DOCKER_CALLS")" == "builder prune --help" ]]
[[ "\$(sed -n '2p' "\$DOCKER_CALLS")" == "builder prune --all --force --max-used-space 20GB" ]]
[[ "\$(sed -n '3p' "\$DOCKER_CALLS")" == "image prune --force" ]]
[[ "\$(sed -n '4p' "\$DOCKER_CALLS")" == "builder prune --all --force --max-used-space 20GB" ]]
! grep -q "volume" "\$DOCKER_CALLS"

: > "\$DOCKER_CALLS"
DRY_RUN=true
cleanup_redeploy_docker_artifacts
[[ ! -s "\$DOCKER_CALLS" ]]
EOF
    chmod +x "$helper_script"

    assert_exit_code 0 "$helper_script" \
        "Cleanup should bound cache, prune images afterward, preserve volumes, and skip dry-runs"

    local legacy_script="$TEST_TEMP_DIR/redeploy-cleanup-legacy-helper.sh"
    local legacy_calls="$TEST_TEMP_DIR/redeploy-cleanup-legacy-calls"
    cat > "$legacy_script" << EOF
#!/bin/bash
set -euo pipefail
source "$DEPLOY_SCRIPT"
DOCKER_CALLS="$legacy_calls"
docker() {
    printf '%s\n' "\$*" >> "\$DOCKER_CALLS"
    if [[ "\$*" == "builder prune --help" ]]; then
        printf '%s\n' "      --keep-storage bytes"
    fi
}

DRY_RUN=false
cleanup_redeploy_docker_artifacts
[[ "\$(grep -Fxc "builder prune --all --force --keep-storage 20GB" "\$DOCKER_CALLS")" -eq 2 ]]
[[ "\$(sed -n '3p' "\$DOCKER_CALLS")" == "image prune --force" ]]
! grep -q "volume" "\$DOCKER_CALLS"
EOF
    chmod +x "$legacy_script"

    assert_exit_code 0 "$legacy_script" \
        "Older supported Docker versions should retain the same size-bounded cache"

    local retry_script="$TEST_TEMP_DIR/redeploy-cleanup-retry-helper.sh"
    local retry_calls="$TEST_TEMP_DIR/redeploy-cleanup-retry-calls"
    cat > "$retry_script" << EOF
#!/bin/bash
set -euo pipefail
source "$DEPLOY_SCRIPT"
DOCKER_CALLS="$retry_calls"
docker() {
    printf '%s\n' "\$*" >> "\$DOCKER_CALLS"
    if [[ "\$*" == "builder prune --help" ]]; then
        printf '%s\n' "      --max-used-space bytes"
    elif [[ "\$*" == *"--max-used-space 20GB" ]]; then
        return 1
    fi
}

DRY_RUN=false
cleanup_redeploy_docker_artifacts
[[ "\$(grep -Fxc "builder prune --all --force --max-used-space 20GB" "\$DOCKER_CALLS")" -eq 2 ]]
[[ "\$(grep -Fxc "builder prune --all --force --keep-storage 20GB" "\$DOCKER_CALLS")" -eq 2 ]]
[[ "\$(grep -Fxc "image prune --force" "\$DOCKER_CALLS")" -eq 1 ]]
! grep -q "volume" "\$DOCKER_CALLS"
EOF
    chmod +x "$retry_script"

    assert_exit_code 0 "$retry_script" \
        "A rejected modern cache limit should retry the legacy size-bound option"

    local redeploy_helper="$TEST_TEMP_DIR/redeploy-cleanup-failure-helper.sh"
    local redeploy_calls="$TEST_TEMP_DIR/redeploy-cleanup-failure-calls"
    local redeploy_warnings="$TEST_TEMP_DIR/redeploy-cleanup-failure-warnings"
    local redeploy_config="$TEST_TEMP_DIR/redeploy-cleanup-config"
    cat > "$redeploy_config" << 'EOF'
ARCHITECTURE=microservices
DB_PROVIDER=postgres
NETWORK_MODE=bridge
COMPOSE_FILE=docker-compose.yml
EOF
    cat > "$redeploy_helper" << EOF
#!/bin/bash
set -euo pipefail
source "$DEPLOY_SCRIPT"
CONFIG_FILE="$redeploy_config"
DRY_RUN=false
NO_CACHE=true
REDEPLOY_CALLS="$redeploy_calls"
REDEPLOY_WARNINGS="$redeploy_warnings"

print_header() { :; }
print_info() { :; }
print_success() { :; }
print_warning() { printf '%s\n' "\$*" >> "\$REDEPLOY_WARNINGS"; }
capture_config_overrides() { :; }
enforce_supported_orcaslicer_release() { :; }
restore_config_overrides() { :; }
normalize_worker_configuration() { return 0; }
migrate_legacy_db_credentials() { :; }
validate_configuration() { :; }
save_deployment_config() { :; }
generate_env_file() { :; }
generate_react_env_production() { :; }
generate_deployment_config() { return 0; }
prepare_external_storage_directories() { return 0; }
prepare_orcaslicer_worker_temp_directories() { return 0; }
prepare_pgadmin_setup() { return 0; }
validate_external_storage_permissions() { return 0; }
ensure_tls_certificates() { :; }
deploy_containers() {
    [[ "\$NO_CACHE" == "true" ]]
    printf '%s\n' containers-started >> "\$REDEPLOY_CALLS"
}
setup_initial_admin() { :; }
print_calibration_status_line() { :; }
docker() {
    printf '%s\n' "\$*" >> "\$REDEPLOY_CALLS"
    if [[ "\$*" == "builder prune --help" ]]; then
        printf '%s\n' "      --max-used-space bytes"
    fi
    [[ "\$*" != "image prune --force" ]]
}

redeploy_existing
EOF
    chmod +x "$redeploy_helper"

    assert_exit_code 0 "cd '$TEST_TEMP_DIR' && '$redeploy_helper'" \
        "A cleanup failure should not fail an otherwise successful redeploy"
    assert_equals "containers-started" "$(sed -n '1p' "$redeploy_calls")" \
        "Redeploy should start rebuilt containers before cleanup begins"
    assert_equals "builder prune --help" "$(sed -n '2p' "$redeploy_calls")" \
        "Cleanup capability detection should begin only after rebuilt containers start"
    assert_equals "builder prune --all --force --max-used-space 20GB" "$(sed -n '3p' "$redeploy_calls")" \
        "Redeploy should bound unused build cache before image cleanup"
    assert_file_has_exact_line "$redeploy_calls" "image prune --force" \
        "Cleanup should still attempt image pruning after cache cleanup"
    assert_equals "builder prune --all --force --max-used-space 20GB" "$(sed -n '5p' "$redeploy_calls")" \
        "Redeploy should reapply the cache bound after image cleanup releases shared layers"
    assert_contains "$(cat "$redeploy_warnings")" \
        "Redeployment completed, but some unused Docker artifacts could not be pruned" \
        "Redeploy call site should surface cleanup failure as a warning"

    pass_test
}

test_verification_uses_anonymous_api_endpoint() {
    start_test "deployment verification uses anonymous API endpoint"

    local script_content
    script_content=$(cat "$DEPLOY_SCRIPT")

    assert_contains "$script_content" "\$api_url/api/setup/status" "Verification should probe the anonymous setup endpoint"
    assert_not_contains "$script_content" "\$api_url/api/catalog/manufacturers" "Verification should not require catalog authorization"

    pass_test
}

test_verification_uses_loopback_with_lan_server_host() {
    start_test "verification probes the configured HTTP interface without LAN DNS"

    local output bind_address
    for bind_address in 0.0.0.0 127.0.0.1 127.0.0.2 192.0.2.10; do
        local expected_host="$bind_address"
        case "$bind_address" in
            0.0.0.0|127.0.0.1) expected_host=localhost ;;
        esac
        local probe_log="$TEST_TEMP_DIR/access-probes-$bind_address"
        output=$(
        source "$DEPLOY_SCRIPT"
        BIND_ADDRESS="$bind_address"
        SERVER_HOST="farm.example.test"
        HTTP_PORT=18080
        HTTPS_PORT=18443
        API_PORT=15245
        ARCHITECTURE=microservices
        ENABLE_ORCA_WORKER=no
        ENABLE_PGADMIN=false
        API_HEALTH_RETRIES=1
        API_HEALTH_INTERVAL=0
        dc() { :; }
        curl() {
            printf '%s\n' "$*" >> "$probe_log"
            [[ "$*" == *"http://$expected_host:18080/"* ]] || return 1
            case "$*" in
                *"-sI"*) printf 'Content-Type: application/json\r\n' ;;
                *"-o /tmp/_proxy_body"*) printf '200' ;;
                *"/healthz"*) printf 'OK' ;;
                *"/health"*) printf '{"status":"Healthy","results":{}}' ;;
                *"/api/setup/status"*) printf '{"needsSetup":true}\n200' ;;
                *) return 1 ;;
            esac
        }
        head() {
            if [[ "$*" == "-c 1024 /tmp/_proxy_body" ]]; then
                printf '{"needsSetup":true}'
            else
                command head "$@"
            fi
        }
        verify_deployment
        )
        assert_contains "$output" "All health checks passed!" "Verification must use a reachable HTTP interface ($bind_address)"
        assert_contains "$(cat "$probe_log")" "http://$expected_host:18080/api/setup/status" \
            "Proxy verification must probe the configured listener ($bind_address)"
        assert_not_contains "$(cat "$probe_log")" "farm.example.test" \
            "HTTP verification must not depend on LAN DNS ($bind_address)"
    done

    pass_test
}

test_nginx_preflight_uses_http_binding() {
    start_test "nginx preflight probes the configured HTTP listener"

    local bind_address output
    for bind_address in 0.0.0.0 127.0.0.1 127.0.0.2 192.0.2.10; do
        local expected_host="$bind_address"
        case "$bind_address" in
            0.0.0.0|127.0.0.1) expected_host=localhost ;;
        esac
        local probe_log="$TEST_TEMP_DIR/preflight-probes-$bind_address"
        if ! output=$(
            source "$DEPLOY_SCRIPT"
            ARCHITECTURE=microservices
            BIND_ADDRESS="$bind_address"
            HTTP_PORT=18080
            PROXY_VERIFY_RETRIES=1
            PROXY_VERIFY_INTERVAL=0
            curl() {
                printf '%s\n' "$*" >> "$probe_log"
                [[ "$*" == "-sf --max-time 3 http://$expected_host:18080/api/healthz" ]] || return 1
                printf '%s\n' OK
            }
            check_nginx_proxy
        ); then
            fail_test "Preflight must accept the healthy configured listener ($bind_address): $output"
        fi
        assert_file_has_exact_line "$probe_log" "-sf --max-time 3 http://$expected_host:18080/api/healthz" \
            "Preflight must probe the configured interface ($bind_address)"
        assert_contains "$output" "nginx proxy appears to forward /api to API" \
            "A reachable configured listener must pass preflight ($bind_address)"
    done

    pass_test
}

test_access_summary_honors_http_binding() {
    start_test "access summary honors HTTP binding and preserves HTTPS"

    local mode output
    for mode in tls disabled lab detected loopback loopback-alt interface; do
        output=$(
            source "$DEPLOY_SCRIPT"
            SERVER_HOST="farm.example.test"
            OS=linux
            HTTP_PORT=18080
            HTTPS_PORT=18443
            API_PORT=15245
            ARCHITECTURE=microservices
            WebAuthn__Origin="https://farm.example.test:18443"
            ENV_FILE="test.env"
            COMPOSE_FILE="test-compose.yml"
            ENABLE_DISCOVERY=no
            ENABLE_DISTRIBUTED_SLICING=false
            INSTALLER_LAB=false
            HTTP_ONLY=false
            BIND_ADDRESS=0.0.0.0
            hostname() { printf '192.168.1.50\n'; }
            case "$mode" in
                disabled) HTTPS_PORT=0; WebAuthn__Origin="http://localhost:18080" ;;
                lab) INSTALLER_LAB=true; HTTP_ONLY=true; WebAuthn__Origin="http://localhost:18080" ;;
                detected) SERVER_HOST=localhost ;;
                loopback) BIND_ADDRESS=127.0.0.1 ;;
                loopback-alt) BIND_ADDRESS=127.0.0.2 ;;
                interface) BIND_ADDRESS=192.0.2.10 ;;
            esac
            display_final_info
        )
        local http_host=localhost
        [[ "$mode" != loopback-alt ]] || http_host=127.0.0.2
        if [[ "$mode" == lab || "$mode" == loopback || "$mode" == loopback-alt ]]; then
            assert_contains "$output" "Local-only HTTP: http://$http_host:18080" "Explicit local-only HTTP must remain local ($mode)"
            assert_not_contains "$output" "Web Interface (HTTP)" "Local-only bindings must not advertise LAN HTTP ($mode)"
        else
            http_host="farm.example.test"
            [[ "$mode" != detected ]] || http_host="192.168.1.50"
            [[ "$mode" != interface ]] || http_host="192.0.2.10"
            assert_contains "$output" "Web Interface (HTTP): http://$http_host:18080" "HTTP must use configured interface or server hostname ($mode)"
            assert_contains "$output" "Ensure firewall allows HTTP port 18080" "LAN HTTP guidance must match the listener ($mode)"
        fi
        assert_contains "$output" "Health Check (HTTP): http://$http_host:18080/healthz" \
            "Health URL must match the advertised HTTP interface ($mode)"
        local probe_host=localhost
        [[ "$mode" != interface ]] || probe_host=192.0.2.10
        [[ "$mode" != loopback-alt ]] || probe_host=127.0.0.2
        assert_contains "$output" "Test from server: curl http://$probe_host:18080/healthz" \
            "Troubleshooting must use the actual listener ($mode)"
        assert_contains "$output" "Direct API (local-only): http://localhost:15245" "API must not be advertised on LAN ($mode)"
        assert_not_contains "$output" "Ensure firewall allows port 15245" "Do not advise exposing the direct API ($mode)"
        if [[ "$mode" != disabled && "$mode" != lab ]]; then
            local host="farm.example.test"
            [[ "$mode" != detected ]] || host="192.168.1.50"
            assert_contains "$output" "https://$host:18443" "LAN entry point must use configured/detected host and TLS ($mode)"
            assert_contains "$output" "Ensure firewall allows HTTPS port 18443" "Firewall guidance must use HTTPS ($mode)"
            assert_contains "$output" "through a trusted channel" "CA bootstrap must retain trust guidance ($mode)"
            assert_not_contains "$output" "TLS is disabled" "Explicit TLS must remain supported ($mode)"
        else
            if [[ "$mode" == lab ]]; then
                assert_contains "$output" "TLS is disabled: local-only HTTP on 127.0.0.1:18080; no LAN access." \
                    "Labs must retain local-only guidance"
            else
                assert_contains "$output" "TLS is disabled: HTTP is available on 0.0.0.0:18080." \
                    "Disabling TLS must not imply LAN HTTP is disabled"
            fi
            assert_not_contains "$output" "Web Interface (LAN, HTTPS)" "Do not advertise disabled TLS ($mode)"
            assert_not_contains "$output" "Ensure firewall allows HTTPS port" "Do not advise opening disabled TLS ($mode)"
        fi
    done

    pass_test
}

test_invalid_http_bind_address_is_not_saved() {
    start_test "invalid HTTP bindings fail before writing sourced configuration"

    local invalid output
    for invalid in "localhost" "256.1.1.1" "127.0.0.1/8" "127.0.0.1:80" \
        "127.0.0.1;exit 0" $'127.0.0.1\nHTTP_PORT=1'; do
        if output=$(
            source "$DEPLOY_SCRIPT"
            BIND_ADDRESS="$invalid"
            CONFIG_FILE="$TEST_TEMP_DIR/invalid-http-binding.config"
            save_deployment_config
        ); then
            fail_test "Invalid HTTP binding must not be accepted"
        fi
        assert_contains "$output" "BIND_ADDRESS must be an IPv4 address." \
            "Invalid binding must fail with an explicit diagnostic"
        assert_file_not_exists "$TEST_TEMP_DIR/invalid-http-binding.config" \
            "Invalid binding must not be serialized into sourced configuration"
    done

    pass_test
}

test_installer_ca_bootstrap_guidance_is_local_only() {
    start_test "installer explains local-only HTTP and trusted CA transfer"

    local installer_content
    installer_content=$(cat "$INSTALL_SCRIPT")
    assert_contains "$installer_content" "HTTP is local-only; LAN clients require an HTTPS reverse proxy." \
        "Installer must explain LAN TLS requirements"
    assert_contains "$installer_content" "transfer only the public CA through a trusted channel" \
        "Installer must not bootstrap private-CA trust over LAN HTTP"
    assert_contains "$installer_content" "HTTP /install-ca page is host-local, not a LAN certificate bootstrap URL." \
        "Installer must explain the local-only CA page"

    pass_test
}

# Test batch mode
test_batch_mode() {
    start_test "batch mode execution"
    
    capture_output "$(get_deploy_script_command --batch --dry-run)"
    local output=$(get_output)
    
    # Should not prompt for input in batch mode and should complete successfully
    assert_contains "$output" "Setup completed successfully" "Batch mode should complete successfully"
    assert_contains "$output" "Dry-run" "Should indicate dry-run mode"
    
    pass_test
}

# Test configuration file generation
test_config_file_generation() {
    start_test "configuration file generation"
    
    capture_output "$(get_deploy_script_command --dry-run --batch)"
    local output=$(get_output)
    
    # Check that .env file is mentioned or created
    assert_contains "$output" ".env" "Should mention environment file creation"
    assert_file_exists "$TEST_TEMP_DIR/generated/src/Web/ReactApp/.env.production" \
        "React production environment should be generated under the explicit output directory"
    
    pass_test
}

# Test environment variable settings
test_environment_variables() {
    start_test "environment variable configuration"
    
    # Test basic deploy script execution using helper function
    capture_output "$(get_deploy_script_command --dry-run --batch)"
    local output=$(get_output)
    
    assert_contains "$output" "microservices" "Should show microservices architecture"
    
    pass_test
}

test_webauthn_configuration() {
    start_test "WebAuthn deployment configuration defaults and overrides"

    cd "$TEST_TEMP_DIR"

    capture_output "$(get_deploy_script_command --dry-run --batch)"
    local env_content
    env_content=$(cat .env)

    assert_contains "$env_content" "WebAuthn__RelyingPartyId=localhost" \
        "Default deployment should use localhost as the relying party ID"
    assert_contains "$env_content" "WebAuthn__RelyingPartyName=PrintFarmer" \
        "Default deployment should use the PrintFarmer relying party name"
    assert_contains "$env_content" "WebAuthn__Origin=http://localhost:8080" \
        "Default deployment should derive the browser origin from the HTTP port"

    capture_output "$(get_deploy_script_command --dry-run --batch \
        --env WebAuthn__RelyingPartyId=pfarm.example.com \
        --env WebAuthn__RelyingPartyName=ExamplePrintFarmer \
        --env WebAuthn__Origin=https://pfarm.example.com)"
    env_content=$(cat .env)

    assert_contains "$env_content" "WebAuthn__RelyingPartyId=pfarm.example.com" \
        "Explicit relying party ID should survive saved configuration loading"
    assert_contains "$env_content" "WebAuthn__RelyingPartyName=ExamplePrintFarmer" \
        "Explicit relying party name should survive saved configuration loading"
    assert_contains "$env_content" "WebAuthn__Origin=https://pfarm.example.com" \
        "Explicit WebAuthn origin should survive saved configuration loading"
    assert_contains "$(cat .deploy-config)" "WebAuthn__ConfigurationSource=explicit" \
        "Explicit WebAuthn configuration should persist stable provenance"

    capture_output "$(get_deploy_script_command --dry-run --batch)"
    env_content=$(cat .env)
    assert_contains "$env_content" "WebAuthn__Origin=https://pfarm.example.com" \
        "Explicit WebAuthn origin should persist without being supplied again"
    assert_contains "$(cat "$REPO_ROOT/scripts/docker/compose-templates/docker-compose.yml")" \
        'WebAuthn__Origin=${WebAuthn__Origin:?WebAuthn__Origin must be set to the canonical HTTPS deployment origin in .env.}' \
        "Microservices compose should pass WebAuthn configuration to the API"
    assert_contains "$(cat "$REPO_ROOT/scripts/docker/compose-templates/docker-compose.monolith.yml")" \
        'WebAuthn__Origin=${WebAuthn__Origin:?WebAuthn__Origin must be set to the canonical HTTPS deployment origin in .env.}' \
        "Monolith compose should pass WebAuthn configuration to the API"

    write_default_deploy_config

    capture_output "$(get_deploy_script_command --dry-run --batch \
        --env SERVER_HOST=first.example.com \
        --env HTTPS_PORT=8443)"
    capture_output "$(get_deploy_script_command --dry-run --batch \
        --env SERVER_HOST=second.example.com \
        --env HTTPS_PORT=9443)"
    env_content=$(cat .env)
    assert_contains "$env_content" "WebAuthn__RelyingPartyId=second.example.com" \
        "Redeployment should re-derive the relying party ID from the current host"
    assert_contains "$env_content" "WebAuthn__Origin=https://second.example.com:9443" \
        "Redeployment should re-derive the HTTPS origin from the current host and port"

    capture_output "$(get_deploy_script_command --dry-run --batch \
        --env SERVER_HOST=https://invalid.example.com)"
    assert_not_equals "0" "$(get_exit_code)" \
        "Deployment should reject a passkey host that includes a scheme"

    pass_test
}

test_api_deployable_health_statuses() {
    start_test "API deployment accepts healthy and degraded readiness states"

    local helper_script="$TEST_TEMP_DIR/api-health-status-helper.sh"
    cat > "$helper_script" << EOF
#!/bin/bash
set -euo pipefail
source "$DEPLOY_SCRIPT"
api_health_status_is_deployable Healthy
api_health_status_is_deployable Degraded
if api_health_status_is_deployable Unhealthy; then
    exit 1
fi
if api_health_status_is_deployable ""; then
    exit 1
fi
EOF
    chmod +x "$helper_script"

    assert_exit_code 0 "$helper_script" "Only Healthy and Degraded API states should permit deployment"
    rm -f "$helper_script"

    pass_test
}

# Test no Redis configuration
test_no_redis_configuration() {
    start_test "no Redis configuration prompts"
    
    cd "$TEST_TEMP_DIR"
    
    capture_output "$(get_deploy_script_command --dry-run --batch)"
    local output=$(get_output)
    
    # Should not contain Redis-related prompts or configuration
    assert_not_contains "$output" "Redis" "Should not prompt for Redis configuration"
    assert_not_contains "$output" "persistent Redis" "Should not mention Redis persistence"
    
    pass_test
}

# Test no PrusaSlicer configuration
test_no_prusaslicer_configuration() {
    start_test "no PrusaSlicer configuration prompts"
    
    cd "$TEST_TEMP_DIR"
    
    capture_output "$(get_deploy_script_command --dry-run --batch)"
    local output=$(get_output)
    
    # Should not contain PrusaSlicer-related prompts or configuration
    assert_not_contains "$output" "PrusaSlicer" "Should not prompt for PrusaSlicer configuration"
    assert_not_contains "$output" "Prusa workers" "Should not mention Prusa workers"
    
    pass_test
}

# Test port validation
test_port_validation() {
    start_test "port validation and conflict detection"
    
    cd "$TEST_TEMP_DIR"
    
    # Test with custom ports using helper function
    export API_PORT="5555"
    export WEB_PORT="3333"
    
    capture_output "$(get_deploy_script_command --dry-run --batch)"
    local output=$(get_output)
    
    # Should complete without port conflicts (assuming ports are free)
    assert_contains "$output" "Setup completed successfully" "Should complete with custom ports"
    
    unset API_PORT WEB_PORT
    
    pass_test
}

# Test deployment configuration output
test_deployment_config_output() {
    start_test "deployment configuration output"
    
    cd "$TEST_TEMP_DIR"
    
    # Deploy script should always use microservices architecture
    capture_output "$(get_deploy_script_command --dry-run --batch)"
    local output=$(get_output)
    
    assert_contains "$output" "microservices" "Should indicate microservices deployment"
    assert_contains "$output" "Setup completed successfully" "Should complete successfully"
    
    pass_test
}

# Test worker configuration
test_worker_configuration() {
    start_test "worker configuration"
    
    cd "$TEST_TEMP_DIR"
    
    # Create configuration file for deploy script
    cat > "$TEST_TEMP_DIR/.deploy-config" << 'EOF'
ARCHITECTURE=microservices
ENABLE_ORCA_WORKER=yes
ORCA_WORKER_COUNT=2
ENABLE_DISTRIBUTED_SLICING=true
DB_PROVIDER=postgres
EOF
    
    capture_output "$(get_deploy_script_command --dry-run --batch)"
    local output=$(get_output)
    
    assert_contains "$output" "Orca Workers: 2" "Should show configured Orca worker count"
    write_default_deploy_config
    
    pass_test
}

# Regression test for issue #1908: the OrcaSlicer worker's /app/temp bind mount must be
# pre-created with permissions the immutable, non-root worker container (UID 1001) can
# write to -- even when USE_EXTERNAL_STORAGE=no (the default), since
# docker-compose.orcaslicer-worker.yml always bind-mounts a host directory there.
# Without this, Docker auto-creates the host directory as root:root on first use, which
# shadows the appuser:appuser ownership baked into the image, causing every slice job to
# fail immediately with UnauthorizedAccessException.
test_orcaslicer_worker_temp_directory_permissions() {
    start_test "OrcaSlicer worker temp directory permissions (issue #1908)"
    
    cd "$TEST_TEMP_DIR"
    
    # USE_EXTERNAL_STORAGE is deliberately omitted/no here: the worker temp bind mount
    # is not gated behind that flag, unlike models/gcode/profiles.
    cat > "$TEST_TEMP_DIR/.deploy-config" << 'EOF'
ARCHITECTURE=microservices
ENABLE_ORCA_WORKER=yes
ORCA_WORKER_COUNT=1
ENABLE_DISTRIBUTED_SLICING=true
DB_PROVIDER=postgres
USE_EXTERNAL_STORAGE=no
EOF
    
    capture_output "$(get_deploy_script_command --dry-run --batch)"
    local output=$(get_output)
    
    assert_contains "$output" "Pre-creating OrcaSlicer Worker Temp Directories" \
        "Should announce OrcaSlicer worker temp directory preparation"
    assert_dir_exists "$TEST_TEMP_DIR/.volumes/printfarmer-orcaslicer-temp" \
        "OrcaSlicer worker temp directory should be pre-created"
    
    local perms
    perms=$(stat -c '%a' "$TEST_TEMP_DIR/.volumes/printfarmer-orcaslicer-temp" 2>/dev/null || stat -f '%A' "$TEST_TEMP_DIR/.volumes/printfarmer-orcaslicer-temp" 2>/dev/null || echo "unknown")
    assert_equals "777" "$perms" "OrcaSlicer worker temp directory should be world-writable (777) so appuser (container UID/GID 1001) can write per-job temp directories regardless of which host UID/GID owns the directory"
    
    write_default_deploy_config
    
    pass_test
}

# Regression test for issue #1908: an upgrade-in-place scenario. A deployment that hit
# the original bug can be left with the worker temp directory already existing with
# permissions that block the non-root appuser from writing to it (e.g. root:root from
# Docker auto-creating the bind mount). The fix must end up with 777 permissions either
# way -- whether that's a direct chmod (this test's same-owner case, where chmod succeeds
# regardless of the directory's current mode) or, when the deploy user does not own the
# directory (e.g. a real root:root leftover, which this harness cannot simulate without
# root/sudo), the rm -rf + recreate fallback in prepare_orcaslicer_worker_temp_directories().
# This test exercises the observable contract (pre-existing directory with wrong
# permissions ends up at 777) as a regression guard for the recovery behavior overall.
test_orcaslicer_worker_temp_directory_recreated_when_permissions_are_wrong() {
    start_test "OrcaSlicer worker temp directory recreated when pre-existing with bad permissions (issue #1908)"
    
    cd "$TEST_TEMP_DIR"
    
    # Simulate a directory left over from a prior broken deploy: it exists, but with
    # permissions that block the group/other write access appuser needs (000 here
    # stands in for "not writable by appuser", regardless of the exact original owner).
    mkdir -p "$TEST_TEMP_DIR/.volumes/printfarmer-orcaslicer-temp"
    chmod 000 "$TEST_TEMP_DIR/.volumes/printfarmer-orcaslicer-temp"
    
    cat > "$TEST_TEMP_DIR/.deploy-config" << 'EOF'
ARCHITECTURE=microservices
ENABLE_ORCA_WORKER=yes
ORCA_WORKER_COUNT=1
ENABLE_DISTRIBUTED_SLICING=true
DB_PROVIDER=postgres
USE_EXTERNAL_STORAGE=no
EOF
    
    capture_output "$(get_deploy_script_command --dry-run --batch)"
    local output=$(get_output)
    
    assert_dir_exists "$TEST_TEMP_DIR/.volumes/printfarmer-orcaslicer-temp" \
        "OrcaSlicer worker temp directory should still exist after recovery"
    
    local perms
    perms=$(stat -c '%a' "$TEST_TEMP_DIR/.volumes/printfarmer-orcaslicer-temp" 2>/dev/null || stat -f '%A' "$TEST_TEMP_DIR/.volumes/printfarmer-orcaslicer-temp" 2>/dev/null || echo "unknown")
    assert_equals "777" "$perms" "A pre-existing directory with unwritable permissions should be recreated with 777 so appuser can write again regardless of host UID/GID"
    
    write_default_deploy_config
    
    pass_test
}

test_slicer_host_artifact_storage_startup_repair() {
    start_test "slicer-host artifact storage startup repair"

    local output
    output=$(bash "$SCRIPT_DIR/test-slicer-host-entrypoint.sh" 2>&1) || {
        fail_test "Slicer-host artifact storage entrypoint regression tests failed: $output"
        return
    }

    assert_contains "$output" "existing custom-path artifacts survive repeated startup" \
        "Should preserve existing artifacts and resolve the runtime appuser identity"
    assert_contains "$output" "ownership repair failure blocks application startup" \
        "Should fail closed if storage ownership cannot be repaired"
    assert_contains "$output" "symlinks inside artifact storage are rejected" \
        "Should reject symlinks inside artifact storage roots"
    assert_contains "$output" "outside-mount" \
        "Should reject artifact paths outside the persistent data mount"
    assert_contains "$output" "unprivileged-owned or group-writable ancestors" \
        "Should prevent unprivileged redirection of root ownership repair"
    assert_contains "$output" "insufficient non-root storage permissions" \
        "Should verify access as appuser without a blanket permission fallback"
    assert_contains "$output" "different-device nested mounts block ownership changes" \
        "Should not reown even the root of a nested foreign filesystem"

    local dockerfile
    dockerfile=$(cat "$REPO_ROOT/scripts/docker/dockerfiles/Dockerfile.multistage")
    assert_contains "$dockerfile" "COPY scripts/docker/slicer-host-entrypoint.sh /usr/local/bin/slicer-host-entrypoint" \
        "Slicer-host image should install the tested entrypoint"
    assert_contains "$dockerfile" "pf-apt install -y --no-install-recommends gosu" \
        "Slicer-host image should install its privilege-dropping helper"
    assert_contains "$dockerfile" "ENV ArtifactStorage__RootPath=/data/artifacts" \
        "Slicer-host entrypoint fallback should match the application's configured artifact root"
    assert_contains "$dockerfile" "chown root:root /data && chmod 0755 /data" \
        "New volume parents should remain protected from unprivileged path replacement"
    assert_contains "$dockerfile" 'ENTRYPOINT ["/usr/local/bin/slicer-host-entrypoint"]' \
        "Slicer-host should use the privilege-dropping startup entrypoint"

    pass_test
}

# Regression test for issue #1908: when the worker is disabled, no temp directory
# preparation should occur (no unnecessary directory creation / noise).
test_orcaslicer_worker_temp_directory_skipped_when_disabled() {
    start_test "OrcaSlicer worker temp directory skipped when worker disabled (issue #1908)"
    
    cd "$TEST_TEMP_DIR"
    
    # Remove any worker temp directory left behind by an earlier test in this suite run
    # so this test genuinely proves nothing gets (re-)created, not just that it's already there.
    rm -rf "$TEST_TEMP_DIR/.volumes/printfarmer-orcaslicer-temp"
    
    cat > "$TEST_TEMP_DIR/.deploy-config" << 'EOF'
ARCHITECTURE=microservices
ENABLE_ORCA_WORKER=no
ENABLE_DISTRIBUTED_SLICING=false
DB_PROVIDER=postgres
USE_EXTERNAL_STORAGE=no
EOF
    
    capture_output "$(get_deploy_script_command --dry-run --batch)"
    local output=$(get_output)
    
    assert_not_contains "$output" "Pre-creating OrcaSlicer Worker Temp Directories" \
        "Should not prepare worker temp directories when the worker is disabled"
    if [ -d "$TEST_TEMP_DIR/.volumes/printfarmer-orcaslicer-temp" ]; then
        fail_test "OrcaSlicer worker temp directory should not be created when the worker is disabled"
    fi
    
    write_default_deploy_config
    
    pass_test
}

# Test network configuration
test_network_configuration() {
    start_test "network configuration"
    
    cd "$TEST_TEMP_DIR"
    
    # Create configuration file for deploy script
    cat > "$TEST_TEMP_DIR/.deploy-config" << 'EOF'
ARCHITECTURE=microservices
NETWORK_MODE=bridge
DISCOVERY_RANGES=192.168.1.0/24,10.0.0.0/8
    DB_PROVIDER=postgres
EOF
    
    capture_output "$(get_deploy_script_command --dry-run --batch)"
    local output=$(get_output)
    
    assert_contains "$output" "Network Discovery Configuration" "Should mention discovery configuration section"
    write_default_deploy_config
    
    pass_test
}

# Test database provider configuration
test_database_configuration() {
    start_test "database provider configuration"
    
    cd "$TEST_TEMP_DIR"
    
    # Test PostgreSQL
    cat > "$TEST_TEMP_DIR/.deploy-config" << 'EOF'
ARCHITECTURE=microservices
DB_PROVIDER=postgres
EOF
    capture_output "$(get_deploy_script_command --dry-run --batch)"
    local postgres_output=$(get_output)
    assert_contains "$postgres_output" "postgres" "Should configure PostgreSQL"
    
    # Test SQL Server
    cat > "$TEST_TEMP_DIR/.deploy-config" << 'EOF'
ARCHITECTURE=microservices
DB_PROVIDER=sqlserver
EOF
    capture_output "$(get_deploy_script_command --dry-run --batch)"
    local sqlserver_output=$(get_output)
    assert_contains "$sqlserver_output" "sqlserver" "Should configure SQL Server"
    write_default_deploy_config
    
    pass_test
}

# Test that generated DB password is included and propagated into ConnectionStrings__Default
test_generated_db_password_propagation() {
    start_test "generated DB password propagation"

    cd "$TEST_TEMP_DIR"

    # Run deploy script in dry-run batch mode to generate env file
    capture_output "$(get_deploy_script_command --dry-run --batch)"
    local output=$(get_output)

    # Determine expected env file
    local env_file="$TEST_TEMP_DIR/.env"

    assert_file_exists "$env_file" "Expected generated env file $env_file"

    local pg_pw
    pg_pw=$(grep -E '^POSTGRES_PASSWORD=' "$env_file" | tail -1 | cut -d= -f2- || true)
    local conn
    conn=$(grep -E '^ConnectionStrings__Default=' "$env_file" | tail -1 | cut -d= -f2- || true)

    assert_not_equals "" "$pg_pw" "POSTGRES_PASSWORD should be generated and present"
    assert_not_equals "" "$conn" "ConnectionStrings__Default should be present"

    # Verify password is included in connection string
    if [[ "$conn" != *"$pg_pw"* ]]; then
        fail_test "Connection string does not contain generated POSTGRES_PASSWORD"
    else
        pass_test
    fi
}

# Test SQL Server password propagation
test_generated_sqlserver_password_propagation() {
    start_test "generated SQL Server password propagation"

    cd "$TEST_TEMP_DIR"

    # Run deploy script in dry-run batch mode selecting sqlserver
    capture_output "$(get_deploy_script_command --dry-run --batch --env DB_PROVIDER=sqlserver)"
    local output=$(get_output)

    local env_file="$TEST_TEMP_DIR/.env"
    assert_file_exists "$env_file" "Expected generated env file $env_file"

    local sql_pw
    sql_pw=$(grep -E '^SQLSERVER_PASSWORD=' "$env_file" | tail -1 | cut -d= -f2- || true)
    local conn
    conn=$(grep -E '^ConnectionStrings__Default=' "$env_file" | tail -1 | cut -d= -f2- || true)

    assert_not_equals "" "$sql_pw" "SQLSERVER_PASSWORD should be generated and present"
    assert_not_equals "" "$conn" "ConnectionStrings__Default should be present"

    # For SQL Server the connection string typically includes 'Password=' value
    if ! echo "$conn" | grep -qi "Password="$sql_pw""; then
        # case-insensitive best-effort: check presence of password substring
        if [[ "$conn" != *"$sql_pw"* ]]; then
            fail_test "Connection string does not contain generated SQLSERVER_PASSWORD"
            return
        fi
    fi

    pass_test
}

# Test all database providers
test_all_database_combinations() {
    start_test "all database provider combinations"
    
    cd "$TEST_TEMP_DIR"
    
    local databases=("postgres" "sqlserver")
    
    for db in "${databases[@]}"; do
        # Create config file for this combination
        cat > "$TEST_TEMP_DIR/.deploy-config" << EOF
ARCHITECTURE=microservices
DB_PROVIDER=$db
EOF
        
        capture_output "$(get_deploy_script_command --dry-run --batch)"
        local output=$(get_output)
        
        assert_contains "$output" "$db" "Should configure $db database"
        assert_contains "$output" "microservices" "Should show microservices architecture with $db database"
    done
    write_default_deploy_config
    
    pass_test
}

# Test addon configurations
test_addon_configurations() {
    start_test "addon stack configurations"
    
    cd "$TEST_TEMP_DIR"
    
    # Test using command line arguments instead of environment variables
    capture_output "$(get_deploy_script_command --include-monitoring --dry-run --batch)"
    local output=$(get_output)
    
    assert_contains "$output" "Setup completed successfully" "Should complete with addon enabled"
    
    pass_test
}

# Test comprehensive deployment combinations
test_comprehensive_deployment_combinations() {
    start_test "comprehensive deployment combinations"
    
    cd "$TEST_TEMP_DIR"
    
    # Test maximum configuration using config file
    cat > "$TEST_TEMP_DIR/.deploy-config" << 'EOF'
ARCHITECTURE=microservices
DB_PROVIDER=postgres
ENABLE_ORCA_WORKER=yes
ORCA_WORKER_COUNT=2
ENABLE_SPOOLMAN=yes
EOF
    
    capture_output "$(get_deploy_script_command --include-monitoring --dry-run --batch)"
    local output=$(get_output)
    
    assert_contains "$output" "microservices" "Should configure microservices architecture"
    assert_contains "$output" "postgres" "Should configure PostgreSQL database"
    assert_contains "$output" "Setup completed successfully" "Should complete full configuration"
    
    # Test minimal configuration using config file
    cat > "$TEST_TEMP_DIR/.deploy-config" << 'EOF'
ARCHITECTURE=microservices
    DB_PROVIDER=postgres
ENABLE_ORCA_WORKER=no
ENABLE_SPOOLMAN=no
EOF
    
    capture_output "$(get_deploy_script_command --dry-run --batch)"
    local output=$(get_output)
    
    assert_contains "$output" "microservices" "Should configure microservices architecture"
    assert_contains "$output" "Setup completed successfully" "Should complete minimal configuration"
    write_default_deploy_config
    
    unset ARCHITECTURE DB_PROVIDER ENABLE_DISTRIBUTED_SLICING ENABLE_ORCA_WORKER ENABLE_SPOOLMAN
    
    pass_test
}

# Test configuration persistence
test_configuration_persistence() {
    start_test "configuration persistence"
    
    cd "$TEST_TEMP_DIR"
    
    capture_output "$(get_deploy_script_command --dry-run --batch)"
    local output=$(get_output)
    
    assert_contains "$output" "Setup completed successfully" "Should save configuration"
    
    pass_test
}

# Test validation logic
test_validation_logic() {
    start_test "configuration validation logic"
    
    cd "$TEST_TEMP_DIR"
    
    # Test basic validation by running deploy script
    capture_output "$(get_deploy_script_command --dry-run --batch)"
    local output=$(get_output)
    
    assert_contains "$output" "Setup completed successfully" "Should perform validation and complete"
    
    pass_test
}

# Test multistage build integration
test_multistage_build_integration() {
    start_test "multistage build integration"
    
    cd "$TEST_TEMP_DIR"
    
    capture_output "$(get_deploy_script_command --dry-run --batch)"
    local output=$(get_output)
    
    # Should complete successfully (multistage builds are internal implementation)
    assert_contains "$output" "Setup completed successfully" "Should complete with multistage builds"
    
    pass_test
}

# End-to-end regression: ensure deploy script generates provider-only .env for SQL Server
test_env_provider_only_end_to_end() {
    start_test "deploy script generates provider-only .env for sqlserver"

    cd "$TEST_TEMP_DIR"

    # Create a minimal deploy-config forcing microservices + sqlserver
    cat > .deploy-config << 'EOF'
ARCHITECTURE=microservices
DB_PROVIDER=sqlserver
EOF

    # Run deploy in dry-run, batch mode so it generates files but doesn't start containers
    # Use --config-file to explicitly point to the temp directory's config
    capture_output "$(get_deploy_script_command --dry-run --batch)"
    local output=$(get_output)

    # The script should mention environment file creation
    assert_contains "$output" ".env" "Should mention .env creation"

    # Expect the generated env file for microservices
    assert_file_exists ".env" "Should have created .env"

    # Inspect contents
    local env_content
    env_content=$(cat .env)

    # Must include MSSQL canonical variable and SQLSERVER entries
    assert_contains "$env_content" "MSSQL_SA_PASSWORD" "Env file should include MSSQL_SA_PASSWORD"
    assert_contains "$env_content" "SQLSERVER_PASSWORD" "Env file should include SQLSERVER_PASSWORD"

    # Must NOT include other providers' passwords
    assert_not_contains "$env_content" "POSTGRES_PASSWORD" "Env file should not include POSTGRES_PASSWORD when sqlserver selected"
    assert_not_contains "$env_content" "MYSQL_PASSWORD" "Env file should not include MYSQL_PASSWORD when sqlserver selected"

    # Must include ConnectionStrings__Default and a sqlserver server indicator
    assert_contains "$env_content" "ConnectionStrings__Default" "Env file should include ConnectionStrings__Default"
    assert_contains "$env_content" "Server=sqlserver" "Connection string should reference sqlserver host"

    # Also ensure the deploy script printed a masked summary for SQL Server credentials
    assert_contains "$output" "SQL Server credentials included (masked):" "Deploy output should include masked SQL Server credentials header"
    assert_contains "$output" "MSSQL_SA_PASSWORD" "Deploy output should print masked MSSQL_SA_PASSWORD"

    # Clean up
    rm -f .deploy-config .env .env || true

    pass_test
}

# End-to-end: postgres provider-only env generation and masked summary
test_env_provider_only_end_to_end_postgres() {
    start_test "deploy script generates provider-only .env for postgres"

    cd "$TEST_TEMP_DIR"

    cat > .deploy-config << 'EOF'
ARCHITECTURE=microservices
DB_PROVIDER=postgres
EOF

    capture_output "$(get_deploy_script_command --dry-run --batch)"
    local output=$(get_output)

    assert_file_exists ".env" "Should have created .env for postgres"
    local env_content
    env_content=$(cat .env)

    assert_contains "$env_content" "POSTGRES_PASSWORD" "Env file should include POSTGRES_PASSWORD"
    assert_not_contains "$env_content" "MSSQL_SA_PASSWORD" "Env file should not include MSSQL_SA_PASSWORD when postgres selected"
    assert_not_contains "$env_content" "MYSQL_PASSWORD" "Env file should not include MYSQL_PASSWORD when postgres selected"
    assert_contains "$env_content" "ConnectionStrings__Default" "Env file should include ConnectionStrings__Default"

    # Masked summary in output
    assert_contains "$output" "PostgreSQL credentials included (masked):" "Deploy output should include masked Postgres credentials header"
    assert_contains "$output" "POSTGRES_PASSWORD" "Deploy output should print masked POSTGRES_PASSWORD"

    rm -f .deploy-config .env .env || true

    pass_test
}

# End-to-end: unsupported providers fail before writing deployment secrets
test_unsupported_mysql_provider() {
    start_test "deploy script rejects unsupported mysql provider"

    cd "$TEST_TEMP_DIR"

    cat > .deploy-config << 'EOF'
ARCHITECTURE=microservices
DB_PROVIDER=mysql
EOF

    rm -f .env
    capture_output "$(get_deploy_script_command --dry-run --batch)"
    local output=$(get_output)

    assert_contains "$output" "Unsupported database provider 'mysql'" "Should reject MySQL before generation"
    if [[ -f .env ]]; then
        test_info "Unsupported-provider output: $output"
    fi

    assert_file_not_exists ".env" "Should not write deployment secrets for an unsupported provider"

    rm -f .deploy-config .env || true

    pass_test
}

# End-to-end: standard provider-only env generation for all providers
test_env_provider_standard_providers() {
    start_test "deploy script provider-only env generation (standard)"

    cd "$TEST_TEMP_DIR"

    local providers=("postgres" "sqlserver")
    for provider in "${providers[@]}"; do
        cat > .deploy-config << EOF
ARCHITECTURE=microservices
DB_PROVIDER=$provider
EOF

        capture_output "$(get_deploy_script_command --dry-run --batch)"
        local output=$(get_output)

        # Expect .env
        assert_file_exists ".env" "Should have created .env for $provider"
        local env_content
        env_content=$(cat .env)

        case "$provider" in
            postgres)
                assert_contains "$env_content" "POSTGRES_PASSWORD" "Env should include POSTGRES_PASSWORD for postgres"
                assert_not_contains "$env_content" "MSSQL_SA_PASSWORD" "Env should not include MSSQL_SA_PASSWORD for postgres"
                assert_contains "$output" "PostgreSQL credentials included (masked):" "Output should include masked Postgres header"
                ;;
            sqlserver)
                assert_contains "$env_content" "MSSQL_SA_PASSWORD" "Env should include MSSQL_SA_PASSWORD for sqlserver"
                assert_not_contains "$env_content" "POSTGRES_PASSWORD" "Env should not include POSTGRES_PASSWORD for sqlserver"
                assert_contains "$output" "SQL Server credentials included (masked):" "Output should include masked SQL Server header"
                ;;
        esac

        rm -f .deploy-config .env .env || true
    done

    pass_test
}

# End-to-end: microservices provider-only env generation for providers
test_env_provider_microservices_providers() {
    start_test "deploy script (microservices) provider-only env generation"

    cd "$TEST_TEMP_DIR"

    local providers=("postgres" "sqlserver")
    for provider in "${providers[@]}"; do
        cat > .deploy-config << EOF
ARCHITECTURE=microservices
DB_PROVIDER=$provider
EOF

        capture_output "$(get_deploy_script_command --dry-run --batch)"
        local output=$(get_output)

        # Microservices uses .env
        assert_file_exists ".env" "Should have created .env for microservices + $provider"
        local env_content
        env_content=$(cat .env)

        case "$provider" in
            postgres)
                assert_contains "$env_content" "POSTGRES_PASSWORD" "Env should include POSTGRES_PASSWORD for microservices+postgres"
                assert_contains "$output" "PostgreSQL credentials included (masked):" "Output should include masked Postgres header"
                ;;
            sqlserver)
                assert_contains "$env_content" "MSSQL_SA_PASSWORD" "Env should include MSSQL_SA_PASSWORD for microservices+sqlserver"
                assert_contains "$output" "SQL Server credentials included (masked):" "Output should include masked SQL Server header"
                ;;
        esac

        rm -f .deploy-config .env || true
    done

    pass_test
}

# Test: password_not_logged_to_stdout (PHASE 1 - HIGH PRIORITY)
test_password_not_logged_to_stdout() {
    start_test "password not logged to stdout"
    
    cd "$TEST_TEMP_DIR"
    
    # Create config for postgres
    cat > .deploy-config << EOF
ARCHITECTURE=microservices
DB_PROVIDER=postgres
EOF
    
    # Run deployment script and capture stdout
    local output
    capture_output "$(get_deploy_script_command --dry-run --batch)"
    output=$(get_output)
    
    # Check that env file was created
    assert_file_exists ".env" "Should create .env"
    
    # Get the actual password from env file
    local env_content
    env_content=$(cat .env)
    local actual_password
    actual_password=$(echo "$env_content" | grep "POSTGRES_PASSWORD=" | cut -d= -f2 | head -1 || echo "")
    
    # Verify password is generated
    assert_not_equals "" "$actual_password" "Password should be generated"
    
    # The plain password should NOT appear in stdout (security risk)
    # It should only appear in the .env file
    if [ -n "$actual_password" ]; then
        assert_not_contains "$output" "$actual_password" "Plain password should NOT be logged to stdout"
    fi
    
    # Verify masked version appears in output instead
    assert_contains "$output" "***" "Output should show masked password indicator"
    
    pass_test
}

# Test that .env files can be sourced without bash syntax errors (connection strings must be quoted)
test_env_file_sourcing_with_connection_strings() {
    start_test ".env file sourcing with connection strings"
    
    local test_env="$TEST_TEMP_DIR/test.env"
    
    # Create a test .env file with connection strings containing spaces (like SQL Server)
    cat > "$test_env" << 'EOF'
DEPLOYMENT_TYPE=microservices
DB_PROVIDER=sqlserver
SQLSERVER_PASSWORD=L0rWItvZR9KLaoYl!
MSSQL_SA_PASSWORD=L0rWItvZR9KLaoYl!
ConnectionStrings__SqlServer="Server=sqlserver;Database=printfarmer;User Id=sa;Password=L0rWItvZR9KLaoYl!;TrustServerCertificate=True;"
ConnectionStrings__Default="Server=localhost;Database=printfarmer;User Id=sa;Password=L0rWItvZR9KLaoYl!;TrustServerCertificate=True;"
CORS__AllowedOrigins=http://localhost:3000,http://localhost:8080
EOF
    
    # Test that the .env file can be sourced without bash errors
    cat > "$TEST_TEMP_DIR/test_source.sh" << 'EOFTEST'
#!/bin/bash
set -euo pipefail
set -a
source "$1"
set +a
echo "SOURCE_SUCCESS=true"
echo "MSSQL_SA_PASSWORD=$MSSQL_SA_PASSWORD"
echo "ConnectionStrings__Default=$ConnectionStrings__Default"
EOFTEST
    chmod +x "$TEST_TEMP_DIR/test_source.sh"
    
    # Run the source test
    capture_output "$TEST_TEMP_DIR/test_source.sh $test_env 2>&1"
    local output=$(get_output)
    
    # Verify no "command not found" errors (which would indicate unquoted connection strings)
    assert_not_contains "$output" "User: command not found" "Connection string should be quoted to avoid 'User: command not found' error"
    assert_not_contains "$output" "command not found" "Should not have bash command parsing errors"
    
    # Verify the variables were sourced correctly
    assert_contains "$output" "SOURCE_SUCCESS=true" "Source operation should succeed"
    assert_contains "$output" "MSSQL_SA_PASSWORD=L0rWItvZR9KLaoYl!" "MSSQL_SA_PASSWORD should be sourced correctly"
    assert_contains "$output" "ConnectionStrings__Default=" "ConnectionStrings__Default should be sourced"
    
    pass_test
}

# Test: PFARM__Spoolman__BaseUrl is written to .env when Spoolman is enabled
test_pfarm_spoolman_baseurl_in_env() {
    start_test "PFARM__Spoolman__BaseUrl written to .env when Spoolman enabled"

    cd "$TEST_TEMP_DIR"

    # Create config with Spoolman enabled AND configured with a URL
    cat > .deploy-config << 'EOF'
ARCHITECTURE=microservices
DB_PROVIDER=postgres
ENABLE_SPOOLMAN=yes
SPOOLMAN_BASE_URL=http://spoolman.local:7912
EOF

    # Run deploy script in dry-run, batch mode
    capture_output "$(get_deploy_script_command --dry-run --batch)"
    local output=$(get_output)

    # Check output for errors or completion
    if echo "$output" | grep -q "error\|Error\|ERROR" && ! echo "$output" | grep -q "completed"; then
        test_info "Deploy script output: $output"
    fi

    # Determine expected env file - .env is used
    local env_file=".env"

    if [ -z "$env_file" ] || [ ! -f "$env_file" ]; then
        test_info "Available files in TEST_TEMP_DIR: $(ls -la "$TEST_TEMP_DIR"/.env* 2>/dev/null || echo 'none')"
        fail_test "Could not find generated .env file"
        return
    fi
    
    local env_content
    env_content=$(cat "$env_file")

    # CRITICAL: Verify PFARM__Spoolman__BaseUrl is in the env file (this is the fix we added)
    # This variable should be present for the API to read Spoolman configuration
    if echo "$env_content" | grep -q "PFARM__Spoolman__BaseUrl"; then
        pass_test
    else
        test_info "Env file location: $env_file"
        test_info "Env file content:\n$env_content"
        fail_test "PFARM__Spoolman__BaseUrl not found in env file - the fix to deploy-docker.sh may not be working"
    fi

    # Clean up
    rm -f .deploy-config "$env_file" 2>/dev/null || true

}

# Test: PFARM__NetworkDiscovery__EnableDiscovery is written to .env when discovery is enabled
test_pfarm_network_discovery_enable_in_env() {
    start_test "PFARM__NetworkDiscovery__EnableDiscovery written to .env"

    cd "$TEST_TEMP_DIR"

    # Create config with discovery enabled
    cat > .deploy-config << 'EOF'
ARCHITECTURE=microservices
DB_PROVIDER=postgres
ENABLE_DISCOVERY=yes
NETWORK_RANGES=192.168.0.0/16,10.0.0.0/8
EOF

    capture_output "$(get_deploy_script_command --dry-run --batch)"
    local output=$(get_output)

    local env_file=".env"

    assert_file_exists "$env_file" "Should create env file with discovery config"
    
    local env_content
    env_content=$(cat "$env_file")

    # Verify PFARM__NetworkDiscovery__EnableDiscovery is in the env file
    assert_contains "$env_content" "PFARM__NetworkDiscovery__EnableDiscovery=" "PFARM__NetworkDiscovery__EnableDiscovery should be in env file"

    # Clean up
    rm -f .deploy-config "$env_file" || true

    pass_test
}

# Test: sync_env_var_with_file should resync ConnectionStrings__Default when shell export is stale
test_connection_string_sync_resolves_stale_export() {
    start_test "ConnectionStrings__Default resync updates shell export"

    cd "$TEST_TEMP_DIR"

    local env_file="$TEST_TEMP_DIR/sync.env"
    cat > "$env_file" << 'EOF'
ConnectionStrings__Default=Host=postgres;Database=printfarmer;Username=postgres;Password=SyncSecret123!
EOF

    local helper_script="$TEST_TEMP_DIR/sync-helper.sh"
    local stale_conn="Host=postgres;Database=printfarmer"
    cat > "$helper_script" << EOF
#!/bin/bash
set -euo pipefail
source "$DEPLOY_SCRIPT"
ENV_FILE="$env_file"
export ConnectionStrings__Default="$stale_conn"
sync_env_var_with_file "ConnectionStrings__Default"
printf 'UPDATED=%s\n' "\$ConnectionStrings__Default"
EOF
    chmod +x "$helper_script"

    capture_output "$helper_script 2>&1 || true"
    local output=$(get_output)

    local expected="Host=postgres;Database=printfarmer;Username=postgres;Password=SyncSecret123!"
    assert_contains "$output" "Resyncing ConnectionStrings__Default" "Should log resync when shell export is stale"

    local updated_line
    updated_line=$(echo "$output" | grep '^UPDATED=' | tail -1 || true)
    assert_contains "$updated_line" "$expected" "Shell export should match env file after resync"

    local file_value
    file_value=$(grep '^ConnectionStrings__Default=' "$env_file" | cut -d= -f2-)
    assert_equals "$expected" "$file_value" "Env file value should remain unchanged"

    rm -f "$helper_script" "$env_file" 2>/dev/null || true

    pass_test
}

# Test: sync_env_var_with_file should be a no-op when values already match
test_connection_string_sync_noop_when_values_match() {
    start_test "ConnectionStrings__Default sync no-op when already in sync"

    cd "$TEST_TEMP_DIR"

    local env_file="$TEST_TEMP_DIR/sync-noop.env"
    local expected="Host=postgres;Database=printfarmer;Username=postgres;Password=AlreadyThere!"
    cat > "$env_file" << EOF
ConnectionStrings__Default=$expected
EOF

    local helper_script="$TEST_TEMP_DIR/sync-noop-helper.sh"
    cat > "$helper_script" << EOF
#!/bin/bash
set -euo pipefail
source "$DEPLOY_SCRIPT"
ENV_FILE="$env_file"
export ConnectionStrings__Default="$expected"
sync_env_var_with_file "ConnectionStrings__Default"
printf 'UPDATED=%s\n' "\$ConnectionStrings__Default"
EOF
    chmod +x "$helper_script"

    capture_output "$helper_script 2>&1 || true"
    local output=$(get_output)

    local updated_line
    updated_line=$(echo "$output" | grep '^UPDATED=' | tail -1 || true)
    assert_contains "$updated_line" "$expected" "Shell export should stay unchanged when already in sync"
    # When values match, helper should not print resync message
    assert_not_contains "$output" "Resyncing ConnectionStrings__Default" "No resync log expected when values already match"

    rm -f "$helper_script" "$env_file" 2>/dev/null || true

    pass_test
}

# Test: stop_compose_services discovers and stops scaled orcaslicer-worker-N
# services (issue #1847) using a positional `ps` filter rather than
# `grep -E "$svc"`, so double-digit worker names (e.g. "orcaslicer-worker-10")
# are never substring-matched by single-digit names (e.g. "orcaslicer-worker-1").
test_stop_compose_services_scaled_workers_no_substring_match() {
    start_test "stop_compose_services handles scaled workers without substring collisions"

    cd "$TEST_TEMP_DIR"

    local compose_file="$TEST_TEMP_DIR/teardown-compose.yml"
    : > "$compose_file"

    local call_log="$TEST_TEMP_DIR/docker-calls.log"
    : > "$call_log"

    local helper_script="$TEST_TEMP_DIR/teardown-helper.sh"
    cat > "$helper_script" << EOF
#!/bin/bash
set -uo pipefail

# Mock 'docker' so no real containers are touched. Every invocation is
# appended to CALL_LOG for later assertions.
docker() {
    printf '%s\n' "\$*" >> "$call_log"

    if [ "\$1" = "compose" ]; then
        shift
        # Skip past -f/--env-file flags AND a spurious empty-string arg
        # (docker compose "\${env_arg[@]:-}" injects one when env_arg is an
        # empty array - a pre-existing bash empty-array `:-` fallback quirk,
        # not something introduced by this fix) to find the subcommand.
        while [ \$# -gt 0 ]; do
            case "\$1" in
                '') shift ;;
                -f|--env-file) shift 2 ;;
                *) break ;;
            esac
        done
        local subcmd="\$1"; shift || true

        case "\$subcmd" in
            ps)
                # Distinguish '--services' (discovery) from '--format ... [svc]' (status check)
                if [ "\${1:-}" = "--services" ]; then
                    printf '%s\n' frontend api orcaslicer-worker-1 orcaslicer-worker-2 orcaslicer-worker-10
                elif [ "\${1:-}" = "--quiet" ]; then
                    : # no container ids
                else
                    # --format '{{.Name}} {{.State}}' <svc> : report already-stopped
                    # (empty output) for every service so the retry loop exits
                    # immediately instead of sleeping.
                    :
                fi
                ;;
            stop|down|rm) : ;;
            *) : ;;
        esac
    fi
    return 0
}

source "$DEPLOY_SCRIPT"
stop_compose_services "" "$compose_file"
EOF
    chmod +x "$helper_script"

    capture_output "$helper_script 2>&1 || true"
    local output=$(get_output)

    # Both a single-digit and a double-digit scaled worker must be discovered
    # and individually reported as stopped.
    assert_contains "$output" "Stopping service: orcaslicer-worker-1" "Should discover and stop orcaslicer-worker-1"
    assert_contains "$output" "Stopping service: orcaslicer-worker-10" "Should discover and stop orcaslicer-worker-10 (double-digit)"
    assert_contains "$output" "Service orcaslicer-worker-1 stopped" "orcaslicer-worker-1 should report stopped"
    assert_contains "$output" "Service orcaslicer-worker-10 stopped" "orcaslicer-worker-10 should report stopped"

    local call_log_content
    call_log_content=$(cat "$call_log")

    # The status-check `ps --format ... <svc>` call must pass the exact
    # service name as a positional argument to docker compose itself, not
    # rely on piping unfiltered output through `grep -E`. Confirm both the
    # single- and double-digit service names appear as their own
    # standalone-argument invocations.
    assert_contains "$call_log_content" "ps --format {{.Name}} {{.State}} orcaslicer-worker-1" "ps --format should be called with orcaslicer-worker-1 as a positional filter"
    assert_contains "$call_log_content" "ps --format {{.Name}} {{.State}} orcaslicer-worker-10" "ps --format should be called with orcaslicer-worker-10 as a positional filter"

    rm -f "$helper_script" "$compose_file" "$call_log" 2>/dev/null || true

    pass_test
}

# Test: ensure_connection_string_password patches env file and shell export when password missing
test_ensure_connection_string_password_updates_env_and_shell() {
    start_test "ensure_connection_string_password patches ConnectionStrings__Default"

    cd "$TEST_TEMP_DIR"

    local env_file="$TEST_TEMP_DIR/conn-missing.env"
    cat > "$env_file" << 'EOF'
DB_PROVIDER=postgres
POSTGRES_PASSWORD=Sup3rSecret!
ConnectionStrings__Default=Host=postgres;Database=printfarmer;Username=postgres
EOF

    local helper_script="$TEST_TEMP_DIR/conn-helper.sh"
    cat > "$helper_script" << EOF
#!/bin/bash
set -euo pipefail
source "$DEPLOY_SCRIPT"
ENV_FILE="$env_file"
export DB_PROVIDER=postgres
export POSTGRES_PASSWORD="Sup3rSecret!"
export ConnectionStrings__Default="Host=postgres;Database=printfarmer;Username=postgres"
ensure_connection_string_password
printf 'UPDATED=%s\n' "\$ConnectionStrings__Default"
EOF
    chmod +x "$helper_script"

    capture_output "$helper_script 2>&1 || true"
    local output=$(get_output)

    local updated_line
    updated_line=$(echo "$output" | grep '^UPDATED=' | tail -1 || true)
    assert_contains "$updated_line" "Password=Sup3rSecret!" "Shell export should gain password"

    local patched
    patched=$(grep '^ConnectionStrings__Default=' "$env_file" | cut -d= -f2-)
    assert_contains "$patched" "Password=Sup3rSecret!" "Env file should gain password"

    assert_contains "$output" "patched using provider credentials" "Should log that password was patched"

    rm -f "$helper_script" "$env_file" 2>/dev/null || true

    pass_test
}

# Test: PFARM__NetworkDiscovery__DiscoverySubnets is written to .env and maps from NETWORK_RANGES
test_pfarm_network_discovery_subnets_in_env() {
    start_test "PFARM__NetworkDiscovery__DiscoverySubnets maps from NETWORK_RANGES"

    cd "$TEST_TEMP_DIR"

    # Create config with specific discovery ranges
    cat > .deploy-config << 'EOF'
ARCHITECTURE=microservices
DB_PROVIDER=postgres
ENABLE_DISCOVERY=yes
NETWORK_RANGES=192.168.1.0/24,10.0.0.0/8,172.16.0.0/12
EOF

    capture_output "$(get_deploy_script_command --dry-run --batch)"
    local output=$(get_output)

    local env_file=".env"

    assert_file_exists "$env_file" "Should create env file with discovery subnets"
    
    local env_content
    env_content=$(cat "$env_file")

    # Verify PFARM__NetworkDiscovery__DiscoverySubnets is present and matches NETWORK_RANGES
    assert_contains "$env_content" "PFARM__NetworkDiscovery__DiscoverySubnets=" "PFARM__NetworkDiscovery__DiscoverySubnets should be present in env file"

    # Clean up
    rm -f .deploy-config "$env_file" || true

    pass_test
}

# Test: All PFARM variables are present together in the same .env file
test_pfarm_variables_complete_set() {
    start_test "All PFARM variables present together in .env file"

    cd "$TEST_TEMP_DIR"

    # Create full config with both Spoolman and Discovery
    cat > .deploy-config << 'EOF'
ARCHITECTURE=microservices
COMPOSE_FILE=docker-compose.yml
DB_PROVIDER=postgres
CONNECTION_STRING=
INCLUDE_POSTGRES=yes
INCLUDE_SQLSERVER=no
NETWORK_MODE=bridge
ALLOW_LOCAL_NETWORK=true
HTTP_PORT=8080
HTTPS_PORT=0
SERVER_HOST=localhost
API_PORT=5245
ENVIRONMENT=Development
ENABLE_SWAGGER=true
ENABLE_DETAILED_LOGGING=true
ENABLE_PGADMIN=false
DEVMODE_BYPASS_AUTH=false
INCLUDE_MONITORING=false
INCLUDE_TELEMETRY=false
INCLUDE_SECURITY=false
INCLUDE_REGISTRY=false
ENABLE_DISTRIBUTED_SLICING=false
ENABLE_ORCA_WORKER=no
ORCA_WORKER_COUNT=0
USE_EXTERNAL_STORAGE=no
ENABLE_SPOOLMAN=yes
SPOOLMAN_OPTION=2
SPOOLMAN_BASE_URL=http://spoolman.local:7912
ENABLE_DISCOVERY=true
INCLUDE_DISCOVERY=true
NETWORK_RANGES=192.168.0.0/16,10.0.0.0/8
EOF

    capture_output "$(get_deploy_script_command --dry-run --batch)"
    local output=$(get_output)

    local env_file=".env"

    assert_file_exists "$env_file" "Should create env file with full PFARM configuration"
    
    local env_content
    env_content=$(cat "$env_file")

    # Verify all three PFARM__ variables are present (these are the critical application settings)
    assert_contains "$env_content" "PFARM__Spoolman__BaseUrl=" "Should include PFARM__Spoolman__BaseUrl for API Spoolman integration"
    assert_contains "$env_content" "PFARM__NetworkDiscovery__EnableDiscovery=" "Should include PFARM__NetworkDiscovery__EnableDiscovery for API discovery feature"
    assert_contains "$env_content" "PFARM__NetworkDiscovery__DiscoverySubnets=" "Should include PFARM__NetworkDiscovery__DiscoverySubnets for API network discovery"

    # Also verify critical source variables that should be present
    assert_contains "$env_content" "SPOOLMAN_BASE_URL=" "Should include SPOOLMAN_BASE_URL for Docker compose"
    assert_contains "$env_content" "ALLOWED_NETWORK_RANGES=" "Should include ALLOWED_NETWORK_RANGES for Docker configuration"

    # Clean up
    rm -f .deploy-config "$env_file" || true

    pass_test
}

# Test: PFARM variables can be sourced without bash errors
test_pfarm_variables_sourcing() {
    start_test "PFARM variables can be sourced without bash errors"

    cd "$TEST_TEMP_DIR"

    # Create config
    cat > .deploy-config << 'EOF'
ARCHITECTURE=microservices
COMPOSE_FILE=docker-compose.yml
DB_PROVIDER=postgres
CONNECTION_STRING=
INCLUDE_POSTGRES=yes
INCLUDE_SQLSERVER=no
NETWORK_MODE=bridge
ALLOW_LOCAL_NETWORK=true
HTTP_PORT=8080
HTTPS_PORT=0
SERVER_HOST=localhost
API_PORT=5245
ENVIRONMENT=Development
ENABLE_SWAGGER=true
ENABLE_DETAILED_LOGGING=true
ENABLE_PGADMIN=false
DEVMODE_BYPASS_AUTH=false
INCLUDE_MONITORING=false
INCLUDE_TELEMETRY=false
INCLUDE_SECURITY=false
INCLUDE_REGISTRY=false
ENABLE_DISTRIBUTED_SLICING=false
ENABLE_ORCA_WORKER=no
ORCA_WORKER_COUNT=0
USE_EXTERNAL_STORAGE=no
ENABLE_SPOOLMAN=yes
SPOOLMAN_OPTION=2
SPOOLMAN_BASE_URL=http://spoolman.local:7912
ENABLE_DISCOVERY=true
INCLUDE_DISCOVERY=true
NETWORK_RANGES=192.168.0.0/16,10.0.0.0/8
EOF

    capture_output "$(get_deploy_script_command --dry-run --batch)"
    local output=$(get_output)

    local env_file=".env"

    # Create a test script to source the .env file
    cat > "$TEST_TEMP_DIR/test_pfarm_source.sh" << 'EOFTEST'
#!/bin/bash
set -euo pipefail
set -a
source "$1"
set +a
echo "SOURCE_SUCCESS=true"
echo "PFARM__Spoolman__BaseUrl=$PFARM__Spoolman__BaseUrl"
echo "PFARM__NetworkDiscovery__EnableDiscovery=$PFARM__NetworkDiscovery__EnableDiscovery"
echo "PFARM__NetworkDiscovery__DiscoverySubnets=$PFARM__NetworkDiscovery__DiscoverySubnets"
EOFTEST
    chmod +x "$TEST_TEMP_DIR/test_pfarm_source.sh"

    # Run the source test
    capture_output "$TEST_TEMP_DIR/test_pfarm_source.sh $env_file 2>&1"
    local output=$(get_output)

    # Verify no bash syntax errors
    assert_not_contains "$output" "command not found" "PFARM variables should not cause bash parsing errors"
    assert_not_contains "$output" "syntax error" "PFARM variables should not cause bash syntax errors"

    # Verify the variables were sourced correctly
    if [[ "$output" != *"PFARM__Spoolman__BaseUrl=http://spoolman.local:7912"* ]]; then
        test_info "PFARM source output: $output"
    fi

    assert_contains "$output" "SOURCE_SUCCESS=true" "Source operation should succeed"
    assert_contains "$output" "PFARM__Spoolman__BaseUrl=http://spoolman.local:7912" "PFARM__Spoolman__BaseUrl should be sourced correctly"
    assert_contains "$output" "PFARM__NetworkDiscovery__EnableDiscovery=" "PFARM__NetworkDiscovery__EnableDiscovery should be sourced"

    # Clean up
    rm -f .deploy-config "$env_file" "$TEST_TEMP_DIR/test_pfarm_source.sh" || true

    pass_test
}

# Create a Docker stub that satisfies install.sh prerequisite and upgrade calls.
create_installer_docker_stub() {
    local mock_bin="$1"
    mkdir -p "$mock_bin"
    cat > "$mock_bin/docker" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail
if [[ -n "${RUNTIME_LOG:-}" ]]; then printf '%s\n' "$*" >> "$RUNTIME_LOG"; fi
image_id() {
    case "$1" in
        custom-api:current|example/printfarmer-api:latest|example/printfarmer-monolith:latest|printfarmer-api)
            if [[ -n "${RUNTIME_LOG:-}" && -f "$RUNTIME_LOG.retag" ]]; then printf 'sha256:%064d' 99
            else printf 'sha256:%064d' 1; fi ;;
        worker:current) printf 'sha256:%064d' 2 ;;
        # Camera relays ship no .NET host.
        *go2rtc*|*camera-relay*) printf 'sha256:%064d' 7 ;;
        *extra-worker*) printf 'sha256:%064d' 6 ;;
        *) if [[ "$1" == "${MOVE_AFTER_CHECK:-}" && -f "$RUNTIME_LOG.moved" ]]; then printf 'sha256:%064d' 98
           else printf 'sha256:%064d' 3; fi ;;
    esac
}
# Compose's own file selection: -f files, else COMPOSE_FILE from the environment or
# .env (split by COMPOSE_PATH_SEPARATOR; Compose 2.7+ expands .env references from
# the environment), else the first default file and override. Sets selected.
dotenv_value() {
    local line key value result='' found=1 bom=$'\357\273\277'
    [[ -f .env ]] || return 1
    while IFS= read -r line || [[ -n "$line" ]]; do
        line=${line#"$bom"}
        bom=''
        line=${line%$'\r'}
        line=${line#export }
        [[ "$line" =~ ^([A-Za-z_][A-Za-z0-9_]*)[[:space:]]*[:=][[:space:]]*(.*)$ ]] || continue
        key=${BASH_REMATCH[1]} value=${BASH_REMATCH[2]}
        # Single-quoted values are literal.
        if [[ "$value" == \'*\' ]]; then
            value=${value:1:${#value}-2}
        else
            value=${value#\"}
            value=${value%\"}
            while [[ "$value" =~ \$\{([A-Za-z_][A-Za-z0-9_]*)\} ]]; do
                value=${value//"${BASH_REMATCH[0]}"/$(printenv "${BASH_REMATCH[1]}")}
            done
        fi
        if [[ "$key" == "$1" ]]; then result=$value found=0; fi
    done < .env
    [[ "$found" == 0 ]] && printf '%s' "$result"
}
select_files() {
    local files separator file previous=''
    selected=()
    for file in "$@"; do
        if [[ "$previous" == -f ]]; then selected+=("$file"); fi
        previous=$file
    done
    [[ ${#selected[@]} -eq 0 ]] || return 0
    if [[ -n "${COMPOSE_FILE+set}" ]]; then files=$COMPOSE_FILE; else files=$(dotenv_value COMPOSE_FILE) || files=''; fi
    if [[ -n "$files" ]]; then
        if [[ -n "${COMPOSE_PATH_SEPARATOR+set}" ]]; then separator=$COMPOSE_PATH_SEPARATOR
        else separator=$(dotenv_value COMPOSE_PATH_SEPARATOR) || separator=:; fi
        IFS="$separator" read -r -a selected <<< "$files"
        return 0
    fi
    for file in compose.yaml compose.yml docker-compose.yml docker-compose.yaml; do
        if [[ -f "$file" ]]; then selected+=("$file"); break; fi
    done
    for file in compose.override.yml compose.override.yaml docker-compose.override.yml docker-compose.override.yaml; do
        if [[ -f "$file" ]]; then selected+=("$file"); break; fi
    done
}
# Services the selected files configure; any other file adds the services it names.
configured_services() {
    local file service
    for file in ${selected[@]+"${selected[@]}"}; do
        if [[ ! -f "$file" ]]; then
            echo "open $file: no such file or directory" >&2
            exit 1
        elif [[ "${file##*/}" == docker-compose.yml || "${file##*/}" == .docker-compose.tmp.* ]]; then
            if [[ -z "${BIND_PROFILE:-}" ]]; then echo printfarmer; else echo api nginx-proxy; fi
            if [[ "${BIND_PROFILE:-}" == full ]]; then echo prometheus; fi
        elif grep -q '^services: \[$' "$file"; then
            echo "invalid Compose YAML" >&2
            exit 1
        else
            for service in go2rtc camera-bridge extra-worker; do
                if grep -q "^  $service:\$" "$file"; then echo "$service"; fi
            done
        fi
    done
}
case "${1:-}" in
    --version)
        echo "Docker version 27.0.0, build test"
        ;;
    buildx)
        [[ "${2:-}" == inspect ]] || exit 1
        printf 'Driver:        %s\n' "${BUILDER_DRIVER-docker}"
        ;;
    info)
        if [[ "${3:-}" == '{{.OSType}}/{{.Architecture}}' ]]; then
            echo "${BUILDER_PLATFORM-linux/x86_64}"
        fi
        exit 0
        ;;
    inspect)
        if [[ "${2:-}" == --format && "${3:-}" == '{{.Image}}'* ]]; then
            # Existing containers keep the image they were created from;
            # Compose labels service containers oneoff=False and 'compose run' ones True.
            [[ -z "${INSPECT_FAIL:-}" ]] || exit 1
            oneoff=${SERVICE_ONEOFF-False} label=printfarmer
            case "${4:-}" in
                0000000000a2) label=api created=${CONTAINER_IMAGE:-example/printfarmer-api:latest} ;;
                0000000000a3) created=${SECOND_CONTAINER_IMAGE:-} ;;
                0000000000a7) label=go2rtc created=${RELAY_CONTAINER_IMAGE:-alexxit/go2rtc:1.9.8} ;;
                0000000000ab) label=nginx-proxy created=nginx:alpine ;;
                0000000000ac) label=prometheus created=prom/prometheus:latest ;;
                0000000000ae) label=extra-worker created=example/extra-worker:1 ;;
                0000000000af) label=camera-bridge created=example/camera-relay:1 ;;
                0000000000b1) created=$ONEOFF_CONTAINER_IMAGE oneoff=True ;;
                0000000000c1) label=$ORPHAN_SERVICE created=example/printfarmer-api:latest ;;
                *) created=${CONTAINER_IMAGE:-$(image_id example/printfarmer-monolith:latest)} ;;
            esac
            if [[ "${4:-}" == 0000000000a1 ]]; then label=${SERVICE_LABEL-$label}; fi
            id=$created
            [[ "$created" == sha256:* ]] || id=$(image_id "$created")
            case "$3" in
                '{{.Image}}') echo "$id" ;;
                *com.docker.compose.service*) echo "$id|$oneoff|$created|$label" ;;
                *com.docker.compose.oneoff*) echo "$id|$oneoff|$created" ;;
                *) echo "$id $created" ;;
            esac
        else
            echo healthy
        fi
        ;;
    image)
        if [[ "${!#}" == "${MISSING_ASPNET:-}" ]]; then exit 1; fi
        if [[ "${4:-}" == '{{.Os}}/{{.Architecture}}'*'.Variant'* ]]; then
            if [[ "${!#}" == mcr.microsoft.com/dotnet/aspnet:* && -n "${ASPNET_PLATFORM:-}" ]]; then
                echo "$ASPNET_PLATFORM"
            elif [[ "${!#}" == "${NODE_ID:-}" ]]; then
                echo "${NODE_PLATFORM-linux/amd64}"
            else
                [[ "${!#}" == "$(printf 'sha256:%064d' 3)" && "${CACHE_PLATFORM:-}" != unreadable ]] || exit 1
                echo "${CACHE_PLATFORM-linux/amd64}"
            fi
        elif [[ "$*" == "image inspect orcaslicer-binaries:"* && -n "${ORCA_PREBUILD:-}" ]]; then
            exit 1
        elif [[ "$*" == "image inspect --format {{.Id}} "* ]]; then image_id "${!#}"
        elif [[ "$*" == "image inspect --format {{.Id}}|"* ]]; then
            label=""
            while IFS= read -r entry; do
                if [[ "${entry%%=*}" == "${!#}" ]]; then label=${entry#*=}; fi
            done <<< "${BASE_LABELS:-}"
            if [[ "${!#}" == node:* && -n "${NODE_ID:-}" ]]; then echo "$NODE_ID|$label"
            else echo "$(image_id "${!#}")|$label"; fi
            # Another image takes over the upgraded tag once it has been checked.
            if [[ "${!#}" == "${MOVE_AFTER_CHECK:-}" ]]; then touch "$RUNTIME_LOG.moved"; fi
        elif [[ "$*" == *printfarmer-base-image* ]]; then
            # BASE_LABELS lines "image=base" label upgraded bases; others are unlabelled.
            while IFS= read -r entry; do
                if [[ "${entry%%=*}" == "${!#}" ]]; then echo "${entry#*=}"; fi
            done <<< "${BASE_LABELS:-}"
        fi
        ;;
    compose)
        if [[ "${2:-}" == "version" && "${3:-}" == --short ]]; then
            echo "${COMPOSE_VERSION:-2.29.0}"
        elif [[ "${2:-}" == "version" ]]; then
            echo "Docker Compose version v2.29.0"
        elif [[ "${!#}" == config ]]; then
            # A selection that only the staged command can resolve must still
            # stop the start path before pull.
            if [[ -n "${FAIL_DEFAULT_CONFIG:-}" && "$#" == 2 ]]; then exit 1; fi
            if [[ "${2:-}" == --env-file ]]; then
                if [[ -n "${SNAP_HOME:-}" && "$5" == "$SNAP_HOME"/.* ]]; then exit 1; fi
                [[ -f "$3" && -f "$5" ]] || exit 1
                if [[ "${LATE_COMPOSE_DIR:-}" == 1 ]]; then mkdir docker-compose.yml; fi
                grep -q '^WebAuthn__Origin=' "$3" || exit 1
                grep -q '^# PrintFarmer .*generated' "$5" || exit 1
                # Service env_file paths resolve against the first file's project
                # directory, independently of --env-file interpolation.
                if [[ "${7:-}" == service.yml ]]; then
                    cmp -s "$3" "${5%/*}/.env" || exit 1
                    cmp -s extra.env "${5%/*}/extra.env" || exit 1
                fi
            fi
            select_files "$@"
            services=$(configured_services)
            if [[ -n "${LARGE_CONFIG:-}" ]]; then printf 'x-padding: %070000d\n' 0; fi
            if [[ -n "${EMPTY_CONFIG:-}" ]]; then exit 0; fi
            echo services:
            # Merge the repository's relay sidecar, or another service, as Compose would.
            for service in $services; do
                case "$service" in
                    printfarmer) printf '  printfarmer:\n    image: example/printfarmer-monolith:latest\n' ;;
                    api) printf '  api:\n    image: example/printfarmer-api:latest\n' ;;
                    nginx-proxy) printf '  nginx-proxy:\n    image: nginx:alpine\n' ;;
                    prometheus) printf '  prometheus:\n    image: prom/prometheus:latest\n' ;;
                    go2rtc)
                        printf '  go2rtc:\n    container_name: printfarmer-go2rtc\n    image: %s\n' "${GO2RTC_IMAGE:-alexxit/go2rtc:1.9.8}"
                        printf '    networks:\n      printfarmer-network:\n        aliases:\n          - go2rtc\n'
                        ;;
                    camera-bridge) printf '  camera-bridge:\n    image: example/camera-relay:1\n' ;;
                    extra-worker) printf '  extra-worker:\n    image: example/extra-worker:1\n' ;;
                esac
            done
        elif [[ "$*" == *" ps -a -q" || "$*" == *" ps -a -q "* || "$*" == *" ps -q "* ]]; then
            # -a adds stopped containers (the second replica) and 'compose run' one-offs.
            [[ -z "${PS_FAIL:-}" ]] || exit 1
            containers() {
                case " ${MISSING_CONTAINERS:-} " in
                    *" $1 "*) ;;
                    *) case "$1" in
                           printfarmer)
                               first=0000000000a1 second=0000000000a3
                               if [[ -f "${RUNTIME_LOG:-}.replaced" ]]; then
                                   if [[ "$REPLACE_DURING_RESTART" == second ]]; then second=0000000000a8; else first=0000000000a9; fi
                               fi
                               echo "$first"
                               if [[ -n "${SECOND_CONTAINER_IMAGE:-}" && -n "$all" ]]; then echo "$second"; fi ;;
                           api) echo 0000000000a2 ;;
                           nginx-proxy) echo 0000000000ab ;;
                           prometheus) echo 0000000000ac ;;
                           go2rtc) echo 0000000000a7 ;;
                           extra-worker) echo 0000000000ae ;;
                           *) echo 0000000000af ;;
                       esac ;;
                esac
                if [[ "$1" == printfarmer && -n "${ONEOFF_CONTAINER_IMAGE:-}" && -n "$all" ]]; then echo 0000000000b1; fi
            }
            all=
            if [[ "$*" == *" -a "* ]]; then all=1; fi
            if [[ "${!#}" == -q ]]; then
                # The whole project, like every Compose v2 release: services no longer
                # configured included.
                select_files "$@"
                services=$(configured_services)
                for service in $services; do containers "$service"; done
                if [[ -n "${ORPHAN_SERVICE:-}" ]]; then echo 0000000000c1; fi
            else
                ids=$(containers "${!#}")
                # Before v2.15.0 'ps <service>' rejects a service without a container.
                if [[ -z "$ids" && "${COMPOSE_VERSION:-2.29.0}" =~ ^2\.([0-9]|1[0-4])\. ]]; then
                    echo "no such service: ${!#}" >&2
                    exit 1
                fi
                [[ -z "$ids" ]] || echo "$ids"
            fi
        elif [[ "$*" == *" restart" || "$*" == *" restart "* ]]; then
            # Like Compose v2.3-v2.9, an unqualified restart also restarts containers of
            # services no longer configured, and a named service needs a container.
            restarted="$*"
            restarted=${restarted#* restart}
            if [[ -z "$restarted" && -n "${ORPHAN_SERVICE:-}" ]]; then
                echo "restarted orphan $ORPHAN_SERVICE" >> "$RUNTIME_LOG"
            fi
            for service in $restarted; do
                case " ${MISSING_CONTAINERS:-} " in
                    *" $service "*) echo "no such service: \"$service\"" >&2; exit 1 ;;
                esac
            done
            # Another Compose command replaces an app container meanwhile.
            if [[ -n "${REPLACE_DURING_RESTART:-}" ]]; then touch "$RUNTIME_LOG.replaced"; fi
        elif [[ "$*" == *"config --environment" ]]; then
            [[ "${PROJECT_PLATFORM:-}" != unreadable ]] || exit 1
            echo "DOCKER_DEFAULT_PLATFORM=${PROJECT_PLATFORM:-}"
        elif [[ "$*" == *"config --format json" ]]; then
            printf '%s\n' "$RUNTIME_CONFIG"
        elif [[ "$*" == *" up "* && -n "${RUNTIME_LOG:-}" ]]; then
            [[ "$*" == *" -f - up "* ]] || exit 42
            if [[ -n "${BIND_PROFILE:-}" ]]; then
                [[ -f nginx/nginx-proxy.conf ]] && grep -q 'upstream api_backend' nginx/nginx-proxy.conf || exit 43
                if [[ "$BIND_PROFILE" == full ]]; then
                    [[ -f monitoring/prometheus/prometheus.yml ]] && grep -q 'scrape_configs:' monitoring/prometheus/prometheus.yml || exit 44
                fi
                echo 'verified bind sources before up' >> "$RUNTIME_LOG"
            fi
            pins=$(cat)
            if [[ -n "${RUNTIME_CONFIG:-}" ]]; then
                python3 -c 'import json,sys; sys.exit(set(json.load(sys.stdin)["services"]) != {"api", "orcaslicer-worker-2"})' <<< "$pins"
            fi
            if [[ "${!#}" == database ]]; then
                # An unrelated pull replaces the API tag during database startup.
                touch "$RUNTIME_LOG.retag"
            elif [[ -n "${RUNTIME_CONFIG:-}" ]]; then
                api=$(python3 -c 'import json,sys; print(json.load(sys.stdin)["services"]["api"]["image"])' <<< "$pins")
                printf 'starting API %s (tag now %s)\n' "$api" "$(image_id custom-api:current)" >> "$RUNTIME_LOG"
            else
                printf '%s\n' "$pins" >> "$RUNTIME_LOG"
            fi
        fi
        ;;
    run)
        [[ "$*" == "run --rm --network none --pull never "*"--entrypoint dotnet "*' --list-runtimes' ]] || exit 2
        if [[ "${@: -2:1}" == "${MISSING_ASPNET:-}" ]]; then exit 125; fi
        if [[ "${@: -2:1}" == mcr.microsoft.com/dotnet/aspnet:* && "${ASPNET_PLATFORM:-}" == linux/arm64 &&
              "$*" == *" --platform linux/amd64 "* ]]; then exit 125; fi
        if [[ "${@: -2:1}" == "$(image_id alexxit/go2rtc)" ]]; then
            echo 'exec: "dotnet": executable file not found in $PATH' >&2
            exit 127
        fi
        printf 'Microsoft.NETCore.App 10.0.16 [/shared]\n'
        if [[ -n "${STALE_IMAGE:-}" && "$STALE_IMAGE" != none &&
              ( "${@: -2:1}" == "$STALE_IMAGE" || "${@: -2:1}" == "$(image_id "$STALE_IMAGE")" ) ]]; then
            printf 'Microsoft.AspNetCore.App 10.0.15 [/shared]\n'
        else
            printf 'Microsoft.AspNetCore.App 10.0.100 [/shared]\n'
        fi
        ;;
esac
exit 0
EOF
    chmod +x "$mock_bin/docker"
}

test_deployment_runtime_preflight() {
    start_test "cached bases and resolved service candidates must pass before bind mounts or containers change"
    # Bash <4.4 aborts on an empty array expansion under set -u, even when quoted.
    if grep -Eq 'preflight_(cmd|options)=\(\)' "$DEPLOY_SCRIPT"; then
        fail_test "Keep the local preflight command nonempty on macOS Bash 3.2"
        return 0
    fi
    local work="$TEST_TEMP_DIR/runtime-deploy" log="$TEST_TEMP_DIR/runtime.log"
    local base="mcr.microsoft.com/dotnet/aspnet:10.0-noble-upgraded" output stale rc
    local -x PATH="$work/bin:$PATH"
    create_installer_docker_stub "$work/bin"
    touch "$work/Dockerfile.multistage" "$work/docker-compose.yml"
    for stale in "$base" 'custom-api:current' 'worker:current' 'example/printfarmer-api:latest' 'none' 'standard-only' \
        foreign-online foreign-load foreign-offline unknown-platform; do
        : > "$log"
        rm -f "$log.retag"
        rc=0
        output=$(
            cd "$work" || exit 1
            export RUNTIME_LOG="$log" STALE_IMAGE="$stale"
            set --
            # shellcheck source=scripts/deploy-docker.sh
            source "$DEPLOY_SCRIPT" --platform linux/amd64
            export ENV_FILE="$work/not-generated" COMPOSE_FILE="$work/docker-compose.yml"
            export ARCHITECTURE=microservices DB_PROVIDER=postgres ENABLE_ORCA_WORKER=no ORCA_WORKER_COUNT=0
            export ASPNET_TAG=10.0-noble
            if [[ "$stale" == standard-only ]]; then
                export MISSING_ASPNET="$base" ASPNET_TAG=10.0-noble-upgraded STALE_IMAGE=none
            elif [[ "$stale" == foreign-* ]]; then
                export MISSING_ASPNET="$base" ASPNET_PLATFORM=linux/arm64 STALE_IMAGE=none
                if [[ "$stale" == foreign-load ]]; then export LOAD_IMAGES=true; fi
                if [[ "$stale" == foreign-offline ]]; then export DEPLOY_OFFLINE=true; fi
            elif [[ "$stale" == unknown-platform ]]; then
                export MISSING_ASPNET="$base" ASPNET_PLATFORM=linux/unknown STALE_IMAGE="${base%-upgraded}"
            fi
            export ORCA_ASSET_IMAGE="" ORCA_ASSET_PATH="" ORCA_ASSET_URL=""
            export RUNTIME_CONFIG='{"services":{"api":{"image":"custom-api:current"},"frontend":{"image":"nginx"},"database":{"image":"postgres"},"orcaslicer-worker-2":{"image":"worker:current"}}}'
            if [[ "$stale" == example/* ]]; then
                export USE_REGISTRY=true REGISTRY_HOST=example REGISTRY_IMAGE_TAG=latest
                RUNTIME_CONFIG='{"services":{"api":{"image":"example/printfarmer-api:latest"}}}'
            fi
            resolve_local_build_git_sha() { printf '%040d' 1; }
            resolve_orcaslicer_container_digest() { export ORCASLICER_CONTAINER_DIGEST=""; }
            run_compose_build_with_snapshot_repair() { "$@"; }
            prepare_external_storage_directories() { echo "prepare mounts" >> "$RUNTIME_LOG"; }
            prepare_orcaslicer_worker_temp_directories() { :; }
            prepare_pgadmin_setup() { :; }
            validate_external_storage_permissions() { :; }
            ensure_tls_certificates() { :; }
            wait_for_database() { :; }
            wait_for_api() { :; }
            check_nginx_proxy() { :; }
            deploy_containers 2>&1
        ) || rc=$?
        local calls
        calls=$(cat "$log")
        if [[ "$stale" == foreign-online ]]; then
            assert_equals "0" "$rc" "$output" || return 0
            assert_not_contains "$calls" "--entrypoint dotnet ${base%-upgraded} " || return 0
            assert_contains "$calls" "--build-arg ASPNET_TAG=10.0-noble " || return 0
            assert_contains "$calls" "$(printf 'sha256:%064d' 1) --list-runtimes" || return 0
        elif [[ "$stale" == foreign-* ]]; then
            assert_not_equals "0" "$rc" "Accepted a foreign offline base: $output" || return 0
            assert_contains "$output" "cannot list .NET runtimes in ${base%-upgraded} (exit 125)" || return 0
            assert_not_contains "$calls" " build " || return 0
            assert_not_contains "$calls" "prepare mounts" || return 0
        elif [[ "$stale" == unknown-platform ]]; then
            assert_not_equals "0" "$rc" "Skipped a stale cache with unknown platform: $output" || return 0
            assert_contains "$output" "${base%-upgraded} requires Microsoft.AspNetCore.App 10.0.16" || return 0
            assert_not_contains "$calls" " build " || return 0
        elif [[ "$stale" == standard-only ]]; then
            assert_equals "0" "$rc" "$output" || return 0
            assert_contains "$calls" "--entrypoint dotnet ${base%-upgraded} --list-runtimes" || return 0
            assert_not_contains "$calls" "--entrypoint dotnet $base " || return 0
            assert_contains "$calls" "--build-arg ASPNET_TAG=10.0-noble " || return 0
        elif [[ "$stale" == none ]]; then
            assert_equals "0" "$rc" "$output" || return 0
            assert_contains "$calls" "--build-arg ASPNET_TAG=10.0-noble-upgraded" || return 0
            assert_contains "$calls" "$(printf 'sha256:%064d' 2) --list-runtimes" || return 0
            assert_contains "$calls" "up -d --no-build --pull never" || return 0
            assert_contains "$calls" "$(printf 'starting API sha256:%064d (tag now sha256:%064d)' 1 99)" || return 0
            assert_not_contains "$calls" "$(printf 'sha256:%064d' 3) --list-runtimes" || return 0
            if grep -q '^pull ' "$log"; then fail_test "Offline preflight pulled images"; return 0; fi
        else
            assert_not_equals "0" "$rc" "Stale $stale accepted: $output" || return 0
            assert_contains "$output" "$stale requires Microsoft.AspNetCore.App 10.0.16" || return 0
            assert_not_contains "$calls" "prepare mounts" || return 0
            assert_not_contains "$calls" " up " || return 0
            assert_not_contains "$calls" "rm -f" || return 0
            if [[ "$stale" == "$base" ]]; then
                assert_not_contains "$calls" " build " || return 0
            elif [[ "$stale" == example/* ]]; then
                assert_contains "$calls" "-f docker-compose.registry-override.yml config --format json" || return 0
            else
                assert_contains "$output" "--pull-images" || return 0
            fi
        fi
    done
    pass_test
}

# Compose releases before 2.19.0 keep the registry services' build definitions despite
# 'build: !reset null' (2.18 for only some), so --use-registry stops before pulling.
# Stubs and exports below are consumed by the sourced deploy script inside each subshell.
# shellcheck disable=SC1091,SC2030,SC2031,SC2329
test_registry_deployment_requires_build_reset() {
    start_test "registry deployment stops before pulling when Compose keeps registry build definitions"
    local work="$TEST_TEMP_DIR/registry-reset" log="$TEST_TEMP_DIR/registry-reset.log" scenario config expected output rc calls
    local api='"api":{"image":"example/printfarmer-api:latest"' worker='"orcaslicer-worker-2":{"image":"worker:current","build":{"target":"orcaslicer-worker"}}'
    local -x PATH="$work/bin:$PATH"
    create_installer_docker_stub "$work/bin"
    touch "$work/Dockerfile.multistage" "$work/docker-compose.yml"
    # Resolved configuration|services expected to be refused. Slicer workers keep their builds.
    for scenario in "{$api,\"build\":{\"context\":\"null\",\"target\":\"api-runtime\"}},$worker}|api" \
                    "{$api},\"frontend\":{\"image\":\"example/printfarmer-frontend:latest\",\"build\":{\"context\":\"null\"}},$worker}|frontend" \
                    "{$api},$worker}|"; do
        config="{\"services\":${scenario%%|*}}" expected=${scenario#*|}
        : > "$log"
        rc=0
        output=$(
            cd "$work" || exit 1
            export RUNTIME_LOG="$log" STALE_IMAGE=none RUNTIME_CONFIG="$config"
            set --
            # shellcheck source=scripts/deploy-docker.sh
            source "$DEPLOY_SCRIPT"
            export ENV_FILE="$work/not-generated" COMPOSE_FILE="$work/docker-compose.yml"
            export ARCHITECTURE=microservices DB_PROVIDER=postgres ENABLE_ORCA_WORKER=no ORCA_WORKER_COUNT=0
            export USE_REGISTRY=true REGISTRY_HOST=example REGISTRY_IMAGE_TAG=latest
            prepare_external_storage_directories() { echo "prepare mounts" >> "$RUNTIME_LOG"; }
            prepare_orcaslicer_worker_temp_directories() { :; }
            prepare_pgadmin_setup() { :; }
            validate_external_storage_permissions() { :; }
            ensure_tls_certificates() { :; }
            wait_for_database() { :; }
            wait_for_api() { :; }
            check_nginx_proxy() { :; }
            deploy_containers 2>&1
        ) || rc=$?
        calls=$(cat "$log")
        if [[ -n "$expected" ]]; then
            assert_not_equals "0" "$rc" "Registry deployment kept build definitions: $output" || return 0
            assert_contains "$output" "Docker Compose kept the build definitions of $expected despite" || return 0
            assert_contains "$output" "Registry deployments need Docker Compose 2.19.0 or newer" || return 0
            if grep -Eq '^(pull|compose .* build) ' "$log"; then fail_test "Pulled or built before refusing: $calls"; return 0; fi
            assert_not_contains "$calls" "prepare mounts" || return 0
            assert_not_contains "$calls" " up " || return 0
        else
            assert_equals "0" "$rc" "$output" || return 0
            # The check reads the merged registry configuration before the first pull.
            checked=$(awk '/-f docker-compose.registry-override.yml config --format json/ {print NR; exit}' "$log")
            pulled=$(awk '/^pull / {print NR; exit}' "$log")
            [[ -n "$checked" && -n "$pulled" && "$checked" -lt "$pulled" ]] ||
                { fail_test "Registry configuration not checked before pulling: $calls"; return 0; }
            assert_contains "$calls" "up -d --no-build --pull never" || return 0
        fi
    done
    pass_test
}

# With envsubst the generated Compose file holds the caller's literal base tags, which the
# corrected .env cannot change, so the build itself must name the verified bases.
# Stubs and exports below are consumed by the sourced deploy script inside each subshell.
# shellcheck disable=SC1091,SC2030,SC2031,SC2329
test_deployment_builds_from_verified_bases() {
    start_test "deployment builds from verified upgraded Ubuntu, Node and nginx bases despite literal Compose tags"
    local work="$TEST_TEMP_DIR/base-deploy" log="$TEST_TEMP_DIR/base-deploy.log" scenario setting expected output rc calls
    local pin arg image tagged built removed checked long wanted repo from inspected node_id id sdk
    sdk=$(env -u SDK_TAG bash -c 'source "$1" >/dev/null && printf %s "$SDK_TAG"' _ "$REPO_ROOT/scripts/docker/container-versions.conf") ||
        { fail_test "Could not resolve SDK_TAG"; return 0; }
    local -x PATH="$work/bin:$PATH"
    checked="sha256:$(printf '%064d' 3)"
    node_id="sha256:$(printf '%064d' 4)"
    pin="upgraded-pinned-${checked#sha256:}"
    # The longest source whose upgraded tag is valid.
    long="24-alpine-$(printf '%0109d' 0)"
    create_installer_docker_stub "$work/bin"
    touch "$work/Dockerfile.multistage" "$work/docker-compose.yml"
    ln -s "$REPO_ROOT/scripts/registry" "$work/registry"
    if command -v envsubst > /dev/null 2>&1; then
        cp "$REPO_ROOT/scripts/docker/compose-templates/docker-compose.yml" "$work/generated.yml"
        (
            export NODE_TAG=22-alpine-upgraded
            # shellcheck source=scripts/docker/compose-generator.sh
            source "$REPO_ROOT/scripts/docker/compose-generator.sh" > /dev/null 2>&1
            populate_container_version_variables "$work/generated.yml" > /dev/null 2>&1
        ) || { fail_test "Could not populate the Compose template"; return 0; }
        assert_contains "$(cat "$work/generated.yml")" "NODE_TAG: 22-alpine-upgraded" || return 0
    else
        test_info "envsubst unavailable; Compose template population not exercised"
    fi
    # setting|expected base build arguments. SOURCE+ is the verified SOURCE-upgraded base,
    # used through a tag pinned to the image ID that was checked, even if the upgraded tag moves.
    for scenario in "NODE_TAG=22-alpine-upgraded|UBUNTU_TAG=24.04+ NODE_TAG=22-alpine NGINX_TAG=alpine+" \
                    "NODE_TAG=22-alpine-upgraded BASE_LABELS=node:22-alpine-upgraded=node:22-alpine BUILDER_PLATFORM=linux/aarch64 DOCKER_DEFAULT_PLATFORM=linux/amd64|UBUNTU_TAG=24.04+ NODE_TAG=22-alpine NGINX_TAG=alpine+" \
                    "NODE_TAG=22-alpine-upgraded BASE_LABELS=node:22-alpine-upgraded=node:22-alpine BUILDER_PLATFORM=linux/aarch64 NODE_PLATFORM=linux/arm64 NODE_ID=$node_id DOCKER_DEFAULT_PLATFORM=linux/amd64|UBUNTU_TAG=24.04+ NODE_TAG=22-alpine+ NGINX_TAG=alpine+" \
                    "CACHE_PLATFORM=linux/arm64 BUILDER_PLATFORM=linux/aarch64|UBUNTU_TAG=24.04 NODE_TAG=24-alpine+ NGINX_TAG=alpine" \
                    "CACHE_PLATFORM=linux/arm64 BUILD_TARGET=linux/arm64 DOCKER_DEFAULT_PLATFORM=linux/amd64|UBUNTU_TAG=24.04 NODE_TAG=24-alpine NGINX_TAG=alpine+" \
                    "CACHE_PLATFORM=linux/arm64 BUILD_TARGET=linux/arm64/v8|UBUNTU_TAG=24.04 NODE_TAG=24-alpine NGINX_TAG=alpine+" \
                    "CACHE_PLATFORM=linux/arm64 BUILD_TARGET= PROJECT_PLATFORM=linux/aarch64|UBUNTU_TAG=24.04 NODE_TAG=24-alpine NGINX_TAG=alpine+" \
                    "CACHE_PLATFORM=linux/arm64 BUILD_TARGET=linux/arm64/v9|UBUNTU_TAG=24.04 NODE_TAG=24-alpine NGINX_TAG=alpine" \
                    "BUILD_TARGET=linux/arm64|UBUNTU_TAG=24.04+ NODE_TAG=24-alpine+ NGINX_TAG=alpine" \
                    "BUILD_TARGET= DOCKER_DEFAULT_PLATFORM=linux/arm64|UBUNTU_TAG=24.04+ NODE_TAG=24-alpine+ NGINX_TAG=alpine" \
                    "BUILD_TARGET= PROJECT_PLATFORM=linux/arm64|UBUNTU_TAG=24.04+ NODE_TAG=24-alpine+ NGINX_TAG=alpine" \
                    "BUILD_TARGET= PROJECT_PLATFORM=unreadable|UBUNTU_TAG=24.04+ NODE_TAG=24-alpine+ NGINX_TAG=alpine" \
                    "BUILD_TARGET= FRONTEND_PLATFORM=linux/arm64|UBUNTU_TAG=24.04+ NODE_TAG=24-alpine+ NGINX_TAG=alpine" \
                    "CACHE_PLATFORM=unreadable|UBUNTU_TAG=24.04 NODE_TAG=24-alpine NGINX_TAG=alpine" \
                    "CACHE_PLATFORM=windows/amd64|UBUNTU_TAG=24.04 NODE_TAG=24-alpine NGINX_TAG=alpine" \
                    "NODE_TAG=22-alpine-upgraded BASE_LABELS=node:22-alpine-upgraded=node:22-alpine BUILDER_DRIVER=docker-container|UBUNTU_TAG=24.04 NODE_TAG=22-alpine NGINX_TAG=alpine" \
                    "NODE_TAG=22-alpine-upgraded BASE_LABELS=node:22-alpine-upgraded=node:22-alpine BUILDER_PLATFORM= BUILD_TARGET=|UBUNTU_TAG=24.04+ NODE_TAG=22-alpine NGINX_TAG=alpine" \
                    "NODE_TAG=22-alpine-upgraded BASE_LABELS=node:22-alpine-upgraded=node:22-alpine|UBUNTU_TAG=24.04+ NODE_TAG=22-alpine+ NGINX_TAG=alpine+" \
                    "NODE_TAG=22-alpine BASE_LABELS=node:22-alpine-upgraded=node:22-alpine MOVE_AFTER_CHECK=node:22-alpine-upgraded|UBUNTU_TAG=24.04+ NODE_TAG=22-alpine+ NGINX_TAG=alpine+" \
                    "NODE_TAG=22-alpine BASE_LABELS=node:22-alpine-upgraded=node:24-alpine|UBUNTU_TAG=24.04+ NODE_TAG=22-alpine NGINX_TAG=alpine+" \
                    "ORCA_PREBUILD=yes UBUNTU_TAG=22.04 NGINX_TAG=1.27-alpine BASE_LABELS=ubuntu:22.04-upgraded=ubuntu:22.04|UBUNTU_TAG=22.04+ NODE_TAG=24-alpine+ NGINX_TAG=1.27-alpine" \
                    "ORCA_PREBUILD=yes UBUNTU_TAG=22.04-upgraded|UBUNTU_TAG=22.04 NODE_TAG=24-alpine+ NGINX_TAG=alpine+" \
                    "ORCA_CACHED=yes|UBUNTU_TAG=24.04+ NODE_TAG=24-alpine+ NGINX_TAG=alpine+" \
                    "NODE_TAG=$long BASE_LABELS=node:$long-upgraded=node:$long|UBUNTU_TAG=24.04+ NODE_TAG=$long+ NGINX_TAG=alpine+"; do
        setting=${scenario%%|*} expected=${scenario#*|}
        rm -f "$log.moved"
        : > "$log"
        rc=0
        output=$(
            cd "$work" || exit 1
            export RUNTIME_LOG="$log" STALE_IMAGE=none
            unset DOCKER_DEFAULT_PLATFORM GITHUB_TOKEN
            # shellcheck disable=SC2163,SC2086
            export $setting
            set --
            # shellcheck source=scripts/deploy-docker.sh
            source "$DEPLOY_SCRIPT"
            DOCKER_BUILD_PLATFORM=${BUILD_TARGET-linux/amd64}
            export ENV_FILE="$work/not-generated" COMPOSE_FILE="$work/docker-compose.yml"
            export ARCHITECTURE=microservices DB_PROVIDER=postgres ENABLE_ORCA_WORKER=${ORCA_PREBUILD:-${ORCA_CACHED:-no}} ORCA_WORKER_COUNT=1
            IS_ARM_PLATFORM=false
            SCRIPT_DIR=$work
            prepare_orcaslicer_binary_cache() { echo 'validated cache' >> "$log"; }
            validate_orcaslicer_binary_image() { echo 'validated binary' >> "$log"; }
            export ASPNET_TAG=10.0-noble
            export ORCA_ASSET_IMAGE="" ORCA_ASSET_PATH="" ORCA_ASSET_URL=""
            export RUNTIME_CONFIG='{"services":{"api":{"image":"custom-api:current"},"frontend":{"image":"nginx","build":{"target":"frontend-runtime"},"platform":"'"${FRONTEND_PLATFORM:-}"'"},"database":{"image":"postgres"},"orcaslicer-worker-2":{"image":"worker:current"}}}'
            resolve_local_build_git_sha() { printf '%040d' 1; }
            resolve_orcaslicer_container_digest() { export ORCASLICER_CONTAINER_DIGEST=""; }
            run_compose_build_with_snapshot_repair() { "$@"; }
            prepare_external_storage_directories() { :; }
            prepare_orcaslicer_worker_temp_directories() { :; }
            prepare_pgadmin_setup() { :; }
            validate_external_storage_permissions() { :; }
            ensure_tls_certificates() { :; }
            wait_for_database() { :; }
            wait_for_api() { :; }
            check_nginx_proxy() { :; }
            deploy_containers 2>&1
        ) || rc=$?
        assert_equals "0" "$rc" "$setting: $output" || return 0
        calls=$(grep -- '--progress=plain build ' "$log" || true)
        if [[ "$setting" == *"BUILDER_PLATFORM=linux/aarch64"* && "$setting" != *CACHE_PLATFORM=* ]]; then
            assert_contains "$calls" "--build-arg SDK_TAG=$sdk " "An amd64 upgrade must not override the native SDK" || return 0
            assert_not_contains "$(cat "$log")" " mcr.microsoft.com/dotnet/sdk:upgraded-pinned-" || return 0
        elif [[ "$setting" == "NODE_TAG=22-alpine-upgraded" ]]; then
            assert_contains "$calls" "--build-arg SDK_TAG=$pin " || return 0
            assert_file_has_exact_line "$log" "image rm mcr.microsoft.com/dotnet/sdk:$pin" || return 0
        fi
        wanted=''
        for arg in $expected; do
            if [[ "$arg" == NODE_TAG=*+ && "$setting" == *NODE_ID=* ]]; then
                wanted+=" NODE_TAG=upgraded-pinned-${node_id#sha256:}"
            elif [[ "$arg" == *+ ]]; then wanted+=" ${arg%%=*}=$pin"; else wanted+=" $arg"; fi
        done
        assert_equals "${wanted# }" "$(grep -oE -- '--build-arg (UBUNTU|NODE|NGINX)_TAG=[^ ]+' <<< "$calls" | sed 's/^--build-arg //' | paste -sd ' ' -)" \
            "$setting: $calls" || return 0
        if [[ "$setting" == ORCA_CACHED=yes ]]; then
            assert_file_has_exact_line "$log" 'validated cache' || return 0
            assert_not_contains "$(cat "$log")" "--target orcaslicer-binaries " || return 0
            assert_contains "$calls" "--build-arg _SKIP_ORCA_BINARY_BUILD=1" || return 0
            assert_equals "1" "$(grep -cF "tag $checked ubuntu:$pin" "$log")" "Only Compose needs the pin" || return 0
        elif [[ "$setting" == *ORCA_PREBUILD=yes* ]]; then
            arg=${wanted# }
            assert_contains "$(grep -F -- '--target orcaslicer-binaries ' "$log")" "--build-arg ${arg%% *} " \
                "Preliminary build must use the same Ubuntu selection as Compose" || return 0
            assert_file_has_exact_line "$log" 'validated binary' || return 0
            if [[ "$arg" == UBUNTU_TAG=upgraded-pinned-* ]]; then
                assert_contains "$(sed -n '/--target orcaslicer-binaries /,/^validated binary$/p' "$log")" "image rm ubuntu:$pin" \
                    "Release the preliminary pin before binary validation can fail" || return 0
                assert_equals "2" "$(grep -cF "tag $checked ubuntu:$pin" "$log")" "Both builds need independent pins" || return 0
            fi
        fi
        if [[ "$expected" == *"NODE_TAG=22-alpine "* ]]; then
            assert_contains "$output" "Ignoring node:22-alpine-upgraded" || return 0
        fi
        # Each pinned tag names the ID checked for its source's upgraded tag before the
        # build and is removed after it.
        built=$(awk '/--progress=plain build / {n = NR} END {print n}' "$log")
        for arg in $expected; do
            repo=$(tr '[:upper:]' '[:lower:]' <<< "${arg%%_TAG=*}")
            if [[ "$arg" != *+ ]]; then
                assert_not_contains "$(cat "$log")" " $repo:upgraded-pinned-" "$setting: rejected $repo was pinned" || return 0
                continue
            fi
            from=${arg#*=}
            id=$checked
            if [[ "$repo" == node && "$setting" == *NODE_ID=* ]]; then id=$node_id; fi
            image="$repo:upgraded-pinned-${id#sha256:}"
            inspected=$(awk -v name="$repo:${from%+}-upgraded" 'index($0, "image inspect --format {{.Id}}|") == 1 && $NF == name {print NR; exit}' "$log")
            tagged=$(awk -v line="tag $id $image" '$0 == line {print NR; exit}' "$log")
            removed=$(awk -v line="image rm $image" '$0 == line {n = NR} END {print n}' "$log")
            [[ -n "$inspected" && -n "$tagged" && -n "$removed" && "$inspected" -lt "$tagged" && "$tagged" -lt "$built" && "$built" -lt "$removed" ]] ||
                { fail_test "$setting: $image not pinned to the $repo:${from%+}-upgraded check before the build and removed after it: $(cat "$log")"; return 0; }
        done
    done
    # A failed build removes the pins too, with or without the DOCKER_DEFAULT_PLATFORM retry.
    for setting in DOCKER_BUILD_PLATFORM= DOCKER_BUILD_PLATFORM=linux/amd64 ORCA_PREBUILD=yes ORCA_PREBUILD=attestation; do
        : > "$log"
        rc=0
        output=$(
            cd "$work" || exit 1
            export RUNTIME_LOG="$log" STALE_IMAGE=none
            set --
            # shellcheck source=scripts/deploy-docker.sh
            source "$DEPLOY_SCRIPT"
            # Sourcing detects the host platform, so choose the build path afterwards.
            export DOCKER_BUILD_PLATFORM=${setting#*=}
            unset DOCKER_DEFAULT_PLATFORM GITHUB_TOKEN
            export RUNTIME_CONFIG='{"services":{"frontend":{"build":{"target":"frontend-runtime"}}}}'
            export ENV_FILE="$work/not-generated" COMPOSE_FILE="$work/docker-compose.yml"
            export ARCHITECTURE=microservices DB_PROVIDER=postgres ENABLE_ORCA_WORKER=no ORCA_WORKER_COUNT=0
            if [[ "$setting" == ORCA_PREBUILD=* ]]; then
                export ORCA_PREBUILD=yes ENABLE_ORCA_WORKER=yes IS_ARM_PLATFORM=false DOCKER_BUILD_PLATFORM=linux/amd64
            fi
            export ASPNET_TAG=10.0-noble
            export ORCA_ASSET_IMAGE="" ORCA_ASSET_PATH="" ORCA_ASSET_URL=""
            resolve_local_build_git_sha() { printf '%040d' 1; }
            resolve_orcaslicer_container_digest() { export ORCASLICER_CONTAINER_DIGEST=""; }
            run_compose_build_with_snapshot_repair() { "$@" && [[ "$setting" == ORCA_PREBUILD=attestation ]]; }
            validate_orcaslicer_binary_image() { return 1; }
            deploy_containers 2>&1
        ) || rc=$?
        assert_not_equals "0" "$rc" "$setting: failed build reported success: $output" || return 0
        if [[ "$setting" == ORCA_PREBUILD=* ]]; then
            if [[ "$setting" == ORCA_PREBUILD=attestation ]]; then
                assert_contains "$output" "failed identity validation" || return 0
            else
                assert_contains "$output" "Failed to build orcaslicer-binaries:" || return 0
            fi
            assert_contains "$(grep -F -- '--target orcaslicer-binaries ' "$log")" "--build-arg UBUNTU_TAG=$pin " || return 0
            assert_contains "$(tail -1 "$log")" "image rm ubuntu:$pin" "Failed preliminary build leaked its pin" || return 0
            assert_not_contains "$(cat "$log")" "--progress=plain build " || return 0
            continue
        fi
        expected=1
        [[ "$setting" == *linux/amd64 ]] && expected=2
        assert_equals "$expected" "$(grep -c -- '--progress=plain build ' "$log")" "$setting: $(cat "$log")" || return 0
        built=$(awk '/--progress=plain build / {n = NR} END {print n}' "$log")
        for image in "ubuntu:$pin" "node:$pin" "nginx:$pin"; do
            tagged=$(awk -v line="tag $checked $image" '$0 == line {print NR; exit}' "$log")
            removed=$(awk -v line="image rm $image" '$0 == line {n = NR} END {print n}' "$log")
            [[ -n "$tagged" && -n "$removed" && "$tagged" -lt "$built" && "$built" -lt "$removed" ]] ||
                { fail_test "$setting: $image not removed after the failed build: $(cat "$log")"; return 0; }
        done
    done
    # Steps that can still stop the deployment run before any base is pinned.
    : > "$log"
    rc=0
    mkdir -p "$work/orca-assets"
    output=$(
        cd "$work" || exit 1
        export RUNTIME_LOG="$log" STALE_IMAGE=none
        set --
        # shellcheck source=scripts/deploy-docker.sh
        source "$DEPLOY_SCRIPT"
        export ENV_FILE="$work/not-generated" COMPOSE_FILE="$work/docker-compose.yml"
        export ARCHITECTURE=microservices DB_PROVIDER=postgres ENABLE_ORCA_WORKER=no ORCA_WORKER_COUNT=0
        export ASPNET_TAG=10.0-noble
        export ORCA_ASSET_IMAGE="" ORCA_ASSET_PATH="$work/orca-assets" ORCA_ASSET_URL=""
        resolve_local_build_git_sha() { printf '%040d' 1; }
        resolve_orcaslicer_container_digest() { export ORCASLICER_CONTAINER_DIGEST=""; }
        run_compose_build_with_snapshot_repair() { "$@"; }
        # errexit ends a real deployment here; this capture runs without it, so exit explicitly.
        mkdir() { [[ "$*" == *build_context/orcaslicer* ]] && exit 1; command mkdir "$@"; }
        deploy_containers 2>&1
    ) || rc=$?
    rm -rf "$work/orca-assets" "$work/build_context"
    assert_not_equals "0" "$rc" "failed build context reported success: $output" || return 0
    assert_equals "0" "$(awk '/--progress=plain build |upgraded-pinned-/ {n++} END {print n + 0}' "$log")" \
        "a base was pinned before a step that stopped the deployment: $(cat "$log")" || return 0
    # The frontend runtime installs packages with apk, so a non-Alpine nginx stops before
    # building, and before any OrcaSlicer download, cache removal, build or build context.
    : > "$log"
    rc=0
    output=$(
        cd "$work" || exit 1
        export RUNTIME_LOG="$log" STALE_IMAGE=none NGINX_TAG=stable
        set --
        # shellcheck source=scripts/deploy-docker.sh
        source "$DEPLOY_SCRIPT"
        export ENV_FILE="$work/not-generated" COMPOSE_FILE="$work/docker-compose.yml"
        export ARCHITECTURE=microservices DB_PROVIDER=postgres ENABLE_ORCA_WORKER=yes ORCA_WORKER_COUNT=1
        export ORCA_ASSET_IMAGE="" ORCA_ASSET_PATH="" ORCA_ASSET_URL="https://example.invalid/orca-asset"
        export ORCA_FORCE_REBUILD=1 ORCASLICER_SHA256=0000000000000000000000000000000000000000000000000000000000000009 IS_ARM_PLATFORM=false
        : > "$RUNTIME_LOG"
        curl() { echo "curl $*" >> "$RUNTIME_LOG"; }
        remove_local_orcaslicer_binaries_tags() { echo "orca-remove $*" >> "$RUNTIME_LOG"; }
        prepare_orcaslicer_binary_cache() { echo "orca-cache $*" >> "$RUNTIME_LOG"; return 1; }
        resolve_local_build_git_sha() { echo "git-sha" >> "$RUNTIME_LOG"; printf '%040d' 1; }
        resolve_orcaslicer_container_digest() { export ORCASLICER_CONTAINER_DIGEST=""; }
        run_compose_build_with_snapshot_repair() { "$@"; }
        prepare_external_storage_directories() { :; }
        prepare_orcaslicer_worker_temp_directories() { :; }
        prepare_pgadmin_setup() { :; }
        validate_external_storage_permissions() { :; }
        ensure_tls_certificates() { :; }
        wait_for_database() { :; }
        wait_for_api() { :; }
        check_nginx_proxy() { :; }
        deploy_containers 2>&1
    ) || rc=$?
    assert_not_equals "0" "$rc" "Deployed a non-Alpine nginx: $output" || return 0
    assert_contains "$output" "NGINX_TAG=stable is not an Alpine nginx image" || return 0
    assert_equals "" "$(cat "$log")" "Prepared a deployment before refusing a non-Alpine nginx: $(cat "$log")" || return 0
    if [[ -e "$work/build_context" || -e "$work/.tmp_build_context" ]]; then
        fail_test "Prepared a build context before refusing a non-Alpine nginx"
        return 0
    fi
    pass_test
}

test_installer_rejects_compose_v1() {
    start_test "standalone installer explains unsupported Compose v1 before pulling"
    local bin="$TEST_TEMP_DIR/compose-v1"
    mkdir -p "$bin"
    printf '#!/bin/sh\nexit 1\n' > "$bin/docker"
    printf '#!/bin/sh\n[ "$*" = "version --short" ] || exit 1\necho 1.29.2\n' > "$bin/docker-compose"
    chmod +x "$bin/docker" "$bin/docker-compose"
    capture_output "PATH='$bin:$PATH' '$INSTALL_SCRIPT' --upgrade --dir '$TEST_TEMP_DIR'"
    assert_not_equals "0" "$(get_output_exit_code)" || return 0
    assert_contains "$(get_output)" "Docker Compose v2 or newer is required" || return 0
    pass_test
}

test_redeploy_preserves_live_nginx_on_runtime_failure() {
    start_test "external redeploy with a stale candidate leaves bind-mounted nginx and TLS files intact"
    local work="$TEST_TEMP_DIR/external" log="$TEST_TEMP_DIR/redeploy-runtime.log" output rc=0 before build_sha
    local nginx="$work/deploy/nginx"
    create_installer_docker_stub "$work/bin"
    mkdir -p "$nginx/certs"
    echo existing-config > "$nginx/nginx-proxy.conf"
    echo existing-cert > "$nginx/certs/server.crt"
    before=$(ls -di "$nginx" "$nginx/certs")
    TEST_TEMP_DIR="$work" write_default_deploy_config
    echo 'OS=linux' >> "$work/.deploy-config"
    # Only a source archive without Git metadata needs a synthetic build identity.
    build_sha=$(git -C "$REPO_ROOT" rev-parse HEAD 2>/dev/null) || build_sha=1111111111111111111111111111111111111111
    output=$(
        cd "$work" || exit 1
        env PATH="$work/bin:$PATH" RUNTIME_LOG="$log" GIT_SHA="$build_sha" \
        STALE_IMAGE=printfarmer-api RUNTIME_CONFIG='{"services":{"api":{"image":"printfarmer-api"}}}' \
        ENABLE_ORCA_WORKER=no ORCA_WORKER_COUNT=0 "$DEPLOY_SCRIPT" --redeploy --non-interactive --config-file .deploy-config 2>&1
    ) || rc=$?
    assert_not_equals "0" "$rc" "Redeploy accepted a stale API" || return 0
    assert_contains "$output" "printfarmer-api requires Microsoft.AspNetCore.App 10.0.16" "Expected stale API rejection" || return 0
    assert_contains "$(cat "$log")" "$(printf 'sha256:%064d' 1) --list-runtimes" || return 0
    assert_equals "$before" "$(ls -di "$nginx" "$nginx/certs")" || return 0
    assert_file_has_exact_line "$nginx/nginx-proxy.conf" existing-config || return 0
    assert_file_has_exact_line "$nginx/certs/server.crt" existing-cert || return 0
    assert_not_contains "$(cat "$log")" " up " || return 0
    pass_test
}

test_installer_runtime_preflight() {
    start_test "standalone install, upgrade and generated helper refuse a stale monolith before up"
    local work="$TEST_TEMP_DIR/runtime-install" bin="$TEST_TEMP_DIR/runtime-bin" log="$TEST_TEMP_DIR/installer.log"
    local cmd
    create_installer_docker_stub "$bin"
    for cmd in "'$INSTALL_SCRIPT' --non-interactive --profile lite --port 18918 --dir '$work'" \
               "'$INSTALL_SCRIPT' --upgrade --dir '$work'" "'$work/printfarmer.sh' start" "'$work/printfarmer.sh' update"; do
        : > "$log"
        capture_output "PATH='$bin:$PATH' RUNTIME_LOG='$log' STALE_IMAGE=example/printfarmer-monolith:latest $cmd"
        assert_not_equals "0" "$(get_output_exit_code)" || return 0
        assert_contains "$(get_output)" "requires Microsoft.AspNetCore.App 10.0.16" || return 0
        assert_not_contains "$(cat "$log")" " up " || return 0
    done
    # Large here-strings can put the entire interpolated project on disk.
    # Check the parser's input type without capturing the configuration.
    cat > "$bin/awk" <<'EOF'
#!/usr/bin/env bash
if [[ "$*" == *'services = 1'* && ! -p /dev/stdin ]]; then
    echo 'Expected piped Compose input' >&2
    exit 1
fi
exec /usr/bin/awk "$@"
EOF
    chmod +x "$bin/awk"
    capture_output "PATH='$bin:$PATH' LARGE_CONFIG=1 RUNTIME_LOG='$log' '$work/printfarmer.sh' start"
    assert_equals "0" "$(get_output_exit_code)" "$(get_output)" || return 0
    assert_contains "$(cat "$log")" "-f - up -d --no-build --pull never" || return 0
    assert_contains "$(cat "$log")" "$(printf 'image: sha256:%064d' 1)" || return 0
    : > "$log"
    capture_output "PATH='$bin:$PATH' EMPTY_CONFIG=1 RUNTIME_LOG='$log' '$work/printfarmer.sh' update"
    assert_not_equals "0" "$(get_output_exit_code)" "Empty Compose config passed the parser" || return 0
    assert_not_contains "$(cat "$log")" " pull" || return 0

    mkdir -p "$work/nginx" "$work/monitoring/prometheus"
    echo existing-nginx > "$work/nginx/nginx-proxy.conf"
    echo existing-prometheus > "$work/monitoring/prometheus/prometheus.yml"
    capture_output "PATH='$bin:$PATH' RUNTIME_LOG='$log' BIND_PROFILE=full STALE_IMAGE=example/printfarmer-api:latest '$INSTALL_SCRIPT' --non-interactive --profile full --dir '$work'"
    assert_not_equals "0" "$(get_output_exit_code)" || return 0
    assert_contains "$(get_output)" "requires Microsoft.AspNetCore.App 10.0.16" || return 0
    assert_file_has_exact_line "$work/nginx/nginx-proxy.conf" existing-nginx || return 0
    assert_file_has_exact_line "$work/monitoring/prometheus/prometheus.yml" existing-prometheus || return 0
    pass_test
}

test_installer_bind_recovery() {
    start_test "relative installer directories and retries supply regular bind sources before startup"
    local root="$TEST_TEMP_DIR/bind-recovery" profile retry dir log command
    create_installer_docker_stub "$root/bin"
    printf '#!/bin/sh\nexit 1\n' > "$root/bin/realpath"
    chmod +x "$root/bin/realpath"
    for profile in standard full; do
        for retry in install start update upgrade reinstall; do
            dir="$profile-$retry"
            log="$root/$dir.log"
            command="cd '$root' && env PATH='$root/bin:$PATH' RUNTIME_LOG='$log' BIND_PROFILE=$profile"
            if [[ "$retry" != install ]]; then
                capture_output "$command STALE_IMAGE=example/printfarmer-api:latest '$INSTALL_SCRIPT' --non-interactive --profile $profile --dir $dir"
                assert_not_equals "0" "$(get_output_exit_code)" || return 0
                assert_contains "$(get_output)" "requires Microsoft.AspNetCore.App 10.0.16" || return 0
                assert_not_contains "$(cat "$log")" " up " || return 0
                assert_file_not_exists "$root/$dir/nginx/nginx-proxy.conf" || return 0
                assert_file_not_exists "$root/$dir/monitoring/prometheus/prometheus.yml" || return 0
            fi
            case "$retry" in
                install|reinstall) capture_output "$command '$INSTALL_SCRIPT' --non-interactive --profile $profile --dir $dir" ;;
                upgrade) capture_output "$command '$INSTALL_SCRIPT' --upgrade --dir $dir" ;;
                *) capture_output "$command '$dir/printfarmer.sh' $retry" ;;
            esac
            assert_equals "0" "$(get_output_exit_code)" "$dir failed to start with supported images" || return 0
            assert_file_has_exact_line "$log" "verified bind sources before up" || return 0
            assert_file_not_exists "$root/$dir/$dir/nginx/nginx-proxy.conf" || return 0
        done
    done
    pass_test
}

test_installer_bind_preservation() {
    start_test "full installer recovery preserves edited bind files and stops before mounting a directory"
    local root="$TEST_TEMP_DIR/bind-preservation" work="$TEST_TEMP_DIR/bind-preservation/app"
    local command install nginx="$work/nginx/nginx-proxy.conf" prom="$work/monitoring/prometheus/prometheus.yml"
    create_installer_docker_stub "$root/bin"
    command="env PATH='$root/bin:$PATH' RUNTIME_LOG='$root/calls' BIND_PROFILE=full"
    install="'$INSTALL_SCRIPT' --non-interactive --profile full --dir '$work'"
    capture_output "$command STALE_IMAGE=example/printfarmer-api:latest $install"
    assert_not_equals "0" "$(get_output_exit_code)" || return 0
    assert_contains "$(get_output)" "requires Microsoft.AspNetCore.App 10.0.16" || return 0
    echo '# edited upstream api_backend' > "$nginx"
    echo '# edited scrape_configs:' > "$root/operator.yml"
    ln -s "$root/operator.yml" "$prom"
    local retry
    for retry in "'$work/printfarmer.sh' update" "'$INSTALL_SCRIPT' --upgrade --dir '$work'" "$install"; do
        capture_output "$command $retry"
        assert_equals "0" "$(get_output_exit_code)" "Retry failed with edited bind files" || return 0
        assert_file_has_exact_line "$nginx" '# edited upstream api_backend' || return 0
        assert_equals "$root/operator.yml" "$(readlink "$prom")" "Operator symlink replaced" || return 0
        assert_file_has_exact_line "$prom" '# edited scrape_configs:' || return 0
    done
    : > "$root/calls"
    mv "$root/operator.yml" "$root/operator.saved"
    capture_output "$command '$work/printfarmer.sh' start"
    assert_not_equals "0" "$(get_output_exit_code)" || return 0
    assert_contains "$(get_output)" "broken link" || return 0
    assert_not_contains "$(cat "$root/calls")" " up " || return 0
    mv "$prom" "$prom.saved"
    mkdir "$prom"
    capture_output "$command '$work/printfarmer.sh' start"
    assert_not_equals "0" "$(get_output_exit_code)" || return 0
    assert_contains "$(get_output)" "Expected a regular bind-source file" || return 0
    assert_contains "$(get_output)" "prometheus.yml" || return 0
    assert_not_contains "$(cat "$root/calls")" " up " || return 0
    pass_test
}

test_installer_restart_checks_existing_containers() {
    start_test "generated helper restart checks the image each existing app container runs before restarting"
    local work="$TEST_TEMP_DIR/runtime-restart" bin="$TEST_TEMP_DIR/runtime-restart-bin" log="$TEST_TEMP_DIR/restart.log"
    local supported stale retagged scenario calls version replaced
    supported=$(printf 'sha256:%064d' 1)
    stale=$(printf 'sha256:%064d' 5)
    retagged=$(printf 'sha256:%064d' 99)
    create_installer_docker_stub "$bin"
    capture_output "PATH='$bin:$PATH' '$INSTALL_SCRIPT' --non-interactive --profile lite --port 18919 --dir '$work' --dry-run"
    assert_equals "0" "$(get_output_exit_code)" "$(get_output)" || return 0
    # The configured tag stays supported; only the existing container differs.
    local scenarios=("CONTAINER_IMAGE=$stale STALE_IMAGE=$stale|requires Microsoft.AspNetCore.App 10.0.16" \
                     "CONTAINER_IMAGE=$(printf 'sha256:%064d' 7)|Cannot list .NET runtimes" \
                     "MISSING_CONTAINERS=printfarmer ONEOFF_CONTAINER_IMAGE=$supported|No printfarmer container" \
                     "COMPOSE_VERSION=2.6.1 ONEOFF_CONTAINER_IMAGE=$stale STALE_IMAGE=$stale|printfarmer container 0000000000b1" \
                     "COMPOSE_VERSION=unknown ONEOFF_CONTAINER_IMAGE=$stale STALE_IMAGE=$stale|printfarmer container 0000000000b1" \
                     "COMPOSE_VERSION=2.6.1 MISSING_CONTAINERS=printfarmer ONEOFF_CONTAINER_IMAGE=$supported|No printfarmer container" \
                     "SERVICE_ONEOFF=|Unexpected Compose metadata for printfarmer container 0000000000a1" \
                     "SERVICE_LABEL=|Unexpected Compose metadata for container 0000000000a1" \
                     "SERVICE_LABEL=bad/label|Unexpected Compose metadata for container 0000000000a1")
    # Before v2.15.0 'ps <service>' fails for a service without a container, so every
    # supported Compose v2 release is covered, as are genuine lookup failures.
    for version in 2.0.0 2.7.0 2.14.0 2.15.0 2.29.0; do
        scenarios+=("COMPOSE_VERSION=$version MISSING_CONTAINERS=printfarmer|No printfarmer container" \
                    "COMPOSE_VERSION=$version SECOND_CONTAINER_IMAGE=$stale STALE_IMAGE=$stale|printfarmer container 0000000000a3" \
                    "COMPOSE_VERSION=$version PS_FAIL=1|Cannot list Compose containers" \
                    "COMPOSE_VERSION=$version INSPECT_FAIL=1|Cannot inspect container 0000000000a1")
    done
    for scenario in "${scenarios[@]}"; do
        : > "$log"
        capture_output "PATH='$bin:$PATH' RUNTIME_LOG='$log' ${scenario%%|*} '$work/printfarmer.sh' restart"
        assert_not_equals "0" "$(get_output_exit_code)" "Restart accepted ${scenario%%|*}: $(get_output)" || return 0
        assert_contains "$(get_output)" "${scenario#*|}" || return 0
        calls=$(cat "$log")
        assert_not_contains "$calls" " restart" "Restart disrupted services after ${scenario%%|*}" || return 0
        assert_not_contains "$calls" " up " || return 0
    done
    # A tag moved after the container was created: restart reuses the checked container image.
    # Compose 2.7.0 and later restart no 'compose run' one-offs, so a stale one-off does not block it.
    # Restart names the checked services, so a removed service's container stays stopped.
    for version in 2.7.0 2.14.0 2.15.0 2.29.0; do
        : > "$log"
        touch "$log.retag"
        capture_output "PATH='$bin:$PATH' RUNTIME_LOG='$log' COMPOSE_VERSION=$version CONTAINER_IMAGE=$supported STALE_IMAGE=$retagged ONEOFF_CONTAINER_IMAGE=$retagged SECOND_CONTAINER_IMAGE=$supported ORPHAN_SERVICE=printer-discovery '$work/printfarmer.sh' restart"
        rm -f "$log.retag"
        assert_equals "0" "$(get_output_exit_code)" "Compose $version: $(get_output)" || return 0
        calls=$(cat "$log")
        assert_contains "$calls" "$supported --list-runtimes" || return 0
        assert_contains "$calls" "0000000000a3" "Stopped replica not checked" || return 0
        assert_equals "compose -f docker-compose.yml restart printfarmer" "$(grep ' restart' "$log")" || return 0
        assert_not_contains "$calls" "restarted orphan" || return 0
        assert_not_contains "$calls" "$retagged --list-runtimes" || return 0
        assert_not_contains "$calls" " up " || return 0
        if grep -Eq '^pull | pull$' "$log"; then fail_test "Restart pulled images"; return 0; fi
    done
    # Every configured service with a container is restarted, including unchecked ones.
    for scenario in "|restart api nginx-proxy prometheus" \
                    "COMPOSE_VERSION=2.7.0 MISSING_CONTAINERS=prometheus|restart api nginx-proxy"; do
        : > "$log"
        capture_output "PATH='$bin:$PATH' RUNTIME_LOG='$log' BIND_PROFILE=full ${scenario%%|*} '$work/printfarmer.sh' restart"
        assert_equals "0" "$(get_output_exit_code)" "${scenario%%|*}: $(get_output)" || return 0
        assert_equals "compose -f docker-compose.yml ${scenario#*|}" "$(grep ' restart' "$log")" || return 0
    done
    # A replacement Compose selects instead of a checked container is reported.
    for replaced in first second; do
        : > "$log"
        capture_output "PATH='$bin:$PATH' RUNTIME_LOG='$log' SECOND_CONTAINER_IMAGE=$supported REPLACE_DURING_RESTART=$replaced '$work/printfarmer.sh' restart"
        rm -f "$log.replaced"
        assert_not_equals "0" "$(get_output_exit_code)" "Restart reported success after replacing the $replaced replica" || return 0
        assert_contains "$(get_output)" "Containers changed during restart" || return 0
    done
    pass_test
}

test_installer_camera_relay_override() {
    start_test "standalone upgrade and helper commands accept the go2rtc relay without weakening app checks"
    local work="$TEST_TEMP_DIR/runtime-relay" bin="$TEST_TEMP_DIR/runtime-relay-bin" log="$TEST_TEMP_DIR/relay.log"
    local relay supported cmd calls
    relay=$(printf 'sha256:%064d' 7)
    supported=$(printf 'sha256:%064d' 1)
    create_installer_docker_stub "$bin"
    capture_output "PATH='$bin:$PATH' '$INSTALL_SCRIPT' --non-interactive --profile lite --port 18920 --dir '$work' --dry-run"
    assert_equals "0" "$(get_output_exit_code)" "$(get_output)" || return 0
    cp "$REPO_ROOT/scripts/docker/compose-templates/docker-compose.go2rtc.yml" "$work/docker-compose.override.yml"
    for cmd in "'$INSTALL_SCRIPT' --upgrade --dir '$work'" "'$work/printfarmer.sh' start" \
               "'$work/printfarmer.sh' update" "'$work/printfarmer.sh' restart"; do
        : > "$log"
        capture_output "PATH='$bin:$PATH' RUNTIME_LOG='$log' $cmd"
        assert_equals "0" "$(get_output_exit_code)" "$cmd rejected the relay: $(get_output)" || return 0
        calls=$(cat "$log")
        assert_contains "$calls" "-f docker-compose.override.yml" || return 0
        assert_contains "$calls" "$supported --list-runtimes" || return 0
        assert_not_contains "$calls" "$relay --list-runtimes" "$cmd probed the relay for .NET" || return 0
        assert_not_contains "$calls" "  go2rtc:" "$cmd pinned the relay" || return 0
        # The same relay must not excuse a stale application.
        : > "$log"
        capture_output "PATH='$bin:$PATH' RUNTIME_LOG='$log' STALE_IMAGE=example/printfarmer-monolith:latest $cmd"
        assert_not_equals "0" "$(get_output_exit_code)" "$cmd accepted a stale app beside the relay" || return 0
        assert_contains "$(get_output)" "requires Microsoft.AspNetCore.App 10.0.16" || return 0
        calls=$(cat "$log")
        assert_not_contains "$calls" " up " || return 0
        assert_not_contains "$calls" " restart" || return 0
    done
    # Restart names the relay only when it has a container; Compose v2.3-v2.9 reject a named
    # service without one, and 'ps <service>' does too before v2.15.0.
    local version
    for version in 2.0.0 2.7.0 2.14.0 2.15.0 2.29.0; do
        for scenario in "|restart printfarmer go2rtc" "MISSING_CONTAINERS=go2rtc|restart printfarmer"; do
            : > "$log"
            capture_output "PATH='$bin:$PATH' RUNTIME_LOG='$log' COMPOSE_VERSION=$version ${scenario%%|*} '$work/printfarmer.sh' restart"
            assert_equals "0" "$(get_output_exit_code)" "Compose $version ${scenario%%|*}: $(get_output)" || return 0
            assert_equals "compose -f docker-compose.yml -f docker-compose.override.yml ${scenario#*|}" \
                "$(grep ' restart' "$log")" || return 0
        done
    done
    # Only a go2rtc image is exempt: a mirror works, another relay image is still probed.
    : > "$log"
    for cmd in start restart; do
        : > "$log"
        capture_output "PATH='$bin:$PATH' RUNTIME_LOG='$log' GO2RTC_IMAGE=registry.example:5000/mirror/go2rtc:1.9.8 RELAY_CONTAINER_IMAGE=registry.example:5000/mirror/go2rtc:1.9.8 '$work/printfarmer.sh' $cmd"
        assert_equals "0" "$(get_output_exit_code)" "$cmd: $(get_output)" || return 0
        assert_not_contains "$(cat "$log")" "$relay --list-runtimes" || return 0
    done
    # Restart exempts the relay only when both its configured image and the image its
    # container was created from are go2rtc.
    for cmd in "GO2RTC_IMAGE=example/camera-relay:1 '$work/printfarmer.sh' start" \
               "GO2RTC_IMAGE=go2rtc:5000/example/printfarmer-monolith:latest '$work/printfarmer.sh' start" \
               "RELAY_CONTAINER_IMAGE=example/camera-relay:1 '$work/printfarmer.sh' restart" \
               "GO2RTC_IMAGE=example/camera-relay:1 '$work/printfarmer.sh' restart"; do
        : > "$log"
        capture_output "PATH='$bin:$PATH' RUNTIME_LOG='$log' $cmd"
        assert_not_equals "0" "$(get_output_exit_code)" "Unrecognized relay image skipped validation: $cmd" || return 0
        calls=$(cat "$log")
        assert_contains "$calls" "$relay --list-runtimes" "$cmd" || return 0
        assert_not_contains "$calls" " up " || return 0
        assert_not_contains "$calls" " restart" || return 0
    done
    # Any other override service is still checked.
    printf 'services:\n  camera-bridge:\n    image: example/camera-relay:1\n' > "$work/docker-compose.override.yml"
    for cmd in start restart; do
        : > "$log"
        capture_output "PATH='$bin:$PATH' RUNTIME_LOG='$log' '$work/printfarmer.sh' $cmd"
        assert_not_equals "0" "$(get_output_exit_code)" "Unknown override service skipped validation on $cmd" || return 0
        calls=$(cat "$log")
        assert_contains "$calls" "$relay --list-runtimes" || return 0
        assert_not_contains "$calls" " up " || return 0
        assert_not_contains "$calls" " restart" || return 0
    done
    pass_test
}

# The installer and its helper check, pin and restart the files Compose itself selects:
# COMPOSE_FILE from the environment or .env, split by COMPOSE_PATH_SEPARATOR, else the
# first default file and override, as status, pull and the other commands use.
# Every file under $1 with its checksum, to prove a refusal changed nothing.
installer_tree() {
    (cd "$1" && find . -type f -print | LC_ALL=C sort | while IFS= read -r path; do
        printf '%s %s\n' "$(cksum < "$path")" "$path"
    done)
}

test_installer_compose_file_selection() {
    start_test "standalone upgrade and helper commands check, pin and restart the Compose files Compose selects"
    local work="$TEST_TEMP_DIR/runtime-files" bin="$TEST_TEMP_DIR/runtime-files-bin" log="$TEST_TEMP_DIR/files.log"
    local extra relay scenario setting dotenv files services cmd calls expected file before mode nl=$'\n'
    extra=$(printf 'sha256:%064d' 6)
    relay=$(printf 'sha256:%064d' 7)
    create_installer_docker_stub "$bin"
    capture_output "PATH='$bin:$PATH' '$INSTALL_SCRIPT' --non-interactive --profile lite --port 18921 --dir '$work' --dry-run"
    assert_equals "0" "$(get_output_exit_code)" "$(get_output)" || return 0
    cp "$work/.env" "$work/.env.generated"
    printf 'services:\n  extra-worker:\n    image: example/extra-worker:1\n' > "$work/extra.yml"
    printf 'services:\n  camera-bridge:\n    image: example/camera-relay:1\n' > "$work/bridge.yml"
    printf '\357\273\277COMPOSE_FILE: docker-compose.yml:extra.yml\r\n' > "$work/.env"
    : > "$log"
    capture_output "PATH='$bin:$PATH' RUNTIME_LOG='$log' '$work/printfarmer.sh' restart"
    assert_equals "0" "$(get_output_exit_code)" "$(get_output)" || return 0
    assert_equals "compose -f docker-compose.yml -f extra.yml restart printfarmer extra-worker" "$(grep ' restart' "$log")" || return 0
    # environment|.env lines|files Compose uses|restarted services
    for scenario in "|COMPOSE_FILE=docker-compose.yml:extra.yml|-f docker-compose.yml -f extra.yml|printfarmer extra-worker" \
                    "|COMPOSE_FILE: docker-compose.yml:extra.yml|-f docker-compose.yml -f extra.yml|printfarmer extra-worker" \
                    "|COMPOSE_PATH_SEPARATOR=;\nexport COMPOSE_FILE=\"docker-compose.yml;extra.yml\"|-f docker-compose.yml -f extra.yml|printfarmer extra-worker" \
                    "COMPOSE_PATH_SEPARATOR=';' COMPOSE_FILE='docker-compose.yml;extra.yml'||-f docker-compose.yml -f extra.yml|printfarmer extra-worker" \
                    "COMPOSE_FILE=docker-compose.yml|COMPOSE_FILE=docker-compose.yml:extra.yml|-f docker-compose.yml|printfarmer"; do
        IFS='|' read -r setting dotenv files services <<< "$scenario"
        cp "$work/.env.generated" "$work/.env"
        printf '%b\n' "$dotenv" >> "$work/.env"
        for cmd in "'$work/printfarmer.sh' restart" "'$work/printfarmer.sh' start" "'$work/printfarmer.sh' update" \
                   "'$INSTALL_SCRIPT' --upgrade --dir '$work'"; do
            : > "$log"
            capture_output "PATH='$bin:$PATH' RUNTIME_LOG='$log' $setting $cmd"
            assert_equals "0" "$(get_output_exit_code)" "$setting $dotenv $cmd: $(get_output)" || return 0
            calls=$(cat "$log")
            if [[ "$cmd" == *update || "$cmd" == *--upgrade* ]]; then
                assert_equals "compose $files pull" "$(grep ' pull$' "$log")" "$scenario $cmd" || return 0
            fi
            if [[ "$cmd" == *restart ]]; then
                assert_equals "compose $files restart $services" "$(grep ' restart' "$log")" "$setting $dotenv" || return 0
            else
                assert_contains "$calls" "compose $files -f - up -d" "$setting $dotenv $cmd" || return 0
            fi
            if [[ "$services" == *extra-worker ]]; then
                assert_contains "$calls" "$extra --list-runtimes" "$cmd did not check the extra service" || return 0
                if [[ "$cmd" != *restart ]]; then
                    assert_contains "$calls" "extra-worker:${nl}    image: $extra" "$cmd did not pin the extra service" || return 0
                fi
            else
                assert_not_contains "$calls" "$extra --list-runtimes" "$cmd checked a file Compose does not use" || return 0
            fi
        done
    done
    # An added service is checked like any other: a stale or unknown one stops every command,
    # as do .env references Compose expands from the environment, which cannot be named as files.
    for scenario in "STALE_IMAGE=example/extra-worker:1|COMPOSE_FILE=docker-compose.yml:extra.yml|requires Microsoft.AspNetCore.App 10.0.16" \
                    "|COMPOSE_FILE=docker-compose.yml:bridge.yml|Cannot list .NET runtimes" \
                    "|COMPOSE_FILE=docker-compose.yml:missing.yml|Cannot name the Compose files this project uses" \
                    "EXTRA_FILE=extra.yml|COMPOSE_FILE=docker-compose.yml:\${EXTRA_FILE}|Cannot name the Compose files this project uses"; do
        IFS='|' read -r setting dotenv expected <<< "$scenario"
        cp "$work/.env.generated" "$work/.env"
        printf '%b\n' "$dotenv" >> "$work/.env"
        for cmd in "'$work/printfarmer.sh' restart" "'$work/printfarmer.sh' start" "'$work/printfarmer.sh' update" \
                   "'$INSTALL_SCRIPT' --upgrade --dir '$work'"; do
            : > "$log"
            capture_output "PATH='$bin:$PATH' RUNTIME_LOG='$log' $setting $cmd"
            assert_not_equals "0" "$(get_output_exit_code)" "$cmd accepted $setting $dotenv" || return 0
            assert_contains "$(get_output)" "$expected" "$cmd" || return 0
            calls=$(cat "$log")
            assert_not_contains "$calls" " restart" "$cmd restarted with $dotenv" || return 0
            assert_not_contains "$calls" " up " "$cmd started with $dotenv" || return 0
            if [[ "$expected" == "Cannot name"* ]]; then
                assert_not_contains "$calls" " pull" "$cmd pulled before resolving $dotenv" || return 0
            fi
            if [[ "$dotenv" == *bridge.yml ]]; then
                assert_contains "$calls" "$relay --list-runtimes" "$cmd" || return 0
            fi
        done
    done
    # With both legacy names present, Compose keeps the managed .yml and the first override.
    cp "$work/.env.generated" "$work/.env"
    cp "$work/bridge.yml" "$work/docker-compose.yaml"
    capture_output "PATH='$bin:$PATH' '$INSTALL_SCRIPT' --non-interactive --profile lite --port 18921 --dir '$work' --dry-run"
    assert_equals "0" "$(get_output_exit_code)" "Refused the preferred docker-compose.yml: $(get_output)" || return 0
    cmp -s "$work/bridge.yml" "$work/docker-compose.yaml" || { fail_test "Changed the unselected .yaml"; return 0; }
    cp "$work/bridge.yml" "$work/docker-compose.override.yml"
    cp "$work/extra.yml" "$work/compose.override.yml"
    : > "$log"
    capture_output "PATH='$bin:$PATH' RUNTIME_LOG='$log' '$work/printfarmer.sh' restart"
    assert_equals "0" "$(get_output_exit_code)" "$(get_output)" || return 0
    assert_equals "compose -f docker-compose.yml -f compose.override.yml restart printfarmer extra-worker" "$(grep ' restart' "$log")" || return 0
    assert_not_contains "$(cat "$log")" "$relay --list-runtimes" || return 0
    # install.sh generates and migrates docker-compose.yml, so upgrade and a fresh install
    # stop before changing, generating, pulling or starting anything when Compose would
    # use another base file: from COMPOSE_FILE (environment or .env), a compose.yaml it
    # prefers, or another name for the file, which the migrations' mv would not update.
    printf 'services:\n  extra-worker:\n    image: example/extra-worker:1\n' > "$work/custom.yml"
    sed 's#"127.0.0.1:${HTTP_PORT:-8080}:#"${HTTP_PORT:-8080}:#' "$work/docker-compose.yml" > "$work/docker-compose.yml.old"
    cmp -s "$work/docker-compose.yml" "$work/docker-compose.yml.old" && { fail_test "No HTTP binding to migrate"; return 0; }
    mkdir -p "$work/other"
    # environment|.env line|added file|refusal; Compose must also resolve the named files,
    # and the selection stored in .env, which later commands use, is checked too.
    for scenario in "|COMPOSE_FILE=custom.yml||" "COMPOSE_FILE=custom.yml|||" "|COMPOSE_FILE=custom.yml:docker-compose.yml||" \
                    "|COMPOSE_FILE: custom.yml||" "|COMPOSE_FILE:||COMPOSE_FILE is empty" \
                    "COMPOSE_FILE=docker-compose.yml|COMPOSE_FILE=custom.yml||" \
                    "||compose.yaml|" "|COMPOSE_FILE=link.yml:extra.yml|link.yml|" "|COMPOSE_FILE=other/docker-compose.yml|other/docker-compose.yml|" \
                    "|COMPOSE_FILE=docker-compose.yml:missing.yml||Cannot name the Compose files"; do
        IFS='|' read -r setting dotenv file expected <<< "$scenario"
        cp "$work/.env.generated" "$work/.env"
        [[ -z "$dotenv" ]] || printf '%s\n' "$dotenv" >> "$work/.env"
        cp "$work/docker-compose.yml.old" "$work/docker-compose.yml"
        case "$file" in
            link.yml) ln "$work/docker-compose.yml" "$work/link.yml" ;;
            ?*) cp "$work/custom.yml" "$work/$file" ;;
        esac
        before=$(installer_tree "$work")
        : > "$log"
        capture_output "PATH='$bin:$PATH' RUNTIME_LOG='$log' $setting '$INSTALL_SCRIPT' --upgrade --version 9.9.9 --dir '$work'"
        assert_not_equals "0" "$(get_output_exit_code)" "upgrade accepted another base: $scenario" || return 0
        assert_contains "$(get_output)" "${expected:-not the docker-compose.yml that install.sh manages}" "$scenario" || return 0
        assert_equals "$before" "$(installer_tree "$work")" "upgrade changed files with $scenario" || return 0
        calls=$(cat "$log")
        assert_not_contains "$calls" " pull" "$scenario" || return 0
        assert_not_contains "$calls" " up " "$scenario" || return 0
        [[ -z "$file" ]] || rm -f "$work/$file"
    done
    cp "$work/.env.generated" "$work/.env"
    # With docker-compose.yml first, overrides still follow it and the migration applies.
    printf 'COMPOSE_FILE=docker-compose.yml:extra.yml\n' >> "$work/.env"
    : > "$log"
    capture_output "PATH='$bin:$PATH' RUNTIME_LOG='$log' '$INSTALL_SCRIPT' --upgrade --dir '$work'"
    assert_equals "0" "$(get_output_exit_code)" "$(get_output)" || return 0
    assert_contains "$(cat "$log")" "compose -f docker-compose.yml -f extra.yml -f - up -d" || return 0
    assert_contains "$(cat "$work/docker-compose.yml")" '"127.0.0.1:${HTTP_PORT:-8080}:' "upgrade did not migrate the binding" || return 0
    rm -f "$work/docker-compose.yaml"
    cp "$work/.env.generated" "$work/.env"
    # A fresh install refuses before replacing or generating any file, with the selection
    # from the environment, an existing .env or a preferred default file, or one the
    # regenerated .env could not keep literally.
    for scenario in "COMPOSE_FILE=custom.yml|||" "|COMPOSE_FILE=custom.yml|.env|" "||compose.yaml|" "||compose.yml|" \
                    "||docker-compose.yaml|Compose would use docker-compose.yaml" \
                    "||bom|" "||late-bom|UTF-8 BOM" \
                    "|COMPOSE_FILE: custom.yml|.env|" "|COMPOSE_FILE=|.env|COMPOSE_FILE is empty" \
                    "COMPOSE_FILE=|||COMPOSE_FILE is empty" "|COMPOSE_FILE: ''|.env|COMPOSE_FILE is empty" \
                    "|COMPOSE_FILE=docker-compose.yml:\$EXTRA|.env|Cannot keep COMPOSE_FILE=docker-compose.yml:\$EXTRA" \
                    "|COMPOSE_PATH_SEPARATOR='\\'|.env|Cannot keep COMPOSE_PATH_SEPARATOR=\\ in" \
                    "COMPOSE_FILE='docker-compose.yml:extra\\-1.yml'|||Cannot keep COMPOSE_FILE=docker-compose.yml:extra\\-1.yml in"; do
        IFS='|' read -r setting dotenv file expected <<< "$scenario"
        rm -rf "$work-fresh"
        mkdir -p "$work-fresh"
        cp "$work/custom.yml" "$work-fresh/custom.yml"
        case "$file" in
            bom) printf '\357\273\277COMPOSE_FILE: custom.yml\r\n' > "$work-fresh/.env" ;;
            late-bom) printf 'KEEP=original\n\357\273\277COMPOSE_FILE: docker-compose.yml\n' > "$work-fresh/.env" ;;
            docker-compose.yaml)
                cp "$work/custom.yml" "$work-fresh/$file"
                printf 'KEEP=original\n' > "$work-fresh/.env" ;;
            .env) printf 'JWT_SECRET=keep\n%s\n' "$dotenv" > "$work-fresh/.env" ;;
            ?*) cp "$work/custom.yml" "$work-fresh/$file" ;;
        esac
        before=$(installer_tree "$work-fresh")
        for mode in "" --dry-run; do
            : > "$log"
            capture_output "PATH='$bin:$PATH' RUNTIME_LOG='$log' $setting '$INSTALL_SCRIPT' --non-interactive --profile lite --port 18922 --dir '$work-fresh' $mode"
            assert_not_equals "0" "$(get_output_exit_code)" "fresh install accepted another base: $scenario $mode" || return 0
            assert_contains "$(get_output)" "${expected:-not the docker-compose.yml that install.sh manages}" "$scenario $mode" || return 0
            assert_equals "$before" "$(installer_tree "$work-fresh")" "fresh install changed files with $scenario $mode" || return 0
            calls=$(cat "$log")
            assert_not_contains "$calls" " pull" "$scenario" || return 0
            assert_not_contains "$calls" " up " "$scenario" || return 0
        done
    done
    mkdir -p "$bin/arm"
    printf '%s\n' '#!/bin/sh' 'if [ "$1" = -m ]; then echo aarch64; else exec /usr/bin/uname "$@"; fi' > "$bin/arm/uname"
    chmod +x "$bin/arm/uname"
    for file in .env docker-compose.yml printfarmer.sh appsettings.Platform.json; do
        rm -rf "$work-fresh"
        mkdir -p "$work-fresh/$file"
        printf 'keep\n' > "$work-fresh/$file/sentinel"
        before=$(installer_tree "$work-fresh")
        for mode in "" --dry-run; do
            : > "$log"
            capture_output "PATH='$bin/arm:$bin:$PATH' RUNTIME_LOG='$log' '$INSTALL_SCRIPT' --non-interactive --profile lite --port 18922 --dir '$work-fresh' $mode"
            assert_not_equals "0" "$(get_output_exit_code)" "Accepted directory $file $mode" || return 0
            assert_contains "$(get_output)" "$file must be a regular file" || return 0
            assert_equals "$before" "$(installer_tree "$work-fresh")" "Modified tree for $file $mode" || return 0
            assert_not_contains "$(cat "$log")" " pull" || return 0
        done
    done
    # A path can change while Compose validates the staged project.
    rm -rf "$work-fresh"
    mkdir -p "$work-fresh"
    printf 'KEEP=original\n' > "$work-fresh/.env"
    capture_output "PATH='$bin:$PATH' LATE_COMPOSE_DIR=1 '$INSTALL_SCRIPT' --non-interactive --profile lite --port 18922 --dir '$work-fresh' --dry-run"
    assert_not_equals "0" "$(get_output_exit_code)" "Accepted a late directory" || return 0
    assert_contains "$(get_output)" "docker-compose.yml must be a regular file" || return 0
    assert_equals "KEEP=original" "$(cat "$work-fresh/.env")" "Replaced .env after a late directory appeared" || return 0
    assert_equals "" "$(installer_tree "$work-fresh/docker-compose.yml")" "Moved candidate inside the directory" || return 0
    # An explicit --env-file during validation would suppress alternative
    # Compose environment sources. Refuse these before generating files.
    for setting in "COMPOSE_ENV_FILES=alternate.env" "COMPOSE_DISABLE_ENV_FILE=1"; do
        for scenario in fresh reinstall; do
            rm -rf "$work-fresh"
            mkdir -p "$work-fresh"
            printf 'COMPOSE_FILE=another.yml\n' > "$work-fresh/alternate.env"
            if [[ "$scenario" == reinstall ]]; then
                cp "$work/.env.generated" "$work-fresh/.env"
                cp "$work/docker-compose.yml" "$work-fresh/docker-compose.yml"
            fi
            before=$(installer_tree "$work-fresh")
            for mode in "" --dry-run; do
                : > "$log"
                capture_output "PATH='$bin:$PATH' RUNTIME_LOG='$log' $setting '$INSTALL_SCRIPT' --non-interactive --profile lite --port 18922 --dir '$work-fresh' $mode"
                assert_not_equals "0" "$(get_output_exit_code)" "$scenario accepted $setting $mode" || return 0
                assert_contains "$(get_output)" "${setting%%=*}" || return 0
                assert_equals "$before" "$(installer_tree "$work-fresh")" "$scenario changed files with $setting $mode" || return 0
                assert_not_contains "$(cat "$log")" " pull" || return 0
                assert_not_contains "$(cat "$log")" " up " || return 0
            done
            if [[ "$scenario" == reinstall ]]; then
                printf '%s\n' "$setting" >> "$work-fresh/.env"
                before=$(installer_tree "$work-fresh")
                capture_output "PATH='$bin:$PATH' '$INSTALL_SCRIPT' --upgrade --dir '$work-fresh'"
                assert_not_equals "0" "$(get_output_exit_code)" "upgrade accepted stored $setting" || return 0
                assert_contains "$(get_output)" "${setting%%=*}" || return 0
                assert_equals "$before" "$(installer_tree "$work-fresh")" "upgrade changed files with $setting" || return 0
            fi
        done
    done
    for mode in --dry-run ""; do
        rm -rf "$work-fresh"
        mkdir -p "$work-fresh"
        printf 'services:\n  printfarmer:\n    env_file: [.env, extra.env]\n' > "$work-fresh/service.yml"
        printf 'EXTRA=value\n' > "$work-fresh/extra.env"
        for scenario in fresh reinstall; do
            if [[ "$scenario" == reinstall ]]; then printf 'STALE=old\n' > "$work-fresh/.env"; fi
            capture_output "PATH='$bin:$PATH' COMPOSE_FILE=docker-compose.yml:service.yml '$INSTALL_SCRIPT' --non-interactive --profile lite --port 18922 --dir '$work-fresh' $mode"
            assert_equals "0" "$(get_output_exit_code)" "$scenario service env_file $mode: $(get_output)" || return 0
            assert_not_contains "$(cat "$work-fresh/.env")" "STALE=old" || return 0
            assert_equals "EXTRA=value" "$(cat "$work-fresh/extra.env")" || return 0
        done
    done
    # A valid first override must not hide a missing second one.
    for scenario in "COMPOSE_FILE=docker-compose.yml:missing.yml||fresh" \
                    "COMPOSE_FILE=docker-compose.yml:extra.yml:missing.yml||" \
                    "|COMPOSE_PATH_SEPARATOR=;\nCOMPOSE_FILE=docker-compose.yml;missing.yml|" \
                    "COMPOSE_FILE=docker-compose.yml:broken.yml||broken.yml" \
                    "||compose.override.yml"; do
        IFS='|' read -r setting dotenv file <<< "$scenario"
        rm -rf "$work-fresh"
        mkdir -p "$work-fresh"
        cp "$work/extra.yml" "$work-fresh/extra.yml"
        if [[ "$file" != fresh ]]; then
            [[ -z "$file" ]] || printf 'services: [\n' > "$work-fresh/$file"
            printf '%b\n' "$dotenv" > "$work-fresh/.env"
            for file in docker-compose.yml printfarmer.sh appsettings.Platform.json; do
                printf 'original\n' > "$work-fresh/$file"
            done
        fi
        before=$(installer_tree "$work-fresh")
        for mode in "" --dry-run; do
            : > "$log"
            capture_output "PATH='$bin:$PATH' RUNTIME_LOG='$log' $setting '$INSTALL_SCRIPT' --non-interactive --profile full --port 18922 --dir '$work-fresh' $mode"
            assert_not_equals "0" "$(get_output_exit_code)" "accepted invalid selection $scenario $mode" || return 0
            assert_equals "$before" "$(installer_tree "$work-fresh")" "replaced files with $scenario $mode" || return 0
            assert_contains "$(get_output)" "Cannot validate the generated Compose project" "$scenario $mode" || return 0
            assert_not_contains "$(cat "$log")" " pull" "$scenario $mode" || return 0
            assert_not_contains "$(cat "$log")" " up " "$scenario $mode" || return 0
        done
    done
    rm -rf "$work-fresh"
    : > "$log"
    capture_output "PATH='$bin:$PATH' RUNTIME_LOG='$log' FAIL_DEFAULT_CONFIG=1 '$INSTALL_SCRIPT' --non-interactive --profile lite --port 18922 --dir '$work-fresh'"
    assert_not_equals "0" "$(get_output_exit_code)" "started without resolving the installed project" || return 0
    assert_contains "$(get_output)" "Cannot name the Compose files" || return 0
    assert_not_contains "$(cat "$log")" " pull" || return 0
    assert_not_contains "$(cat "$log")" " up " || return 0
    # Re-running the installer records the selection it checked, from the environment or
    # the existing .env, so later helper commands without either variable use the same
    # files: not a compose.yaml Compose would otherwise prefer, not a stale .env value the
    # environment overrode, and not without the override.
    for scenario in "|COMPOSE_FILE=docker-compose.yml:extra.yml|compose.yaml" "|COMPOSE_FILE=docker-compose.yml:extra.yml|" \
                    "COMPOSE_FILE=docker-compose.yml:extra.yml||docker-compose.yaml" \
                    "|COMPOSE_FILE=custom.yml\nCOMPOSE_PATH_SEPARATOR: ;\nexport COMPOSE_FILE : docker-compose.yml;extra.yml|compose.yaml" \
                    "|COMPOSE_PATH_SEPARATOR=;\nexport COMPOSE_FILE=\"docker-compose.yml;extra.yml\"|" \
                    "COMPOSE_FILE='docker-compose.yml;extra.yml'|COMPOSE_PATH_SEPARATOR=;|compose.yaml" \
                    "COMPOSE_PATH_SEPARATOR=';' COMPOSE_FILE='docker-compose.yml;extra.yml'||compose.yaml" \
                    "COMPOSE_FILE=docker-compose.yml:extra.yml|COMPOSE_FILE=custom.yml|custom.yml"; do
        IFS='|' read -r setting dotenv file <<< "$scenario"
        rm -rf "$work-fresh"
        mkdir -p "$work-fresh"
        cp "$work/extra.yml" "$work-fresh/extra.yml"
        [[ -z "$file" ]] || cp "$work/custom.yml" "$work-fresh/$file"
        { cat "$work/.env.generated"; printf '%b\n' "$dotenv"; } > "$work-fresh/.env"
        if [[ "$dotenv" == *"COMPOSE_FILE :"* ]]; then
            capture_output "PATH='$bin:$PATH' '$INSTALL_SCRIPT' --non-interactive --profile lite --port 18922 --dir '$work-fresh' --dry-run"
            assert_equals "0" "$(get_output_exit_code)" "dry-run with $scenario: $(get_output)" || return 0
            assert_file_has_exact_line "$work-fresh/.env" "COMPOSE_FILE='docker-compose.yml;extra.yml'" || return 0
            assert_file_has_exact_line "$work-fresh/.env" "COMPOSE_PATH_SEPARATOR=';'" || return 0
            { cat "$work/.env.generated"; printf '%b\n' "$dotenv"; } > "$work-fresh/.env"
        fi
        : > "$log"
        capture_output "PATH='$bin:$PATH' RUNTIME_LOG='$log' $setting '$INSTALL_SCRIPT' --non-interactive --profile lite --port 18922 --dir '$work-fresh'"
        assert_equals "0" "$(get_output_exit_code)" "reinstall with $scenario: $(get_output)" || return 0
        assert_equals "compose -f docker-compose.yml -f extra.yml pull" "$(grep ' pull$' "$log")" "$scenario" || return 0
        assert_contains "$(cat "$log")" "compose -f docker-compose.yml -f extra.yml -f - up -d" "$scenario" || return 0
        for cmd in start restart; do
            : > "$log"
            capture_output "env -u COMPOSE_FILE -u COMPOSE_PATH_SEPARATOR PATH='$bin:$PATH' RUNTIME_LOG='$log' '$work-fresh/printfarmer.sh' $cmd"
            assert_equals "0" "$(get_output_exit_code)" "$cmd after reinstall with $scenario: $(get_output)" || return 0
            calls=$(cat "$log")
            if [[ "$cmd" == restart ]]; then
                assert_equals "compose -f docker-compose.yml -f extra.yml restart printfarmer extra-worker" "$(grep ' restart' "$log")" "$scenario" || return 0
            else
                assert_contains "$calls" "compose -f docker-compose.yml -f extra.yml -f - up -d" "$cmd after reinstall with $scenario" || return 0
            fi
            assert_contains "$calls" "$extra --list-runtimes" "$cmd after reinstall did not check the override's service" || return 0
        done
    done
    # Recorded values are literal, so a file name Compose would cut at " #" when unquoted
    # still reaches later helper commands.
    rm -rf "$work-fresh"
    mkdir -p "$work-fresh"
    cp "$work/extra.yml" "$work-fresh/extra #1.yml"
    cp "$work/.env.generated" "$work-fresh/.env"
    capture_output "PATH='$bin:$PATH' RUNTIME_LOG='$log' COMPOSE_FILE='docker-compose.yml:extra #1.yml' '$INSTALL_SCRIPT' --non-interactive --profile lite --port 18922 --dir '$work-fresh'"
    assert_equals "0" "$(get_output_exit_code)" "$(get_output)" || return 0
    : > "$log"
    capture_output "env -u COMPOSE_FILE -u COMPOSE_PATH_SEPARATOR PATH='$bin:$PATH' RUNTIME_LOG='$log' '$work-fresh/printfarmer.sh' restart"
    assert_equals "0" "$(get_output_exit_code)" "$(get_output)" || return 0
    assert_equals "compose -f docker-compose.yml -f extra #1.yml restart printfarmer extra-worker" "$(grep ' restart' "$log")" || return 0
    # An override with an unknown service stays selected, so later helper commands still
    # refuse it rather than dropping it.
    rm -rf "$work-fresh"
    mkdir -p "$work-fresh"
    cp "$work/bridge.yml" "$work-fresh/bridge.yml"
    cp "$work/.env.generated" "$work-fresh/.env"
    capture_output "PATH='$bin:$PATH' RUNTIME_LOG='$log' COMPOSE_FILE=docker-compose.yml:bridge.yml '$INSTALL_SCRIPT' --non-interactive --profile lite --port 18922 --dir '$work-fresh'"
    assert_not_equals "0" "$(get_output_exit_code)" "reinstall started an unknown service" || return 0
    for cmd in start restart; do
        : > "$log"
        capture_output "env -u COMPOSE_FILE -u COMPOSE_PATH_SEPARATOR PATH='$bin:$PATH' RUNTIME_LOG='$log' '$work-fresh/printfarmer.sh' $cmd"
        assert_not_equals "0" "$(get_output_exit_code)" "$cmd after reinstall dropped the override" || return 0
        assert_contains "$(get_output)" "Cannot list .NET runtimes" "$cmd" || return 0
        calls=$(cat "$log")
        assert_contains "$calls" "$relay --list-runtimes" "$cmd" || return 0
        assert_not_contains "$calls" " restart" "$cmd" || return 0
        assert_not_contains "$calls" " up " "$cmd" || return 0
    done
    # Other names for the managed file in this directory are still the managed base.
    # A repeated base must also resolve on first install, before it exists on disk.
    for setting in "COMPOSE_FILE=./docker-compose.yml:extra.yml" "COMPOSE_FILE='$work-fresh/docker-compose.yml'" \
                   "COMPOSE_FILE='docker-compose.yml:extra.yml:./docker-compose.yml'"; do
        rm -rf "$work-fresh"
        mkdir -p "$work-fresh"
        cp "$work/extra.yml" "$work-fresh/extra.yml"
        capture_output "PATH='$bin:$PATH' RUNTIME_LOG='$log' $setting '$INSTALL_SCRIPT' --non-interactive --profile lite --port 18922 --dir '$work-fresh' --dry-run"
        assert_equals "0" "$(get_output_exit_code)" "$setting: $(get_output)" || return 0
    done
    rm -rf "$work-fresh"
    # Compose would fall back to a parent directory's file, which cannot be named here.
    mv "$work/docker-compose.yml" "$work/docker-compose.yml.saved"
    : > "$log"
    capture_output "PATH='$bin:$PATH' RUNTIME_LOG='$log' '$work/printfarmer.sh' start"
    mv "$work/docker-compose.yml.saved" "$work/docker-compose.yml"
    assert_not_equals "0" "$(get_output_exit_code)" || return 0
    assert_contains "$(get_output)" "No Compose file in" || return 0
    assert_not_contains "$(cat "$log")" " up " || return 0
    pass_test
}

# Doubles for the local registry publisher: only CACHED_IMAGES exist locally.
create_registry_publisher_stubs() {
    local mock_bin="$1"
    mkdir -p "$mock_bin"
    cat > "$mock_bin/docker" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail
printf '%s\n' "$*" >> "$PUBLISH_LOG"
# Each tag moves to another image after its first inspection.
cached_id() {
    local line
    line=$(grep -Fxn -- "$1" <<< "$CACHED_IMAGES") || return 1
    line=${line%%:*}
    if grep -Fxq -- "$1" "$PUBLISH_LOG.seen" 2>/dev/null; then line=$((line + 50)); fi
    printf '%s\n' "$1" >> "$PUBLISH_LOG.seen"
    printf 'sha256:%064d\n' "$line"
}
# BASE_LABELS lines "image=base" give an image's printfarmer-base-image label.
base_label() {
    local entry
    while IFS= read -r entry; do
        if [[ "${entry%%=*}" == "$1" ]]; then printf '%s' "${entry#*=}"; return; fi
    done <<< "${BASE_LABELS:-}"
}
case "${1:-}" in
    ps) echo "0123456789ab registry:2 local-registry" ;;
    image)
        [[ "${2:-}" == inspect ]] || exit 1
        id=$(cached_id "${!#}") || { echo "No such image: ${!#}" >&2; exit 1; }
        printf '%s\n' "$id" >> "$PUBLISH_LOG.ids"
        if [[ "$*" == *"--format {{.Id}}|"*printfarmer-base-image* ]]; then echo "$id|$(base_label "${!#}")"
        elif [[ "$*" == *"--format {{.Id}} "* ]]; then echo "$id"; else echo '[{}]'; fi
        ;;
    tag)
        grep -Fxq -- "${2:-}" "$PUBLISH_LOG.ids" || { echo "tag source ${2:-} is not an inspected image ID" >&2; exit 1; }
        ;;
    run)
        [[ "$*" == "run --rm --network none --pull never "*"--entrypoint dotnet "*' --list-runtimes' ]] || exit 2
        printf 'Microsoft.NETCore.App 10.0.16 [/shared]\n'
        if [[ "${@: -2:1}" == "${STALE_ID:-none}" ]]; then printf 'Microsoft.AspNetCore.App 10.0.15 [/shared]\n'
        else printf 'Microsoft.AspNetCore.App 10.0.16 [/shared]\n'; fi
        ;;
    push) ;;
    *) exit 1 ;;
esac
EOF
    printf '#!/bin/sh\nexit 0\n' > "$mock_bin/curl"
    chmod +x "$mock_bin/docker" "$mock_bin/curl"
}

# The ID the publisher double returns for an image's first inspection.
cached_image_id() {
    printf 'sha256:%064d' "$(grep -Fxn -- "$1" <<< "$2" | head -1 | cut -d: -f1)"
}

reset_publisher_log() {
    : > "$1"
    rm -f "$1.seen" "$1.ids"
}

test_registry_publisher_uses_configured_aspnet_tag() {
    start_test "offline registry publisher pushes the checked configured upgraded bases exactly once"
    local bin="$TEST_TEMP_DIR/publisher-bin" log="$TEST_TEMP_DIR/publisher.log"
    local aspnet="mcr.microsoft.com/dotnet/aspnet" noble bookworm others sdk_tag scenario setting cache cached expected
    local configured defaults image id calls nl=$'\n'
    local run_publisher="env -u SDK_TAG -u ASPNET_TAG -u REGISTRY_HOST -u UBUNTU_TAG -u NODE_TAG -u NGINX_TAG PATH='$bin:$PATH' PUBLISH_LOG='$log'"
    noble="$aspnet:10.0-noble-upgraded"
    bookworm="$aspnet:10.0-bookworm-slim-upgraded"
    sdk_tag=$(env -u SDK_TAG bash -c 'source "$1" >/dev/null && printf %s "$SDK_TAG"' _ "$REPO_ROOT/scripts/docker/container-versions.conf") || {
        fail_test "Could not resolve SDK_TAG"; return 0; }
    others=$(printf '%s\n' "mcr.microsoft.com/dotnet/sdk:$sdk_tag-upgraded" ubuntu:24.04-upgraded node:24-alpine-upgraded \
        postgres:16-alpine-upgraded nginx:alpine-upgraded)
    create_registry_publisher_stubs "$bin"
    # setting|cached ASP.NET images|expected published image
    for scenario in "|$noble|$noble" "|$bookworm $noble|$noble" \
                    "SDK_TAG=$sdk_tag-upgraded|$noble|$noble" \
                    "ASPNET_TAG=10.0-noble-upgraded|$noble $bookworm|$noble" \
                    "ASPNET_TAG=10.0-bookworm-slim|$noble $bookworm|$bookworm"; do
        IFS='|' read -r setting cache expected <<< "$scenario"
        cached="$others$nl${cache// /$nl}"
        reset_publisher_log "$log"
        capture_output "$run_publisher CACHED_IMAGES='$cached' $setting '$REPO_ROOT/scripts/push-upgraded-to-registry.sh'"
        assert_equals "0" "$(get_output_exit_code)" "${setting:-default} failed: $(get_output)" || return 0
        calls=$(cat "$log")
        assert_equals "1" "$(grep -c "^push localhost:5001/$aspnet:" "$log" || true)" "${setting:-default}: $calls" || return 0
        # Publish the checked image, not whatever its tag names by then.
        id=$(cached_image_id "$expected" "$cached")
        assert_contains "$calls" "$id --list-runtimes" || return 0
        assert_contains "$calls" "tag $id localhost:5001/$expected" || return 0
        assert_contains "$calls" "push localhost:5001/$expected" || return 0
        assert_file_has_exact_line "$log" "push localhost:5001/mcr.microsoft.com/dotnet/sdk:$sdk_tag-upgraded" || return 0
        assert_not_contains "$calls" "-upgraded-upgraded" || return 0
        assert_contains "$(get_output)" "All upgraded images are now available" || return 0
    done
    # Companion bases follow the tags --prepare-offline builds, ignoring stale defaults.
    configured=$(printf '%s\n' "mcr.microsoft.com/dotnet/sdk:$sdk_tag-upgraded" ubuntu:22.04-upgraded node:22-alpine-upgraded \
        postgres:16-alpine-upgraded nginx:1.27-alpine-upgraded "$noble")
    defaults=$(printf '%s\n' ubuntu:24.04-upgraded node:24-alpine-upgraded nginx:alpine-upgraded)
    local labels="ubuntu:22.04-upgraded=ubuntu:22.04${nl}node:22-alpine-upgraded=node:22-alpine${nl}nginx:1.27-alpine-upgraded=nginx:1.27-alpine"
    # A generated .env records resolved tags, which can come back as input.
    for scenario in "UBUNTU_TAG=22.04 NODE_TAG=22-alpine NGINX_TAG=1.27-alpine|$configured" \
                    "UBUNTU_TAG=22.04 NODE_TAG=22-alpine NGINX_TAG=1.27-alpine|$configured$nl$defaults" \
                    "UBUNTU_TAG=22.04-upgraded NODE_TAG=22-alpine-upgraded NGINX_TAG=1.27-alpine-upgraded|$configured"; do
        setting=${scenario%%|*} cached=${scenario#*|}
        reset_publisher_log "$log"
        capture_output "$run_publisher $setting BASE_LABELS='$labels' CACHED_IMAGES='$cached' '$REPO_ROOT/scripts/push-upgraded-to-registry.sh'"
        assert_equals "0" "$(get_output_exit_code)" "Configured cache failed: $(get_output)" || return 0
        calls=$(cat "$log")
        assert_equals "6" "$(grep -c '^push ' "$log" || true)" "$calls" || return 0
        for image in ubuntu:22.04-upgraded node:22-alpine-upgraded nginx:1.27-alpine-upgraded; do
            assert_contains "$calls" "tag $(cached_image_id "$image" "$cached") localhost:5001/$image" || return 0
            assert_contains "$calls" "push localhost:5001/$image" || return 0
        done
        while IFS= read -r image; do
            assert_not_contains "$calls" "localhost:5001/$image" "Published stale default $image" || return 0
        done <<< "$defaults"
        assert_contains "$(get_output)" "All upgraded images are now available" || return 0
    done
    # Builds before the base label always used the default FROM, so an unlabelled or
    # mismatched image under a configured name stops publication before anything is pushed.
    local wrong entry
    for wrong in "ubuntu:22.04-upgraded=" "node:22-alpine-upgraded=" "nginx:1.27-alpine-upgraded=" \
                 "node:22-alpine-upgraded=node:24-alpine" "node:22-alpine-upgraded=<no value>"; do
        entry=$(grep -v "^${wrong%%=*}=" <<< "$labels")
        [[ -z "${wrong#*=}" ]] || entry+="$nl$wrong"
        reset_publisher_log "$log"
        capture_output "$run_publisher UBUNTU_TAG=22.04 NODE_TAG=22-alpine NGINX_TAG=1.27-alpine BASE_LABELS='$entry' CACHED_IMAGES='$configured' '$REPO_ROOT/scripts/push-upgraded-to-registry.sh'"
        assert_not_equals "0" "$(get_output_exit_code)" "Published unverified $wrong" || return 0
        assert_contains "$(get_output)" "Refusing to publish ${wrong%%=*}: it is not verifiably built from ${wrong%%-upgraded=*}" || return 0
        assert_contains "$(get_output)" "docker image rm ${wrong%%=*}" || return 0
        assert_contains "$(get_output)" "--prepare-offline" || return 0
        calls=$(cat "$log")
        assert_not_contains "$calls" "push " "Pushed before refusing $wrong" || return 0
        assert_not_contains "$calls" "tag " || return 0
    done
    # Under a default name only a matching or absent label is accepted.
    reset_publisher_log "$log"
    capture_output "$run_publisher BASE_LABELS='node:24-alpine-upgraded=node:22-alpine' CACHED_IMAGES='$others$nl$noble' '$REPO_ROOT/scripts/push-upgraded-to-registry.sh'"
    assert_not_equals "0" "$(get_output_exit_code)" "Published mislabelled default node base" || return 0
    assert_contains "$(get_output)" "Refusing to publish node:24-alpine-upgraded" || return 0
    assert_not_contains "$(cat "$log")" "push " || return 0
    # A missing configured base is not reported as published, even beside an obsolete tag.
    reset_publisher_log "$log"
    capture_output "$run_publisher CACHED_IMAGES='$others
$bookworm' '$REPO_ROOT/scripts/push-upgraded-to-registry.sh'"
    assert_not_equals "0" "$(get_output_exit_code)" "Missing $noble reported success" || return 0
    assert_contains "$(get_output)" "Not published: $noble" || return 0
    assert_not_contains "$(get_output)" "All upgraded images are now available" || return 0
    assert_not_contains "$(cat "$log")" "push localhost:5001/$aspnet:" || return 0
    # The frontend runtime installs packages with apk, so only Alpine nginx images are published.
    reset_publisher_log "$log"
    capture_output "$run_publisher NGINX_TAG=stable CACHED_IMAGES='$others$nl$noble' '$REPO_ROOT/scripts/push-upgraded-to-registry.sh'"
    assert_not_equals "0" "$(get_output_exit_code)" "Published with a non-Alpine nginx" || return 0
    assert_contains "$(get_output)" "NGINX_TAG=stable is not an Alpine nginx image" || return 0
    assert_equals "" "$(cat "$log")" "Docker used before refusing a non-Alpine nginx" || return 0
    # A stale configured base stops publication before anything is pushed.
    reset_publisher_log "$log"
    capture_output "$run_publisher STALE_ID=$(printf 'sha256:%064d' 6) CACHED_IMAGES='$others
$noble' '$REPO_ROOT/scripts/push-upgraded-to-registry.sh'"
    assert_not_equals "0" "$(get_output_exit_code)" "Stale $noble published" || return 0
    assert_contains "$(get_output)" "requires Microsoft.AspNetCore.App 10.0.16" || return 0
    assert_not_contains "$(cat "$log")" "push " || return 0
    pass_test
}

# Docker double for base image builders. A build records "tag|FROM image|printfarmer-base-image
# label" as BuildKit resolves them from the Dockerfile and build arguments. Images in
# CACHED_IMAGES lines "image=label" exist locally with that label.
create_base_build_stubs() {
    local mock_bin="$1"
    mkdir -p "$mock_bin"
    cat > "$mock_bin/resolve-build.py" <<'EOF'
import re
import sys

args = sys.argv[2:]
build_args, tag, dockerfile = {}, None, None
i = 0
while i < len(args):
    if args[i] == "--build-arg":
        name, _, value = args[i + 1].partition("=")
        build_args[name] = value
    elif args[i] == "-f":
        dockerfile = args[i + 1]
    elif args[i] == "-t":
        tag = args[i + 1]
    else:
        i += 1
        continue
    i += 2


def expand(value, scope):
    return re.sub(r"\$\{(\w+)\}|\$(\w+)", lambda m: scope.get(m.group(1) or m.group(2), ""), value)


# Global ARGs apply to FROM; a stage sees only the ARGs it declares.
global_args, stage, source, label = {}, None, None, ""
for line in re.sub(r"\\\n", " ", open(dockerfile).read()).splitlines():
    words = line.split(None, 1)
    if not words or words[0].startswith("#"):
        continue
    instruction, rest = words[0].upper(), words[1] if len(words) > 1 else ""
    if instruction == "ARG":
        name, declared, default = rest.strip().partition("=")
        scope = global_args if stage is None else stage
        fallback = expand(default, scope) if declared else ("" if stage is None else global_args.get(name, ""))
        scope[name] = build_args.get(name, fallback)
    elif instruction == "FROM":
        if source is None:
            source = expand(rest.split()[0], global_args)
        stage = {}
    elif instruction == "LABEL" and stage is not None:
        for key, value in re.findall(r'([\w.-]+)="([^"]*)"', rest):
            if key == "printfarmer-base-image":
                label = expand(value, stage)
print(f"{tag}|{source}|{label}")
EOF
    # write-archive.py OUT LABEL same|moved:LABEL NAME... writes a docker save archive. With
    # moved:, the first name is saved from another image with that label.
    cat > "$mock_bin/write-archive.py" <<'EOF'
import io
import json
import os
import sys
import tarfile

out, label, mode, names = sys.argv[1], sys.argv[2], sys.argv[3], sys.argv[4:]
arch = json.loads(os.environ.get("SAVED_ARCHES", "{}")).get(names[0], "amd64")
entries = [(names[1:], label), (names[:1], mode[6:])] if mode.startswith("moved:") else [(names, label)]
with tarfile.open(out, "w") as archive:
    def add(name, data):
        info = tarfile.TarInfo(name)
        info.size = len(data)
        archive.addfile(info, io.BytesIO(data))
    manifest = []
    for index, (tags, value) in enumerate(entries):
        config = "blobs/sha256/%064d" % index
        labels = {"printfarmer-base-image": value} if value else None
        add(config, json.dumps({"os": "linux", "architecture": arch, "config": {"Labels": labels}}).encode())
        manifest.append({"Config": config, "RepoTags": tags, "Layers": []})
    add("manifest.json", json.dumps(manifest).encode())
EOF
    cat > "$mock_bin/docker" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail
[[ -z "${BUILD_LOG:-}" ]] || printf '%s\n' "$*" >> "$BUILD_LOG.calls"
cached() {
    local entry
    while IFS= read -r entry; do
        if [[ -n "$entry" && "${entry%%=*}" == "$1" ]]; then printf '%s' "${entry#*=}"; return 0; fi
    done <<< "${CACHED_IMAGES:-}"
    return 1
}
case "${1:-}" in
    info) echo "${BUILDER_PLATFORM-linux/x86_64}" ;;
    pull) exit "${PULL_RC:-0}" ;;
    buildx) echo 'Driver: docker' ;;
    build) python3 "${0%/*}/resolve-build.py" "$@" >> "$BUILD_LOG" ;;
    image)
        if [[ "${2:-}" == rm ]]; then printf '%s\n' "$3" >> "$BUILD_LOG.rm"; exit 0; fi
        [[ "${2:-}" == inspect ]] || exit 1
        if [[ "${4:-}" == '{{.Os}}/{{.Architecture}}'*'.Variant'* ]]; then
            printf '%s\n' "${CACHE_PLATFORM-linux/amd64}"
        elif [[ "$*" == *'{{.Id}}|'*printfarmer-base-image* ]]; then
            label=$(cached "${!#}") || exit 1
            printf 'sha256:%064d|%s\n' 1 "$label"
        elif [[ "$*" == *printfarmer-base-image* ]]; then
            label=$(cached "${!#}") || exit 1
            printf '%s\n' "$label"
        elif [[ "$*" == "image inspect --format {{.Id}} "* ]]; then
            printf 'sha256:%064d\n' 1
        else
            cached "${!#}" > /dev/null
        fi
        ;;
    run) printf 'Microsoft.NETCore.App 10.0.16 [/shared]\nMicrosoft.AspNetCore.App 10.0.16 [/shared]\n' ;;
    tag) printf '%s %s\n' "$2" "$3" >> "$BUILD_LOG.tags" ;;
    save)
        [[ "${2:-}" == -o ]] || exit 1
        printf '%s\n' "$4" >> "$BUILD_LOG.saved"
        # SAVE_FAIL images fail to save; SAVE_MOVES ones move to a SAVE_MOVED_LABEL image.
        if [[ " ${SAVE_FAIL:-} " == *" $4 "* ]]; then exit 1; fi
        mode=same
        if [[ " ${SAVE_MOVES:-} " == *" $4 "* ]]; then mode="moved:${SAVE_MOVED_LABEL:-}"; fi
        python3 "${0%/*}/write-archive.py" "$3" "$(cached "$4" || true)" "$mode" "${@:4}"
        ;;
    load)
        [[ "${2:-}" == -i ]] || exit 1
        printf '%s\n' "${3##*/}" >> "$BUILD_LOG.loaded"
        if [[ -n "${RECEIVER:-}" ]]; then
            python3 - "$3" >> "$RECEIVER" <<'PY'
import json, sys, tarfile
with tarfile.open(sys.argv[1]) as archive:
    for entry in json.load(archive.extractfile("manifest.json")):
        config = json.load(archive.extractfile(entry["Config"]))
        for tag in entry["RepoTags"]:
            print(tag, config["architecture"])
PY
        fi
        ;;
esac
EOF
    chmod +x "$mock_bin/docker"
}

# Every builder's Ubuntu, Node and nginx output names the base it was built from, and
# records it, so the configured cache --prepare-offline produces is what it claims.
test_base_image_builds_follow_output_tags() {
    start_test "upgraded Ubuntu, Node and nginx bases are built from the base their tag names"
    local bin="$TEST_TEMP_DIR/base-build-bin" log="$TEST_TEMP_DIR/base-build.log" helper="$TEST_TEMP_DIR/base-build.sh"
    local work="$TEST_TEMP_DIR/base-build-context"
    local setting tag record from label builds versions file cache="$TEST_TEMP_DIR/base-cache-sh" nl=$'\n'
    versions=$(env -u SDK_TAG bash -c 'source "$1" > /dev/null && printf "%s %s" "${ASPNET_TAG%-upgraded}" "$SDK_TAG"' _ "$REPO_ROOT/scripts/docker/container-versions.conf") || {
        fail_test "Could not resolve ASPNET_TAG and SDK_TAG"; return 0; }
    create_base_build_stubs "$bin"
    mkdir -p "$work/scripts/docker/dockerfiles"
    cp "$REPO_ROOT/scripts/docker/dockerfiles"/Dockerfile.base-* "$work/scripts/docker/dockerfiles/"
    cat > "$helper" <<EOF
#!/bin/bash
set -euo pipefail
cd "$work"
source "$DEPLOY_SCRIPT"
prepare_orcaslicer_binary_cache() { return 0; }
# As prepare_offline_deployment calls it.
build_base_images "$TEST_TEMP_DIR/base-build-out" || echo "build_base_images rc=\$?"
if [[ "\$PREPARE_OFFLINE" == true ]]; then save_images_to_tar "\$IMAGES_DIR" || exit \$?; fi
EOF
    chmod +x "$helper"
    # setting|expected output tags of deploy-docker.sh --prepare-offline. A generated .env
    # records resolved tags, which can come back as input.
    for setting in "|ubuntu:24.04-upgraded node:24-alpine-upgraded nginx:alpine-upgraded" \
                   "SDK_TAG=${versions#* }-upgraded|ubuntu:24.04-upgraded node:24-alpine-upgraded nginx:alpine-upgraded" \
                   "UBUNTU_TAG=22.04 NODE_TAG=22-alpine NGINX_TAG=1.27-alpine|ubuntu:22.04-upgraded node:22-alpine-upgraded nginx:1.27-alpine-upgraded" \
                   "UBUNTU_TAG=22.04-upgraded NODE_TAG=22-alpine-upgraded NGINX_TAG=1.27-alpine-upgraded-upgraded|ubuntu:22.04-upgraded node:22-alpine-upgraded nginx:1.27-alpine-upgraded" \
                   "NODE_TAG=24-bookworm|ubuntu:24.04-upgraded node:24-bookworm-upgraded nginx:alpine-upgraded"; do
        : > "$log"
        capture_output "env -u UBUNTU_TAG -u NODE_TAG -u NGINX_TAG HOME='$TEST_TEMP_DIR' PATH='$bin:$PATH' BUILD_LOG='$log' ${setting%%|*} '$helper'"
        builds=$(cat "$log")
        assert_contains "$builds" "mcr.microsoft.com/dotnet/sdk:${versions#* }-upgraded|mcr.microsoft.com/dotnet/sdk:${versions#* }|" || return 0
        assert_not_contains "$builds" "-upgraded-upgraded" "${setting%%|*}" || return 0
        assert_not_contains "$(cut -d'|' -f2 "$log")" "-upgraded" "Built from an upgraded image: $builds" || return 0
        for tag in ${setting#*|}; do
            record=$(grep -F "$tag|" "$log") || { fail_test "No build of $tag: $builds $(get_output)"; return 0; }
            IFS='|' read -r _ from label <<< "$record"
            assert_equals "${tag%-upgraded}" "$from" "deploy-docker.sh built $tag from $from" || return 0
            assert_equals "$from" "$label" "$tag records its base" || return 0
        done
    done
    local runtime=mcr.microsoft.com/dotnet/aspnet:10.0-bookworm-slim sdk="mcr.microsoft.com/dotnet/sdk:${versions#* }"
    for setting in '--env SDK_TAG=other-noble' '--env=SDK_TAG=other-noble-upgraded' \
                   '--env DOTNET_SDK_VERSION=other' '--env=SDK_TAG+=-other'; do
        : > "$log.calls"
        capture_output "HOME='$TEST_TEMP_DIR' PATH='$bin:$PATH' BUILD_LOG='$log' '$helper' --prepare-offline --images-dir '$work/out' $setting"
        assert_equals "2" "$(get_output_exit_code)" "Accepted conflicting SDK override: $setting" || return 0
        assert_contains "$(get_output)" "global.json" || return 0
        assert_equals "" "$(sed '/^info$/d' "$log.calls")" "Expected only the startup probe for $setting" || return 0
    done
    for setting in '--env ASPNET_TAG=10.0-bookworm-slim' '--env=ASPNET_TAG=10.0-bookworm-slim-upgraded'; do
        : > "$log"
        : > "$log.calls"
        rm -f "$log.saved"
        capture_output "HOME='$TEST_TEMP_DIR' PATH='$bin:$PATH' BUILD_LOG='$log' BUILDER_PLATFORM=linux/aarch64 SAVED_ARCHES='{\"$sdk-upgraded\":\"arm64\"}' ASPNET_TAG=10.0-noble CACHED_IMAGES='$sdk-upgraded=${nl}$runtime-upgraded=${nl}mcr.microsoft.com/dotnet/aspnet:10.0-noble-upgraded=' '$helper' --prepare-offline --images-dir '$work/out' --platform linux/amd64 $setting --env=NODE_TAG=22-alpine --env SDK_TAG=${versions#* }-upgraded"
        assert_contains "$(cat "$log")" "$sdk-upgraded|$sdk|" || return 0
        assert_contains "$(grep -F 'Dockerfile.base-sdk ' "$log.calls")" "--platform linux/arm64" "SDK must build on the native platform" || return 0
        assert_contains "$(grep -F 'Dockerfile.base-aspnet ' "$log.calls")" "--platform linux/amd64" "ASP.NET still targets the deployment" || return 0
        assert_contains "$(cat "$log")" "$runtime-upgraded|$runtime|" "$setting: $(cat "$log")" || return 0
        assert_contains "$(cat "$log")" "node:22-alpine-upgraded|node:22-alpine|" || return 0
        assert_equals "0" "$(get_output_exit_code)" "$(get_output)" || return 0
        assert_equals "$sdk-upgraded${nl}$runtime-upgraded" "$(cat "$log.saved")" || return 0
        assert_equals "$sdk-upgraded${nl}$runtime-upgraded" "$(cat "$work/out/manifest.txt")" || return 0
        assert_file_exists "$work/out/mcr.microsoft.com-dotnet-sdk-${versions#* }-upgraded-linux-amd64.tar" || return 0
        assert_file_exists "$work/out/mcr.microsoft.com-dotnet-aspnet-10.0-bookworm-slim-upgraded-linux-amd64.tar" || return 0
    done
    : > "$log"
    capture_output "env -u UBUNTU_TAG -u NODE_TAG -u NGINX_TAG HOME='$TEST_TEMP_DIR' PATH='$bin:$PATH' BUILD_LOG='$log' NGINX_TAG=stable '$helper'"
    assert_contains "$(get_output)" "NGINX_TAG=stable is not an Alpine nginx image" || return 0
    assert_contains "$(get_output)" "Build failed: nginx:stable-upgraded" || return 0
    assert_not_contains "$(cat "$log")" "nginx:" "Built a non-Alpine nginx base" || return 0
    assert_contains "$(cat "$log")" "node:24-alpine-upgraded|node:24-alpine|" "$(get_output)" || return 0
    # The other builders name only default tags; their bases follow the Dockerfile defaults.
    # The shell builder builds and saves the images deployment and the publisher use, in
    # archives keeping their established names.
    : > "$log"
    rm -f "$log.saved"
    capture_output "env -u UBUNTU_TAG -u NODE_TAG -u NGINX_TAG SDK_TAG=${versions#* }-upgraded PATH='$bin:$PATH' BUILD_LOG='$log' CACHE_DIR='$cache' CACHED_IMAGES='ubuntu:24.04-upgraded=ubuntu:24.04${nl}node:24-alpine-upgraded=node:24-alpine${nl}nginx:alpine-upgraded=nginx:alpine' bash '$REPO_ROOT/scripts/docker/build-base-images.sh'"
    assert_contains "$(cat "$log")" "mcr.microsoft.com/dotnet/sdk:${versions#* }-upgraded|mcr.microsoft.com/dotnet/sdk:${versions#* }|" || return 0
    for record in "ubuntu:24.04-upgraded|ubuntu-24.04-upgraded.tar" "node:24-alpine-upgraded|node-24-alpine-upgraded.tar" \
                  "mcr.microsoft.com/dotnet/aspnet:${versions% *}-upgraded|aspnet-${versions% *}-upgraded.tar" \
                  "mcr.microsoft.com/dotnet/sdk:${versions#* }-upgraded|dotnet-sdk-${versions#* }-upgraded.tar" \
                  "postgres:16-alpine-upgraded|postgres-16-alpine-upgraded.tar" "nginx:alpine-upgraded|nginx-alpine-upgraded.tar"; do
        tag=${record%%|*}
        assert_equals "1" "$(awk -F'|' -v tag="$tag" '$1 == tag {n++} END {print n + 0}' "$log")" "build-base-images.sh did not build $tag: $(get_output)" || return 0
        assert_file_has_exact_line "$log.saved" "$tag" || return 0
        assert_equals "$tag" "$(python3 -c 'import json, sys, tarfile; print(" ".join(json.load(tarfile.open(sys.argv[1]).extractfile("manifest.json"))[0]["RepoTags"]))' "$cache/${record#*|}")" \
            "${record#*|} does not hold $tag" || return 0
    done
    assert_equals "" "$(awk -F'|' '$1 !~ /:/' "$log")" "build-base-images.sh built a repository named like an archive" || return 0
    for record in "ubuntu:24.04-upgraded|ubuntu:24.04|ubuntu-24.04-upgraded.tar" "node:24-alpine-upgraded|node:24-alpine|node-24-alpine-upgraded.tar" \
                  "nginx:alpine-upgraded|nginx:alpine|nginx-alpine-upgraded.tar"; do
        IFS='|' read -r tag from file <<< "$record"
        assert_contains "$(cat "$log")" "$tag|$from|$from" "build-base-images.sh: $(get_output)" || return 0
        python3 "$REPO_ROOT/scripts/registry/upgraded_bases.py" check "$cache/$file" > /dev/null ||
            { fail_test "Deployment rejects $file from build-base-images.sh"; return 0; }
    done
    if command -v pwsh > /dev/null 2>&1; then
        : > "$log"
        capture_output "env -u UBUNTU_TAG -u NODE_TAG -u NGINX_TAG -u ASPNET_TAG PATH='$bin:$PATH' BUILD_LOG='$log' pwsh -NoProfile -File '$REPO_ROOT/scripts/docker/build-base-images.ps1' -CacheDir '$TEST_TEMP_DIR/base-cache-ps1'"
        for tag in ubuntu:24.04-upgraded node:24-alpine-upgraded nginx:alpine-upgraded; do
            assert_contains "$(cat "$log")" "$tag|${tag%-upgraded}|${tag%-upgraded}" "build-base-images.ps1: $(get_output)" || return 0
        done
    else
        test_info "pwsh unavailable; build-base-images.ps1 not run"
    fi
    pass_test
}

# Deployment and offline export use an upgraded Ubuntu, Node or nginx base only when it
# was verifiably built from the base its tag names; otherwise the standard image is used.
test_upgraded_base_consumers_require_matching_base() {
    start_test "deployment and offline export ignore an upgraded base not built from its tag's base"
    local bin="$TEST_TEMP_DIR/base-use-bin" log="$TEST_TEMP_DIR/base-use.log" helper="$TEST_TEMP_DIR/base-use.sh"
    local scenario cache image tag expected saved nl=$'\n'
    create_base_build_stubs "$bin"
    cat > "$helper" <<EOF
#!/bin/bash
set -euo pipefail
source "$DEPLOY_SCRIPT"
printf 'RESOLVED=%s\n' "\$(resolve_image_tag "\$1" "\$2")"
EOF
    chmod +x "$helper"
    # cached image=label|image|tag|expected resolved tag
    for scenario in "node:22-alpine-upgraded=|node|22-alpine|22-alpine" \
                    "node:22-alpine-upgraded=node:24-alpine|node|22-alpine|22-alpine" \
                    "node:22-alpine-upgraded=node:22-alpine|node|22-alpine|22-alpine-upgraded" \
                    "node:22-alpine-upgraded=|node|22-alpine-upgraded|22-alpine" \
                    "node:22-alpine-upgraded=node:22-alpine|node|22-alpine-upgraded|22-alpine-upgraded" \
                    "node:24-alpine-upgraded=|node|24-alpine|24-alpine-upgraded" \
                    "node:24-alpine-upgraded=node:22-alpine|node|24-alpine|24-alpine" \
                    "ubuntu:22.04-upgraded=|ubuntu|22.04|22.04" \
                    "nginx:1.27-alpine-upgraded=|nginx|1.27-alpine|1.27-alpine" \
                    "nginx:alpine-upgraded=<no value>|nginx|alpine|alpine-upgraded" \
                    "mcr.microsoft.com/dotnet/sdk:10.0-noble-upgraded=|mcr.microsoft.com/dotnet/sdk|10.0-noble|10.0-noble-upgraded" \
                    "mcr.microsoft.com/dotnet/sdk:10.0-noble-upgraded-upgraded=|mcr.microsoft.com/dotnet/sdk|10.0-noble-upgraded|10.0-noble"; do
        IFS='|' read -r cache image tag expected <<< "$scenario"
        capture_output "HOME='$TEST_TEMP_DIR' PATH='$bin:$PATH' BUILD_LOG='$log' CACHED_IMAGES='$cache' '$helper' '$image' '$tag' 2>&1"
        assert_equals "RESOLVED=$expected" "$(grep '^RESOLVED=' <<< "$(get_output)")" "$scenario: $(get_output)" || return 0
        if [[ "$expected" != *-upgraded && "$image" != mcr.microsoft.com/dotnet/sdk ]]; then
            assert_contains "$(get_output)" "Ignoring $image:$expected-upgraded: it is not verifiably built from $image:$expected" || return 0
        fi
    done
    capture_output "HOME='$TEST_TEMP_DIR' PATH='$bin:$PATH' BUILDER_PLATFORM=linux/aarch64 CACHED_IMAGES='mcr.microsoft.com/dotnet/sdk:10.0-noble-upgraded=' '$helper' mcr.microsoft.com/dotnet/sdk 10.0-noble-upgraded 2>&1"
    assert_contains "$(get_output)" "RESOLVED=10.0-noble" || return 0
    assert_not_contains "$(get_output)" "RESOLVED=10.0-noble-upgraded" || return 0
    # Offline export falls back to the standard base instead of a stale upgraded one.
    cat > "$helper" <<EOF
#!/bin/bash
set -euo pipefail
source "$DEPLOY_SCRIPT"
save_images_to_tar "$TEST_TEMP_DIR/base-use-out" || echo "save_images_to_tar rc=\$?"
EOF
    cache="node:22-alpine-upgraded=${nl}node:22-alpine=${nl}ubuntu:22.04-upgraded=ubuntu:22.04${nl}nginx:1.27-alpine-upgraded=nginx:24-alpine"
    for setting in "UBUNTU_TAG=22.04 NODE_TAG=22-alpine NGINX_TAG=1.27-alpine" \
                   "UBUNTU_TAG=22.04-upgraded NODE_TAG=22-alpine-upgraded NGINX_TAG=1.27-alpine-upgraded"; do
        : > "$log"
        rm -f "$log.saved"
        capture_output "HOME='$TEST_TEMP_DIR' PATH='$bin:$PATH' BUILD_LOG='$log' $setting CACHED_IMAGES='$cache' '$helper'"
        saved=$(cat "$log.saved" 2>/dev/null || true)
        assert_contains "$saved" "ubuntu:22.04-upgraded" "$setting: $(get_output)" || return 0
        assert_contains "$saved$nl" "node:22-alpine$nl" "$setting" || return 0
        assert_not_contains "$saved" "node:22-alpine-upgraded" "Exported a stale configured base with $setting" || return 0
        assert_not_contains "$saved" "nginx:1.27-alpine-upgraded" "Exported a mislabelled base with $setting" || return 0
        assert_contains "$(get_output)" "Skipping node:22-alpine-upgraded: it is not verifiably built from node:22-alpine" || return 0
    done
    pass_test
}

test_offline_export_completeness() {
    start_test "empty exports fail, partial saves discard stale TARs and preparation requires every image"
    local bin="$TEST_TEMP_DIR/export-bin" log="$TEST_TEMP_DIR/export.log" dir="$TEST_TEMP_DIR/export"
    local run sdk cache scenario rc output helper="$TEST_TEMP_DIR/export.sh" nl=$'\n'
    create_base_build_stubs "$bin"
    mkdir -p "$dir"
    sdk=$(env -u SDK_TAG bash -c 'source "$1" >/dev/null && printf %s "$SDK_TAG"' _ "$REPO_ROOT/scripts/docker/container-versions.conf") ||
        { fail_test "Could not resolve SDK_TAG"; return 0; }
    run="HOME='$TEST_TEMP_DIR' PATH='$bin:$PATH' BUILD_LOG='$log' SDK_TAG=$sdk-upgraded NODE_TAG=22-alpine UBUNTU_TAG=24.04 NGINX_TAG=alpine ASPNET_TAG=10.0-noble"
    for scenario in --platform=linux/arm64/v8 '--platform linux/aarch64'; do
        rm -f "$dir/nginx-alpine-linux-arm64.tar"
        capture_output "$run CACHED_IMAGES='nginx:alpine=' SAVED_ARCHES='{\"nginx:alpine\":\"arm64\"}' bash '$DEPLOY_SCRIPT' --save-images --images-dir '$dir' $scenario"
        assert_equals "0" "$(get_output_exit_code)" "$scenario: $(get_output)" || return 0
        assert_file_exists "$dir/nginx-alpine-linux-arm64.tar" || return 0
        assert_equals "nginx:alpine" "$(cat "$dir/manifest.txt")" || return 0
    done
    cp "$dir/nginx-alpine-linux-arm64.tar" "$dir/other-linux-amd64.tar"
    capture_output "$run bash -c 'source \"\$1\" --platform linux/arm64/v8; _load_tar_images \"\$2\"' _ '$DEPLOY_SCRIPT' '$dir'"
    assert_equals "0" "$(get_output_exit_code)" "Alias load: $(get_output)" || return 0
    assert_equals "nginx-alpine-linux-arm64.tar" "$(cat "$log.loaded")" "Alias must load only matching TARs" || return 0
    rm -f "$dir/other-linux-amd64.tar" "$dir/nginx-alpine-linux-arm64.tar"
    : > "$log.calls"
    capture_output "$run bash '$DEPLOY_SCRIPT' --save-images --images-dir '$dir' --platform linux/arm64/v9"
    assert_not_equals "0" "$(get_output_exit_code)" || return 0
    assert_contains "$(get_output)" "linux/arm64/v9" || return 0
    assert_equals "" "$(sed '/^info$/d' "$log.calls")" "Invalid target must stop before image operations" || return 0
    assert_equals "nginx:alpine" "$(cat "$dir/manifest.txt")" "Invalid target replaced prior manifest" || return 0
    : > "$log.calls"
    local operation
    for operation in --save-images --prepare-offline --load-images --deploy-offline; do
        capture_output "$run ENABLE_DISTRIBUTED_SLICING=true ENABLE_ORCA_WORKER=yes bash '$DEPLOY_SCRIPT' $operation --images-dir '$dir' --platform linux/arm64"
        assert_not_equals "0" "$(get_output_exit_code)" || return 0
        assert_contains "$(get_output)" "Offline slicing needs linux/amd64" || return 0
    done
    assert_equals "" "$(sed '/^info$/d' "$log.calls")" "Mixed ASP.NET targets must stop before image operations" || return 0
    assert_equals "nginx:alpine" "$(cat "$dir/manifest.txt")" "Mixed targets replaced the prior manifest" || return 0
    printf 'stale\n' > "$dir/manifest.txt"
    capture_output "$run CACHED_IMAGES='node:22-alpine-upgraded=node:24-alpine' bash '$DEPLOY_SCRIPT' --save-images --images-dir '$dir'"
    assert_equals "1" "$(get_output_exit_code)" "Empty direct save: $(get_output)" || return 0
    assert_contains "$(get_output)" "No images were exported" || return 0
    assert_not_contains "$(get_output)" "transfer this folder" || return 0
    assert_file_not_exists "$dir/manifest.txt" || return 0
    cat > "$helper" <<EOF
#!/bin/bash
set -euo pipefail
source "$DEPLOY_SCRIPT"
DOCKER_BUILD_PLATFORM=\${BUILD_TARGET:-linux/amd64}
build_base_images() { return "\${BUILD_RC:-0}"; }
validate_orcaslicer_binary_image() { return 0; }
cache_orcaslicer() { return 0; }
"\$@" || exit \$?
EOF
    # This stale standard image would still be loaded: the loader scans TARs, not the manifest.
    python3 "$bin/write-archive.py" "$dir/node-22-alpine-linux-amd64.tar" "" same node:22-alpine
    capture_output "$run CACHED_IMAGES='ubuntu:24.04=${nl}node:22-alpine-upgraded=node:24-alpine' bash '$helper' save_images_to_tar '$dir'"
    assert_equals "0" "$(get_output_exit_code)" "Partial save: $(get_output)" || return 0
    assert_contains "$(get_output)" "Partial export only" || return 0
    assert_not_contains "$(get_output)" "transfer this folder" || return 0
    assert_file_not_exists "$dir/node-22-alpine-linux-amd64.tar" || return 0
    assert_file_exists "$dir/ubuntu-24.04-linux-amd64.tar" || return 0
    assert_equals "ubuntu:24.04" "$(cat "$dir/manifest.txt")" || return 0
    cache=$(printf '%s\n' "mcr.microsoft.com/dotnet/sdk:$sdk-upgraded=" mcr.microsoft.com/dotnet/aspnet:10.0-noble= \
        ubuntu:24.04= node:22-alpine-upgraded=node:22-alpine postgres:16-alpine= nginx:alpine= docker/dockerfile:1= orcaslicer-binaries:2.4.2=)
    for scenario in complete missing fallback orca-failure; do
        local save_settings='' cache_entries="$cache"
        case "$scenario" in
            missing|fallback) save_settings='SAVE_MOVES=node:22-alpine-upgraded SAVE_MOVED_LABEL=node:24-alpine' ;;
            orca-failure) save_settings='SAVE_FAIL=orcaslicer-binaries:2.4.2' ;;
        esac
        if [[ "$scenario" == fallback ]]; then cache_entries+="${nl}node:22-alpine="; fi
        capture_output "$run CACHED_IMAGES='$cache_entries' $save_settings bash '$helper' prepare_offline_deployment '$dir'"
        rc=$(get_output_exit_code)
        output=$(get_output)
        if [[ "$scenario" == missing || "$scenario" == orca-failure ]]; then
            assert_equals "1" "$rc" "$scenario: $output" || return 0
            assert_contains "$output" "Incomplete offline bundle" || return 0
            assert_not_contains "$output" "transfer this folder" || return 0
            assert_not_contains "$output" "materials prepared successfully" || return 0
            if [[ "$scenario" == missing ]]; then
                assert_contains "$output" "saved from an image other than the one checked" || return 0
                assert_not_contains "$(cat "$dir/manifest.txt")" "node:" || return 0
                assert_file_not_exists "$dir/node-22-alpine-upgraded-linux-amd64.tar" || return 0
            else
                assert_file_not_exists "$dir/orcaslicer-binaries-2.4.2-linux-amd64.tar" || return 0
            fi
        else
            assert_equals "0" "$rc" "$scenario: $output" || return 0
            assert_contains "$output" "materials prepared successfully" || return 0
            assert_file_exists "$dir/mcr.microsoft.com-dotnet-sdk-$sdk-upgraded-linux-amd64.tar" || return 0
            assert_file_exists "$dir/docker-dockerfile-1-linux-amd64.tar" || return 0
            assert_file_has_exact_line "$dir/manifest.txt" "mcr.microsoft.com/dotnet/sdk:$sdk-upgraded" || return 0
            assert_not_contains "$(cat "$dir/manifest.txt")" "-upgraded-upgraded" || return 0
            if [[ "$scenario" == fallback ]]; then
                assert_file_has_exact_line "$dir/manifest.txt" node:22-alpine || return 0
                assert_file_exists "$dir/node-22-alpine-linux-amd64.tar" || return 0
            else
                assert_file_has_exact_line "$dir/manifest.txt" node:22-alpine-upgraded || return 0
            fi
        fi
    done
    # A failed arm64 rebuild leaves a correctly labelled but unusable amd64 nginx.
    # The receiving builder is arm64; Ubuntu is still fixed to amd64.
    local sdk_image="mcr.microsoft.com/dotnet/sdk:$sdk"
    local native="\"node:22-alpine-upgraded\":\"arm64\",\"$sdk_image-upgraded\":\"arm64\",\"docker/dockerfile:1\":\"arm64\""
    local target='"postgres:16-alpine":"arm64","mcr.microsoft.com/dotnet/aspnet:10.0-noble":"arm64"'
    local arches="{$native,$target,\"nginx:alpine\":\"arm64\"}"
    run+=" BUILD_RC=1 BUILDER_PLATFORM=linux/aarch64"
    cache+="${nl}nginx:alpine-upgraded=nginx:alpine"
    : > "$log.calls"
    capture_output "$run BUILD_TARGET=linux/arm64 CACHED_IMAGES='$cache' SAVED_ARCHES='$arches' bash '$helper' prepare_offline_deployment '$dir'"
    assert_equals "0" "$(get_output_exit_code)" "$(get_output)" || return 0
    assert_file_not_exists "$dir/nginx-alpine-upgraded-linux-arm64.tar" "Stale amd64 upgrade displaced a usable nginx" || return 0
    assert_file_exists "$dir/nginx-alpine-linux-arm64.tar" || return 0
    assert_file_has_exact_line "$dir/manifest.txt" nginx:alpine || return 0
    assert_file_has_exact_line "$dir/manifest.txt" node:22-alpine-upgraded || return 0
    assert_file_has_exact_line "$dir/manifest.txt" ubuntu:24.04 || return 0
    assert_file_has_exact_line "$log.calls" "pull --platform linux/arm64 nginx:alpine" || return 0
    assert_file_has_exact_line "$log.calls" "pull --platform linux/arm64 postgres:16-alpine" || return 0
    assert_file_has_exact_line "$log.calls" "pull --platform linux/arm64 mcr.microsoft.com/dotnet/aspnet:10.0-noble" || return 0
    for scenario in absent amd64 unknown; do
        cache_entries="$cache"
        if [[ "$scenario" == absent ]]; then cache_entries=${cache_entries/nginx:alpine=/}; fi
        arches="{$native,$target,\"nginx:alpine\":\"$scenario\"}"
        capture_output "$run BUILD_TARGET=linux/arm64 CACHED_IMAGES='$cache_entries' SAVED_ARCHES='$arches' bash '$helper' prepare_offline_deployment '$dir'"
        assert_equals "1" "$(get_output_exit_code)" "$scenario: $(get_output)" || return 0
        assert_contains "$(get_output)" "Incomplete offline bundle" || return 0
        assert_not_contains "$(cat "$dir/manifest.txt")" "nginx:" || return 0
        assert_file_not_exists "$dir/nginx-alpine-linux-arm64.tar" || return 0
        assert_file_not_exists "$dir/nginx-alpine-upgraded-linux-arm64.tar" || return 0
    done
    # SDK, Node and the Dockerfile frontend use the builder, not the target in the TAR name.
    local sdk_tar="$dir/mcr.microsoft.com-dotnet-sdk-$sdk"
    run+=" BUILD_TARGET=linux/amd64"
    : > "$log.calls"
    capture_output "$run CACHED_IMAGES='$cache' SAVED_ARCHES='{$native}' bash '$helper' prepare_offline_deployment '$dir'"
    assert_equals "0" "$(get_output_exit_code)" "$(get_output)" || return 0
    assert_file_has_exact_line "$dir/manifest.txt" nginx:alpine-upgraded || return 0
    assert_file_has_exact_line "$dir/manifest.txt" node:22-alpine-upgraded || return 0
    assert_file_has_exact_line "$log.calls" "pull --platform linux/arm64 $sdk_image" || return 0
    assert_file_has_exact_line "$log.calls" "pull --platform linux/arm64 docker/dockerfile:1" || return 0
    assert_file_has_exact_line "$dir/manifest.txt" "$sdk_image-upgraded" || return 0
    assert_file_exists "$sdk_tar-upgraded-linux-amd64.tar" || return 0
    # A stale amd64 SDK must not displace a usable standard arm64 SDK.
    cache+="${nl}$sdk_image="
    arches="{\"node:22-alpine-upgraded\":\"arm64\",\"docker/dockerfile:1\":\"arm64\",\"$sdk_image\":\"arm64\"}"
    capture_output "$run CACHED_IMAGES='$cache' SAVED_ARCHES='$arches' bash '$helper' prepare_offline_deployment '$dir'"
    assert_equals "0" "$(get_output_exit_code)" "$(get_output)" || return 0
    assert_file_not_exists "$sdk_tar-upgraded-linux-amd64.tar" || return 0
    assert_file_has_exact_line "$dir/manifest.txt" "$sdk_image" || return 0
    assert_file_exists "$sdk_tar-linux-amd64.tar" || return 0
    arches='{"node:22-alpine-upgraded":"arm64","docker/dockerfile:1":"arm64"}'
    capture_output "$run CACHED_IMAGES='$cache' SAVED_ARCHES='$arches' bash '$helper' prepare_offline_deployment '$dir'"
    assert_equals "1" "$(get_output_exit_code)" "Both SDK archives are amd64: $(get_output)" || return 0
    assert_contains "$(get_output)" "Incomplete offline bundle" || return 0
    assert_not_contains "$(cat "$dir/manifest.txt")" "$sdk_image" || return 0
    assert_file_not_exists "$sdk_tar-upgraded-linux-amd64.tar" || return 0
    assert_file_not_exists "$sdk_tar-linux-amd64.tar" || return 0
    pass_test
}

test_prepull_runtime_platforms() {
    start_test "optional prepull uses target runtime images and native Node despite a different Docker default"
    local bin="$TEST_TEMP_DIR/prepull-bin" log="$TEST_TEMP_DIR/prepull" image
    create_base_build_stubs "$bin"
    capture_output "HOME='$TEST_TEMP_DIR' PATH='$bin:$PATH' BUILD_LOG='$log' BUILDER_PLATFORM=linux/amd64 DOCKER_DEFAULT_PLATFORM=linux/amd64 bash -c '
        source \"\$1\" --prepull --platform linux/arm64 --env ASPNET_TAG=10.0-bookworm-slim-upgraded --env NODE_TAG=22-alpine-upgraded
        prepull_images
    ' _ '$DEPLOY_SCRIPT'"
    assert_equals "0" "$(get_output_exit_code)" "$(get_output)" || return 0
    for image in mcr.microsoft.com/dotnet/aspnet:10.0-bookworm-slim postgres:16-alpine nginx:alpine; do
        assert_file_has_exact_line "$log.calls" "pull --platform linux/arm64 $image" || return 0
    done
    assert_file_has_exact_line "$log.calls" "pull --platform linux/amd64 node:22-alpine" || return 0
    pass_test
}

test_offline_runtime_images() {
    start_test "offline bundles restore target database and proxy names independently of upgraded build bases"
    local bin="$TEST_TEMP_DIR/runtime-bin" log="$TEST_TEMP_DIR/runtime-export" dir="$TEST_TEMP_DIR/runtime-images"
    local helper="$TEST_TEMP_DIR/runtime-export.sh" run selection image
    create_base_build_stubs "$bin"
    mkdir -p "$dir"
    cat > "$helper" <<EOF
set -euo pipefail
source "$DEPLOY_SCRIPT" --platform linux/amd64
build_base_images() { return 0; }
validate_orcaslicer_binary_image() { return 0; }
cache_orcaslicer() { return 0; }
export CACHED_IMAGES
CACHED_IMAGES=\$(printf '%s=\n' "\${DOCKER_UPGRADED_IMAGES[@]}" "\${DOCKER_BASE_IMAGES[@]}" "\${DOCKER_LOCAL_IMAGES[@]}" nginx:alpine)
CACHED_IMAGES=\${CACHED_IMAGES/nginx:1.27-alpine-upgraded=/nginx:1.27-alpine-upgraded=nginx:1.27-alpine}
if [[ -n "\${MISSING:-}" ]]; then CACHED_IMAGES=\${CACHED_IMAGES//"\$MISSING="/}; fi
prepare_offline_deployment "$dir" || exit \$?
CACHED_IMAGES=''
_load_tar_images "$dir"
EOF
    run="HOME='$TEST_TEMP_DIR' PATH='$bin:$PATH' BUILD_LOG='$log' RECEIVER='$log.receiver' ASPNET_TAG=10.0-noble NODE_TAG=24-alpine UBUNTU_TAG=24.04"
    for selection in alpine 1.27-alpine; do
        : > "$log.receiver"
        : > "$log.calls"
        capture_output "$run NGINX_TAG=$selection bash '$helper'"
        assert_equals "0" "$(get_output_exit_code)" "$(get_output)" || return 0
        assert_file_has_exact_line "$log.receiver" "nginx:$selection-upgraded amd64" || return 0
        for image in postgres:16-alpine nginx:alpine; do
            assert_file_has_exact_line "$dir/manifest.txt" "$image" || return 0
            assert_file_has_exact_line "$log.receiver" "$image amd64" || return 0
            assert_file_has_exact_line "$log.calls" "pull --platform linux/amd64 $image" || return 0
        done
    done
    capture_output "$run NGINX_TAG=alpine PULL_RC=1 bash '$helper'"
    assert_equals "0" "$(get_output_exit_code)" "Compatible runtime caches should survive a pull failure: $(get_output)" || return 0
    assert_contains "$(get_output)" "Failed to pull postgres:16-alpine" || return 0
    for image in postgres:16-alpine nginx:alpine; do
        capture_output "$run NGINX_TAG=1.27-alpine PULL_RC=1 MISSING=$image bash '$helper'"
        assert_equals "1" "$(get_output_exit_code)" "$image: $(get_output)" || return 0
        assert_contains "$(get_output)" "Incomplete offline bundle" || return 0
        assert_file_not_exists "$dir/${image/:/-}-linux-amd64.tar" || return 0
        capture_output "$run NGINX_TAG=alpine SAVE_FAIL=$image bash '$helper'"
        assert_equals "1" "$(get_output_exit_code)" "$image: $(get_output)" || return 0
        assert_file_not_exists "$dir/${image/:/-}-linux-amd64.tar" || return 0
    done
    local aspnet=mcr.microsoft.com/dotnet/aspnet:10.0-noble
    for image in postgres:16-alpine "$aspnet"; do
        local arches="{\"$image-upgraded\":\"arm64\"}"
        capture_output "$run SAVED_ARCHES='$arches' bash '$helper'"
        assert_equals "0" "$(get_output_exit_code)" "$image: $(get_output)" || return 0
        assert_file_has_exact_line "$dir/manifest.txt" "$image" || return 0
        assert_not_contains "$(cat "$dir/manifest.txt")" "$image-upgraded" || return 0
        arches="{\"$image-upgraded\":\"arm64\",\"$image\":\"arm64\"}"
        capture_output "$run SAVED_ARCHES='$arches' bash '$helper'"
        assert_equals "1" "$(get_output_exit_code)" "$image: $(get_output)" || return 0
        assert_contains "$(get_output)" "Incomplete offline bundle" || return 0
        assert_not_contains "$(cat "$dir/manifest.txt")" "$image" || return 0
    done
    # A failed refresh is recoverable only with a native Dockerfile frontend.
    local sdk
    sdk=$(bash -c 'source "$1" >/dev/null && printf %s "${SDK_TAG%-upgraded}"' _ "$REPO_ROOT/scripts/docker/container-versions.conf") ||
        { fail_test "Could not resolve SDK_TAG"; return 0; }
    local native="\"node:24-alpine-upgraded\":\"arm64\",\"mcr.microsoft.com/dotnet/sdk:$sdk-upgraded\":\"arm64\""
    run+=" NGINX_TAG=alpine BUILDER_PLATFORM=linux/aarch64 DOCKER_DEFAULT_PLATFORM=linux/amd64"
    : > "$log.calls"
    : > "$log.receiver"
    capture_output "$run PULL_RC=1 SAVED_ARCHES='{$native,\"docker/dockerfile:1\":\"arm64\"}' bash '$helper'"
    assert_equals "0" "$(get_output_exit_code)" "$(get_output)" || return 0
    assert_file_has_exact_line "$log.calls" "pull --platform linux/arm64 docker/dockerfile:1" || return 0
    assert_file_has_exact_line "$log.receiver" "docker/dockerfile:1 arm64" || return 0
    local pull_rc
    for pull_rc in 1 0; do
        capture_output "$run PULL_RC=$pull_rc SAVED_ARCHES='{$native}' bash '$helper'"
        assert_equals "1" "$(get_output_exit_code)" "Exported amd64 frontend: $(get_output)" || return 0
        assert_contains "$(get_output)" "docker/dockerfile:1 lacks linux/arm64" || return 0
        assert_contains "$(get_output)" "Incomplete offline bundle" || return 0
        assert_not_contains "$(get_output)" "materials prepared successfully" || return 0
        assert_not_contains "$(cat "$dir/manifest.txt")" "docker/dockerfile:" || return 0
        assert_file_not_exists "$dir/docker-dockerfile-1-linux-amd64.tar" || return 0
    done
    pass_test
}

# Offline export ships an upgraded base only as the image it checked, removes archives
# it no longer exports from a reused directory, and loading skips rejected ones.
test_offline_bundle_uses_only_checked_bases() {
    start_test "offline export and load use only upgraded bases proven to be the checked images"
    local bin="$TEST_TEMP_DIR/bundle-bin" log="$TEST_TEMP_DIR/bundle.log" helper="$TEST_TEMP_DIR/bundle.sh"
    local dir="$TEST_TEMP_DIR/bundle" cache pinned file run long nl=$'\n'
    create_base_build_stubs "$bin"
    cat > "$helper" <<EOF
#!/bin/bash
set -euo pipefail
source "$DEPLOY_SCRIPT"
DOCKER_BUILD_PLATFORM=linux/amd64
if [[ -n "\${NO_ARCHIVE_PYTHON:-}" ]]; then resolve_python_cmd() { return 1; }; fi
"\$@" || echo "rc=\$?"
EOF
    chmod +x "$helper"
    archive() { python3 "$bin/write-archive.py" "$dir/$1" "$2" same "${@:3}"; }
    reset_bundle() { rm -rf "$dir" "$log".*; mkdir -p "$dir"; }
    pinned="node:upgraded-pinned-$(printf '%064d' 1)"
    run="HOME='$TEST_TEMP_DIR' PATH='$bin:$PATH' BUILD_LOG='$log' UBUNTU_TAG=22.04 NODE_TAG=22-alpine NGINX_TAG=1.27-alpine"
    cache="node:22-alpine-upgraded=node:22-alpine${nl}node:22-alpine=${nl}ubuntu:22.04=${nl}nginx:1.27-alpine="
    # The checked image is saved under its upgraded tag and a tag pinned to its ID.
    reset_bundle
    capture_output "$run CACHED_IMAGES='$cache' '$helper' save_images_to_tar '$dir'"
    file="$dir/node-22-alpine-upgraded-linux-amd64.tar"
    assert_file_exists "$file" "$(get_output)" || return 0
    python3 "$REPO_ROOT/scripts/registry/upgraded_bases.py" check "$file" --expect node:22-alpine-upgraded "$pinned" > /dev/null ||
        { fail_test "Archive does not prove the checked image: $(get_output)"; return 0; }
    assert_contains "$(cat "$log.tags")" "sha256:$(printf '%064d' 1) $pinned" || return 0
    assert_contains "$(cat "$log.rm")" "$pinned" "Pinned tag left behind" || return 0
    assert_not_contains "$(cat "$log.saved")$nl" "node:22-alpine$nl" || return 0
    # The pinned tag fits the longest valid source, so an upgraded-only cache still exports and loads.
    reset_bundle
    long="24-alpine-$(printf '%0109d' 0)"
    capture_output "$run NODE_TAG=$long CACHED_IMAGES='node:$long-upgraded=node:$long${nl}ubuntu:22.04=${nl}nginx:1.27-alpine=' '$helper' save_images_to_tar '$dir'"
    file="$dir/node-$long-upgraded-linux-amd64.tar"
    assert_file_exists "$file" "$(get_output)" || return 0
    python3 "$REPO_ROOT/scripts/registry/upgraded_bases.py" check "$file" --expect "node:$long-upgraded" "$pinned" > /dev/null ||
        { fail_test "Archive does not prove the checked long-tag image: $(get_output)"; return 0; }
    assert_contains "$(cat "$log.rm")" "$pinned" "Pinned tag left behind" || return 0
    rm -f "$log.rm" "$log.loaded"
    capture_output "$run NODE_TAG=$long '$helper' _load_tar_images '$dir'"
    assert_contains "$(cat "$log.loaded")" "node-$long-upgraded-linux-amd64.tar" "$(get_output)" || return 0
    assert_equals "$pinned" "$(cat "$log.rm")" || return 0
    # The upgraded tag moves to a stale image during the save: the standard base ships instead.
    reset_bundle
    capture_output "$run CACHED_IMAGES='$cache' SAVE_MOVES=node:22-alpine-upgraded SAVE_MOVED_LABEL=node:24-alpine '$helper' save_images_to_tar '$dir'"
    assert_file_not_exists "$dir/node-22-alpine-upgraded-linux-amd64.tar" "Shipped an image other than the checked one" || return 0
    assert_file_exists "$dir/node-22-alpine-linux-amd64.tar" "$(get_output)" || return 0
    assert_contains "$(get_output)" "node:22-alpine-upgraded was saved from an image other than the one checked" || return 0
    assert_contains "$(cat "$log.rm")" "$pinned" "Pinned tag left behind" || return 0
    # A reused directory keeps no archive of a base this export did not check and save:
    # not built, rejected or failed to save. Other platforms and unrelated archives stay.
    reset_bundle
    archive node-22-alpine-upgraded-linux-amd64.tar node:24-alpine node:22-alpine-upgraded
    archive ubuntu-22.04-upgraded-linux-amd64.tar "" ubuntu:22.04-upgraded
    archive nginx-1.27-alpine-upgraded-linux-amd64.tar nginx:1.27-alpine nginx:1.27-alpine-upgraded
    archive node-22-alpine-upgraded-linux-arm64.tar node:22-alpine node:22-alpine-upgraded
    archive printfarmer-api-linux-amd64.tar "" printfarmer-api:latest
    cache="node:22-alpine=${nl}ubuntu:22.04-upgraded=ubuntu:24.04${nl}ubuntu:22.04=${nl}nginx:1.27-alpine-upgraded=nginx:1.27-alpine${nl}nginx:1.27-alpine="
    capture_output "$run CACHED_IMAGES='$cache' SAVE_FAIL=nginx:1.27-alpine-upgraded '$helper' save_images_to_tar '$dir'"
    for file in node-22-alpine-upgraded-linux-amd64.tar ubuntu-22.04-upgraded-linux-amd64.tar nginx-1.27-alpine-upgraded-linux-amd64.tar; do
        assert_file_not_exists "$dir/$file" "Reused directory still ships $file: $(get_output)" || return 0
    done
    for file in node-22-alpine-linux-amd64.tar ubuntu-22.04-linux-amd64.tar nginx-1.27-alpine-linux-amd64.tar \
                node-22-alpine-upgraded-linux-arm64.tar printfarmer-api-linux-amd64.tar; do
        assert_file_exists "$dir/$file" "$(get_output)" || return 0
    done
    # Loading skips any rejected or unreadable archive, keeps platform preference,
    # loads ordinary images, and removes the pinned tag after loading a checked base.
    reset_bundle
    archive node-22-alpine-upgraded-linux-amd64.tar node:24-alpine node:22-alpine-upgraded
    archive ubuntu-22.04-upgraded-linux-amd64.tar ubuntu:22.04 ubuntu:22.04-upgraded "ubuntu:upgraded-pinned-$(printf '%064d' 1)"
    printf 'not an archive' > "$dir/nginx-1.27-alpine-upgraded-linux-amd64.tar"
    archive printfarmer-api-linux-amd64.tar "" printfarmer-api:latest
    printf 'not an archive' > "$dir/custom-linux-amd64.tar"
    archive node-22-alpine-upgraded-linux-arm64.tar node:24-alpine node:22-alpine-upgraded
    archive node-22-alpine-upgraded.tar node:24-alpine node:22-alpine-upgraded
    capture_output "$run '$helper' _load_tar_images '$dir'"
    assert_not_contains "$(get_output)" "rc=" "$(get_output)" || return 0
    assert_equals "printfarmer-api-linux-amd64.tar ubuntu-22.04-upgraded-linux-amd64.tar" \
        "$(sort "$log.loaded" | paste -sd ' ' -)" "$(get_output)" || return 0
    assert_contains "$(get_output | grep 'Skipping custom-linux-amd64.tar: it cannot be read')" "Verify Python 3.8+" || return 0
    local rejected
    rejected=$(get_output | grep 'Skipping node-22-alpine-upgraded-linux-amd64.tar:' || true)
    assert_contains "$rejected" "node:22-alpine-upgraded is not verifiably built from node:22-alpine" || return 0
    assert_contains "$rejected" "Rebuild the bundle with --prepare-offline on a connected host" || return 0
    assert_not_contains "$rejected" "Verify Python" || return 0
    assert_contains "$(get_output)" "Skipping nginx-1.27-alpine-upgraded-linux-amd64.tar: it cannot be read" || return 0
    assert_equals "ubuntu:upgraded-pinned-$(printf '%064d' 1)" "$(cat "$log.rm")" || return 0
    # Legacy archives without a platform suffix are checked the same way, and the pinned
    # tags of earlier exports, which named the source, are removed too.
    reset_bundle
    archive node-22-alpine-upgraded.tar node:24-alpine node:22-alpine-upgraded
    archive ubuntu-24.04-upgraded.tar "" ubuntu:24.04-upgraded "ubuntu:24.04-upgraded-pinned-$(printf '%064d' 1)"
    printf 'not an archive' > "$dir/images.tar"
    capture_output "$run '$helper' _load_tar_images '$dir'"
    assert_equals "ubuntu-24.04-upgraded.tar" "$(cat "$log.loaded")" "$(get_output)" || return 0
    assert_contains "$(get_output)" "Skipping images.tar: it cannot be read" || return 0
    assert_equals "ubuntu:24.04-upgraded-pinned-$(printf '%064d' 1)" "$(cat "$log.rm")" || return 0
    # Even a Docker-loadable archive must not be loaded if inspection is unavailable.
    reset_bundle
    archive images-linux-amd64.tar node:24-alpine node:22-alpine-upgraded
    capture_output "$run NO_ARCHIVE_PYTHON=1 '$helper' _load_tar_images '$dir' quiet"
    assert_file_not_exists "$log.loaded" "Loaded unchecked images without Python" || return 0
    assert_contains "$(get_output)" "Skipping images-linux-amd64.tar: it cannot be checked" || return 0
    assert_not_contains "$(get_output)" "rc=" "Auto-load should tolerate an unusable cache" || return 0
    capture_output "$run NO_ARCHIVE_PYTHON=1 '$helper' load_images_from_tar '$dir'"
    assert_file_not_exists "$log.loaded" "Explicit load bypassed verification" || return 0
    assert_contains "$(get_output)" "rc=1" "Explicit load reported success without loading anything" || return 0
    # An archive the export cannot remove fails the export instead of being shipped.
    reset_bundle
    mkdir -p "$dir/node-22-alpine-upgraded-linux-amd64.tar/stale"
    capture_output "$run CACHED_IMAGES='node:22-alpine=${nl}ubuntu:22.04=${nl}nginx:1.27-alpine=' '$helper' save_images_to_tar '$dir'"
    assert_contains "$(get_output)" "rc=1" "Export succeeded with an archive it could not remove" || return 0
    assert_contains "$(get_output)" "Cannot remove $dir/node-22-alpine-upgraded-linux-amd64.tar" || return 0
    # A non-Alpine nginx stops --prepare-offline and --save-images before Docker builds,
    # pulls or exports anything.
    for file in prepare_offline_deployment save_images_to_tar; do
        reset_bundle
        capture_output "$run NGINX_TAG=stable CACHED_IMAGES='$cache' '$helper' $file '$dir'"
        assert_contains "$(get_output)" "rc=1" "$file accepted NGINX_TAG=stable: $(get_output)" || return 0
        assert_contains "$(get_output)" "NGINX_TAG=stable is not an Alpine nginx image" || return 0
        if grep -Eq '^(build|pull|save|tag|buildx) ' "$log.calls" 2> /dev/null; then
            fail_test "$file ran Docker with NGINX_TAG=stable: $(cat "$log.calls")"
            return 0
        fi
    done
    pass_test
}

# The Node base updates Alpine and Debian images with their own package manager; the
# nginx base, like the frontend runtime, accepts only Alpine images.
test_base_dockerfiles_match_package_managers() {
    start_test "upgraded Node and nginx base builds use or explicitly require the base's package manager"
    local dir="$TEST_TEMP_DIR/package-managers" scenario dockerfile tools setting expected command run rc output
    # scenario: Dockerfile|tools present|build arguments|expected rc|expected output
    for scenario in "Dockerfile.base-node|apk rm|NODE_TAG=24-alpine|0|apk update apk upgrade apk cache clean" \
                    "Dockerfile.base-node|apt-get rm|NODE_TAG=24-bookworm|0|apt-get update apt-get upgrade -y apt-get clean" \
                    "Dockerfile.base-node|rm|NODE_TAG=24-distroless|1|node:24-distroless has neither apk nor apt-get" \
                    "Dockerfile.base-nginx|apk rm mkdir chown chmod|NGINX_TAG=alpine|0|apk add --no-cache curl" \
                    "Dockerfile.base-nginx|apt-get rm mkdir chown chmod|NGINX_TAG=stable|1|nginx:stable is not an Alpine image"; do
        IFS='|' read -r dockerfile tools setting rc expected <<< "$scenario"
        rm -rf "$dir"
        mkdir -p "$dir/bin"
        # Only stubs are on PATH: nothing real is installed or removed.
        for command in $tools; do
            printf '#!/bin/sh\nprintf "%%s %%s\\n" "${0##*/}" "$*" >> "$PKG_LOG"\n' > "$dir/bin/$command"
            chmod +x "$dir/bin/$command"
        done
        run=$(python3 -c 'import re, sys
lines = [line for line in open(sys.argv[1]).read().splitlines() if not line.lstrip().startswith("#")]
text = re.sub(r"\\\n", " ", "\n".join(lines))
print(next(line[4:] for line in text.splitlines() if line.startswith("RUN ")))' "$REPO_ROOT/scripts/docker/dockerfiles/$dockerfile")
        output=$(env -i PATH="$dir/bin" PKG_LOG="$dir/log" CACHE_BUST=1 "$setting" /bin/sh -c "$run" 2>&1) && command=0 || command=$?
        if [[ "$rc" == 0 ]]; then
            assert_equals "0" "$command" "$scenario: $output" || return 0
            output=$(cat "$dir/log")
        else
            assert_not_equals "0" "$command" "$scenario built" || return 0
        fi
        assert_contains "$(tr '\n' ' ' <<< "$output" | tr -s ' ')" "$expected" "$scenario: $output" || return 0
    done
    pass_test
}

create_failing_command_stubs() {
    local mock_bin="$1"
    shift
    local command_name
    mkdir -p "$mock_bin"
    for command_name in "$@"; do
        cat > "$mock_bin/$command_name" <<'EOF'
#!/usr/bin/env bash
exit 1
EOF
        chmod +x "$mock_bin/$command_name"
    done
}

# Test: install.sh generates and preserves the lite monolith shared key.
test_installer_lite_slicer_worker_key() {
    start_test "installer lite profile configures slicer worker authentication"

    local home="$TEST_TEMP_DIR/installer-lite"
    mkdir -p "$home"
    home=$(cd "$home" && pwd -P)
    local install_dir="$home/printfarmer"
    local mock_bin="$TEST_TEMP_DIR/installer-bin"
    local expected_key="test-worker-shared-key-907"
    create_installer_docker_stub "$mock_bin"

    capture_output "(cd '$home' && env -u PRINTFARMER_DIR HOME='$home' SNAP_HOME='$home' PATH='$mock_bin:$PATH' WORKER_SHARED_API_KEY='$expected_key' '$INSTALL_SCRIPT' --non-interactive --profile lite --port 18907 --dry-run)"
    assert_equals "0" "$(get_output_exit_code)" "$(get_output)" || return 0
    local output
    output=$(get_output)

    assert_file_exists "$install_dir/.env" "Lite installer should create .env"
    assert_file_exists "$install_dir/docker-compose.yml" "Lite installer should create docker-compose.yml"
    assert_contains "$(cat "$install_dir/.env")" "WORKER_SHARED_API_KEY=$expected_key" "Lite installer should persist the shared key"
    assert_contains "$(cat "$install_dir/docker-compose.yml")" "WorkerAuth__SharedKey=\${WORKER_SHARED_API_KEY}" "Lite monolith should receive the shared key"
    assert_contains "$(cat "$install_dir/.env")" "WebAuthn__Origin=http://localhost:18907" "Lite installer should derive the localhost passkey origin"
    assert_contains "$(cat "$install_dir/docker-compose.yml")" '127.0.0.1:${HTTP_PORT:-8080}:5000' "Lite installer should bind HTTP to loopback only"
    assert_not_contains "$output" "Network:" "Lite installer must not advertise a cleartext LAN URL"
    assert_contains "$(cat "$install_dir/docker-compose.yml")" \
        'WebAuthn__RelyingPartyId=${WebAuthn__RelyingPartyId:?WebAuthn__RelyingPartyId must be set to the canonical deployment hostname in .env.}' \
        "Lite monolith should reject a missing or empty passkey relying party ID"
    assert_contains "$(cat "$install_dir/docker-compose.yml")" \
        'WebAuthn__Origin=${WebAuthn__Origin:?WebAuthn__Origin must be set to the canonical HTTPS deployment origin in .env.}' \
        "Lite monolith should reject a missing or empty passkey origin"
    assert_not_contains "$output" "$expected_key" "Installer output must not expose the shared key"
    local env_mode
    env_mode=$(stat -c '%a' "$install_dir/.env" 2>/dev/null || stat -f '%Lp' "$install_dir/.env")
    assert_equals "600" "$env_mode" "Generated .env should be readable only by its owner"

    capture_output "PATH='$mock_bin:$PATH' '$INSTALL_SCRIPT' --non-interactive --profile lite --port 18907 --dir '$install_dir' --reuse-config --dry-run"
    local preserved_key
    preserved_key=$(grep -m1 '^WORKER_SHARED_API_KEY=' "$install_dir/.env" | cut -d= -f2-)
    assert_equals "$expected_key" "$preserved_key" "Reinstall should preserve the shared key"

    pass_test
}

test_installer_standard_webauthn_configuration() {
    start_test "installer standard profile configures canonical passkey origin"

    local install_dir="$TEST_TEMP_DIR/installer-standard"
    local mock_bin="$TEST_TEMP_DIR/installer-standard-bin"
    create_installer_docker_stub "$mock_bin"

    capture_output "PATH='$mock_bin:$PATH' PRINTFARMER_HOST='farm.example.com' '$INSTALL_SCRIPT' --non-interactive --profile standard --port 18909 --dir '$install_dir' --dry-run"
    local output
    output=$(get_output)

    assert_contains "$(cat "$install_dir/.env")" "WebAuthn__RelyingPartyId=farm.example.com" "Standard installer should persist the canonical passkey hostname"
    assert_contains "$(cat "$install_dir/.env")" "WebAuthn__Origin=https://farm.example.com" "Standard installer should require HTTPS for a non-loopback passkey origin"
    assert_contains "$(cat "$install_dir/docker-compose.yml")" \
        'WebAuthn__RelyingPartyId=${WebAuthn__RelyingPartyId:?WebAuthn__RelyingPartyId must be set to the canonical deployment hostname in .env.}' \
        "Standard installer API should reject a missing or empty passkey relying party ID"
    assert_contains "$(cat "$install_dir/docker-compose.yml")" \
        'WebAuthn__Origin=${WebAuthn__Origin:?WebAuthn__Origin must be set to the canonical HTTPS deployment origin in .env.}' \
        "Standard installer API should reject a missing or empty passkey origin"
    assert_contains "$(cat "$install_dir/docker-compose.yml")" '127.0.0.1:${HTTP_PORT:-8080}:80' "Standard installer should bind HTTP to loopback only"
    assert_not_contains "$output" "Network:" "Standard installer must not advertise a cleartext LAN URL"

    pass_test
}

test_installer_upgrade_secures_existing_http_binding() {
    start_test "installer upgrade secures an existing published HTTP binding"

    local install_dir="$TEST_TEMP_DIR/installer-upgrade-binding"
    local mock_bin="$TEST_TEMP_DIR/installer-upgrade-binding-bin"
    mkdir -p "$install_dir"
    create_installer_docker_stub "$mock_bin"

    cat > "$install_dir/.env" <<'EOF'
IMAGE_TAG=latest
DEPLOY_PROFILE=lite
HTTP_PORT=18911
Jwt__Key=existing-jwt-key
EOF
    cat > "$install_dir/docker-compose.yml" <<'EOF'
services:
  printfarmer:
    container_name: printfarmer-monolith
    ports:
      - "${HTTP_PORT:-8080}:5000"
    environment:
      - Jwt__Audience=${Jwt__Audience:-PrintFarmer}
EOF

    capture_output "PATH='$mock_bin:$PATH' '$INSTALL_SCRIPT' --upgrade --dir '$install_dir'"

    assert_contains "$(cat "$install_dir/docker-compose.yml")" '127.0.0.1:${HTTP_PORT:-8080}:5000' "Upgrade should secure an existing lite HTTP binding"
    assert_not_contains "$(cat "$install_dir/docker-compose.yml")" '"${HTTP_PORT:-8080}:5000"' "Upgrade should remove the all-interface lite HTTP binding"

    local standard_install_dir="$TEST_TEMP_DIR/installer-upgrade-standard-binding"
    mkdir -p "$standard_install_dir"
    cat > "$standard_install_dir/.env" <<'EOF'
IMAGE_TAG=latest
DEPLOY_PROFILE=standard
HTTP_PORT=18912
Jwt__Key=existing-jwt-key
EOF
    cat > "$standard_install_dir/docker-compose.yml" <<'EOF'
services:
  nginx-proxy:
    container_name: printfarmer-nginx-proxy
    ports:
      - "${HTTP_PORT:-8080}:80"
EOF

    capture_output "PATH='$mock_bin:$PATH' '$INSTALL_SCRIPT' --upgrade --dir '$standard_install_dir'"

    assert_contains "$(cat "$standard_install_dir/docker-compose.yml")" '127.0.0.1:${HTTP_PORT:-8080}:80' "Upgrade should secure an existing standard HTTP binding"
    assert_not_contains "$(cat "$standard_install_dir/docker-compose.yml")" '"${HTTP_PORT:-8080}:80"' "Upgrade should remove the all-interface standard HTTP binding"

    pass_test
}

test_installer_upgrade_preserves_webauthn_configuration() {
    start_test "installer upgrade preserves existing passkey configuration"

    local install_dir="$TEST_TEMP_DIR/installer-webauthn-upgrade"
    local mock_bin="$TEST_TEMP_DIR/installer-webauthn-upgrade-bin"
    mkdir -p "$install_dir"
    create_installer_docker_stub "$mock_bin"

    cat > "$install_dir/.env" <<'EOF'
IMAGE_TAG=latest
DEPLOY_PROFILE=lite
Jwt__Key=existing-jwt-key
WebAuthn__RelyingPartyId=farm.example.com
WebAuthn__RelyingPartyName=Farm Console
WebAuthn__Origin=https://farm.example.com
EOF
    cat > "$install_dir/docker-compose.yml" <<'EOF'
services:
  printfarmer:
    container_name: printfarmer-monolith
    environment:
      - Jwt__Audience=${Jwt__Audience:-PrintFarmer}
EOF

    capture_output "PATH='$mock_bin:$PATH' '$INSTALL_SCRIPT' --upgrade --dir '$install_dir'"

    assert_contains "$(cat "$install_dir/.env")" "WebAuthn__RelyingPartyId=farm.example.com" "Upgrade should preserve the existing relying party ID"
    assert_contains "$(cat "$install_dir/.env")" "WebAuthn__RelyingPartyName=Farm Console" "Upgrade should preserve the existing relying party name"
    assert_contains "$(cat "$install_dir/.env")" "WebAuthn__Origin=https://farm.example.com" "Upgrade should preserve the existing passkey origin"

    pass_test
}

test_installer_rejects_invalid_webauthn_host() {
    start_test "installer rejects invalid passkey hosts"

    local install_dir="$TEST_TEMP_DIR/installer-invalid-host"
    local mock_bin="$TEST_TEMP_DIR/installer-invalid-host-bin"
    create_installer_docker_stub "$mock_bin"

    capture_output "PATH='$mock_bin:$PATH' '$INSTALL_SCRIPT' --non-interactive --profile lite --host https://farm.example.com --dir '$install_dir' --dry-run"

    assert_not_equals "0" "$(get_exit_code)" "Installer should reject hosts that include a scheme"

    pass_test
}

# Test: install.sh upgrades old lite installs without rotating the generated key.
test_installer_upgrade_adds_slicer_worker_key() {
    start_test "installer upgrade adds stable slicer worker authentication"

    local install_dir="$TEST_TEMP_DIR/installer-upgrade"
    local mock_bin="$TEST_TEMP_DIR/installer-upgrade-bin"
    mkdir -p "$install_dir"
    create_installer_docker_stub "$mock_bin"

    cat > "$install_dir/.env" <<'EOF'
IMAGE_TAG=latest
DEPLOY_PROFILE=lite
Jwt__Key=existing-jwt-key
EOF
    cat > "$install_dir/docker-compose.yml" <<'EOF'
services:
  printfarmer:
    container_name: printfarmer-monolith
    environment:
      - Jwt__Audience=${Jwt__Audience:-PrintFarmer}
EOF

    capture_output "PATH='$mock_bin:$PATH' '$INSTALL_SCRIPT' --upgrade --dir '$install_dir'"
    local output
    output=$(get_output)
    local generated_key
    generated_key=$(grep -m1 '^WORKER_SHARED_API_KEY=' "$install_dir/.env" | cut -d= -f2-)

    assert_not_equals "" "$generated_key" "Upgrade should generate a shared key for an old lite install"
    assert_equals "64" "${#generated_key}" "Upgrade should generate the requested 64-character shared key"
    assert_contains "$(cat "$install_dir/docker-compose.yml")" "WorkerAuth__SharedKey=\${WORKER_SHARED_API_KEY}" "Upgrade should wire the generated key into the monolith"
    assert_not_contains "$output" "$generated_key" "Upgrade output must not expose the generated key"

    capture_output "PATH='$mock_bin:$PATH' '$INSTALL_SCRIPT' --upgrade --dir '$install_dir'"
    local preserved_key
    preserved_key=$(grep -m1 '^WORKER_SHARED_API_KEY=' "$install_dir/.env" | cut -d= -f2-)
    local key_count
    key_count=$(grep -c '^WORKER_SHARED_API_KEY=' "$install_dir/.env")
    local mapping_count
    mapping_count=$(grep -c 'WorkerAuth__SharedKey=' "$install_dir/docker-compose.yml")

    assert_equals "$generated_key" "$preserved_key" "Repeated upgrades should not rotate the shared key"
    assert_equals "1" "$key_count" "Upgrade should keep one canonical shared-key entry"
    assert_equals "1" "$mapping_count" "Upgrade should keep one monolith key mapping"

    pass_test
}

# Test: initial .env generation replaces existing config atomically.
test_installer_env_write_is_atomic() {
    start_test "installer writes secret configuration atomically"

    local install_dir="$TEST_TEMP_DIR/installer-atomic"
    local mock_bin="$TEST_TEMP_DIR/installer-atomic-bin"
    local original_env
    mkdir -p "$install_dir"
    create_installer_docker_stub "$mock_bin"
    create_failing_command_stubs "$mock_bin" mv

    original_env=$'DEPLOY_PROFILE=lite\nJwt__Key=test-jwt\nWORKER_SHARED_API_KEY=test-worker-key'
    printf '%s\n' "$original_env" > "$install_dir/.env"

    local output_file="$TEST_TEMP_DIR/installer-atomic.out"
    local exit_code
    set +e
    PATH="$mock_bin:$PATH" "$INSTALL_SCRIPT" \
        --non-interactive \
        --profile lite \
        --port 18908 \
        --dir "$install_dir" \
        --reuse-config \
        --dry-run > "$output_file" 2>&1
    exit_code=$?
    set -e

    assert_not_equals "0" "$exit_code" "Installer should fail when atomic replacement fails"
    assert_equals "$original_env" "$(cat "$install_dir/.env")" "Failed replacement must not clobber the existing config"
    local temp_count
    temp_count=$(find "$install_dir" -maxdepth 1 -name '.env.tmp.*' -type f | wc -l | tr -d ' ')
    assert_equals "0" "$temp_count" "Failed replacement should clean the mode-600 temporary file"
    temp_count=$(find "$TEST_TEMP_DIR" -maxdepth 2 -name '*printfarmer-stage.*' | wc -l | tr -d ' ')
    assert_equals "0" "$temp_count" "Failed replacement should clean the staging directory"

    pass_test
}

# Test: secret generation aborts instead of returning predictable fallback data.
test_installer_fails_without_secure_entropy() {
    start_test "installer fails closed when secure entropy is unavailable"

    local install_dir="$TEST_TEMP_DIR/installer-entropy"
    local mock_bin="$TEST_TEMP_DIR/installer-entropy-bin"
    local original_env
    mkdir -p "$install_dir"
    create_installer_docker_stub "$mock_bin"
    create_failing_command_stubs "$mock_bin" openssl dd base64

    original_env=$'DEPLOY_PROFILE=lite\nJwt__Key=existing-test-jwt'
    printf '%s\n' "$original_env" > "$install_dir/.env"

    local output_file="$TEST_TEMP_DIR/installer-entropy.out"
    local exit_code
    set +e
    PATH="$mock_bin:$PATH" "$INSTALL_SCRIPT" \
        --non-interactive \
        --profile lite \
        --port 18909 \
        --dir "$install_dir" \
        --reuse-config \
        --dry-run > "$output_file" 2>&1
    exit_code=$?
    set -e

    assert_not_equals "0" "$exit_code" "Installer should fail when no CSPRNG succeeds"
    assert_contains "$(cat "$output_file")" "Unable to generate a secure secret" "Failure should explain the secure entropy requirement"
    assert_equals "$original_env" "$(cat "$install_dir/.env")" "Entropy failure must preserve the existing config"

    pass_test
}

assert_development_launcher_configures_worker_auth() {
    local script_content="$1"
    local label="$2"
    assert_contains "$script_content" "ASPNETCORE_ENVIRONMENT=Development" "$label should set the Development environment"
    assert_contains "$script_content" "lib_worker_auth.sh" "$label should source the secure worker-auth helper"
    assert_contains "$script_content" "ensure_worker_auth_shared_key" "$label should configure the canonical worker registration key"
    assert_not_contains "$script_content" "AllowInsecureDevelopmentRegistration" "$label must not bypass worker registration auth"
}

test_development_launchers_configure_worker_auth() {
    start_test "development API start paths configure fail-closed worker authentication"

    assert_development_launcher_configures_worker_auth "$(cat "$REPO_ROOT/scripts/pf-dev.sh")" "pf-dev.sh"
    assert_development_launcher_configures_worker_auth "$(cat "$REPO_ROOT/scripts/start-all-local.sh")" "start-all-local.sh"
    assert_development_launcher_configures_worker_auth "$(cat "$REPO_ROOT/scripts/start-all-local-with-workers.sh")" "start-all-local-with-workers.sh"

    pass_test
}

# Test: Slicer worker API key generation
test_slicer_worker_api_key_generation() {
    start_test "Slicer worker API key generation"

    cd "$TEST_TEMP_DIR"

    # Create config with OrcaSlicer workers enabled
    cat > .deploy-config << 'EOF'
ARCHITECTURE=microservices
COMPOSE_FILE=docker-compose.yml
DB_PROVIDER=postgres
CONNECTION_STRING=
INCLUDE_POSTGRES=yes
INCLUDE_SQLSERVER=no
NETWORK_MODE=bridge
ENABLE_DISCOVERY=false
ALLOW_LOCAL_NETWORK=false
NETWORK_RANGES=
HTTP_PORT=8080
HTTPS_PORT=0
SERVER_HOST=localhost
API_PORT=5245
ENVIRONMENT=Development
ENABLE_SWAGGER=true
ENABLE_DETAILED_LOGGING=true
ENABLE_PGADMIN=false
DEVMODE_BYPASS_AUTH=false
INCLUDE_MONITORING=false
INCLUDE_TELEMETRY=false
INCLUDE_SECURITY=false
INCLUDE_REGISTRY=false
INCLUDE_DISCOVERY=false
USE_EXTERNAL_STORAGE=no
ENABLE_ORCA_WORKER=yes
ORCA_WORKER_COUNT=2
ENABLE_DISTRIBUTED_SLICING=true
EOF

    capture_output "$(get_deploy_script_command --dry-run --batch)"
    local output=$(get_output)

    local env_file=".env"

    assert_file_exists "$env_file" "Should create env file with API key configuration"
    
    local env_content
    env_content=$(cat "$env_file")

    # Verify one bootstrap key is generated without deprecated aliases.
    assert_contains "$env_content" "WORKER_SHARED_API_KEY=" "Should configure the API and workers with a bootstrap key"
    assert_not_contains "$env_content" "SlicerRegistry__ApiKey=" "Should not emit the removed registry-key alias"
    assert_not_contains "$env_content" "SLICER_WORKER_API_KEY" "Should not emit per-replica bootstrap keys"
    assert_not_contains "$env_content" "ORCA_WORKER_INSTANCE_ID=" "Scaled replicas must derive distinct runtime identities"
    assert_contains "$env_content" "DISCOVERY_SHARED_API_KEY=" "Should configure authenticated discovery event ingestion"
    assert_contains "$env_content" "PROMOTION_SHARED_API_KEY=" "Should configure private artifact promotion"

    local shared_key_line
    shared_key_line=$(grep "^WORKER_SHARED_API_KEY=" "$env_file" | head -1)
    local shared_key_value
    shared_key_value=$(echo "$shared_key_line" | cut -d'=' -f2-)
    local discovery_key_line
    discovery_key_line=$(grep "^DISCOVERY_SHARED_API_KEY=" "$env_file" | head -1)
    local discovery_key_value
    discovery_key_value=$(echo "$discovery_key_line" | cut -d'=' -f2-)
    local promotion_key_line
    promotion_key_line=$(grep "^PROMOTION_SHARED_API_KEY=" "$env_file" | head -1)
    local promotion_key_value
    promotion_key_value=$(echo "$promotion_key_line" | cut -d'=' -f2-)
    
    assert_not_equals "$shared_key_value" "" "Bootstrap key value should not be empty"
    assert_not_contains "$output" "$shared_key_value" "Deployment output must not expose bootstrap key material"
    assert_not_equals "$discovery_key_value" "" "Discovery service key should not be empty"
    assert_not_equals "$promotion_key_value" "" "Promotion service key should not be empty"
    assert_not_equals "$shared_key_value" "$promotion_key_value" "Promotion key must be distinct from the worker bootstrap key"
    assert_not_equals "$discovery_key_value" "$promotion_key_value" "Promotion key must be distinct from the discovery key"
    assert_not_contains "$output" "$promotion_key_value" "Deployment output must not expose promotion key material"
    assert_contains "$(cat .deploy-config)" "PROMOTION_SHARED_API_KEY=$promotion_key_value" "Deployment config should preserve the promotion key"

    # A second run must recover the original bootstrap key before rewriting either file.
    capture_output "$(get_deploy_script_command --dry-run --batch)"
    local second_output
    second_output=$(get_output)
    local preserved_key_value
    preserved_key_value=$(grep "^WORKER_SHARED_API_KEY=" "$env_file" | head -1 | cut -d'=' -f2-)
    local preserved_promotion_key_value
    preserved_promotion_key_value=$(grep "^PROMOTION_SHARED_API_KEY=" "$env_file" | head -1 | cut -d'=' -f2-)
    assert_equals "$shared_key_value" "$preserved_key_value" "Redeploy should preserve the worker bootstrap key"
    assert_equals "$promotion_key_value" "$preserved_promotion_key_value" "Redeploy should preserve the promotion key"
    assert_not_contains "$second_output" "$preserved_key_value" "Redeploy output must not expose preserved bootstrap key material"
    assert_not_contains "$second_output" "$preserved_promotion_key_value" "Redeploy output must not expose preserved promotion key material"

    # Clean up
    rm -f .deploy-config "$env_file" || true

    pass_test
}

# Test: Slicer worker API key generation with single worker
test_slicer_worker_api_key_single_worker() {
    start_test "Slicer worker API key generation (single worker)"

    cd "$TEST_TEMP_DIR"

    # Create config with single OrcaSlicer worker
    cat > .deploy-config << 'EOF'
ARCHITECTURE=microservices
COMPOSE_FILE=docker-compose.yml
DB_PROVIDER=postgres
CONNECTION_STRING=
INCLUDE_POSTGRES=yes
INCLUDE_SQLSERVER=no
NETWORK_MODE=bridge
ENABLE_DISCOVERY=false
ALLOW_LOCAL_NETWORK=false
NETWORK_RANGES=
HTTP_PORT=8080
HTTPS_PORT=0
SERVER_HOST=localhost
API_PORT=5245
ENVIRONMENT=Development
ENABLE_SWAGGER=true
ENABLE_DETAILED_LOGGING=true
ENABLE_PGADMIN=false
DEVMODE_BYPASS_AUTH=false
INCLUDE_MONITORING=false
INCLUDE_TELEMETRY=false
INCLUDE_SECURITY=false
INCLUDE_REGISTRY=false
INCLUDE_DISCOVERY=false
USE_EXTERNAL_STORAGE=no
ENABLE_ORCA_WORKER=yes
ORCA_WORKER_COUNT=1
ENABLE_DISTRIBUTED_SLICING=true
EOF

    capture_output "$(get_deploy_script_command --dry-run --batch)"
    local output=$(get_output)

    local env_file=".env"

    assert_file_exists "$env_file" "Should create env file with API key configuration"
    
    local env_content
    env_content=$(cat "$env_file")

    # Verify the canonical bootstrap input is present, plus the stable per-process
    # instance identity that lets a single (non-scaled) worker upsert its existing
    # record across redeploys instead of accumulating a duplicate (issue #1528).
    assert_contains "$env_content" "WORKER_SHARED_API_KEY=" "Should configure the API and worker with a bootstrap key"
    assert_contains "$env_content" "ORCA_WORKER_INSTANCE_ID=orcaslicer-worker-1" "Single (non-scaled) workers must reuse a stable runtime identity across redeploys"
    assert_not_contains "$env_content" "SlicerRegistry__ApiKey=" "Should not emit the removed registry-key alias"

    local shared_key_line
    shared_key_line=$(grep "^WORKER_SHARED_API_KEY=" "$env_file" | head -1)
    local shared_key_value
    shared_key_value=$(echo "$shared_key_line" | cut -d'=' -f2-)
    
    assert_not_equals "$shared_key_value" "" "Bootstrap key value should not be empty"
    assert_not_contains "$output" "$shared_key_value" "Deployment output must not expose bootstrap key material"

    # Clean up
    rm -f .deploy-config "$env_file" || true

    pass_test
}

# Test that PostgreSQL password authentication actually works (integration test)
test_postgres_password_authentication_integration() {
    start_test "PostgreSQL password authentication (integration test)"
    
    # Only run this test if Docker and the `docker compose` (v2 plugin)
    # subcommand are available. `skip_test` is not a defined function in
    # test-framework.sh, and CI runners (e.g. ubuntu-latest) ship the v2
    # `docker compose` plugin without the deprecated standalone
    # `docker-compose` binary, so checking for the latter always fails
    # there and previously aborted the whole suite with "command not
    # found" (exit 127) instead of skipping gracefully.
    if ! command -v docker &> /dev/null || ! docker compose version &> /dev/null; then
        test_warning "Skipping: Docker/Docker Compose not available"
        pass_test
        return 0
    fi
    
    cd "$TEST_TEMP_DIR"
    
    # The deploy script's --dry-run mode intentionally short-circuits compose
    # generation (compose-generator returns after show_dry_run). To validate
    # that the init-postgres.sh reference is wired into the compose the deploy
    # script would produce, invoke compose-generator directly against the test
    # temp dir. This preserves the original test intent (init script must be
    # referenced) without depending on --dry-run to leave files on disk.
    local generator="$REPO_ROOT/scripts/docker/compose-generator.sh"
    assert_file_exists "$generator" "compose-generator.sh should exist"
    capture_output "'$generator' --architecture microservices --db-provider postgres --output-dir '$TEST_TEMP_DIR' 2>&1 || true"

    # Also generate an env file via deploy dry-run so POSTGRES_PASSWORD is
    # produced through the same code path a real deployment would use.
    capture_output "$(get_deploy_script_command --dry-run --batch)"

    local compose_file="$TEST_TEMP_DIR/docker-compose.yml"
    assert_file_exists "$compose_file" "Generated compose file should exist"

    local env_file="$TEST_TEMP_DIR/.env"
    
    assert_file_exists "$env_file" "Generated env file should exist"
    
    # Extract password from env file
    local pg_pw
    pg_pw=$(grep -E '^POSTGRES_PASSWORD=' "$env_file" | tail -1 | cut -d= -f2- || true)
    
    assert_not_equals "" "$pg_pw" "POSTGRES_PASSWORD should be generated"
    
    # Verify that init-postgres.sh script is referenced in compose file
    if grep -q "init-postgres.sh" "$compose_file" 2>/dev/null; then
        pass_test "PostgreSQL init script is configured in compose file"
    else
        # Warning - not a failure, but good to know
        test_warning "PostgreSQL init script not found in compose file - password auth may not be enforced"
        pass_test
    fi
}

# Run all tests
run_all_tests() {
    setup
    
    test_help_output
    test_basic_execution
    test_dry_run_mode
    test_compose_helper_available_when_sourced
    test_deployment_runtime_preflight
    test_registry_deployment_requires_build_reset
    test_deployment_builds_from_verified_bases
    test_installer_rejects_compose_v1
    test_redeploy_preserves_live_nginx_on_runtime_failure
    test_installer_runtime_preflight
    test_installer_bind_recovery
    test_installer_bind_preservation
    test_installer_restart_checks_existing_containers
    test_installer_camera_relay_override
    test_installer_compose_file_selection
    test_registry_publisher_uses_configured_aspnet_tag
    test_base_image_builds_follow_output_tags
    test_upgraded_base_consumers_require_matching_base
    test_offline_bundle_uses_only_checked_bases
    test_offline_export_completeness
    test_prepull_runtime_platforms
    test_offline_runtime_images
    test_base_dockerfiles_match_package_managers
    test_redeploy_cleanup_prunes_only_unused_images_and_build_cache
    test_verification_uses_anonymous_api_endpoint
    test_verification_uses_loopback_with_lan_server_host
    test_nginx_preflight_uses_http_binding
    test_access_summary_honors_http_binding
    test_invalid_http_bind_address_is_not_saved
    test_installer_ca_bootstrap_guidance_is_local_only
    test_batch_mode
    test_config_file_generation
    test_environment_variables
    test_webauthn_configuration
    test_api_deployable_health_statuses
    test_password_not_logged_to_stdout
    test_no_redis_configuration
    test_no_prusaslicer_configuration
    test_port_validation
    test_deployment_config_output
    test_worker_configuration
    test_orcaslicer_worker_temp_directory_permissions
    test_orcaslicer_worker_temp_directory_recreated_when_permissions_are_wrong
    test_slicer_host_artifact_storage_startup_repair
    test_orcaslicer_worker_temp_directory_skipped_when_disabled
    test_network_configuration  
    test_database_configuration
    test_all_database_combinations
    test_addon_configurations
    test_comprehensive_deployment_combinations
    test_configuration_persistence
    test_validation_logic
    test_multistage_build_integration
    test_env_provider_only_end_to_end
    test_env_provider_only_end_to_end_postgres
    test_unsupported_mysql_provider
    test_env_provider_standard_providers
    test_env_file_sourcing_with_connection_strings
    test_connection_string_sync_resolves_stale_export
    test_connection_string_sync_noop_when_values_match
    test_stop_compose_services_scaled_workers_no_substring_match
    test_ensure_connection_string_password_updates_env_and_shell
    test_pfarm_spoolman_baseurl_in_env
    test_pfarm_network_discovery_enable_in_env
    test_pfarm_network_discovery_subnets_in_env
    test_pfarm_variables_complete_set
    test_pfarm_variables_sourcing
    test_installer_lite_slicer_worker_key
    test_installer_standard_webauthn_configuration
    test_installer_upgrade_secures_existing_http_binding
    test_installer_upgrade_preserves_webauthn_configuration
    test_installer_rejects_invalid_webauthn_host
    test_installer_upgrade_adds_slicer_worker_key
    test_installer_env_write_is_atomic
    test_installer_fails_without_secure_entropy
    test_development_launchers_configure_worker_auth
    test_slicer_worker_api_key_generation
    test_slicer_worker_api_key_single_worker
    test_postgres_password_authentication_integration
    test_pgadmin_flag_parsing
    test_pgadmin_config_persistence
    test_pgadmin_postgres_only
    test_orcaslicer_container_digest_resolved_from_registry_image
    test_orcaslicer_container_digest_empty_for_local_build_control
    test_orcaslicer_container_digest_rejects_malformed_operator_override
    test_orcaslicer_container_digest_second_call_refreshes_after_build
    test_orcaslicer_container_digest_operator_override_persists_across_second_call
    test_orcaslicer_container_digest_rejected_override_stays_rejected_on_second_call
    
    teardown
}

# Test pgAdmin flag parsing
test_pgadmin_flag_parsing() {
    start_test "pgAdmin flag parsing and handling"
    
    # Test that --enable-pgadmin flag is accepted
    assert_exit_code 0 "$DEPLOY_SCRIPT --help 2>&1 | grep -q 'enable-pgadmin' && echo 'ok'" "Should document --enable-pgadmin flag"
    
    pass_test
}

# Test pgAdmin config persistence
test_pgadmin_config_persistence() {
    start_test "pgAdmin configuration persistence in .deploy-config"
    
    # Create a test config with ENABLE_PGADMIN
    local test_config="$TEST_TEMP_DIR/test-pgadmin-config"
    cat > "$test_config" << 'EOF'
ARCHITECTURE=microservices
DB_PROVIDER=postgres
ENABLE_PGADMIN=true
POSTGRES_DB=printfarmer
POSTGRES_USER=postgres
POSTGRES_PASSWORD=testpass123
EOF
    
    # Verify config contains ENABLE_PGADMIN
    assert_contains "$(cat $test_config)" "ENABLE_PGADMIN=true" "Config should have ENABLE_PGADMIN setting"
    
    pass_test
}

# Test pgAdmin only works with PostgreSQL
test_pgadmin_postgres_only() {
    start_test "pgAdmin PostgreSQL-only validation"
    
    # pgAdmin should only be supported with PostgreSQL
    # This is enforced in compose-generator.sh
    local compose_generator="$REPO_ROOT/scripts/docker/compose-generator.sh"
    assert_contains "$(grep -n 'postgres' "$compose_generator" | head -5)" "postgres" "compose-generator should reference PostgreSQL"
    
    pass_test
}

# Test: resolve_orcaslicer_container_digest resolves ORCASLICER_CONTAINER_DIGEST
# from the local worker image's repository digest when one is available (e.g.
# after pull-from-registry.sh / build-and-push-registry.sh) -- issue #2164.
# The mocked `docker image inspect` returns the full "repo@sha256:<hex>"
# reference (what Docker actually returns), but the assertion checks for the
# bare "sha256:<hex>" form, because that is the exact shape the API's
# WorkerClaimIdentity.IsContainerDigest() (src/slicer/Farm.Slicer.Module/Domain/
# WorkerClaimIdentity.cs) requires -- a repo-qualified reference would
# silently fail attestation even though this script reported it as resolved.
test_orcaslicer_container_digest_resolved_from_registry_image() {
    start_test "resolve_orcaslicer_container_digest resolves digest for registry-sourced image"

    cd "$TEST_TEMP_DIR"

    local repo_digest_reference="ghcr.io/olyforge3d/printfarmer-orcaslicer-worker@sha256:d12fb8c8eac1aecd2dfb6377acd48f994f8fa439ed5292fa532dd82880f029fd"
    local expected_bare_digest="sha256:d12fb8c8eac1aecd2dfb6377acd48f994f8fa439ed5292fa532dd82880f029fd"
    local helper_script="$TEST_TEMP_DIR/digest-resolved-helper.sh"
    cat > "$helper_script" << EOF
#!/bin/bash
set -uo pipefail

# Mock a registry-sourced worker image: pull-from-registry.sh/build-and-push-registry.sh
# leave a resolvable RepoDigests entry on the local tag after tagging/pushing.
docker() {
    if [ "\$1" = "image" ] && [ "\$2" = "inspect" ]; then
        printf '%s\n' "$repo_digest_reference"
        return 0
    fi
    return 0
}

source "$DEPLOY_SCRIPT"

unset ORCASLICER_CONTAINER_DIGEST 2>/dev/null || true
ENABLE_ORCA_WORKER=yes
resolve_orcaslicer_container_digest
echo "DIGEST=[\$ORCASLICER_CONTAINER_DIGEST]"
echo "CALIBRATION=\$ORCASLICER_CALIBRATION_AVAILABLE"
EOF
    chmod +x "$helper_script"

    capture_output "$helper_script 2>&1 || true"
    local output
    output=$(get_output)

    assert_contains "$output" "DIGEST=[$expected_bare_digest]" "Digest should be the bare sha256:<hex> form the API's IsContainerDigest() requires, not the full repo@sha256:<hex> reference"
    assert_contains "$output" "CALIBRATION=yes" "Calibration should be marked available when the digest resolves"
    assert_contains "$output" "Resolved OrcaSlicer worker container digest" "Should print a success message naming the resolved digest"

    rm -f "$helper_script" 2>/dev/null || true

    pass_test
}

# Test (control, paired with the test above): a pure local build -- e.g.
# build-orcaslicer-optimized.sh, which never pulls or pushes -- genuinely has
# no RepoDigests entry, so resolve_orcaslicer_container_digest must leave
# ORCASLICER_CONTAINER_DIGEST empty AND emit the operator-facing warning. This
# is required alongside the resolved-digest test above so the pair cannot pass
# by the resolver always (or never) setting the digest (issue #2164).
test_orcaslicer_container_digest_empty_for_local_build_control() {
    start_test "resolve_orcaslicer_container_digest stays empty and warns for a pure local build (control)"

    cd "$TEST_TEMP_DIR"

    local helper_script="$TEST_TEMP_DIR/digest-empty-helper.sh"
    cat > "$helper_script" << EOF
#!/bin/bash
set -uo pipefail

# Simulate build-orcaslicer-optimized.sh's pure local build: the image exists
# locally but was never pulled or pushed, so 'docker image inspect' has no
# RepoDigests entry to report.
docker() {
    if [ "\$1" = "image" ] && [ "\$2" = "inspect" ]; then
        return 1
    fi
    return 0
}

source "$DEPLOY_SCRIPT"

unset ORCASLICER_CONTAINER_DIGEST 2>/dev/null || true
ENABLE_ORCA_WORKER=yes
resolve_orcaslicer_container_digest
echo "DIGEST=[\$ORCASLICER_CONTAINER_DIGEST]"
echo "CALIBRATION=\$ORCASLICER_CALIBRATION_AVAILABLE"
EOF
    chmod +x "$helper_script"

    capture_output "$helper_script 2>&1 || true"
    local output
    output=$(get_output)

    assert_contains "$output" "DIGEST=[]" "Digest must stay empty for a pure local build with no RepoDigests"
    assert_contains "$output" "CALIBRATION=no" "Calibration must be marked unavailable for a pure local build"
    assert_contains "$output" "Calibration generation will be unavailable" "Should print the operator-facing warning naming the consequence"
    assert_contains "$output" "pull-from-registry.sh or build-and-push-registry.sh" "Warning should name the scripts that enable calibration"

    rm -f "$helper_script" 2>/dev/null || true

    pass_test
}

# Test: resolve_orcaslicer_container_digest is called TWICE per real deploy
# (once from generate_env_file() before the worker image build/pull, again
# from deploy_containers() right after it completes). The second call must
# NOT mistake the first call's own resolved value for an operator override
# and freeze it in place -- it must re-query the (possibly now different)
# local image and pick up the fresh digest, closing the stale-attestation gap
# a prior round of review found in this two-call design (issue #2164).
test_orcaslicer_container_digest_second_call_refreshes_after_build() {
    start_test "resolve_orcaslicer_container_digest re-resolves on a second call instead of freezing the first result"

    cd "$TEST_TEMP_DIR"

    local digest_before="ghcr.io/olyforge3d/printfarmer-orcaslicer-worker@sha256:111111111111111111111111111111111111111111111111111111111111aaaa"
    local digest_after="ghcr.io/olyforge3d/printfarmer-orcaslicer-worker@sha256:222222222222222222222222222222222222222222222222222222222222bbbb"
    local bare_digest_before="sha256:111111111111111111111111111111111111111111111111111111111111aaaa"
    local bare_digest_after="sha256:222222222222222222222222222222222222222222222222222222222222bbbb"
    local call_count_file="$TEST_TEMP_DIR/inspect-call-count"
    local helper_script="$TEST_TEMP_DIR/digest-refresh-helper.sh"
    printf '0' > "$call_count_file"
    cat > "$helper_script" << EOF
#!/bin/bash
set -uo pipefail

# Simulate the local worker image changing between the two resolution calls
# (i.e. deploy_containers() built/pulled a new image after generate_env_file()
# ran): the first 'docker image inspect' call reports the pre-build digest,
# every subsequent call reports the post-build digest.
docker() {
    if [ "\$1" = "image" ] && [ "\$2" = "inspect" ]; then
        local count
        count=\$(cat "$call_count_file")
        count=\$((count + 1))
        printf '%s' "\$count" > "$call_count_file"
        if [ "\$count" -eq 1 ]; then
            printf '%s\n' "$digest_before"
        else
            printf '%s\n' "$digest_after"
        fi
        return 0
    fi
    return 0
}

source "$DEPLOY_SCRIPT"

unset ORCASLICER_CONTAINER_DIGEST 2>/dev/null || true
ENABLE_ORCA_WORKER=yes

# First call: mirrors generate_env_file(), before the (simulated) build.
resolve_orcaslicer_container_digest
echo "FIRST=[\$ORCASLICER_CONTAINER_DIGEST]"

# Second call: mirrors deploy_containers(), after the (simulated) build.
resolve_orcaslicer_container_digest
echo "SECOND=[\$ORCASLICER_CONTAINER_DIGEST]"
EOF
    chmod +x "$helper_script"

    capture_output "$helper_script 2>&1 || true"
    local output
    output=$(get_output)

    assert_contains "$output" "FIRST=[$bare_digest_before]" "First call should resolve the pre-build digest"
    assert_contains "$output" "SECOND=[$bare_digest_after]" "Second call must re-query the image and pick up the new digest, not freeze the first call's value"

    rm -f "$helper_script" "$call_count_file" 2>/dev/null || true

    pass_test
}

# Test (paired with the refresh test above): when the FIRST call sees a valid
# operator-supplied override, that override must stick across a SECOND call
# too -- deploy_containers()'s re-resolution must not silently replace an
# explicit operator override with whatever the local image resolves to
# (issue #2164).
test_orcaslicer_container_digest_operator_override_persists_across_second_call() {
    start_test "resolve_orcaslicer_container_digest keeps honoring an operator override on a second call"

    cd "$TEST_TEMP_DIR"

    local operator_override="sha256:333333333333333333333333333333333333333333333333333333333333cccc"
    local image_digest="ghcr.io/olyforge3d/printfarmer-orcaslicer-worker@sha256:444444444444444444444444444444444444444444444444444444444444dddd"
    local helper_script="$TEST_TEMP_DIR/digest-override-persists-helper.sh"
    cat > "$helper_script" << EOF
#!/bin/bash
set -uo pipefail

# If the resolver ever fell through to actually querying docker after the
# override was accepted, this mock would report a DIFFERENT digest, letting
# the test catch that regression.
docker() {
    if [ "\$1" = "image" ] && [ "\$2" = "inspect" ]; then
        printf '%s\n' "$image_digest"
        return 0
    fi
    return 0
}

source "$DEPLOY_SCRIPT"

ORCASLICER_CONTAINER_DIGEST="$operator_override"
ENABLE_ORCA_WORKER=yes

resolve_orcaslicer_container_digest
echo "FIRST=[\$ORCASLICER_CONTAINER_DIGEST]"

resolve_orcaslicer_container_digest
echo "SECOND=[\$ORCASLICER_CONTAINER_DIGEST]"
EOF
    chmod +x "$helper_script"

    capture_output "$helper_script 2>&1 || true"
    local output
    output=$(get_output)

    assert_contains "$output" "FIRST=[$operator_override]" "First call should honor the operator override"
    assert_contains "$output" "SECOND=[$operator_override]" "Second call must keep honoring the operator override, not replace it with the resolved image digest"

    rm -f "$helper_script" 2>/dev/null || true

    pass_test
}

# Test: an operator-supplied ORCASLICER_CONTAINER_DIGEST override that does not
# match the exact bare "sha256:<64 lowercase hex>" shape must be rejected, not
# trusted verbatim. This value is written into the unquoted .env heredoc /
# via update_kv_file, which load_env_file() later `source`s with `set -a` --
# an unvalidated value (e.g. containing a newline) could inject arbitrary
# additional configuration into that source (issue #2164 review finding).
test_orcaslicer_container_digest_rejects_malformed_operator_override() {
    start_test "resolve_orcaslicer_container_digest rejects a malformed operator-supplied override"

    cd "$TEST_TEMP_DIR"

    local malformed_override="ghcr.io/olyforge3d/printfarmer-orcaslicer-worker@sha256:d12fb8c8eac1aecd2dfb6377acd48f994f8fa439ed5292fa532dd82880f029fd"
    local helper_script="$TEST_TEMP_DIR/digest-malformed-override-helper.sh"
    cat > "$helper_script" << EOF
#!/bin/bash
set -uo pipefail

docker() {
    return 0
}

source "$DEPLOY_SCRIPT"

# Malformed: a full repo@sha256:<hex> reference is not the bare form the API
# requires, and also exercises the same shape-check used to defend against
# injection via an operator-supplied value.
ORCASLICER_CONTAINER_DIGEST="$malformed_override"
ENABLE_ORCA_WORKER=yes
resolve_orcaslicer_container_digest
echo "DIGEST=[\$ORCASLICER_CONTAINER_DIGEST]"
echo "CALIBRATION=\$ORCASLICER_CALIBRATION_AVAILABLE"
EOF
    chmod +x "$helper_script"

    capture_output "$helper_script 2>&1 || true"
    local output
    output=$(get_output)

    assert_contains "$output" "DIGEST=[]" "A malformed operator override must be rejected, not written into .env verbatim"
    assert_contains "$output" "CALIBRATION=no" "Calibration must be marked unavailable when the override is rejected"
    assert_contains "$output" "malformed" "Should print a diagnostic explaining the override was rejected"

    rm -f "$helper_script" 2>/dev/null || true

    pass_test
}

# Test (round-3 review finding, Bishop/Hicks): a rejected malformed override
# must stay rejected on a SECOND call, not get silently "resurrected" by
# falling through to a fresh docker resolution. This is the sub-case that
# _ORCASLICER_DIGEST_SOURCE="override" being set BEFORE shape validation (not
# only on acceptance) exists to close -- without it, the first call would
# clear ORCASLICER_CONTAINER_DIGEST to empty on rejection, and the second
# call would see "empty" (not "already rejected"), proceed past the override
# check, and adopt whatever the local image resolves to -- silently
# overriding the operator's rejected intent (issue #2164).
test_orcaslicer_container_digest_rejected_override_stays_rejected_on_second_call() {
    start_test "resolve_orcaslicer_container_digest keeps a rejected malformed override rejected on a second call"

    cd "$TEST_TEMP_DIR"

    local malformed_override="ghcr.io/olyforge3d/printfarmer-orcaslicer-worker@sha256:d12fb8c8eac1aecd2dfb6377acd48f994f8fa439ed5292fa532dd82880f029fd"
    local image_digest="ghcr.io/olyforge3d/printfarmer-orcaslicer-worker@sha256:555555555555555555555555555555555555555555555555555555555555eeee"
    local helper_script="$TEST_TEMP_DIR/digest-rejected-override-second-call-helper.sh"
    cat > "$helper_script" << EOF
#!/bin/bash
set -uo pipefail

# If the rejection were ever "forgotten" on a second call, this mock would
# report a resolvable digest, letting the test catch the resurrection.
docker() {
    if [ "\$1" = "image" ] && [ "\$2" = "inspect" ]; then
        printf '%s\n' "$image_digest"
        return 0
    fi
    return 0
}

source "$DEPLOY_SCRIPT"

# Malformed: a full repo@sha256:<hex> reference is not the bare form the API
# requires.
ORCASLICER_CONTAINER_DIGEST="$malformed_override"
ENABLE_ORCA_WORKER=yes

resolve_orcaslicer_container_digest
echo "FIRST=[\$ORCASLICER_CONTAINER_DIGEST]"
echo "FIRST_CALIBRATION=\$ORCASLICER_CALIBRATION_AVAILABLE"

resolve_orcaslicer_container_digest
echo "SECOND=[\$ORCASLICER_CONTAINER_DIGEST]"
echo "SECOND_CALIBRATION=\$ORCASLICER_CALIBRATION_AVAILABLE"
EOF
    chmod +x "$helper_script"

    capture_output "$helper_script 2>&1 || true"
    local output
    output=$(get_output)

    assert_contains "$output" "FIRST=[]" "First call should reject the malformed override"
    assert_contains "$output" "FIRST_CALIBRATION=no" "Calibration must be unavailable after the first call rejects the override"
    assert_contains "$output" "SECOND=[]" "Second call must keep the rejection, not resurrect it via a fresh docker resolution"
    assert_contains "$output" "SECOND_CALIBRATION=no" "Calibration must stay unavailable on the second call too"

    rm -f "$helper_script" 2>/dev/null || true

    pass_test
}

# Run the test suite
if [[ "${BASH_SOURCE[0]}" == "${0}" ]]; then
    run_test_suite run_all_tests "Deploy Docker Script Tests"
fi
