#!/usr/bin/env python3
"""Match log message text against generated log_sites.json templates.

Python 3.9+ compatible, stdlib only.
"""

import re
from functools import lru_cache
from typing import Any, Dict, Optional, Pattern, Sequence, Tuple


@lru_cache(maxsize=512)
def _compile_template(template: str) -> Pattern[str]:
    """Compile a site template with `{*}` holes into a DOTALL start-anchored regex."""
    parts = template.split("{*}")
    pattern = "^" + "(.*?)".join(re.escape(part) for part in parts)
    return re.compile(pattern, re.DOTALL)


def match_line(
    message: str,
    sites: Sequence[Dict[str, Any]],
    level: Optional[str] = None,
) -> Optional[str]:
    """Return the best-matching site id for `message`, or None if nothing matches.

    Skips templates with zero literal characters. Prefers the matching template
    with the most literal characters; ties are broken by `level` match if given.
    """
    best_id: Optional[str] = None
    best_score: Tuple[int, int] = (-1, -1)

    for site in sites:
        literals = site.get("literals") or ()
        literal_len = sum(len(lit) for lit in literals)
        if literal_len == 0:
            continue

        template = site.get("template", "")
        if _compile_template(template).match(message) is None:
            continue

        level_bonus = 1 if (level is not None and site.get("level") == level) else 0
        score = (literal_len, level_bonus)
        if score > best_score:
            best_score = score
            best_id = site["id"]

    return best_id
