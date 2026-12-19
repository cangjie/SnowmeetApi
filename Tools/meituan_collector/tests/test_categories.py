import json
import tempfile
import unittest
from pathlib import Path

from meituan_collector import categories, sync


class CategoryNameTests(unittest.TestCase):
    def test_names_come_from_latest_catalog_and_local_doc_is_untouched(self):
        with tempfile.TemporaryDirectory() as tmp:
            out = Path(tmp)
            self.assertEqual(categories.load_names(out), {})
            (out / "dishes").mkdir()
            (out / "dishes" / "catalog_2026-12-18.json").write_text(json.dumps({"categoriesTree": [{"categoryId": 1, "categoryName": "旧名"}]}), "utf-8")
            (out / "dishes" / "catalog_2026-12-19.json").write_text(json.dumps({"categoriesTree": [
                {"categoryId": 1, "categoryName": "酒水", "subCategoryDto": [{"categoryId": 2, "categoryName": "啤酒"}]}]}), "utf-8")
            names = categories.load_names(out)
            self.assertEqual(names, {"1": "酒水", "2": "啤酒"})
            doc = {"kind": "店内", "version": 1, "fullDigest": "h", "detail": {"orderBase": {"orderNo": "A", "status": 200},
                   "itemList": [{"name": "朝日", "cateId": 1}, {"name": "未知", "cateId": 9}]}}
            item = sync.build_sync_item(doc, "2026-12-19", names)
            rows = json.loads(item["latest_json"])["detail"]["itemList"]
            self.assertEqual(rows[0]["cateName"], "酒水")
            self.assertNotIn("cateName", rows[1])
            self.assertEqual(item["content_hash"], "h")
            self.assertNotIn("cateName", doc["detail"]["itemList"][0])


if __name__ == "__main__":
    unittest.main()
