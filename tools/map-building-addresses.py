"""Convert an Overpass JSON export with building geometry into offline GeoJSON."""
import argparse
from collections import defaultdict
from contextlib import contextmanager, nullcontext
from datetime import datetime, timezone
import json
import math
import os
import sys
from pathlib import Path
from uuid import uuid4


def coordinates(points):
    result = [[p.get("lon"), p.get("lat")] for p in points]
    if any(not isinstance(v, (int, float)) or isinstance(v, bool) or not math.isfinite(v)
           for point in result for v in point):
        return []
    return result if all(abs(x) <= 180 and abs(y) <= 90 for x, y in result) else []


def rings(members):
    pending = [coordinates(m.get("geometry", [])) for m in members]
    if any(len(part) < 2 for part in pending):
        return None
    result = []
    while pending:
        ring = pending.pop()
        while ring[0] != ring[-1]:
            for i, part in enumerate(pending):
                if part[0] == ring[-1] or part[-1] == ring[-1]:
                    ring.extend((part if part[0] == ring[-1] else part[::-1])[1:])
                    pending.pop(i)
                    break
            else:
                return None
        if len(ring) < 4:
            return None
        result.append(ring)
    return result


def inside(point, ring):
    x, y = point
    found = False
    for (xi, yi), (xj, yj) in zip(ring, ring[1:]):
        if (yi > y) != (yj > y) and x < (xj - xi) * (y - yi) / (yj - yi) + xi:
            found = not found
    return found


def geometry(element):
    if element.get("type") == "node":
        point = coordinates([element])
        return {"type": "Point", "coordinates": point[0]} if point else None
    if not element.get("tags", {}).get("building"):
        return None
    if element.get("type") == "relation":
        if element.get("tags", {}).get("type") != "multipolygon":
            return None
        members = [m for m in element.get("members", []) if m.get("type") == "way"]
        outer = rings([m for m in members if m.get("role", "") in ("", "outer")])
        inner = rings([m for m in members if m.get("role") == "inner"])
        if not outer or inner is None:
            return None
        polygons = [[ring] for ring in outer]
        for hole in inner:
            owners = [polygon for polygon in polygons if inside(hole[0], polygon[0])]
            if len(owners) != 1:
                return None
            owners[0].append(hole)
        return {"type": "MultiPolygon", "coordinates": polygons}
    ring = coordinates(element.get("geometry", []))
    return {"type": "Polygon", "coordinates": [ring]} if len(ring) >= 4 and ring[0] == ring[-1] else None


def interior_point(shape):
    if shape["type"] == "Point":
        return shape
    polygons = shape["coordinates"] if shape["type"] == "MultiPolygon" else [shape["coordinates"]]
    for polygon in polygons:
        # A scan line between vertex heights cannot touch a vertex. Holes count as gaps.
        heights = sorted({y for ring in polygon for _, y in ring})
        if len(heights) < 2:
            continue
        low, high = max(zip(heights, heights[1:]), key=lambda span: span[1] - span[0])
        y = (low + high) / 2
        cuts = sorted(x1 + (y - y1) * (x2 - x1) / (y2 - y1)
                      for ring in polygon for (x1, y1), (x2, y2) in zip(ring, ring[1:])
                      if (y1 > y) != (y2 > y))
        if len(cuts) >= 2 and len(cuts) % 2 == 0:
            left, right = max(zip(cuts[::2], cuts[1::2]), key=lambda span: span[1] - span[0])
            if left < right:
                return {"type": "Point", "coordinates": [(left + right) / 2, y]}
    return None


def building_features(elements):
    for element in elements:
        tags = element.get("tags", {})
        shape = geometry(element)
        if not shape:
            continue
        emitted = set()
        for prefix in ("addr:", "addr2:", "addr3:"):
            street = tags.get(prefix + "street") or tags.get(prefix + "place")
            number = tags.get(prefix + "housenumber")
            if not street or not number:
                continue
            city = tags.get(prefix + "city") or tags.get("addr:city")
            props = {"address": ", ".join(filter(None, [city, street, number])), "housenumber": number}
            label = (street.strip().casefold(), number.strip().casefold())
            if label in emitted:
                continue
            emitted.add(label)
            if city:
                props["locality"] = city
            if element.get("id") is not None:
                props["osm_source"] = f"{element['type']}/{element['id']}"
            address_shape = shape
            if prefix != "addr:":
                props["address_role"] = "alternative"
                address_shape = interior_point(shape)
            if address_shape:
                yield {"type": "Feature", "geometry": address_shape, "properties": props}


def same_geometry(left, right):
    if left == right:
        return True
    if "Point" in (left["type"], right["type"]):
        return False

    def boundaries(shape):
        # Legacy catalogues encode the same closed rings with different starting points and winding.
        polygons = shape["coordinates"] if shape["type"] == "MultiPolygon" else [shape["coordinates"]]
        def edges(ring):
            return frozenset(tuple(sorted((tuple(a), tuple(b)))) for a, b in zip(ring, ring[1:]))
        return frozenset((edges(outer), frozenset(edges(ring) for ring in holes))
                         for outer, *holes in polygons)

    return boundaries(left) == boundaries(right)


def merge(features, imported):
    by_id = {}
    by_address = defaultdict(list)

    def label(feature):
        # Locality may have been added to the same building in a later export.
        return tuple(part.strip().casefold() for part in feature["properties"]["address"].rsplit(",", 2)[-2:])

    def index(pos, feature):
        address = label(feature)
        by_address[address].append(pos)
        origin = feature["properties"].get("osm_source")
        if origin:
            by_id[origin, address] = pos

    before = len(features)
    for pos, feature in enumerate(features):
        index(pos, feature)
    matched = set()
    locality_by_source = {}
    for feature in imported:
        props = feature["properties"]
        origin, address = props.get("osm_source"), label(feature)
        pos = by_id.get((origin, address))
        if pos is None:
            # With no OSM id, require the same address AND geometry. Names repeat across settlements.
            pos = next((i for i in by_address.get(address, [])
                        if (not origin or not features[i]["properties"].get("osm_source"))
                        and same_geometry(features[i]["geometry"], feature["geometry"])), None)
        if props.get("address_role") == "alternative" and "locality" not in props and origin in locality_by_source:
            props["locality"] = locality_by_source[origin]
        if pos is None:
            index(len(features), feature)
            features.append(feature)
            if origin and props.get("locality"):
                locality_by_source[origin] = props["locality"]
            continue
        if pos < before:
            matched.add(pos)
        existing = features[pos]
        previous = existing["properties"]
        if previous.get("address_source"):
            continue
        if origin:
            by_id[origin, address] = pos
        combined = {**previous, **props}
        if "locality" in previous and "locality" not in props and not same_geometry(existing["geometry"], feature["geometry"]):
            combined.pop("locality")
        features[pos] = {**existing, **feature, "properties": combined}
        if origin and combined.get("locality") and props.get("address_role") != "alternative":
            locality_by_source[origin] = combined["locality"]
    return len(features) - before, before - len(matched)


@contextmanager
def install_lock(destination):
    # Lock a stable sibling because replacing the catalogue changes its underlying file.
    # The OS releases the lock even if the importer crashes.
    with Path(str(destination) + ".lock").open("a+b") as lock:
        if os.name == "nt":
            import msvcrt
            lock.seek(0)
            msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
        else:
            import fcntl
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        yield


def prepare(source, destination, coverage, dry_run=False):
    data = json.loads(source.read_text(encoding="utf-8-sig"))
    if data.get("remark"):
        raise ValueError("Incomplete Overpass export. The existing catalogue was kept.")
    imported = list(building_features(data.get("elements", [])))
    if not imported:
        raise ValueError("No addressed buildings found. The existing catalogue was kept.")
    del data
    with nullcontext() if dry_run else install_lock(destination):
        catalogue = (json.loads(destination.read_text(encoding="utf-8-sig")) if destination.exists()
                     else {"type": "FeatureCollection", "features": []})
        if catalogue.get("type") != "FeatureCollection" or not isinstance(catalogue.get("features"), list):
            raise ValueError("Invalid existing catalogue. Restore a verified backup before importing.")
        features = catalogue["features"]
        added, retained = merge(features, imported)
        print(f"Всего адресных записей: {len(features)}. Новых: {added}. "
              f"Отсутствуют в выгрузке и будут сохранены: {retained}. Удалений: 0.")
        if dry_run:
            return len(features)
        metadata = catalogue.setdefault("avers", {})
        metadata["preparedAt"] = datetime.now(timezone.utc).isoformat(timespec="milliseconds")
        if coverage:
            metadata["coverage"] = coverage
        temporary = destination.with_name(destination.name + "." + uuid4().hex + ".tmp")
        try:
            with temporary.open("x", encoding="utf-8") as stream:
                json.dump(catalogue, stream, ensure_ascii=False, separators=(",", ":"), allow_nan=False)
            temporary.replace(destination)
        finally:
            temporary.unlink(missing_ok=True)
    return len(features)


def main():
    if not sys.stdout.isatty():
        sys.stdout.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    parser.add_argument("destination", type=Path)
    parser.add_argument("--coverage", help="Territory included in the source export")
    parser.add_argument("--dry-run", action="store_true", help="Preview the merge without writing any files")
    args = parser.parse_args()
    if not args.dry_run:
        args.destination.parent.mkdir(parents=True, exist_ok=True)
    try:
        prepare(args.source, args.destination, args.coverage, args.dry_run)
    except Exception:
        if args.dry_run:
            raise
        status = Path(str(args.destination) + ".status.json")
        receipt = status.with_name(status.name + "." + uuid4().hex + ".tmp")
        try:
            with receipt.open("x", encoding="utf-8") as stream:
                json.dump({"finishedAt": datetime.now(timezone.utc).isoformat(timespec="milliseconds"), "succeeded": False}, stream)
            receipt.replace(status)
        finally:
            receipt.unlink(missing_ok=True)
        raise


if __name__ == "__main__":
    main()
