"""Stage the resolved Compose images before a no-build, no-pull startup."""

import argparse
import json
import re
import subprocess
import sys

from printfarmer_registry import (DIGEST_RE, RUNTIME_PINS_LABEL, MigrationError, Runner,
                                 TARGET_TO_COMPONENT, verify_dotnet_image)
from upgraded_bases import BASE_ARGS, matches_build_platform, nginx_supported, pin_build_base

# The first Compose release whose compose-go applies !reset to every service (v1.14.0).
RESET_COMPOSE_VERSION = "2.19.0"


def check_registry_services(compose, services):
    """Fail unless Compose removed the build definitions of the registry SERVICES.

    Registry overrides clear them with build: !reset null. Older Compose
    releases keep them (2.18 for only some services), so a service could be
    built locally, or fail to build, instead of using its registry image.
    """
    code, text = Runner().run(compose + ["config", "--format", "json"], check=False)
    if code:
        raise MigrationError("could not resolve the deployment's Compose configuration")
    candidates = json.loads(text)["services"]
    retained = sorted(name for name in services if (candidates.get(name) or {}).get("build"))
    if retained:
        raise MigrationError(
            "Docker Compose kept the build definitions of %s despite the registry override's "
            "'build: !reset null'. Registry deployments need Docker Compose %s or newer; upgrade "
            "Docker Compose, or deploy without --use-registry to build locally."
            % (", ".join(retained), RESET_COMPOSE_VERSION))


def build_base_compatible(compose, repo, identity, platform):
    """Check a shell build's candidate before it is tagged for the whole project."""
    runner = Runner()
    frontends = []
    if repo == "nginx":
        code, text = runner.run(compose + ["config", "--format", "json"], check=False)
        if code:
            raise MigrationError("could not resolve the frontend build platform")
        frontends = [service for service in json.loads(text)["services"].values()
                     if (service.get("build") or {}).get("target") == "frontend-runtime"]
    return matches_build_platform(runner, repo, identity, compose, frontends, platform)


def build_service(runner, compose, name, service):
    """Build NAME from verified bases, whatever upgraded tags the Compose file names."""
    build_args = service["build"].get("args") or {}
    options = []
    pinned = []
    try:
        for arg, repo in BASE_ARGS:
            value = build_args.get(arg) or ""
            if value.endswith("-upgraded"):
                tag, temporary = pin_build_base(runner, repo, value, compose, service)
                options += ["--build-arg", "%s=%s" % (arg, tag)]
                if temporary:
                    pinned.append(temporary)
        subprocess.run(compose + ["build", *options, name], check=True, stdout=sys.stderr)
    finally:
        for image in pinned:
            runner.run(["docker", "image", "rm", image], check=False)


def preflight(compose, services, build_missing):
    runner = Runner()
    # Compose includes dependencies of the requested services. Keep its resolved
    # config (including credentials) in memory and never log it.
    code, text = runner.run(compose + ["config", "--format", "json", *services], check=False)
    if code:
        raise MigrationError("could not resolve the deployment's Compose images")
    candidates = json.loads(text)["services"]
    if not candidates or (not services and not {"api", "printfarmer", "monolith"}.intersection(candidates)):
        raise MigrationError("no application service in the resolved Compose configuration")
    if not set(services).issubset(candidates):
        raise MigrationError("requested service missing from resolved Compose configuration")

    # A non-Alpine frontend can be used from cache but never built. Check
    # every such dependency before mutating the cache for an earlier service.
    cache_only = {}
    for name, service in candidates.items():
        image = service.get("image")
        if not image or image.startswith("-"):
            raise MigrationError("no explicit candidate image for %s" % name)
        build = service.get("build") or {}
        if build_missing and build.get("target") == "frontend-runtime":
            tag = (build.get("args") or {}).get("NGINX_TAG") or "alpine"
            if not nginx_supported(tag):
                cache_only[name] = ("NGINX_TAG=%s is not an Alpine nginx image. The frontend runtime installs "
                                    "packages with apk; use a tag such as alpine or 1.27-alpine." % tag)
                code, identity = runner.run(["docker", "image", "inspect", "--format", "{{.Id}}", image], check=False)
                if code or not DIGEST_RE.fullmatch(identity.strip()):
                    raise MigrationError(cache_only[name])

    checked = set()
    pins = {}
    for name, service in candidates.items():
        image = service["image"]
        platform = service.get("platform")
        build = service.get("build") or {}
        target = build.get("target")
        inspect = ["docker", "image", "inspect", "--format", "{{.Id}}", image]
        code, identity = runner.run(inspect, check=False)
        if code:
            if build:
                if not build_missing:
                    raise MigrationError("expected local image %s for %s after build" % (image, name))
                if name in cache_only:
                    raise MigrationError(cache_only[name])
                build_args = build.get("args") or {}
                aspnet_tag = build_args.get("ASPNET_TAG") or ""
                if aspnet_tag.endswith("-upgraded") and target != "frontend-runtime":
                    verify_dotnet_image(runner, "mcr.microsoft.com/dotnet/aspnet:" + aspnet_tag, platform)
                build_service(runner, compose, name, service)
            else:
                # Bring in missing dependencies now, not during 'up'. Never
                # refresh a cached tag merely to perform an offline check.
                args = ["--platform", platform] if platform else []
                subprocess.run(["docker", "pull", *args, image], check=True, stdout=sys.stderr)
            code, identity = runner.run(inspect, check=False)
        identity = identity.strip()
        if code or not DIGEST_RE.fullmatch(identity):
            raise MigrationError("cannot resolve a local image ID for %s" % name)

        if (name in ("api", "printfarmer", "monolith", "slicer-host", "printer-discovery")
                or re.fullmatch(r"orcaslicer-worker(?:-[0-9]+|-previous)?", name)
                or target == "moonraker-emulator-runtime"
                or (target in TARGET_TO_COMPONENT and TARGET_TO_COMPONENT[target] != "frontend")):
            if (identity, platform) not in checked:
                verify_dotnet_image(runner, identity, platform, display_name=image)
                checked.add((identity, platform))
            pins[name] = {"image": identity, "labels": {RUNTIME_PINS_LABEL: "v1"}}
    # A targeted infrastructure-only deploy needs no stdin Compose file.
    return {"services": pins} if pins else None


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--image")
    parser.add_argument("--platform")
    parser.add_argument("--check-build-base", nargs=2, metavar=("REPO", "IMAGE_ID"))
    parser.add_argument("--service", action="append", default=[])
    parser.add_argument("--build-missing", action="store_true")
    parser.add_argument("--registry-service", action="append", default=[],
                        help="only check that Compose removed this registry service's build definition")
    parser.add_argument("compose", nargs=argparse.REMAINDER)
    args = parser.parse_args()
    try:
        if args.image:
            verify_dotnet_image(Runner(), args.image, args.platform)
        elif args.compose[:2] == ["docker", "compose"] and args.check_build_base:
            if not build_base_compatible(args.compose, *args.check_build_base, args.platform):
                sys.exit(1)  # The shell reports the fallback with the original image name.
        elif args.compose[:2] == ["docker", "compose"] and args.registry_service:
            check_registry_services(args.compose, args.registry_service)
        elif args.compose[:2] == ["docker", "compose"]:
            print(json.dumps(preflight(args.compose, args.service, args.build_missing)))
        else:
            parser.error("provide --image or a docker compose command")
    except (MigrationError, OSError, subprocess.CalledProcessError, ValueError, KeyError) as error:
        sys.exit("Runtime preflight failed: %s" % error)


if __name__ == "__main__":
    main()
