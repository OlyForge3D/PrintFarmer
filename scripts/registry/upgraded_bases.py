"""Check upgraded Ubuntu, Node and nginx bases against the images they were built from.

Each upgraded base records its source image in the printfarmer-base-image label.
Builds from before that label always used the default tags, so an unlabelled
image is trusted only under its default name.

Usage:
  upgraded_bases.py check ARCHIVE [--expect IMAGE PINNED]
      exits 0 when the docker save archive holds no rejected upgraded base,
      3 (printing the reason) when it does, and 1 for archive read or
      structural validation errors.
      --expect also requires one saved image to carry both names, proving that
      IMAGE was saved as the checked image tagged PINNED. An OCI index.json
      must also give both names the same top-level target.
  upgraded_bases.py check ARCHIVE --export IMAGE PLATFORM PINNED
      also requires IMAGE to include PLATFORM in the saved archive. An OCI
      index with no selectable child is a validation error (1).
      Pass an empty PINNED for a standard fallback without a temporary tag.
  upgraded_bases.py pinned ARCHIVE
      prints the temporary pinned tags held by the archive: <repo>:upgraded-pinned-<id>,
      or <repo>:<source>-upgraded-pinned-<id> from earlier exports.
"""

import hashlib
import json
import os
import re
import sys
import tarfile
from contextlib import suppress

# tarfile supports uncompressed images even on Python builds without these codecs.
_ARCHIVE_READ_ERRORS = (OSError, EOFError, tarfile.TarError, ValueError, KeyError, TypeError, AttributeError)
with suppress(ImportError):
    import lzma
    _ARCHIVE_READ_ERRORS += (lzma.LZMAError,)
with suppress(ImportError):
    import zlib
    _ARCHIVE_READ_ERRORS += (zlib.error,)
if hasattr(tarfile.TarFile, "zstopen"):
    with suppress(ImportError):
        from compression import zstd
        _ARCHIVE_READ_ERRORS += (zstd.ZstdError,)

LABEL = "printfarmer-base-image"
IMAGE_NAME_ANNOTATION = "io.containerd.image.name"
LEGACY_DEFAULTS = {"ubuntu:24.04", "node:24-alpine", "nginx:alpine"}
SDK_REPO = "mcr.microsoft.com/dotnet/sdk"
BASE_ARGS = (("UBUNTU_TAG", "ubuntu"), ("NODE_TAG", "node"), ("NGINX_TAG", "nginx"), ("SDK_TAG", SDK_REPO))
DIGEST_RE = re.compile(r"^sha256:[0-9a-f]{64}$")
BASE_TAG_RE = re.compile(r"^(ubuntu|node|nginx):(.+?)-upgraded(-pinned-[0-9a-f]{64})?$")
PIN_TAG_RE = re.compile(r"^(ubuntu|node|nginx):upgraded-pinned-[0-9a-f]{64}$")


class _ArchiveValidationError(ValueError):
    """A fixed diagnostic safe to report without archive contents or paths."""


def source_tag(tag):
    while tag.endswith("-upgraded"):
        tag = tag[:-len("-upgraded")]
    return tag


def label_matches(repo, source, label):
    expected = "%s:%s" % (repo, source)
    return label == expected or (not label and expected in LEGACY_DEFAULTS)


def pinned_tag(identity):
    """The tag that names one checked image; its 80 characters fit any source tag."""
    return "upgraded-pinned-%s" % identity[len("sha256:"):]


def _normalize(name):
    if name.startswith(("docker.io/docker/dockerfile:", "index.docker.io/docker/dockerfile:")):
        return name.split("/", 1)[1]
    # Docker expands a single-component Hub repository into library/<repo>.
    # Never strip a mirror's hostname or an unrelated user namespace.
    return re.sub(r"^(?:(?:index\.)?docker\.io/)?(?:library/)?(?=[^/]+$)", "", name)


def _read_json(archive, name):
    member = archive.extractfile(name)
    if member is None:
        raise _ArchiveValidationError("archive member is not a file")
    return json.load(member)


def nginx_supported(value):
    """The frontend runtime installs packages with apk, so only Alpine nginx images work."""
    return "alpine" in source_tag(value)


def _index_targets(archive, export_name, platform):
    """Map each name in an OCI index.json to the digests it was saved as, or None without one."""
    try:
        index = _read_json(archive, "index.json")
    except KeyError:
        return None
    if index.get("schemaVersion") != 2 or not isinstance(index.get("manifests"), list):
        raise _ArchiveValidationError("invalid OCI index")
    targets = {}
    for descriptor in index["manifests"]:
        annotations = descriptor.get("annotations") or {}
        for key in (IMAGE_NAME_ANNOTATION, "org.opencontainers.image.ref.name"):
            name = annotations.get(key)
            if name:
                name = _normalize(name)
                if name == export_name and descriptor.get("platform") and _platform(descriptor["platform"]) != platform:
                    raise _ArchiveValidationError("OCI export target has a different platform")
                targets.setdefault(name, set()).add(descriptor["digest"])
    return targets


def _oci_blob(archive, digest):
    if not DIGEST_RE.fullmatch(digest):
        raise _ArchiveValidationError("invalid OCI digest")
    with archive.extractfile("blobs/" + digest.replace(":", "/")) as member:
        data = member.read()
    if "sha256:" + hashlib.sha256(data).hexdigest() != digest:
        raise _ArchiveValidationError("OCI blob digest mismatch")
    return json.loads(data)


def _buildkit_attestation(child):
    # BuildKit uses unknown/unknown for non-runnable provenance and SBOMs.
    # Neither an unknown platform nor the annotation alone exempts an image.
    platform = child.get("platform") or {}
    annotations = child.get("annotations") or {}
    return (annotations.get("vnd.docker.reference.type") == "attestation-manifest"
            and platform.get("os") == "unknown" and platform.get("architecture") == "unknown"
            and child.get("mediaType") == "application/vnd.oci.image.manifest.v1+json")


def _canonical_platform(value):
    """Only containerd aliases of the two supported Linux baselines match."""
    if not isinstance(value, str):
        return None
    if re.fullmatch(r"linux/(arm64|aarch64)(/(8|v8|v8\.0))?", value):
        return "linux/arm64"
    if re.fullmatch(r"linux/(amd64|x86_64|x86-64)(/v1)?", value):
        return "linux/amd64"
    return None


def _platform(config):
    variant = config.get("variant", "")
    arch = config.get("architecture")
    if not isinstance(variant, str) or not isinstance(arch, str) or "/" in arch or config.get("os") != "linux":
        return None
    value = "linux/" + arch
    return _canonical_platform(value if variant == "" else "%s/%s" % (value, variant))


def _oci_configs(archive, targets, selected, require_all):
    """Follow nested platform indexes, not just docker save's host manifest."""
    pending = {(digest, True) for digest in targets}
    seen = set()
    while pending:
        digest, eligible = pending.pop()
        seen.add((digest, eligible))
        document = _oci_blob(archive, digest)
        if document.get("schemaVersion") != 2 or ("config" in document) == ("manifests" in document):
            raise _ArchiveValidationError("invalid OCI target")
        if "config" in document:
            config = _oci_blob(archive, document["config"]["digest"])
            if not isinstance(config.get("config"), dict):
                raise _ArchiveValidationError("missing OCI image config")
            yield config, eligible
        else:
            children = document["manifests"]
            if not isinstance(children, list):
                raise _ArchiveValidationError("invalid OCI index")
            # A standard pull can retain the upstream index without downloading
            # other architectures. Upgraded labels still require every child.
            images = set()
            has_image = False
            for child in children:
                if _buildkit_attestation(child):
                    continue
                has_image = True
                matches = eligible and (not selected or not child.get("platform")
                                        or _platform(child["platform"]) == selected)
                if require_all or matches:
                    images.add((child["digest"], matches))
            if not has_image:
                raise _ArchiveValidationError("OCI index has no image")
            if not images:
                raise _ArchiveValidationError("OCI index lacks the requested platform %s" % selected)
            pending.update(images - seen)


def _base_problem(name, config):
    repo, source, _ = BASE_TAG_RE.fullmatch(name).groups()
    label = ((config.get("config") or {}).get("Labels") or {}).get(LABEL) or ""
    if not label_matches(repo, source, label):
        return "%s is not verifiably built from %s:%s" % (name, repo, source)
    return None


def archive_problem(path, expect=None, export=None):
    """Return None when the archive holds only verified upgraded bases, otherwise the reason."""
    if expect is not None:
        expect = tuple(_normalize(name) for name in expect)
    export_name, platform = (_normalize(export[0]), _canonical_platform(export[1])) if export else (None, None)
    if export and not platform:
        return "unsupported export platform: %s" % export[1]

    with tarfile.open(path) as archive:
        manifest = _read_json(archive, "manifest.json")
        if not isinstance(manifest, list):
            raise _ArchiveValidationError("manifest.json is not a list")
        entries = [[_normalize(name) for name in entry.get("RepoTags") or []] for entry in manifest]
        targets = _index_targets(archive, export_name, platform)
        if expect is not None:
            # manifest.json groups names by the host platform's manifest, so a tag
            # moved to an index holding the checked image would still share an
            # entry with the pinned tag. index.json keeps each name's own target.
            if targets is not None:
                saved = targets.get(expect[0], set()) | targets.get(expect[1], set())
                if not targets.get(expect[0]) or not targets.get(expect[1]) or len(saved) != 1:
                    return "%s was saved from an image other than the one checked" % expect[0]
            holding = [names for names in entries if expect[0] in names]
            if not holding:
                return "%s is not in the archive" % expect[0]
            if any(expect[1] not in names for names in holding):
                return "%s was saved from an image other than the one checked" % expect[0]
        if targets is not None:
            # Both Docker archive readers must restore the same upgraded names,
            # including the temporary tags removed after a successful load.
            def upgraded(names):
                return {name for name in names if BASE_TAG_RE.fullmatch(name) or PIN_TAG_RE.fullmatch(name)}

            if upgraded(targets) != upgraded(name for names in entries for name in names):
                return "OCI and Docker upgraded image names disagree"
            checked_names = upgraded(targets)
            if export_name:
                if export_name not in targets:
                    return "%s is not in the OCI index" % export_name
                checked_names.add(export_name)
            for name in checked_names:
                pin = PIN_TAG_RE.fullmatch(name)
                if pin:
                    if not any(base.startswith(pin.group(1) + ":") and BASE_TAG_RE.fullmatch(base)
                               and targets[base] == targets[name] for base in targets):
                        return "%s is a temporary tag without its upgraded base" % name
                    continue
                compatible = False
                is_base = BASE_TAG_RE.fullmatch(name)
                for config, eligible in _oci_configs(archive, targets[name], platform, require_all=bool(is_base)):
                    if is_base:
                        problem = _base_problem(name, config)
                        if problem:
                            return problem
                    if name == export_name and eligible and _platform(config) == platform:
                        compatible = True
                if name == export_name and not compatible:
                    return "%s lacks %s in the OCI index" % (name, platform)
        compatible = False
        for entry, names in zip(manifest, entries):
            bases = [(name, BASE_TAG_RE.fullmatch(name)) for name in names]
            bases = [(name, match) for name, match in bases if match]
            # A pinned tag names no source, so it is only trusted beside the
            # upgraded tag whose label is checked below.
            for name in names:
                pin = PIN_TAG_RE.match(name)
                if pin and not any(match.group(1) == pin.group(1) for _, match in bases):
                    return "%s is a temporary tag without its upgraded base" % name
            if not bases and export_name not in names:
                continue
            config = _read_json(archive, entry["Config"])
            if export_name in names and _platform(config) == platform:
                compatible = True
            for name, _ in bases:
                problem = _base_problem(name, config)
                if problem:
                    return problem
        if export_name and not compatible:
            return "%s lacks %s in the Docker manifest" % (export_name, platform)
    return None


def pinned_archive_tags(path):
    with tarfile.open(path) as archive:
        manifest = _read_json(archive, "manifest.json")
    tags = []
    for entry in manifest:
        for name in entry.get("RepoTags") or []:
            name = _normalize(name)
            match = BASE_TAG_RE.match(name)
            if PIN_TAG_RE.match(name) or (match and match.group(3)):
                tags.append(name)
    return tags


def _compose_default_platform(runner, compose):
    if "DOCKER_DEFAULT_PLATFORM" in os.environ:
        return os.environ["DOCKER_DEFAULT_PLATFORM"]
    # Compose may also take its default from --env-file. Keep the project
    # environment in memory and never log it, even when the command fails.
    code, text = runner.run(compose + ["config", "--environment"], check=False)
    if code:
        return None
    values = [line.partition("=")[2] for line in text.splitlines() if line.startswith("DOCKER_DEFAULT_PLATFORM=")]
    if not values:
        return ""  # No default: the integrated builder uses its native platform.
    return values[0] if len(values) == 1 else None


def matches_build_platform(runner, repo, identity, compose, services, requested=None):
    """Check the immutable image against the stage that consumes it in Dockerfile.multistage."""
    # Only the integrated Docker builder can consume the local daemon's pins.
    code, details = runner.run(["docker", "buildx", "inspect"], check=False)
    if code or not re.search(r"^Driver:[ \t]+docker[ \t]*$", details, re.MULTILINE):
        return False
    fmt = "{{.Os}}/{{.Architecture}}{{with .Variant}}/{{.}}{{end}}"
    code, image = runner.run(["docker", "image", "inspect", "--format", fmt, identity], check=False)
    image = _canonical_platform(image.strip())
    if code or not image:
        return False
    if repo == "ubuntu":
        return image == "linux/amd64"  # orcaslicer-binaries is always amd64.

    # The shell passes one nginx argument to every frontend in the build.
    # A single image ID cannot satisfy multiple target platforms.
    if repo == "nginx":
        if not services or (requested and _canonical_platform(requested) != image):
            return False
        default = requested
        if not default and any(not service.get("platform") for service in services):
            default = _compose_default_platform(runner, compose)
            if default is None:
                return False
        needs_native = False
        for service in services:
            platforms = (service.get("build") or {}).get("platforms") or []
            if platforms and (not isinstance(platforms, list) or len(platforms) != 1
                              or _canonical_platform(platforms[0]) != image):
                return False
            target = service.get("platform") or default
            if target and _canonical_platform(target) != image:
                return False
            if not target and not platforms:
                needs_native = True
        if not needs_native:
            return True
    elif repo not in ("node", SDK_REPO):
        return False

    # Node and the SDK compile on BUILDPLATFORM, independent of the requested target.
    code, host = runner.run(["docker", "info", "--format", "{{.OSType}}/{{.Architecture}}"], check=False)
    return not code and image == _canonical_platform(host.strip())


def pin_build_base(runner, repo, value, compose, service):
    """Return the build argument value for a base named VALUE, and any temporary tag to remove.

    A verified upgraded base is tagged by its checked image ID so the build uses
    that image even if the upgraded tag moves; anything else uses the standard base.
    """
    source = source_tag(value)
    upgraded = "%s:%s-upgraded" % (repo, source)
    code, record = runner.run(["docker", "image", "inspect", "--format",
                               '{{.Id}}|{{index .Config.Labels "%s"}}' % LABEL, upgraded], check=False)
    if code:
        return source, None
    identity, _, label = record.strip().partition("|")
    if label == "<no value>":
        label = ""
    tag = pinned_tag(identity) if DIGEST_RE.fullmatch(identity) else None
    # SDK images have no companion source label. They still need a checked native ID.
    if tag is None or (repo != SDK_REPO and not label_matches(repo, source, label)):
        print("Ignoring %s: it is not verifiably built from %s:%s. Remove it and rebuild with --prepare-offline."
              % (upgraded, repo, source), file=sys.stderr)
        return source, None
    if not matches_build_platform(runner, repo, identity, compose, [service]):
        print("Ignoring %s: cannot confirm the local image matches the build stage platform." % upgraded,
              file=sys.stderr)
        return source, None
    code, _ = runner.run(["docker", "tag", identity, "%s:%s" % (repo, tag)], check=False)
    if code:
        print("Ignoring %s: could not pin the checked image %s." % (upgraded, identity), file=sys.stderr)
        return source, None
    return tag, "%s:%s" % (repo, tag)


def main(argv):
    command = argv[0] if argv else ""
    try:
        if len(argv) == 2 and command == "pinned":
            for tag in pinned_archive_tags(argv[1]):
                print(tag)
            return 0
        if command == "check" and len(argv) >= 2:
            if len(argv) == 6 and argv[2] == "--export":
                expect = (argv[3], argv[5]) if argv[5] else None
                problem = archive_problem(argv[1], expect, (argv[3], argv[4]))
            elif len(argv) == 2 or (len(argv) == 5 and argv[2] == "--expect"):
                problem = archive_problem(argv[1], argv[3:5] or None)
            else:
                print(__doc__, file=sys.stderr)
                return 2
            if problem:
                print(problem)
                return 3
            return 0
    except _ArchiveValidationError as error:
        print(error, file=sys.stdout if command == "check" else sys.stderr)
        return 1
    except _ARCHIVE_READ_ERRORS as error:
        # Only a check reports why; pinned prints nothing but tags.
        print("it cannot be read as a Docker image archive (%s)" % error.__class__.__name__,
              file=sys.stdout if command == "check" else sys.stderr)
        return 1
    print(__doc__, file=sys.stderr)
    return 2


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
