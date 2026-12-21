"""Read-only inventory of serialized objects in the installed REPLACED build."""

from collections import Counter
from pathlib import Path
import argparse
import json

import UnityPy


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("game_data", type=Path)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    sources = [path for path in args.game_data.glob("*.assets")]
    sources += sorted((args.game_data / "StreamingAssets" / "aa" / "StandaloneWindows64").glob("*.bundle"))
    records = []
    for index, path in enumerate(sources, 1):
        row = {"path": str(path), "bytes": path.stat().st_size}
        try:
            env = UnityPy.load(str(path))
            row["types"] = dict(Counter(obj.type.name for obj in env.objects))
            row["text_assets"] = []
            for obj in env.objects:
                if obj.type.name == "TextAsset":
                    try:
                        asset = obj.read()
                        row["text_assets"].append({"path_id": obj.path_id, "name": asset.m_Name,
                                                   "size": len(asset.m_Script)})
                    except Exception as exc:
                        row.setdefault("errors", []).append(str(exc)[:200])
        except Exception as exc:
            row["error"] = str(exc)[:300]
        records.append(row)
        if index % 10 == 0:
            print(f"{index}/{len(sources)}", flush=True)
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(records, ensure_ascii=False, indent=2), encoding="utf-8")
    print(f"Wrote {len(records)} sources to {args.output}")


if __name__ == "__main__":
    main()
