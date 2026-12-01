import concurrent.futures
import multiprocessing
import os
import pathlib
import sqlite3
import tempfile


def connect(path):
    db = sqlite3.connect(path, timeout=5, isolation_level=None)
    db.execute("PRAGMA synchronous=EXTRA")
    assert db.execute("PRAGMA synchronous").fetchone() == (3,)
    assert db.execute("PRAGMA journal_mode").fetchone() == ("delete",)
    return db

def save(path, key, finish=True):
    with connect(path) as db:
        db.execute("BEGIN IMMEDIATE")
        row = db.execute(
            "INSERT INTO snapshots VALUES (?, ?) ON CONFLICT(id) DO NOTHING",
            (key, "offline before state"),
        )
        if finish:
            db.commit()
        else:
            db.rollback()
        return row.rowcount

def crash(path, key, commit):
    db = connect(path)
    db.execute("BEGIN IMMEDIATE")
    db.execute("INSERT INTO snapshots VALUES (?, ?)", (key, "offline before state"))
    if commit:
        db.commit()
    os._exit(23)

def run(path):
    db = connect(path)
    db.execute("CREATE TABLE snapshots (id TEXT PRIMARY KEY NOT NULL, body TEXT NOT NULL)")
    db.close()

    with concurrent.futures.ProcessPoolExecutor(max_workers=8) as pool:
        winners = sum(pool.map(save, [path] * 32, ["shared"] * 32))
    assert winners == 1, winners

    for key, commit in [("before-commit", False), ("after-commit", True)]:
        process = multiprocessing.Process(target=crash, args=(path, key, commit))
        process.start()
        process.join(10)
        assert process.exitcode == 23, process.exitcode
        with connect(path) as db:
            exists = db.execute("SELECT body FROM snapshots WHERE id=?", (key,)).fetchone()
            assert bool(exists) == commit
    assert save(path, "rollback", False) == 1
    assert save(path, "rollback") == 1
    assert save(path, "after-commit") == 0
    print(f"SQLite {sqlite3.sqlite_version}: 1/32 claims won; pre-commit exit absent; post-commit exit readable; uncommitted transaction rolled back; committed ID remained claimed")


if __name__ == "__main__":
    os.umask(0o077)
    with tempfile.TemporaryDirectory(prefix="sqlite-journal-probe-") as root:
        run(pathlib.Path(root) / "fixture.sqlite3")
