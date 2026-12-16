"""Stage the resolved Compose images before a no-build, no-pull startup."""

import argparse
import json
import re
import subprocess
import sys

from printfarmer_registry import (DIGEST_RE, RUNTIME_PINS_LABEL, MigrationError, Runner,
                                 TARGET_TO_COMPONENT, verify_dotnet_image)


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

    checked = set()
    pins = {}
    for name, service in candidates.items():
        image = service.get("image")
        if not image or image.startswith("-"):
            raise MigrationError("no explicit candidate image for %s" % name)
        platform = service.get("platform")
        build = service.get("build") or {}
        target = build.get("target")
        inspect = ["docker", "image", "inspect", "--format", "{{.Id}}", image]
        code, identity = runner.run(inspect, check=False)
        if code:
            if build:
                if not build_missing:
                    raise MigrationError("expected local image %s for %s after build" % (image, name))
                aspnet_tag = (build.get("args") or {}).get("ASPNET_TAG") or ""
                if aspnet_tag.endswith("-upgraded") and target != "frontend-runtime":
                    verify_dotnet_image(runner, "mcr.microsoft.com/dotnet/aspnet:" + aspnet_tag, platform)
                subprocess.run(compose + ["build", name], check=True, stdout=sys.stderr)
            else:
                # Bring in missing dependencies now, not during 'up'. Never
                # refresh a cached tag merely to perform an offline check.
                args = ["--platform", platform] if platform else []
                subprocess.run(["docker", "pull", *args, image], check=True, stdout=sys.stderr)
            code, identity = runner.run(inspect, check=False)
        identity = identity.strip()
        if code or not DIGEST_RE.fullmatch(identity):
            raise MigrationError("cannot resolve a local image ID for %s" % name)

        pins[name] = {"labels": {RUNTIME_PINS_LABEL: "v1"}}
        if (name in ("api", "printfarmer", "monolith", "slicer-host", "printer-discovery")
                or re.fullmatch(r"orcaslicer-worker(?:-[0-9]+|-previous)?", name)
                or target == "moonraker-emulator-runtime"
                or (target in TARGET_TO_COMPONENT and TARGET_TO_COMPONENT[target] != "frontend")):
            if (identity, platform) not in checked:
                verify_dotnet_image(runner, identity, platform, display_name=image)
                checked.add((identity, platform))
            pins[name]["image"] = identity
    # Only the pins travel on stdout, as an in-memory Compose override (-f -).
    return {"services": pins}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--image")
    parser.add_argument("--platform")
    parser.add_argument("--service", action="append", default=[])
    parser.add_argument("--build-missing", action="store_true")
    parser.add_argument("compose", nargs=argparse.REMAINDER)
    args = parser.parse_args()
    try:
        if args.image:
            verify_dotnet_image(Runner(), args.image, args.platform)
        elif args.compose[:2] == ["docker", "compose"]:
            print(json.dumps(preflight(args.compose, args.service, args.build_missing)))
        else:
            parser.error("provide --image or a docker compose command")
    except (MigrationError, OSError, subprocess.CalledProcessError, ValueError, KeyError) as error:
        sys.exit("Runtime preflight failed: %s" % error)


if __name__ == "__main__":
    main()
