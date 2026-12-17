"""Offline review of one family and one source at a time, never a catalog pass."""
import json
import math
import sys
from pathlib import Path

DIRECTIONS = {"left": (-1, 0), "right": (1, 0), "up": (0, -1), "down": (0, 1)}
MATERIAL = "inventory.filter.material.PETG"
DONE = "jobList.history.done"


def node(item):
    frame = tuple(item["frame"])
    require(len(frame) == 4 and all(math.isfinite(x) for x in frame)
            and min(frame[2:]) > 0, "invalid accessible frame")
    return item["role"], item["id"], item["label"], frame


def signature(state):
    return (node(state["generic"]), node(state["identifier"]), state["window"], state["job"], state["bar"])


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def edge(record, direction):
    rows = record["samples"]
    require(record["completed"] is True and not record.get("unstable") and 4 <= len(rows) <= 12, "incomplete edge")
    center = record["center"]
    scale = record["scale"]
    require(1 <= scale <= 4 and all(math.isfinite(v) for v in center), "unknown pixel conversion")
    direct, identified, *_ = signature(record["origin"])
    require(len(record["byID"]) == 1 and node(record["byID"][0]) == identified
            and identified[1:3] == (DONE, "Done"), "no unique Done by ID")
    require(len(record["byLabel"]) == 1 and node(record["byLabel"][0]) == direct
            and direct[2] == "Done", "generic lookup ambiguous")
    bounds = identified[-1]
    require(center == [bounds[0] + bounds[2]/2, bounds[1] + bounds[3]/2], "changed center")
    hits, misses = [], []
    count = 0
    for i, row in enumerate(rows):
        mode = "identifier" if i == len(rows)-1 else "generic" if i == len(rows)-2 else "coordinate"
        require(row["mode"] == mode, "unexpected activation mode")
        distance, outcome = row["distance"], row["outcome"]
        require(math.isfinite(distance) and 0 <= distance <= 80, "invalid distance")
        require(outcome in ("done","miss"), "unresolved outcome: "+outcome)
        for state in ("before","after"):
            require(signature(row[state]) == signature(record["origin"]) and
                    all(row[state][kind]["hit"] is True for kind in ("identifier","generic")), "unstable or hidden query")
        if mode == "coordinate":
            require(all(abs(origin + distance*delta - row[coord]) < 0.001
                        for origin, delta, coord in zip(center, DIRECTIONS[direction], ("x", "y"))), "tap coordinate shifted")
        if i == 0 or mode != "coordinate":
            require(distance == 0 and outcome == "done", "center, generic or ID control failed")
        elif i == 1:
            require(distance > 0, "missing outer tap")
        else:
            require(misses and abs(distance - (max(hits)+min(misses))/2) < 0.001, "invalid bisect")
        if outcome == "done":
            count += 1
            require(row.get("queueActive") is True and row.get("reopened") is True
                    and row["signal"] == f"Done actions: {count}", "non-causal dismissal or absent reopen")
            hits.append(distance)
        else:
            require(not row.get("reopened") and not row.get("queueActive") and not row["signal"], "not a safe History miss")
            misses.append(distance)
    lower = max(hits)
    upper = min(misses) if misses else None
    if upper is not None:
        require(0 < upper - lower <= 0.501, "unbracketed or non-monotone taps")
    return lower, upper


def history(records, size):
    rows = {d: records[f"history-{size}-{d}"] for d in DIRECTIONS}
    base = rows["left"]
    for row in rows.values():
        require(row["center"] == base["center"] and row["scale"] == base["scale"]
                and signature(row["origin"]) == signature(base["origin"]), "different presentation")
    edges = {d: edge(row, d) for d, row in rows.items()}
    result = {"identifierFrame": base["origin"]["identifier"]["frame"], "genericFrame": base["origin"]["generic"]["frame"],
              "matchingIdentityAndGeometry": node(base["origin"]["identifier"]) == node(base["origin"]["generic"]),
              "labelFrames": [b["frame"] for b in base["byLabel"]],
              "edges": edges, "assumption": "contiguous central cross-sections, +/- one display pixel per edge"}
    for axis, pair in (("width", ("left", "right")), ("height", ("up", "down"))):
        padding = 2 / base["scale"]
        low = max(0, sum(edges[d][0] for d in pair) - padding)
        high = None if any(edges[d][1] is None for d in pair) else sum(edges[d][1] for d in pair) + padding
        status = "at least 44" if low >= 44 else "below 44" if high is not None and high < 44 else "inconclusive"
        if not result["matchingIdentityAndGeometry"]:
            status = "inconclusive"
        result[axis] = dict(low=low, high=high, measured=status)
    return result


def material(row):
    labels, ids = row["byLabel"], row["byID"]
    require(all(n.get("label") == "PETG" for n in labels) and all(n.get("id") == MATERIAL for n in ids),
            "query changed during observation")
    kinds = {"0": "conditional", "1": "section-loop-text", "2": "loop-text", "3": "section-explicit-text",
             "4": "section-loop-label", "5": "top-label", "6": "top-text"}
    key = row["key"]
    if key.startswith("probe-"):
        path = kinds[key.split("-")[-1]]
    else:
        require(key.startswith("real-") and ("-chip-" in key or "-menu-" in key), "unknown path")
        path = "direct chip" if "-chip-" in key else "actual inventory menu"
    if len(labels) == 1 and len(ids) == 1 and node(labels[0]) == node(ids[0]):
        result = "matching button identity and geometry"
    elif len(labels) == 1 and not ids and labels[0]["id"] == "":
        result = "label present without identifier"
    elif not labels and not ids:
        result = "no exact PETG match"
    else:
        result = "ambiguous or differing nodes"
    return dict(path=path, width=row["width"], observation=result, allRoles=row["allRoles"],
                labels=[(n["role"], n["id"], n["selected"]) for n in labels],
                more=[n["value"] for n in row["more"]], noNFC=[n["id"] for n in row["control"]])


if __name__ == "__main__":
    records = {}
    for path in sys.argv[1:]:
        item = json.loads(Path(path).read_bytes())
        require(item["key"] not in records, "duplicate input")
        records[item["key"]] = item
    require(records, "supply extracted probe JSON attachments")
    for key, item in records.items():
        if not key.startswith("history-"):
            try:
                print(key, json.dumps(item if key.endswith("-profile") else material(item)))
            except (KeyError, TypeError, ValueError, IndexError) as error:
                print(key, "unresolved", error)
    for size in ("large", "ax5"):
        if any(k.startswith("history-" + size + "-") for k in records):
            try:
                print(size, json.dumps(history(records, size)))
            except (KeyError, TypeError, ValueError, IndexError) as error:
                print(size, "inconclusive", error)
