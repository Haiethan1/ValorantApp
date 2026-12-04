#!/usr/bin/env python3
"""Fail-closed privacy backstop for the prod digest (docs/plans/prod-digest.md, section 2).

find_leaks(text, db_path) returns a list of short reasons; an empty list means the text is safe to post.
Reasons name the kind of finding and where its source came from, never the value itself.
Python 3.9, stdlib only. The DB is opened read-only.
"""

import re
import sqlite3
from typing import List, Optional, Set, Tuple
from urllib.parse import quote, unquote

# Columns whose values identify a person or an account. Matched against column names in every table, so
# a schema change that adds such a column is covered without editing this file.
_IDENTITY_COLUMN = re.compile(r"(name|tag|puuid|disc|user|guild|channel|account)", re.IGNORECASE)

# Shapes that must never appear, whatever the DB says.
_PATTERNS = [
    ("snowflake-shaped number", re.compile(r"(?<!\d)\d{17,20}(?!\d)")),
    ("long hex run", re.compile(r"[0-9a-fA-F]{32,}")),
    ("uuid", re.compile(r"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")),
    ("discord-token shape", re.compile(r"[A-Za-z0-9_-]{20,}\.[A-Za-z0-9_-]{6}\.[A-Za-z0-9_-]{20,}")),
    ("henrikdev key shape", re.compile(r"HDEV-[0-9a-fA-F-]{20,}", re.IGNORECASE)),
    ("long token-like run", re.compile(r"[A-Za-z0-9_\-]{32,}")),
]

# Short values collide with ordinary words and counts. A value is checked only if it is at least this long,
# and purely numeric values (tags such as 1234) only from this length (a bare tag identifies no one).
_MIN_LEN = 3
_MIN_NUMERIC_LEN = 6


def _identity_values(db_path: str) -> Tuple[Set[str], List[str]]:
    """Collect identity values from the DB. Returns (values, problems). Never raises."""
    values = set()  # type: Set[str]
    problems = []  # type: List[str]
    try:
        con = sqlite3.connect("file:{}?mode=ro".format(quote(db_path)), uri=True)
    except sqlite3.Error as e:
        return values, ["db open failed ({})".format(type(e).__name__)]
    try:
        tables = [r[0] for r in con.execute("SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'")]
        if not tables:
            problems.append("db has no tables")
        for table in tables:
            cols = [r[1] for r in con.execute('PRAGMA table_info("{}")'.format(table.replace('"', '""')))]
            for col in cols:
                if not _IDENTITY_COLUMN.search(col):
                    continue
                q = 'SELECT DISTINCT "{}" FROM "{}"'.format(col.replace('"', '""'), table.replace('"', '""'))
                for (v,) in con.execute(q):
                    if v is None:
                        continue
                    s = str(v).strip()
                    if len(s) < _MIN_LEN or (s.isdigit() and len(s) < _MIN_NUMERIC_LEN):
                        continue
                    values.add(s)
    except sqlite3.Error as e:
        problems.append("db read failed ({})".format(type(e).__name__))
    finally:
        con.close()
    return values, problems


def _contains(haystack_lower: str, value: str) -> bool:
    v = value.lower()
    if len(v) >= 6:
        return v in haystack_lower
    # Short values: whole-word match only, so "abc" doesn't fire inside "abcdef".
    return re.search(r"(?<![0-9a-z]){}(?![0-9a-z])".format(re.escape(v)), haystack_lower) is not None


def find_leaks(text: str, db_path: Optional[str]) -> List[str]:
    """Return reasons the text must not be posted. Fails closed: an unreadable DB is itself a finding."""
    reasons = []  # type: List[str]
    variants = [text, unquote(text), unquote(unquote(text))]
    for label, pat in _PATTERNS:
        if any(pat.search(t) for t in variants):
            reasons.append("pattern: " + label)
    if db_path is None:
        reasons.append("no db given: identity check not run")
        return reasons
    values, problems = _identity_values(db_path)
    reasons.extend(problems)
    lowered = [t.lower() for t in variants]
    hits = 0
    for v in values:
        encoded = quote(v)
        if any(_contains(h, v) or _contains(h, encoded) for h in lowered):
            hits += 1
    if hits:
        reasons.append("identity: {} DB value(s) found in output".format(hits))
    return reasons
