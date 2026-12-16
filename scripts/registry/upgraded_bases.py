"""Check upgraded Ubuntu, Node and nginx bases against the images they were built from.

Each upgraded base records its source image in the printfarmer-base-image label.
Builds from before that label always used the default tags, so an unlabelled
image is trusted only under its default name.

Usage:
  upgraded_bases.py check ARCHIVE [--expect IMAGE PINNED]
      exits 0 when the docker save archive holds no rejected upgraded base,
      3 (printing the reason) when it does, and 1 when it cannot be read.
      --expect also requires one saved image to carry both names, proving that
      IMAGE was saved as the checked image tagged PINNED. An OCI index.json
      must also give both names the same top-level target.
  upgraded_bases.py pinned ARCHIVE
      prints the temporary pinned tags held by the archive: <repo>:upgraded-pinned-<id>,
      or <repo>:<source>-upgraded-pinned-<id> from earlier exports.
"""

import json
import re
import sys
import tarfile

LABEL = "printfarmer-base-image"
IMAGE_NAME_ANNOTATION = "io.containerd.image.name"
LEGACY_DEFAULTS = {"ubuntu:24.04", "node:24-alpine", "nginx:alpine"}
BASE_ARGS = (("UBUNTU_TAG", "ubuntu"), ("NODE_TAG", "node"), ("NGINX_TAG", "nginx"))
DIGEST_RE = re.compile(r"^sha256:[0-9a-f]{64}$")
BASE_TAG_RE = re.compile(r"^(?:docker\.io/library/)?(ubuntu|node|nginx):(.+?)-upgraded(-pinned-[0-9a-f]{64})?$")
PIN_TAG_RE = re.compile(r"^(?:docker\.io/library/)?(ubuntu|node|nginx):upgraded-pinned-[0-9a-f]{64}$")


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
    return name[len("docker.io/library/"):] if name.startswith("docker.io/library/") else name


def _read_json(archive, name):
    member = archive.extractfile(name)
    if member is None:
        raise ValueError("%s is not a file" % name)
    return json.load(member)


def nginx_supported(value):
    """The frontend runtime installs packages with apk, so only Alpine nginx images work."""
    return "alpine" in source_tag(value)


def _index_targets(archive):
    """Map each name in an OCI index.json to the digests it was saved as, or None without one."""
    try:
        index = _read_json(archive, "index.json")
    except KeyError:
        return None
    targets = {}
    for descriptor in index.get("manifests") or []:
        name = (descriptor.get("annotations") or {}).get(IMAGE_NAME_ANNOTATION)
        if name:
            targets.setdefault(_normalize(name), set()).add(descriptor.get("digest"))
    return targets


def archive_problem(path, expect=None):
    """Return None when the archive holds only verified upgraded bases, otherwise the reason."""
    with tarfile.open(path) as archive:
        manifest = _read_json(archive, "manifest.json")
        if not isinstance(manifest, list):
            raise ValueError("manifest.json is not a list")
        entries = [[_normalize(name) for name in entry.get("RepoTags") or []] for entry in manifest]
        if expect is not None:
            # manifest.json groups names by the host platform's manifest, so a tag
            # moved to an index holding the checked image would still share an
            # entry with the pinned tag. index.json keeps each name's own target.
            targets = _index_targets(archive)
            if targets is not None:
                saved = targets.get(expect[0], set()) | targets.get(expect[1], set())
                if not targets.get(expect[0]) or not targets.get(expect[1]) or len(saved) != 1:
                    return "%s was saved from an image other than the one checked" % expect[0]
            holding = [names for names in entries if expect[0] in names]
            if not holding:
                return "%s is not in the archive" % expect[0]
            if any(expect[1] not in names for names in holding):
                return "%s was saved from an image other than the one checked" % expect[0]
        for entry, names in zip(manifest, entries):
            bases = [(name, BASE_TAG_RE.match(name)) for name in names]
            bases = [(name, match) for name, match in bases if match]
            # A pinned tag names no source, so it is only trusted beside the
            # upgraded tag whose label is checked below.
            for name in names:
                pin = PIN_TAG_RE.match(name)
                if pin and not any(match.group(1) == pin.group(1) for _, match in bases):
                    return "%s is a temporary tag without its upgraded base" % name
            if not bases:
                continue
            config = _read_json(archive, entry["Config"])
            label = ((config.get("config") or {}).get("Labels") or {}).get(LABEL) or ""
            for name, match in bases:
                repo, source = match.group(1), match.group(2)
                if not label_matches(repo, source, label):
                    return "%s is not verifiably built from %s:%s" % (name, repo, source)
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


def pin_build_base(runner, repo, value):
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
    if tag is None or not label_matches(repo, source, label):
        print("Ignoring %s: it is not verifiably built from %s:%s. Remove it and rebuild with --prepare-offline."
              % (upgraded, repo, source), file=sys.stderr)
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
        if len(argv) in (2, 5) and command == "check" and (len(argv) == 2 or argv[2] == "--expect"):
            problem = archive_problem(argv[1], tuple(argv[3:5]) if len(argv) == 5 else None)
            if problem:
                print(problem)
                return 3
            return 0
    except (OSError, tarfile.TarError, ValueError, KeyError, TypeError, AttributeError) as error:
        # Only a check reports why; pinned prints nothing but tags.
        print("it cannot be read as a Docker image archive (%s)" % error.__class__.__name__,
              file=sys.stdout if command == "check" else sys.stderr)
        return 1
    print(__doc__, file=sys.stderr)
    return 2


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
