"""订单里的菜品只有分类编号（cateId），按每天抓的菜品档案补上分类名称（cateName）。只用于发给服务器，不改本地订单文件。"""

from __future__ import annotations

from pathlib import Path
from typing import Any

from .storage import read_json

_cache: tuple[str, float, dict[str, str]] | None = None


def load_names(out_dir: Path | None) -> dict[str, str]:
    """最近一份菜品档案里的 {分类编号: 名称}；读不到就返回空，订单照常同步。"""
    global _cache
    if out_dir is None:
        return {}
    try:
        files = sorted((out_dir / "dishes").glob("catalog_*.json"), reverse=True)
        for path in files[:3]:
            mtime = path.stat().st_mtime
            if _cache is not None and _cache[0] == str(path) and _cache[1] == mtime:
                return _cache[2]
            names: dict[str, str] = {}
            _walk((read_json(path) or {}).get("categoriesTree"), names)
            if names:
                _cache = (str(path), mtime, names)
                return names
    except Exception:
        pass
    return {}


def _walk(nodes: Any, names: dict[str, str]) -> None:
    for node in nodes if isinstance(nodes, list) else []:
        if not isinstance(node, dict):
            continue
        cid, name = node.get("categoryId"), str(node.get("categoryName") or "").strip()
        if cid and name:
            names[str(cid)] = name
        _walk(node.get("subCategoryDto"), names)


def with_names(items: Any, names: dict[str, str]) -> list[Any]:
    return [{**i, "cateName": names[str(i.get("cateId"))]} if isinstance(i, dict) and str(i.get("cateId")) in names else i
            for i in items or []]
