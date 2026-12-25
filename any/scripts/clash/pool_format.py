"""Read the generated POOL/EXITS tables without executing JavaScript."""
import json
import re


def _block(text, name, optional=False):
    match = re.search(r"var\s+" + name + r"\s*=\s*\[(.*?)\r?\n\];", text, re.S)
    if match:
        return match.group(1)
    if optional and not re.search(r"var\s+" + name + r"\s*=", text):
        return ""
    raise ValueError("Missing or malformed " + name + " table")


def parse_pool(text):
    nodes, seen = [], set()
    decoder = json.JSONDecoder()
    for line in _block(text, "POOL", optional=True).splitlines():
        line = line.strip()
        if not line or line.startswith("//"):
            continue
        # Decode JSON first: // inside a URL or password is data, not a comment.
        node, end = decoder.raw_decode(line)
        tail = line[end:].lstrip()
        if tail.startswith(","):
            tail = tail[1:].lstrip()
        if tail and not tail.startswith("//"):
            raise ValueError("Unexpected POOL row suffix")
        if not isinstance(node, dict) or not isinstance(node.get("name"), str) or not node["name"]:
            raise ValueError("POOL row requires a name")
        if node["name"] in seen:
            raise ValueError("Duplicate POOL name")
        seen.add(node["name"])
        nodes.append(node)
    return nodes


def parse_exits(text):
    rows = []
    pattern = re.compile(r"\[\s*'(exit-\d+)'\s*,\s*'([^']+)'\s*,\s*(\d+)\s*,\s*\[([^\]]*)\]\s*\]\s*,?\s*(?://.*)?$")
    for line in _block(text, "EXITS").splitlines():
        line = line.strip()
        if not line or line.startswith("//"):
            continue
        match = pattern.fullmatch(line)
        if not match:
            raise ValueError("Malformed EXITS row")
        raw = match[4].strip()
        members = []
        for token in raw.split(",") if raw else []:
            token = token.strip()
            if not re.fullmatch(r"'[^'\\\r\n]+'|\"[^\"\\\r\n]+\"", token):
                raise ValueError("Malformed EXITS member")
            members.append(token[1:-1])
        rows.append((match[1], match[2], int(match[3]), members))
    for column in (0, 1, 2):
        if len({row[column] for row in rows}) != len(rows):
            raise ValueError("Duplicate EXITS group, listener or port")
    return sorted(rows, key=lambda row: int(row[0].split("-")[1]))


def validate_exits(rows, depth, count=10):
    if len(rows) != count or {row[0] for row in rows} != {"exit-%02d" % n for n in range(1, count + 1)}:
        raise ValueError("Candidate exit groups do not match")
    for _, _, port, members in rows:
        if not 1 <= port <= 65535 or not 1 <= len(members) <= depth or len(set(members)) != len(members):
            raise ValueError("Invalid exit port or member list")


def merge_pool(proxies, pool):
    """Pool labels are owned by the generator; refresh their definitions too."""
    by_name = {node["name"]: node for node in pool}
    return [node for node in proxies if (node.get("name") if isinstance(node, dict) else node) not in by_name] + list(pool)
