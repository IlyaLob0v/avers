import importlib.util
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from datetime import datetime

SCRIPT = Path(__file__).resolve().parents[1] / "tools" / "map-building-addresses.py"
spec = importlib.util.spec_from_file_location("map_addresses", SCRIPT)
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)


def points(values):
    return [{"lon": x, "lat": y} for x, y in values]


class AddressImportTests(unittest.TestCase):
    def test_prepared_catalogue_and_failed_refresh_are_distinct(self):
        with tempfile.TemporaryDirectory() as directory:
            source, target = Path(directory) / "in.json", Path(directory) / "buildings.geojson"
            source.write_text(json.dumps({"elements": [{"type": "node", "lat": 55, "lon": 73,
                "tags": {"addr:street": "Тестовая", "addr:housenumber": "1"}}]}), encoding="utf-8")
            command = [sys.executable, str(SCRIPT), str(source), str(target), "--coverage", "Омск"]
            subprocess.run(command, check=True, capture_output=True)
            installed = target.read_bytes()
            metadata = json.loads(installed)["avers"]
            self.assertEqual(metadata["coverage"], "Омск")
            self.assertIsNotNone(datetime.fromisoformat(metadata["preparedAt"]).tzinfo)
            status = Path(str(target) + ".status.json")
            self.assertFalse(status.exists())
            source.write_text('{"remark":"timeout"}', encoding="utf-8")
            self.assertNotEqual(subprocess.run(command, capture_output=True).returncode, 0)
            self.assertEqual(target.read_bytes(), installed)
            self.assertFalse(json.loads(status.read_text())["succeeded"])

    def test_success_commits_without_separate_receipt(self):
        with tempfile.TemporaryDirectory() as directory:
            source, target = Path(directory) / "in.json", Path(directory) / "buildings.geojson"
            target.write_text('{"type":"FeatureCollection","features":[]}', encoding="utf-8")
            Path(str(target) + ".status.json").mkdir()  # Запись квитанции недоступна.
            source.write_text(json.dumps({"elements": [{"type": "node", "lat": 55, "lon": 73,
                "tags": {"addr:street": "Тестовая", "addr:housenumber": "1"}}]}), encoding="utf-8")
            subprocess.run([sys.executable, str(SCRIPT), str(source), str(target)], check=True, capture_output=True)
            self.assertIn("preparedAt", json.loads(target.read_bytes())["avers"])

    def test_preview_install_and_repeat_keep_manual_aliases_locality_and_distinct_houses(self):
        ring = [(73, 55), (73.01, 55), (73.01, 55.01), (73, 55.01), (73, 55)]
        tags = {"building": "yes", "addr:street": "Главная улица", "addr:housenumber": "4",
                "addr2:place": "Новая площадь", "addr2:housenumber": "7"}
        fresh = {"type": "way", "id": 87, "tags": tags, "geometry": points(ring)}
        existing = {"type": "Feature", "properties": {"address": "Главная улица, 4", "housenumber": "4",
                     "locality": "Село"}, "geometry":{"type":"MultiPolygon","coordinates":[[ring[::-1]]]}}
        manual = {"type": "Feature", "properties": {"address": "Боковая улица, 1", "housenumber": "1",
                   "osm_source": "way/87", "address_source": "реестр"}, "geometry":{"type":"Point","coordinates":[73.005,55.005]}}
        far = {"type": "node", "id": 99, "tags":{"addr:street":"Главная улица","addr:housenumber":"4"},
               "lon": 80, "lat": 55}
        with tempfile.TemporaryDirectory() as directory:
            target, source = Path(directory) / "buildings.geojson", Path(directory) / "source.json"
            target.write_text(json.dumps({"type":"FeatureCollection","features":[existing,manual],
                                          "avers":{"coverage":"Омская область"}}), encoding="utf-8")
            source.write_text(json.dumps({"elements":[fresh,far]}), encoding="utf-8")
            cmd = [sys.executable, str(SCRIPT), str(source), str(target)]
            original = target.read_bytes()
            preview = subprocess.run(cmd + ["--dry-run"], capture_output=True, check=True)
            self.assertEqual(target.read_bytes(), original)
            self.assertEqual(len(list(Path(directory).iterdir())), 2)
            result = subprocess.run(cmd, capture_output=True, check=True)
            self.assertEqual(result.stdout, preview.stdout)
            catalogue = json.loads(target.read_bytes())
            self.assertEqual(catalogue["avers"]["coverage"], "Омская область")
            installed = catalogue["features"]
            primary, preserved, alias, other = installed
            self.assertEqual(preserved, manual)
            self.assertEqual(primary["properties"]["osm_source"], "way/87")
            self.assertEqual(primary["properties"]["locality"], "Село")
            self.assertEqual(alias["properties"]["locality"], "Село")
            self.assertEqual(alias["properties"]["address_role"], "alternative")
            self.assertEqual(alias["properties"]["osm_source"], "way/87")
            self.assertTrue(module.inside(alias["geometry"]["coordinates"], ring))
            self.assertEqual(other["properties"]["osm_source"], "node/99")
            subprocess.run(cmd, capture_output=True, check=True)
            self.assertEqual(json.loads(target.read_bytes())["features"], installed)
            # A later export also carries the manually verified address.
            tags.update({"addr3:street":"Боковая улица","addr3:housenumber":"1"})
            source.write_text(json.dumps({"elements":[fresh,far]}), encoding="utf-8")
            subprocess.run(cmd, capture_output=True, check=True)
            self.assertEqual(json.loads(target.read_bytes())["features"], installed)

    def test_alias_label_avoids_courtyard_and_duplicate_name(self):
        outer = [(0, 0), (10, 0), (10, 10), (0, 10), (0, 0)]
        hole = [(1, 1), (9, 1), (9, 9), (1, 9), (1, 1)]
        tags = {"type": "multipolygon", "building": "yes", "addr:street": "Первая",
                "addr:housenumber": "6", "addr2:street": "Первая", "addr2:housenumber": "6",
                "addr3:street": "Вторая", "addr3:housenumber": "9", "addr:city": "Омск"}
        relation = {"type": "relation", "id": 1, "tags":tags, "members":[
            {"type":"way","role":"outer","geometry":points(outer)},
            {"type":"way","role":"inner","geometry":points(hole)}]}
        primary, alias = module.building_features([relation])
        self.assertEqual(primary["geometry"]["type"], "MultiPolygon")
        self.assertTrue(module.inside(alias["geometry"]["coordinates"], outer))
        self.assertFalse(module.inside(alias["geometry"]["coordinates"], hole))
        self.assertEqual(alias["properties"]["locality"], "Омск")

    def test_invalid_installed_catalogue_is_not_silently_overwritten(self):
        with tempfile.TemporaryDirectory() as directory:
            source, target = Path(directory) / "in.json", Path(directory) / "buildings.geojson"
            target.write_bytes(b"damaged")
            source.write_text(json.dumps({"elements":[{"type":"node","lon":73,"lat":55,
                 "tags":{"addr:street":"Тестовая","addr:housenumber":"1"}}]}), encoding="utf-8")
            result = subprocess.run([sys.executable, str(SCRIPT), str(source), str(target)], capture_output=True)
            self.assertNotEqual(result.returncode, 0)
            self.assertEqual(target.read_bytes(), b"damaged")

    def test_address_node_does_not_need_building_tag(self):
        features = list(module.building_features([{
            "type": "node", "lat": 55, "lon": 73.4,
            "tags": {"addr:street": "улица Тестовая", "addr:housenumber": "12 к2"}
        }]))
        self.assertEqual(features[0]["geometry"], {"type": "Point", "coordinates": [73.4, 55]})
        self.assertEqual(features[0]["properties"], {"address": "улица Тестовая, 12 к2", "housenumber": "12 к2"})

    def test_building_preserves_full_address_and_geometry(self):
        ring = points([(73, 55), (73.1, 55), (73.1, 55.1), (73, 55)])
        feature, = module.building_features([{
            "type": "way", "geometry": ring,
            "tags": {"building": "yes", "addr:city": "Омск", "addr:place": "Тестовый посёлок", "addr:housenumber": "4/2"}
        }])
        self.assertEqual(feature["properties"]["address"], "Омск, Тестовый посёлок, 4/2")
        self.assertEqual(feature["geometry"]["type"], "Polygon")

    def test_relation_joins_reversed_segments_and_keeps_courtyard(self):
        outer = [(73, 55), (73.1, 55), (73.1, 55.1), (73, 55.1), (73, 55)]
        inner = [(73.02, 55.02), (73.03, 55.02), (73.03, 55.03), (73.02, 55.02)]
        other = [(74, 55), (74.1, 55), (74.1, 55.1), (74, 55)]
        relation = {"type": "relation", "tags": {"building": "yes", "type": "multipolygon"}, "members": [
            {"type": "way", "role": "outer", "geometry": points(outer[:3])},
            {"type": "way", "role": "outer", "geometry": points(outer[2:][::-1])},
            {"type": "way", "role": "inner", "geometry": points(inner)},
            {"type": "way", "role": "outer", "geometry": points(other)}
        ]}
        geometry = module.geometry(relation)
        self.assertEqual(geometry["type"], "MultiPolygon")
        self.assertEqual(len(geometry["coordinates"]), 2)
        self.assertEqual(sorted(map(len, geometry["coordinates"])), [1, 2])
        self.assertIn([list(point) for point in inner], [hole for polygon in geometry["coordinates"] for hole in polygon[1:]])
        relation["members"].pop(1)
        self.assertIsNone(module.geometry(relation))

    def test_missing_address_invalid_coordinate_and_unclosed_ring_are_skipped(self):
        tags = {"building": "yes", "addr:street": "Тестовая", "addr:housenumber": "1"}
        for element in [
            {"type": "node", "lat": 100, "lon": 73, "tags": tags},
            {"type": "node", "lat": float("nan"), "lon": 73, "tags": tags},
            {"type": "node", "lat": 55, "lon": 73, "tags": {"addr:housenumber": "1"}},
            {"type": "way", "geometry": points([(73, 55), (74, 55), (74, 56), (73, 56)]), "tags": tags}
        ]:
            with self.subTest(element=element):
                self.assertEqual(list(module.building_features([element])), [])

    def test_incomplete_or_empty_export_keeps_installed_catalogue(self):
        with tempfile.TemporaryDirectory() as directory:
            source, target = Path(directory) / "source.json", Path(directory) / "buildings.geojson"
            target.write_text("existing catalogue", encoding="utf-8")
            for data in [{"remark": "runtime timeout", "elements": []}, {"elements": []}]:
                source.write_text(json.dumps(data), encoding="utf-8")
                result = subprocess.run([sys.executable, str(SCRIPT), str(source), str(target)], capture_output=True)
                self.assertNotEqual(result.returncode, 0)
                self.assertEqual(target.read_text(encoding="utf-8"), "existing catalogue")


if __name__ == "__main__":
    unittest.main()
