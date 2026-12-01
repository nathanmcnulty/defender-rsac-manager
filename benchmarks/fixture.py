"""Generate the shared TSV and calculate the expected table observations."""
import argparse
from pathlib import Path

PAGE_SIZE = 25
FILTERS = ("engineering", "blocked", "device-099")
COLUMNS = ("Device", "Platform", "Team", "Status")


def devices():
    return [
        (f"device-{i:05d}", ("Windows", "macOS", "Linux")[i % 3],
         ("Engineering", "Operations", "Sales", "Support")[i % 4],
         "Blocked" if i % 7 == 0 else "Allowed")
        for i in range(10_000)
    ]


def expectations():
    rows = devices()
    yield "import", len(rows), 1, rows[:PAGE_SIZE]
    for query in FILTERS:
        matches = [row for row in rows if any(query in cell.lower() for cell in row)]
        yield f"filter:{query}", len(matches), 1, matches[:PAGE_SIZE]
    yield "next", len(matches), 2, matches[PAGE_SIZE:2 * PAGE_SIZE]


def write_fixture(path):
    path.write_bytes(
        ("\n".join("\t".join(row) for row in [COLUMNS, *devices()]) + "\n").encode("ascii")
    )


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    write_fixture(args.output)
