#!/usr/bin/env python3
"""Generate tools/digest/log_sites.json and tools/digest/known_content.json.

Python 3.9+ compatible, stdlib only.
"""

import argparse
import hashlib
import json
import os
import re
import sys
from pathlib import Path
from typing import Any, Dict, List, Optional, Set, Tuple

REPO_ROOT = Path(__file__).resolve().parent.parent.parent
VALORANT_APP_DIR = REPO_ROOT / "ValorantApp"
ENUMS_DIR = VALORANT_APP_DIR / "Valorant" / "Enums"
OUT_DIR = Path(__file__).resolve().parent
LOG_SITES_PATH = OUT_DIR / "log_sites.json"
KNOWN_CONTENT_PATH = OUT_DIR / "known_content.json"

LOG_LEVEL_MAP = {
    "LogTrace": "VRB",
    "LogDebug": "DBG",
    "LogInformation": "INF",
    "LogWarning": "WRN",
    "LogError": "ERR",
    "LogCritical": "FTL",
    "ApiInformation": "INF",
    "ApiOnlyWarning": "WRN",
    "ApiWarning": "WRN",
    "ApiError": "ERR",
}

CALL_PATTERN = re.compile(
    r"\b(?:Logger|_logger|logger)\s*\.\s*"
    r"(Log(?:Trace|Debug|Information|Warning|Error|Critical)"
    r"|Api(?:Information|OnlyWarning|Warning|Error))\s*\("
)

METHOD_SIG_PATTERN = re.compile(
    r"^\s*(?:\[.*?\]\s*)*"
    r"(?:public|private|protected|internal)\s+"
    r"(?:(?:static|async|virtual|override|sealed|new|partial|extern|unsafe)\s+)*"
    r"(?:[\w<>\[\],\.\?\s]+?\s+)?"
    r"([A-Za-z_]\w*)\s*(?:<[^>]+>)?\s*\("
)

CONTROL_KEYWORDS = {
    "if", "for", "foreach", "while", "switch", "catch", "using", "lock", "return", "new", "nameof", "typeof", "sizeof"
}

SIMPLE_ESCAPES = {
    "\\": "\\",
    '"': '"',
    "'": "'",
    "n": "\n",
    "r": "\r",
    "t": "\t",
    "0": "\0",
    "a": "\a",
    "b": "\b",
    "f": "\f",
    "v": "\v",
}


def strip_comments_preserve_lines(source: str) -> str:
    """Replace C# comments with spaces while preserving newlines and string literals."""
    out: List[str] = []
    n = len(source)
    i = 0

    def copy_char(ch: str) -> None:
        out.append(ch)

    def blank_char(ch: str) -> None:
        out.append("\n" if ch == "\n" else " ")

    def scan_verbatim_string(start: int, interpolated: bool) -> int:
        copy_char(source[start])
        j = start + 1
        while j < n:
            ch = source[j]
            if ch == '"':
                copy_char(ch)
                if j + 1 < n and source[j + 1] == '"':
                    copy_char(source[j + 1])
                    j += 2
                    continue
                return j + 1
            if interpolated and ch == "{":
                copy_char(ch)
                if j + 1 < n and source[j + 1] == "{":
                    copy_char(source[j + 1])
                    j += 2
                    continue
                j = scan_interpolation_hole(j + 1)
                continue
            copy_char(ch)
            j += 1
        return j

    def scan_regular_string(start: int, interpolated: bool) -> int:
        copy_char(source[start])
        j = start + 1
        while j < n:
            ch = source[j]
            if ch == "\\":
                copy_char(ch)
                if j + 1 < n:
                    copy_char(source[j + 1])
                    j += 2
                    continue
                return j + 1
            if ch == '"':
                copy_char(ch)
                return j + 1
            if interpolated and ch == "{":
                copy_char(ch)
                if j + 1 < n and source[j + 1] == "{":
                    copy_char(source[j + 1])
                    j += 2
                    continue
                j = scan_interpolation_hole(j + 1)
                continue
            copy_char(ch)
            j += 1
        return j

    def scan_char_literal(start: int) -> int:
        copy_char(source[start])
        j = start + 1
        while j < n:
            ch = source[j]
            if ch == "\\":
                copy_char(ch)
                if j + 1 < n:
                    copy_char(source[j + 1])
                    j += 2
                    continue
                return j + 1
            copy_char(ch)
            j += 1
            if ch == "'":
                return j
        return j

    def scan_interpolation_hole(start: int) -> int:
        j = start
        depth = 1
        while j < n and depth > 0:
            ch = source[j]
            if ch == "{":
                copy_char(ch)
                depth += 1
                j += 1
            elif ch == "}":
                copy_char(ch)
                depth -= 1
                j += 1
            elif ch == '"':
                j = scan_regular_string(j, interpolated=False)
            elif ch == "'":
                j = scan_char_literal(j)
            elif source.startswith('$@"', j) or source.startswith('@$"', j):
                copy_char(source[j])
                copy_char(source[j + 1])
                j = scan_verbatim_string(j + 2, interpolated=True)
            elif source.startswith('@"', j):
                copy_char(source[j])
                j = scan_verbatim_string(j + 1, interpolated=False)
            elif source.startswith('$"', j):
                copy_char(source[j])
                j = scan_regular_string(j + 1, interpolated=True)
            else:
                copy_char(ch)
                j += 1
        return j

    while i < n:
        ch = source[i]
        if ch == "/" and i + 1 < n and source[i + 1] == "/":
            while i < n and source[i] != "\n":
                blank_char(source[i])
                i += 1
        elif ch == "/" and i + 1 < n and source[i + 1] == "*":
            blank_char(source[i])
            blank_char(source[i + 1])
            i += 2
            while i < n:
                if source[i] == "*" and i + 1 < n and source[i + 1] == "/":
                    blank_char(source[i])
                    blank_char(source[i + 1])
                    i += 2
                    break
                blank_char(source[i])
                i += 1
        elif source.startswith('$@"', i) or source.startswith('@$"', i):
            copy_char(source[i])
            copy_char(source[i + 1])
            i = scan_verbatim_string(i + 2, interpolated=True)
        elif source.startswith('@"', i):
            copy_char(source[i])
            i = scan_verbatim_string(i + 1, interpolated=False)
        elif source.startswith('$"', i):
            copy_char(source[i])
            i = scan_regular_string(i + 1, interpolated=True)
        elif ch == '"':
            i = scan_regular_string(i, interpolated=False)
        elif ch == "'":
            i = scan_char_literal(i)
        else:
            copy_char(ch)
            i += 1

    return "".join(out)


def skip_string_in_expr(text: str, pos: int) -> int:
    """Given pos at start of a C# string/char literal, return index just after it."""
    n = len(text)
    if text.startswith('$@"', pos) or text.startswith('@$"', pos):
        interpolated = True
        verbatim = True
        j = pos + 3
    elif text.startswith('@"', pos):
        interpolated = False
        verbatim = True
        j = pos + 2
    elif text.startswith('$"', pos):
        interpolated = True
        verbatim = False
        j = pos + 2
    elif text[pos] == '"':
        interpolated = False
        verbatim = False
        j = pos + 1
    elif text[pos] == "'":
        j = pos + 1
        while j < n:
            if text[j] == "\\":
                j += 2
                continue
            if text[j] == "'":
                return j + 1
            j += 1
        return j
    else:
        return pos + 1

    while j < n:
        ch = text[j]
        if verbatim:
            if ch == '"':
                if j + 1 < n and text[j + 1] == '"':
                    j += 2
                    continue
                return j + 1
        else:
            if ch == "\\":
                j += 2
                continue
            if ch == '"':
                return j + 1

        if interpolated and ch == "{":
            if j + 1 < n and text[j + 1] == "{":
                j += 2
                continue
            j += 1
            depth = 1
            while j < n and depth > 0:
                c = text[j]
                if c == "{":
                    depth += 1
                    j += 1
                elif c == "}":
                    depth -= 1
                    j += 1
                elif (
                    c in ('"', "'")
                    or text.startswith('$@"', j)
                    or text.startswith('@$"', j)
                    or text.startswith('@"', j)
                    or text.startswith('$"', j)
                ):
                    j = skip_string_in_expr(text, j)
                else:
                    j += 1
            continue
        j += 1
    return j


def split_call_args(text: str, open_paren_idx: int) -> Optional[List[str]]:
    """Extract top-level arguments from a call starting at '('."""
    n = len(text)
    i = open_paren_idx + 1
    args: List[str] = []
    arg_start = i
    paren_depth = 1
    bracket_depth = 0
    brace_depth = 0

    while i < n and paren_depth > 0:
        ch = text[i]
        if (
            ch in ('"', "'")
            or text.startswith('$@"', i)
            or text.startswith('@$"', i)
            or text.startswith('@"', i)
            or text.startswith('$"', i)
        ):
            i = skip_string_in_expr(text, i)
            continue
        if ch == "(":
            paren_depth += 1
        elif ch == ")":
            paren_depth -= 1
            if paren_depth == 0:
                arg = text[arg_start:i].strip()
                if arg or args:
                    args.append(arg)
                return args
        elif ch == "[":
            bracket_depth += 1
        elif ch == "]":
            bracket_depth -= 1
        elif ch == "{":
            brace_depth += 1
        elif ch == "}":
            brace_depth -= 1
        elif ch == "," and paren_depth == 1 and bracket_depth == 0 and brace_depth == 0:
            args.append(text[arg_start:i].strip())
            arg_start = i + 1
        i += 1

    return None


def parse_string_literal_segments(expr: str) -> Optional[List[Tuple[bool, str]]]:
    """Parse a single C# string literal into segments: (is_hole, text).

    For literal segments, is_hole is False and text is the unescaped literal text.
    For interpolation holes, is_hole is True and text is '{*}'.
    Returns None if expr is not a C# string literal.
    """
    s = expr.strip()
    if s.startswith('$@"') or s.startswith('@$"'):
        interpolated = True
        verbatim = True
        i = 3
    elif s.startswith('@"'):
        interpolated = False
        verbatim = True
        i = 2
    elif s.startswith('$"'):
        interpolated = True
        verbatim = False
        i = 2
    elif s.startswith('"'):
        interpolated = False
        verbatim = False
        i = 1
    else:
        return None

    segments: List[Tuple[bool, str]] = []
    chars: List[str] = []
    n = len(s)

    def flush_chars() -> None:
        if chars:
            segments.append((False, "".join(chars)))
            chars.clear()

    while i < n:
        ch = s[i]
        if verbatim:
            if ch == '"':
                if i + 1 < n and s[i + 1] == '"':
                    chars.append('"')
                    i += 2
                    continue
                if i + 1 == n:
                    flush_chars()
                    return segments
                return None
        else:
            if ch == "\\":
                if i + 1 < n:
                    esc = s[i + 1]
                    chars.append(SIMPLE_ESCAPES.get(esc, esc))
                    i += 2
                    continue
                return None
            if ch == '"':
                if i + 1 == n:
                    flush_chars()
                    return segments
                return None

        if interpolated and ch == "{":
            if i + 1 < n and s[i + 1] == "{":
                chars.append("{")
                i += 2
                continue
            flush_chars()
            segments.append((True, "{*}"))
            # Skip interpolation hole
            i += 1
            depth = 1
            while i < n and depth > 0:
                c = s[i]
                if c == "{":
                    depth += 1
                    i += 1
                elif c == "}":
                    depth -= 1
                    i += 1
                elif (
                    c in ('"', "'")
                    or s.startswith('$@"', i)
                    or s.startswith('@$"', i)
                    or s.startswith('@"', i)
                    or s.startswith('$"', i)
                ):
                    i = skip_string_in_expr(s, i)
                else:
                    i += 1
            continue

        if interpolated and ch == "}":
            if i + 1 < n and s[i + 1] == "}":
                chars.append("}")
                i += 2
                continue

        chars.append(ch)
        i += 1

    return None


def split_top_level_ternary(expr: str) -> Optional[Tuple[str, str]]:
    """If expr is a top-level ternary `cond ? true_expr : false_expr`, return (true_expr, false_expr)."""
    s = expr.strip()
    n = len(s)
    i = 0
    paren_depth = 0
    bracket_depth = 0
    brace_depth = 0
    q_idx = -1
    ternary_nesting = 0

    while i < n:
        ch = s[i]
        if (
            ch in ('"', "'")
            or s.startswith('$@"', i)
            or s.startswith('@$"', i)
            or s.startswith('@"', i)
            or s.startswith('$"', i)
        ):
            i = skip_string_in_expr(s, i)
            continue
        if ch == "(":
            paren_depth += 1
        elif ch == ")":
            paren_depth -= 1
        elif ch == "[":
            bracket_depth += 1
        elif ch == "]":
            bracket_depth -= 1
        elif ch == "{":
            brace_depth += 1
        elif ch == "}":
            brace_depth -= 1
        elif paren_depth == 0 and bracket_depth == 0 and brace_depth == 0:
            if ch == "?" and i + 1 < n and s[i + 1] not in ("?", "."):
                if q_idx == -1:
                    q_idx = i
                else:
                    ternary_nesting += 1
            elif ch == ":" and q_idx != -1:
                if ternary_nesting == 0:
                    return s[q_idx + 1 : i].strip(), s[i + 1 :].strip()
                ternary_nesting -= 1
        i += 1

    return None


def extract_concat_template(arg: str) -> Optional[Tuple[str, List[str], str]]:
    """Extract (prefix, literals, template) from a string literal or `+` concatenation."""
    parts: List[str] = []
    n = len(arg)
    i = 0
    part_start = 0
    paren_depth = 0
    bracket_depth = 0
    brace_depth = 0

    while i < n:
        ch = arg[i]
        if (
            ch in ('"', "'")
            or arg.startswith('$@"', i)
            or arg.startswith('@$"', i)
            or arg.startswith('@"', i)
            or arg.startswith('$"', i)
        ):
            i = skip_string_in_expr(arg, i)
            continue
        if ch == "(":
            paren_depth += 1
        elif ch == ")":
            paren_depth -= 1
        elif ch == "[":
            bracket_depth += 1
        elif ch == "]":
            bracket_depth -= 1
        elif ch == "{":
            brace_depth += 1
        elif ch == "}":
            brace_depth -= 1
        elif ch == "+" and paren_depth == 0 and bracket_depth == 0 and brace_depth == 0:
            parts.append(arg[part_start:i].strip())
            part_start = i + 1
        i += 1
    parts.append(arg[part_start:].strip())

    all_segments: List[Tuple[bool, str]] = []
    for idx, part in enumerate(parts):
        segs = parse_string_literal_segments(part)
        if segs is None:
            if idx == 0:
                return None
            # Non-literal trailing operand in concatenation -> treat as hole
            all_segments.append((True, "{*}"))
            continue
        all_segments.extend(segs)

    # Merge adjacent literal segments
    merged: List[Tuple[bool, str]] = []
    for is_hole, text in all_segments:
        if not is_hole and merged and not merged[-1][0]:
            merged[-1] = (False, merged[-1][1] + text)
        else:
            merged.append((is_hole, text))

    prefix = ""
    if merged and not merged[0][0]:
        prefix = merged[0][1]

    literals = [text for is_hole, text in merged if not is_hole and text]
    template = "".join(text for _, text in merged)
    return prefix, literals, template


def extract_message_variants(arg: str) -> Optional[List[Tuple[str, List[str], str]]]:
    """Extract one or more (prefix, literals, template) variants from a message argument.

    Handles top-level ternary expressions by returning one entry per branch.
    """
    ternary = split_top_level_ternary(arg)
    if ternary is not None:
        true_expr, false_expr = ternary
        left = extract_message_variants(true_expr)
        right = extract_message_variants(false_expr)
        if left is not None and right is not None:
            return left + right
        return None

    single = extract_concat_template(arg)
    if single is None:
        return None
    return [single]


def find_enclosing_method(lines: List[str], call_line_idx: int) -> str:
    """Best-effort regex on the nearest preceding C# method signature."""
    for idx in range(call_line_idx, -1, -1):
        line = lines[idx]
        m = METHOD_SIG_PATTERN.match(line)
        if m:
            name = m.group(1)
            if name not in CONTROL_KEYWORDS:
                return name
    return "<unknown>"


def scan_log_sites() -> Tuple[List[Dict[str, Any]], List[str]]:
    """Scan ValorantApp/**/*.cs for logging calls."""
    sites: List[Dict[str, Any]] = []
    unparsed: List[str] = []
    seen_ids: Set[str] = set()

    cs_files: List[Path] = []
    for root, dirs, files in os.walk(VALORANT_APP_DIR):
        dirs[:] = sorted(d for d in dirs if d not in ("bin", "obj"))
        for fname in sorted(files):
            if fname.endswith(".cs"):
                cs_files.append(Path(root) / fname)

    for path in cs_files:
        rel_path = path.relative_to(REPO_ROOT).as_posix()
        raw = path.read_text(encoding="utf-8-sig")
        clean = strip_comments_preserve_lines(raw)
        lines = clean.splitlines()
        file_call_order = 0

        for match in CALL_PATTERN.finditer(clean):
            method_called = match.group(1)
            level = LOG_LEVEL_MAP[method_called]
            open_paren_idx = match.end() - 1
            line_num = clean.count("\n", 0, match.start()) + 1

            args = split_call_args(clean, open_paren_idx)
            if not args:
                unparsed.append(f"{rel_path}:{line_num}")
                continue

            variants = extract_message_variants(args[0])
            if variants is None and len(args) >= 2:
                variants = extract_message_variants(args[1])

            if variants is None:
                unparsed.append(f"{rel_path}:{line_num}")
                continue

            enclosing = find_enclosing_method(lines, line_num - 1)
            for prefix, literals, template in variants:
                file_call_order += 1
                base_input = f"{rel_path}|{enclosing}|{level}|{template}"
                site_id = hashlib.sha1(base_input.encode("utf-8")).hexdigest()[:8]
                if site_id in seen_ids:
                    n = file_call_order
                    while True:
                        disambig_input = f"{base_input}|{n}"
                        candidate = hashlib.sha1(disambig_input.encode("utf-8")).hexdigest()[:8]
                        if candidate not in seen_ids:
                            site_id = candidate
                            break
                        n += 1
                seen_ids.add(site_id)

                sites.append({
                    "id": site_id,
                    "level": level,
                    "prefix": prefix,
                    "template": template,
                    "literals": literals,
                    "file": rel_path,
                    "method": enclosing,
                })

    assert len(sites) == len({s["id"] for s in sites}), "Site IDs must be unique"
    sites.sort(key=lambda s: (s["file"], s["method"], s["level"], s["template"], s["id"]))
    return sites, unparsed


def extract_enum_and_mapping_strings(cs_path: Path, enum_name: str, from_str_method: str, to_str_method: str) -> List[str]:
    """Extract enum member names, [Description(...)] strings, and API mapping strings."""
    text = strip_comments_preserve_lines(cs_path.read_text(encoding="utf-8-sig"))
    values: Set[str] = set()

    enum_match = re.search(rf"\bpublic\s+enum\s+{re.escape(enum_name)}\s*\{{(.*?)\}}", text, re.DOTALL)
    if enum_match:
        body = enum_match.group(1)
        for desc_m in re.finditer(r'\[Description\("([^"]+)"\)\]', body):
            values.add(desc_m.group(1))
        body_no_attr = re.sub(r"\[[^\]]*\]", "", body)
        body_no_pp = re.sub(r"(?m)^\s*#.*$", "", body_no_attr)
        for mem_m in re.finditer(r"\b([A-Za-z_]\w*)\b", body_no_pp):
            values.add(mem_m.group(1))

    for fn_name in (from_str_method, to_str_method):
        fn_match = re.search(rf"\b{re.escape(fn_name)}\s*\([^)]*\)\s*\{{", text)
        if not fn_match:
            continue
        start = fn_match.end()
        depth = 1
        i = start
        while i < len(text) and depth > 0:
            if text[i] == "{":
                depth += 1
            elif text[i] == "}":
                depth -= 1
            i += 1
        fn_body = text[start:i]
        for str_m in re.finditer(r'(?:case|return)\s+"([^"]+)"', fn_body):
            values.add(str_m.group(1))

    return sorted(values)


def generate_known_content() -> Dict[str, List[str]]:
    """Generate known_content.json data from ValorantApp/Valorant/Enums."""
    return {
        "agents": extract_enum_and_mapping_strings(
            ENUMS_DIR / "AgentsEnum.cs", "Agents", "AgentFromString", "StringFromAgent"
        ),
        "maps": extract_enum_and_mapping_strings(
            ENUMS_DIR / "MapsEnum.cs", "Maps", "MapFromString", "StringFromMap"
        ),
        "modes": extract_enum_and_mapping_strings(
            ENUMS_DIR / "ModesEnum.cs", "Modes", "ModeFromString", "StringFromMode"
        ),
    }


def format_json(obj: object) -> str:
    return json.dumps(obj, indent=2, ensure_ascii=False) + "\n"


def main(argv: Optional[List[str]] = None) -> int:
    parser = argparse.ArgumentParser(description="Generate log_sites.json and known_content.json.")
    parser.add_argument("--check", action="store_true", help="Exit 1 if committed files differ from generated output.")
    args = parser.parse_args(argv)

    sites, unparsed = scan_log_sites()
    known_content = generate_known_content()

    unmatchable = [s for s in sites if sum(len(lit) for lit in s["literals"]) == 0]
    if unmatchable:
        print(f"Unmatchable sites ({len(unmatchable)} with zero literal characters):", file=sys.stderr)
        for s in unmatchable:
            print(f"  {s['id']} [{s['level']}] {s['file']}::{s['method']} template={s['template']!r}", file=sys.stderr)

    if unparsed:
        print(f"Unparsed call sites ({len(unparsed)}):", file=sys.stderr)
        for loc in unparsed:
            print(f"  {loc}", file=sys.stderr)

    sites_json = format_json(sites)
    known_json = format_json(known_content)

    if args.check:
        diffs: List[str] = []
        for path, expected in ((LOG_SITES_PATH, sites_json), (KNOWN_CONTENT_PATH, known_json)):
            if not path.exists():
                diffs.append(f"Missing {path.relative_to(REPO_ROOT).as_posix()}")
            else:
                actual = path.read_text(encoding="utf-8")
                if actual != expected:
                    diffs.append(f"Out of date: {path.relative_to(REPO_ROOT).as_posix()}")
        if diffs:
            for d in diffs:
                print(d, file=sys.stderr)
            return 1
        return 0

    # Path.write_text has no newline= argument before Python 3.10.
    with open(str(LOG_SITES_PATH), "w", encoding="utf-8", newline="\n") as f:
        f.write(sites_json)
    with open(str(KNOWN_CONTENT_PATH), "w", encoding="utf-8", newline="\n") as f:
        f.write(known_json)
    return 0


if __name__ == "__main__":
    sys.exit(main())
