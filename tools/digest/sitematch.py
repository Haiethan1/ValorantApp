#!/usr/bin/env python3
"""Match log message text against generated log_sites.json templates.

Rules (docs/plans/prod-digest.md, section 1):
- A site is a candidate only if its level matches the line's level (when the line has one). Some helpers log at a
  level other than their name suggests, so if no site of that level matches, sites of any level are tried.
- A template needs at least MIN_LITERALS literal characters; looser ones match too much and are never used.
- Sites with identical (level, template) can't be told apart from the log. They share a group id: group_id().
- Among matches, the template with the most literal characters wins; ties go to the first site in table order.
Python 3.9, stdlib only.
"""

import hashlib
import re
from functools import lru_cache
from typing import Any, Dict, List, Optional, Pattern, Sequence

MIN_LITERALS = 8


@lru_cache(maxsize=1024)
def _compile_template(template: str) -> Pattern[str]:
    """Compile a site template with {*} holes into a DOTALL start-anchored regex."""
    parts = template.split("{*}")
    return re.compile("^" + "(.*?)".join(re.escape(p) for p in parts), re.DOTALL)


def literal_len(site: Dict[str, Any]) -> int:
    return sum(len(x) for x in (site.get("literals") or ()))


def usable(site: Dict[str, Any]) -> bool:
    return literal_len(site) >= MIN_LITERALS


def group_id(site: Dict[str, Any]) -> str:
    """Stable id shared by all sites with the same level and template."""
    key = "{}|{}".format(site.get("level", ""), site.get("template", ""))
    return "g" + hashlib.sha1(key.encode("utf-8")).hexdigest()[:8]


def groups(sites: Sequence[Dict[str, Any]]) -> Dict[str, List[str]]:
    """group id -> list of site ids in it."""
    out = {}  # type: Dict[str, List[str]]
    for s in sites:
        out.setdefault(group_id(s), []).append(s["id"])
    return out


def _best(message: str, candidates: Sequence[Dict[str, Any]]) -> Optional[Dict[str, Any]]:
    best = None
    best_len = -1
    for site in candidates:
        n = literal_len(site)
        if n < MIN_LITERALS or n <= best_len:
            continue
        if _compile_template(site.get("template", "")).match(message) is None:
            continue
        best, best_len = site, n
    return best


def match_site(message: str, sites: Sequence[Dict[str, Any]], level: Optional[str] = None) -> Optional[Dict[str, Any]]:
    """Return the best-matching site dict, or None."""
    if level is not None:
        hit = _best(message, [s for s in sites if s.get("level") == level])
        if hit is not None:
            return hit
    return _best(message, sites)


def match_line(message: str, sites: Sequence[Dict[str, Any]], level: Optional[str] = None) -> Optional[str]:
    """Return the group id of the best-matching site, or None. Group ids (not site ids) are what the digest counts."""
    hit = match_site(message, sites, level)
    return group_id(hit) if hit is not None else None
